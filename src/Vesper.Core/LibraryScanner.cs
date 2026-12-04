using System.Diagnostics;
using System.Security.Cryptography;

namespace Vesper.Core;

public static class LibraryScanner
{
    public static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".m4v", ".mkv", ".avi", ".wmv", ".mov", ".webm", ".mp3", ".m4a", ".wav", ".flac", ".ogg", ".opus", ".ape", ".wma", ".aac" };
    private sealed record MediaFile(string Path, long Length, long Modified);
    private sealed record DirStemKey(string Directory, string NormalizedStem);

    private sealed class DirStemKeyComparer : IEqualityComparer<DirStemKey>
    {
        public static readonly DirStemKeyComparer Instance = new();
        public bool Equals(DirStemKey? x, DirStemKey? y) =>
            x is null ? y is null : y is not null
            && string.Equals(x.Directory, y.Directory, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.NormalizedStem, y.NormalizedStem, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(DirStemKey obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Directory),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.NormalizedStem));
    }

    public static async Task<ScanResult> ScanAsync(IEnumerable<string> directories, IEnumerable<Song> previous,
        CancellationToken cancellationToken = default, IReadOnlyDictionary<string, FileScanCache>? cache = null,
        IProgress<ScanProgress>? progress = null)
    {
        var timer = Stopwatch.StartNew();
        var lastReport = TimeSpan.MinValue;
        void Report(string phase, int completed, int total, bool force = false)
        {
            if (!force && lastReport != TimeSpan.MinValue && timer.Elapsed - lastReport < TimeSpan.FromMilliseconds(150)) return;
            lastReport = timer.Elapsed;
            progress?.Report(new(phase, completed, total));
        }
        Song[] oldSongs = previous.ToArray();
        var oldById = oldSongs.GroupBy(s => s.Id).ToDictionary(g => g.Key, g => g.First());
        var oldByPath = new Dictionary<string, Song>(StringComparer.OrdinalIgnoreCase);
        foreach (Song song in oldSongs)
            foreach (string path in song.Sources) oldByPath.TryAdd(path, song);
        foreach (Song song in oldSongs)
            foreach (string path in song.KnownSources ?? []) oldByPath.TryAdd(path, song);
        var stamps = cache is null ? new Dictionary<string, FileScanCache>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, FileScanCache>(cache, StringComparer.OrdinalIgnoreCase);
        var files = new List<MediaFile>();
        var warnings = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Report("正在检查目录", 0, 0, true);
        foreach (string directory in directories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(directory)) { warnings.Add($"目录不可用：{directory}"); continue; }
            var pending = new Stack<string>();
            pending.Push(directory);
            while (pending.TryPop(out string? current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    foreach (string child in Directory.EnumerateDirectories(current))
                        if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0) pending.Push(child);
                    foreach (string path in Directory.EnumerateFiles(current))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!Extensions.Contains(Path.GetExtension(path)) || !seen.Add(path)) continue;
                        try
                        {
                            var info = new FileInfo(path);
                            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            files.Add(new(path, info.Length, info.LastWriteTimeUtc.Ticks));
                            Report("正在检查目录", files.Count, 0);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        { warnings.Add($"无法读取：{path}（{ex.Message}）"); }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { warnings.Add($"无法扫描：{current}（{ex.Message}）"); }
            }
        }

        // Partition same-directory accompaniment attachments (e.g. *_inst / *(伴奏)) onto matching main stems.
        // Orphan instrumentals with no matching main track in the same folder remain regular playable songs.
        var mainStemsByDir = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (MediaFile file in files)
        {
            string stem = Path.GetFileNameWithoutExtension(file.Path);
            if (LocalInstrumentalMatcher.TryExtractBaseStem(stem, out _)) continue;
            string dir = Path.GetDirectoryName(file.Path) ?? "";
            if (!mainStemsByDir.TryGetValue(dir, out var set))
                mainStemsByDir[dir] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string normalized = LocalInstrumentalMatcher.NormalizeStem(stem);
            if (normalized.Length > 0) set.Add(normalized);
        }

        var mainFiles = new List<MediaFile>(files.Count);
        var foldedInstrumentals = new Dictionary<DirStemKey, List<MediaFile>>(DirStemKeyComparer.Instance);
        var foldedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (MediaFile file in files)
        {
            string stem = Path.GetFileNameWithoutExtension(file.Path);
            string dir = Path.GetDirectoryName(file.Path) ?? "";
            if (LocalInstrumentalMatcher.TryExtractBaseStem(stem, out string baseStem)
                && mainStemsByDir.TryGetValue(dir, out var dirStems))
            {
                string normBase = LocalInstrumentalMatcher.NormalizeStem(baseStem);
                if (normBase.Length > 0 && dirStems.Contains(normBase))
                {
                    var key = new DirStemKey(dir, normBase);
                    if (!foldedInstrumentals.TryGetValue(key, out var list))
                        foldedInstrumentals[key] = list = [];
                    list.Add(file);
                    foldedPaths.Add(file.Path);
                    continue;
                }
            }
            mainFiles.Add(file);
        }

        var found = new Dictionary<string, Song>();
        var aliases = new Dictionary<string, string>();
        var legacyUnavailableTitles = oldSongs.Where(song => song.Sources.Count == 0 && (song.KnownSources?.Count ?? 0) == 0
            && song.Id.Length == 64 && song.Id.All(Uri.IsHexDigit)).Select(song => song.Title)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        int hashedFiles = 0, processed = 0;
        long hashedBytes = 0;
        bool Unchanged(MediaFile file, out FileScanCache? stamp)
        {
            if (stamps.TryGetValue(file.Path, out var saved) && saved.Length == file.Length && saved.ModifiedUtcTicks == file.Modified)
            { stamp = saved; return true; }
            stamp = null; return false;
        }
        string? ExistingId(MediaFile file, string? hash)
        {
            if (Unchanged(file, out var saved)) return saved!.SongId;
            if (stamps.TryGetValue(file.Path, out var changed) && oldById.TryGetValue(changed.SongId, out var tracked))
            {
                if (hash is not null && hash == changed.ContentHash) return tracked.Id;
                if (tracked.Sources.Count <= 1 && (hash is null || changed.ContentHash is null)) return tracked.Id;
            }
            if (hash is not null && oldById.ContainsKey(hash)) return hash; // 兼容旧版 SHA256 歌曲 ID。
            if (!stamps.ContainsKey(file.Path) && oldByPath.TryGetValue(file.Path, out var old))
            {
                bool legacyHash = old.Id.Length == 64 && old.Id.All(Uri.IsHexDigit);
                if (hash is null || !legacyHash || string.Equals(hash, old.Id, StringComparison.OrdinalIgnoreCase)) return old.Id;
            }
            return null;
        }
        void Register(List<MediaFile> group, string? hash)
        {
            string[] existingIds = group.Select(file => ExistingId(file, hash)).OfType<string>().Distinct().ToArray();
            string id = existingIds.FirstOrDefault(candidate => oldById.ContainsKey(candidate))
                ?? existingIds.FirstOrDefault() ?? Guid.NewGuid().ToString("N");
            // 两个不同内容组不能因旧路径记录而共用同一 ID。
            if (found.ContainsKey(id)) id = Guid.NewGuid().ToString("N");
            string title = oldById.TryGetValue(id, out var old) ? old.Title : Path.GetFileNameWithoutExtension(group[0].Path);
            var knownSources = group.Select(file => file.Path).Concat(existingIds.Where(oldById.ContainsKey)
                .SelectMany(previousId => oldById[previousId].Sources.Concat(oldById[previousId].KnownSources ?? [])))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var attachedInstrumentals = new List<MediaFile>();
            var seenAttached = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (MediaFile file in group)
            {
                string dir = Path.GetDirectoryName(file.Path) ?? "";
                string normStem = LocalInstrumentalMatcher.NormalizeStem(Path.GetFileNameWithoutExtension(file.Path));
                if (normStem.Length > 0 && foldedInstrumentals.TryGetValue(new DirStemKey(dir, normStem), out var matched))
                {
                    foreach (MediaFile inst in matched)
                    {
                        if (seenAttached.Add(inst.Path)) attachedInstrumentals.Add(inst);
                    }
                }
            }

            var autoInstrumentalPaths = attachedInstrumentals
                .Select(inst => inst.Path)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            found[id] = new(id, title, group.Select(file => file.Path).ToList())
            {
                KnownSources = knownSources,
                AutoInstrumentalPaths = autoInstrumentalPaths
            };
            foreach (string previousId in existingIds)
                if (previousId != id && !found.ContainsKey(previousId)) aliases[previousId] = id;
            foreach (MediaFile file in group)
            {
                string? knownHash = hash;
                if (knownHash is null && Unchanged(file, out var saved)) knownHash = saved!.ContentHash;
                stamps[file.Path] = new(file.Length, file.Modified, id, knownHash);
            }
            foreach (MediaFile inst in attachedInstrumentals)
            {
                string? knownHash = Unchanged(inst, out var saved) ? saved!.ContentHash : null;
                stamps[inst.Path] = new(inst.Length, inst.Modified, id, knownHash);
                if (oldByPath.TryGetValue(inst.Path, out var oldInstSong)
                    && oldInstSong.Id != id
                    && !found.ContainsKey(oldInstSong.Id)
                    && oldInstSong.Sources.All(src => foldedPaths.Contains(src) || !File.Exists(src)))
                {
                    aliases[oldInstSong.Id] = id;
                }
            }
        }

        async Task<string?> ReadHashAsync(MediaFile file, string phase)
        {
            try
            {
                if (Unchanged(file, out var saved) && saved!.ContentHash is { Length: > 0 } known) return known;
                Report(phase, processed, mainFiles.Count);
                await using var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                string hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
                hashedFiles++; hashedBytes += stream.Length;
                var after = new FileInfo(file.Path);
                if (after.Length != file.Length || after.LastWriteTimeUtc.Ticks != file.Modified)
                { warnings.Add($"文件在扫描中发生变化，请刷新后重试：{file.Path}"); return null; }
                return hash;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { warnings.Add($"无法读取：{file.Path}（{ex.Message}）"); return null; }
        }

        foreach (var sizeGroup in mainFiles.GroupBy(file => file.Length))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidates = sizeGroup.ToList();
            if (candidates.Count == 1)
            {
                string? hash = null;
                MediaFile file = candidates[0];
                // 旧版失效记录没有保留来源路径；同名文件恢复时核对一次，以找回收藏关联。
                if (ExistingId(file, null) is null && legacyUnavailableTitles.Contains(Path.GetFileNameWithoutExtension(file.Path)))
                {
                    hash = await ReadHashAsync(file, "正在恢复历史歌曲关联");
                    if (hash is null) { processed++; continue; }
                }
                Register(candidates, hash); // 长度不同必然不是完全相同的文件，通常无需读取视频内容。
                processed++;
                Report("正在收录歌曲", processed, mainFiles.Count);
                continue;
            }
            var byHash = new Dictionary<string, List<MediaFile>>();
            foreach (MediaFile file in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? hash = await ReadHashAsync(file, "正在核对可能重复的文件");
                if (hash is not null)
                {
                    if (!byHash.TryGetValue(hash, out var matching)) byHash[hash] = matching = [];
                    matching.Add(file);
                }
                processed++;
                Report("正在核对歌曲", processed, mainFiles.Count);
            }
            foreach (var pair in byHash) Register(pair.Value, pair.Key);
        }
        foreach (Song old in oldSongs)
            if (!found.ContainsKey(old.Id) && !aliases.ContainsKey(old.Id)) found[old.Id] = old with { Sources = [], AutoInstrumentalPaths = [] };
        Report("扫描完成", mainFiles.Count, mainFiles.Count, true);
        return new(found.Values.OrderBy(s => s.Title, StringComparer.CurrentCultureIgnoreCase).ToList(), warnings,
            stamps, aliases, new(mainFiles.Count, hashedFiles, hashedBytes, timer.Elapsed));
    }
}
