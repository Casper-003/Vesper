using System.Text.Json;

namespace Vesper.Core;

public sealed record Song(string Id, string Title, List<string> Sources)
{
    public List<string> KnownSources { get; init; } = [];
    public List<string> AutoInstrumentalPaths { get; init; } = [];
    public string Artist => "未知艺人";
    public string? AvailablePath => Sources.FirstOrDefault(File.Exists);
    public string? AvailableAutoInstrumentalPath => AutoInstrumentalPaths.FirstOrDefault(File.Exists);
    public bool IsAvailable => AvailablePath is not null;
}

public sealed class LibraryState
{
    public List<string> Directories { get; set; } = [];
    public List<Song> Songs { get; set; } = [];
    public HashSet<string> Favorites { get; set; } = [];
    public Dictionary<string, DateTimeOffset> FavoriteAddedAt { get; set; } = [];
    public Dictionary<string, SongDetails> Details { get; set; } = [];
    public LibraryCatalog Catalog { get; set; } = new();
    public Dictionary<string, CachedArtistProfile> ArtistProfiles { get; set; } = [];
    public List<QueueEntry> PendingQueue { get; set; } = [];
    public QueueEntry? CurrentQueueSong { get; set; }
    public Dictionary<string, FileScanCache> ScanCache { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class LibraryStore(string path)
{
    public static string ResolveDefaultPath(string? localAppDataRoot = null)
    {
        string baseDir = localAppDataRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string target = Path.Combine(baseDir, "Vesper", "library.json");
        string legacy = Path.Combine(baseDir, "Vesper", "Prototype", "library.json");
        if (!File.Exists(target) && File.Exists(legacy))
        {
            string temp = target + ".migrating";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(legacy, temp, overwrite: true);
                File.Move(temp, target, overwrite: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (File.Exists(target)) return target;
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException) { }
                return legacy;
            }
        }
        return target;
    }

    private readonly SemaphoreSlim saveLock = new(1, 1);
    public string BackupPath => path + ".bak";
    public bool RecoveredFromBackup { get; private set; }
    public string? LastRecoveryNotice { get; private set; }
    public string? LastCorruptBackupPath { get; private set; }

    public static void ValidateState(LibraryState state)
    {
        if (state.Directories is null || state.Songs is null || state.Favorites is null
            || state.Directories.Any(string.IsNullOrWhiteSpace)
            || state.Songs.Any(s => s is null || string.IsNullOrWhiteSpace(s.Id) || s.Title is null || s.Sources is null)
            || state.Songs.Select(s => s.Id).Distinct().Count() != state.Songs.Count)
            throw new InvalidDataException("曲库记录结构不完整。");

        var pending = state.PendingQueue ?? [];
        var restoredQueue = (state.CurrentQueueSong is { } unfinished
            ? new[] { unfinished }.Concat(pending.Where(entry => entry is null || entry.Id != unfinished.Id))
            : pending).ToArray();
        if (restoredQueue.Any(entry => entry is null || entry.Id == Guid.Empty || string.IsNullOrWhiteSpace(entry.SongId) || entry.Title is null)
            || restoredQueue.Select(entry => entry.Id).Distinct().Count() != restoredQueue.Length)
            throw new InvalidDataException("待播记录结构不完整。");

        if (state.Details is not null && state.Details.Values.Any(value => value is null))
            throw new InvalidDataException("歌曲资料记录不完整。");
    }

    public async Task<LibraryState> LoadAsync()
    {
        RecoveredFromBackup = false;
        LastRecoveryNotice = null;
        LastCorruptBackupPath = null;

        if (!File.Exists(path))
        {
            if (File.Exists(BackupPath))
            {
                var recovered = await ReadAndValidateAsync(BackupPath);
                RestorePrimaryFromBackupBestEffort();
                RecoveredFromBackup = true;
                LastRecoveryNotice = "主曲库文件缺失，已自动从上一份备份恢复。";
                return recovered;
            }
            return new();
        }

        try
        {
            return await ReadAndValidateAsync(path);
        }
        catch (Exception primaryEx) when (primaryEx is JsonException or InvalidDataException or IOException)
        {
            if (File.Exists(BackupPath))
            {
                LibraryState? recovered = null;
                try
                {
                    recovered = await ReadAndValidateAsync(BackupPath);
                }
                catch
                {
                    // Fall through and rethrow the original primary exception.
                }

                if (recovered is not null)
                {
                    string corruptCopy = $"{path}.corrupt.{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.bak";
                    try
                    {
                        File.Copy(path, corruptCopy, overwrite: true);
                        LastCorruptBackupPath = corruptCopy;
                    }
                    catch
                    {
                        // Best-effort preservation of the corrupt file.
                    }

                    RestorePrimaryFromBackupBestEffort();
                    RecoveredFromBackup = true;
                    LastRecoveryNotice = "检测到曲库文件损坏，已自动从上一份备份恢复（已保留损坏副本）。";
                    return recovered;
                }
            }
            throw;
        }
    }

    private static async Task<LibraryState> ReadAndValidateAsync(string filePath)
    {
        await using var stream = File.OpenRead(filePath);
        var loaded = await JsonSerializer.DeserializeAsync<LibraryState>(stream)
            ?? throw new InvalidDataException("曲库记录为空，请先备份并检查本机曲库文件。");
        ValidateState(loaded);
        return loaded;
    }

    private void RestorePrimaryFromBackupBestEffort()
    {
        string temporary = path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            using (var source = File.OpenRead(BackupPath))
            using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
                16384, FileOptions.SequentialScan))
            {
                source.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch { }
        }
    }

    public async Task SaveAsync(LibraryState state, bool reconcileCatalog = true)
    {
        if (reconcileCatalog) state.Catalog.Reconcile(state);
        var snapshot = new LibraryState
        {
            Directories = [.. state.Directories], Songs = [.. state.Songs], Favorites = [.. state.Favorites],
            FavoriteAddedAt = new(state.FavoriteAddedAt),
            Details = new(state.Details),
            Catalog = state.Catalog.Snapshot(),
            ArtistProfiles = new(state.ArtistProfiles),
            PendingQueue = [.. state.PendingQueue], CurrentQueueSong = state.CurrentQueueSong,
            ScanCache = new(state.ScanCache, StringComparer.OrdinalIgnoreCase)
        };
        await saveLock.WaitAsync();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            string temporary = path + ".tmp";
            try
            {
                await Task.Run(async () =>
                {
                    await using var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
                        16384, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await JsonSerializer.SerializeAsync(output, snapshot, new JsonSerializerOptions { WriteIndented = true });
                    await output.FlushAsync();
                    output.Flush(flushToDisk: true);
                });
                if (File.Exists(path))
                    File.Replace(temporary, path, BackupPath, ignoreMetadataErrors: true);
                else
                    File.Move(temporary, path, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch { }
                throw;
            }
        }
        finally { saveLock.Release(); }
    }
}

public sealed record FileScanCache(long Length, long ModifiedUtcTicks, string SongId, string? ContentHash);
public sealed record ScanProgress(string Phase, int Completed, int Total);
public sealed record ScanStatistics(int Files, int HashedFiles, long HashedBytes, TimeSpan Elapsed);
public sealed record ScanResult(List<Song> Songs, List<string> Warnings,
    Dictionary<string, FileScanCache> Cache, Dictionary<string, string> Aliases, ScanStatistics Statistics);
