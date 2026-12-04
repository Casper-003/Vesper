using System.Security.Cryptography;
using System.Text.Json;

namespace Vesper.Core;

public sealed record SeparatedCacheHit(
    string ContentHash,
    string ModelId,
    string FilePath,
    long SizeBytes,
    bool MatchesPreferredModel);

public sealed record CacheMigrationProgress(
    int CompletedFiles,
    int TotalFiles,
    long CopiedBytes,
    long TotalBytes,
    string StatusText);

public sealed record CacheMigrationResult(
    bool Succeeded,
    int MigratedFiles,
    long MigratedBytes,
    IReadOnlyList<string> DeferredOldFiles,
    string? ErrorMessage = null);

public sealed class SeparatedCacheStore
{
    private const string IndexFileName = "cache-index.json";

    private sealed class CacheIndexDocument
    {
        public List<CacheEntryRecord> Entries { get; set; } = [];
        public Dictionary<string, string> FileFingerprints { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class CacheEntryRecord
    {
        public string ContentHash { get; set; } = "";
        public string ModelId { get; set; } = "";
        public string FileName { get; set; } = "";
        public long SizeBytes { get; set; }
        public DateTimeOffset CreatedUtc { get; set; }
        public DateTimeOffset LastAccessUtc { get; set; }
    }

    private readonly Lock gate = new();
    private readonly TimeProvider clock;
    private string cacheDirectory;
    private CacheIndexDocument index = new();

    public string CacheDirectory
    {
        get { lock (gate) return cacheDirectory; }
    }

    public SeparatedCacheStore(string cacheDirectory, TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(cacheDirectory))
            throw new ArgumentException("Cache directory cannot be empty.", nameof(cacheDirectory));
        this.cacheDirectory = NormalizeDirectoryPath(cacheDirectory);
        clock = timeProvider ?? TimeProvider.System;
        LoadIndexLocked();
    }

    public static string NormalizeDirectoryPath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static string BuildFingerprintKey(string mediaPath)
    {
        string fullPath = Path.GetFullPath(mediaPath);
        var info = new FileInfo(fullPath);
        if (!info.Exists) return "";
        return $"{fullPath.ToUpperInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
    }

    public static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken ct = default)
    {
        await using var stream = new FileStream(
            Path.GetFullPath(filePath),
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 131072,
            useAsync: true);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[131072];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            sha.AppendData(buffer, 0, read);
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    public string GetTargetFlacPath(string contentHash, string modelId)
    {
        string hashPrefix = contentHash.Length >= 32 ? contentHash[..32].ToLowerInvariant() : contentHash.ToLowerInvariant();
        string safeModel = string.Concat(modelId.Where(c => char.IsLetterOrDigit(c) || c is '_' or '-')).ToLowerInvariant();
        if (string.IsNullOrEmpty(safeModel)) safeModel = "model";
        lock (gate)
            return Path.Combine(cacheDirectory, $"{hashPrefix}_{safeModel}.flac");
    }

    public bool TryLookupByFilePath(string mediaPath, string preferredModelId, out SeparatedCacheHit? hit)
    {
        hit = null;
        if (string.IsNullOrWhiteSpace(mediaPath)) return false;
        string fp = BuildFingerprintKey(mediaPath);
        if (fp.Length == 0) return false;

        lock (gate)
        {
            if (!index.FileFingerprints.TryGetValue(fp, out string? contentHash) || string.IsNullOrWhiteSpace(contentHash))
                return false;
            return TryLookupByContentHashLocked(contentHash, preferredModelId, out hit);
        }
    }

    public bool TryLookupByContentHash(string contentHash, string preferredModelId, string? registerMediaPath, out SeparatedCacheHit? hit)
    {
        hit = null;
        if (string.IsNullOrWhiteSpace(contentHash)) return false;
        string normalizedHash = contentHash.Trim().ToLowerInvariant();

        lock (gate)
        {
            bool dirty = false;
            if (!string.IsNullOrWhiteSpace(registerMediaPath))
            {
                string fp = BuildFingerprintKey(registerMediaPath);
                if (fp.Length > 0 && (!index.FileFingerprints.TryGetValue(fp, out string? existingHash) || existingHash != normalizedHash))
                {
                    index.FileFingerprints[fp] = normalizedHash;
                    dirty = true;
                }
            }

            bool found = TryLookupByContentHashLocked(normalizedHash, preferredModelId, out hit);
            if (dirty) SaveIndexLocked();
            return found;
        }
    }

    private bool TryLookupByContentHashLocked(string contentHash, string preferredModelId, out SeparatedCacheHit? hit)
    {
        hit = null;
        var candidates = index.Entries
            .Where(e => string.Equals(e.ContentHash, contentHash, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => string.Equals(e.ModelId, preferredModelId, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(e => e.LastAccessUtc)
            .ToList();

        bool pruned = false;
        foreach (var entry in candidates)
        {
            string fullPath = Path.Combine(cacheDirectory, entry.FileName);
            if (IsValidFlacFile(fullPath, out long sizeBytes))
            {
                entry.SizeBytes = sizeBytes;
                bool matches = string.Equals(entry.ModelId, preferredModelId, StringComparison.OrdinalIgnoreCase);
                hit = new SeparatedCacheHit(entry.ContentHash, entry.ModelId, fullPath, sizeBytes, matches);
                if (pruned) SaveIndexLocked();
                return true;
            }
            index.Entries.Remove(entry);
            pruned = true;
        }

        if (pruned) SaveIndexLocked();
        return false;
    }

    public void Touch(string contentHash, string modelId)
    {
        lock (gate)
        {
            var entry = index.Entries.FirstOrDefault(e =>
                string.Equals(e.ContentHash, contentHash, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.ModelId, modelId, StringComparison.OrdinalIgnoreCase));
            if (entry is null) return;
            entry.LastAccessUtc = clock.GetUtcNow();
            SaveIndexLocked();
        }
    }

    public void RegisterFile(string? mediaPath, string contentHash, string modelId, string flacPath)
    {
        string normalizedHash = contentHash.Trim().ToLowerInvariant();
        string fullFlac = Path.GetFullPath(flacPath);
        if (!IsValidFlacFile(fullFlac, out long sizeBytes))
            throw new FileNotFoundException("Generated FLAC cache file does not exist or is empty.", fullFlac);

        string fileName = Path.GetFileName(fullFlac);
        var now = clock.GetUtcNow();

        lock (gate)
        {
            if (!string.IsNullOrWhiteSpace(mediaPath))
            {
                string fp = BuildFingerprintKey(mediaPath);
                if (fp.Length > 0) index.FileFingerprints[fp] = normalizedHash;
            }

            var existing = index.Entries.FirstOrDefault(e =>
                string.Equals(e.ContentHash, normalizedHash, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.ModelId, modelId, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                if (!string.Equals(existing.FileName, fileName, StringComparison.OrdinalIgnoreCase))
                    DeleteBestEffort(Path.Combine(cacheDirectory, existing.FileName));
                existing.FileName = fileName;
                existing.SizeBytes = sizeBytes;
                existing.LastAccessUtc = now;
            }
            else
            {
                index.Entries.Add(new CacheEntryRecord
                {
                    ContentHash = normalizedHash,
                    ModelId = modelId,
                    FileName = fileName,
                    SizeBytes = sizeBytes,
                    CreatedUtc = now,
                    LastAccessUtc = now
                });
            }

            SaveIndexLocked();
        }
    }

    public (long TotalBytes, int FileCount) GetUsageStats()
    {
        lock (gate)
        {
            PruneMissingEntriesLocked();
            long total = 0;
            int count = 0;
            foreach (var entry in index.Entries)
            {
                string full = Path.Combine(cacheDirectory, entry.FileName);
                if (IsValidFlacFile(full, out long size))
                {
                    entry.SizeBytes = size;
                    total += size;
                    count++;
                }
            }
            return (total, count);
        }
    }

    public (long FreedBytes, int DeletedCount) EnforceLruLimit(long maxBytes, string? protectedFilePath = null)
    {
        if (maxBytes <= 0) return (0, 0);
        string? protectedFull = string.IsNullOrWhiteSpace(protectedFilePath) ? null : Path.GetFullPath(protectedFilePath);

        lock (gate)
        {
            bool changed = PruneMissingEntriesLocked();
            DeleteOrphanFlacFilesLocked(protectedFull);

            long total = 0;
            foreach (var entry in index.Entries)
            {
                string full = Path.Combine(cacheDirectory, entry.FileName);
                if (IsValidFlacFile(full, out long size))
                {
                    entry.SizeBytes = size;
                    total += size;
                }
            }

            if (total <= maxBytes)
            {
                if (changed) SaveIndexLocked();
                return (0, 0);
            }

            long freed = 0;
            int deleted = 0;
            foreach (var victim in index.Entries.OrderBy(e => e.LastAccessUtc).ThenBy(e => e.CreatedUtc).ToList())
            {
                if (total <= maxBytes) break;
                string full = Path.Combine(cacheDirectory, victim.FileName);
                if (protectedFull is not null && string.Equals(full, protectedFull, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (TryDeleteFile(full))
                {
                    total -= victim.SizeBytes;
                    freed += victim.SizeBytes;
                    deleted++;
                    index.Entries.Remove(victim);
                    changed = true;
                }
            }

            if (changed) SaveIndexLocked();
            return (freed, deleted);
        }
    }

    public (long FreedBytes, int DeletedCount, int SkippedLockedCount) ClearAll(string? protectedFilePath = null)
    {
        string? protectedFull = string.IsNullOrWhiteSpace(protectedFilePath) ? null : Path.GetFullPath(protectedFilePath);

        lock (gate)
        {
            long freed = 0;
            int deleted = 0;
            int skipped = 0;

            foreach (var entry in index.Entries.ToList())
            {
                string full = Path.Combine(cacheDirectory, entry.FileName);
                if (protectedFull is not null && string.Equals(full, protectedFull, StringComparison.OrdinalIgnoreCase))
                {
                    skipped++;
                    continue;
                }
                if (!File.Exists(full))
                {
                    index.Entries.Remove(entry);
                    continue;
                }
                long len = new FileInfo(full).Length;
                if (TryDeleteFile(full))
                {
                    freed += len;
                    deleted++;
                    index.Entries.Remove(entry);
                }
                else
                {
                    skipped++;
                }
            }

            // Clean any stray .flac or .tmp files
            if (Directory.Exists(cacheDirectory))
            {
                foreach (string file in Directory.EnumerateFiles(cacheDirectory, "*.flac", SearchOption.TopDirectoryOnly))
                {
                    string full = Path.GetFullPath(file);
                    if (protectedFull is not null && string.Equals(full, protectedFull, StringComparison.OrdinalIgnoreCase))
                        continue;
                    long len = new FileInfo(full).Length;
                    if (TryDeleteFile(full)) { freed += len; deleted++; }
                    else skipped++;
                }
                foreach (string tmp in Directory.EnumerateFiles(cacheDirectory, "*.tmp*", SearchOption.TopDirectoryOnly))
                    DeleteBestEffort(tmp);
            }

            if (index.Entries.Count == 0)
                index.FileFingerprints.Clear();

            SaveIndexLocked();
            return (freed, deleted, skipped);
        }
    }

    public static bool PathsOverlap(string dirA, string dirB)
    {
        string a = NormalizeDirectoryPath(dirA) + Path.DirectorySeparatorChar;
        string b = NormalizeDirectoryPath(dirB) + Path.DirectorySeparatorChar;
        return a.StartsWith(b, StringComparison.OrdinalIgnoreCase)
            || b.StartsWith(a, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<CacheMigrationResult> MigrateDirectoryAsync(
        string newDirectory,
        IProgress<CacheMigrationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(newDirectory))
            return new CacheMigrationResult(false, 0, 0, [], "目标缓存目录不能为空。");

        string targetDir = NormalizeDirectoryPath(newDirectory);
        string sourceDir;
        List<CacheEntryRecord> snapshotEntries;
        Dictionary<string, string> snapshotFingerprints;

        lock (gate)
        {
            sourceDir = cacheDirectory;
            if (string.Equals(sourceDir, targetDir, StringComparison.OrdinalIgnoreCase))
                return new CacheMigrationResult(false, 0, 0, [], "新位置与当前伴奏缓存目录相同。");
            if (PathsOverlap(sourceDir, targetDir))
                return new CacheMigrationResult(false, 0, 0, [], "新位置不能与当前缓存目录互相包含，请选择独立目录。");

            PruneMissingEntriesLocked();
            snapshotEntries = index.Entries.Select(e => new CacheEntryRecord
            {
                ContentHash = e.ContentHash,
                ModelId = e.ModelId,
                FileName = e.FileName,
                SizeBytes = e.SizeBytes,
                CreatedUtc = e.CreatedUtc,
                LastAccessUtc = e.LastAccessUtc
            }).ToList();
            snapshotFingerprints = new Dictionary<string, string>(index.FileFingerprints, StringComparer.OrdinalIgnoreCase);
        }

        // Verify target directory is writable and check free disk space.
        long totalBytes = 0;
        var filesToMigrate = new List<(CacheEntryRecord Entry, string SourcePath, long SizeBytes)>();
        foreach (var entry in snapshotEntries)
        {
            string src = Path.Combine(sourceDir, entry.FileName);
            if (IsValidFlacFile(src, out long len))
            {
                totalBytes += len;
                filesToMigrate.Add((entry, src, len));
            }
        }

        try
        {
            Directory.CreateDirectory(targetDir);
            string probe = Path.Combine(targetDir, $".vesper-write-probe-{Guid.NewGuid():N}");
            await File.WriteAllTextAsync(probe, "ok", ct).ConfigureAwait(false);
            File.Delete(probe);

            string? root = Path.GetPathRoot(targetDir);
            if (!string.IsNullOrWhiteSpace(root))
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady && drive.AvailableFreeSpace < totalBytes + 32L * 1024 * 1024)
                {
                    return new CacheMigrationResult(false, 0, 0, [],
                        $"目标磁盘剩余空间不足（需要约 {Math.Max(1, totalBytes / (1024.0 * 1024.0)):F0} MB）。");
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new CacheMigrationResult(false, 0, 0, [], $"无法写入目标目录：{ex.Message}");
        }

        var tempFiles = new List<string>();
        var finalMovedFiles = new List<string>();
        long copiedBytes = 0;
        int completedCount = 0;

        try
        {
            progress?.Report(new CacheMigrationProgress(0, filesToMigrate.Count, 0, totalBytes,
                filesToMigrate.Count == 0 ? "正在切换缓存目录…" : $"准备迁移 {filesToMigrate.Count} 个伴奏缓存…"));

            byte[] buffer = new byte[131072];
            foreach (var item in filesToMigrate)
            {
                ct.ThrowIfCancellationRequested();
                string dstFinal = Path.Combine(targetDir, item.Entry.FileName);
                string dstTemp = dstFinal + ".migrating";
                tempFiles.Add(dstTemp);

                string srcHash;
                string dstHash;
                using (var srcSha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                using (var dstSha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    await using (var srcStream = new FileStream(item.SourcePath, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, buffer.Length, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    await using (var dstStream = new FileStream(dstTemp, FileMode.Create, FileAccess.Write,
                        FileShare.None, buffer.Length, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        long fileCopied = 0;
                        int read;
                        while ((read = await srcStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                        {
                            srcSha.AppendData(buffer, 0, read);
                            await dstStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                            fileCopied += read;
                            copiedBytes += read;
                        }
                        await dstStream.FlushAsync(ct).ConfigureAwait(false);
                        if (fileCopied != item.SizeBytes)
                            throw new IOException($"迁移校验失败（长度不一致）：{item.Entry.FileName}");
                    }
                    srcHash = Convert.ToHexString(srcSha.GetHashAndReset());

                    await using var verifyStream = new FileStream(dstTemp, FileMode.Open, FileAccess.Read,
                        FileShare.Read, buffer.Length, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    int vRead;
                    while ((vRead = await verifyStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                        dstSha.AppendData(buffer, 0, vRead);
                    dstHash = Convert.ToHexString(dstSha.GetHashAndReset());
                }

                if (!string.Equals(srcHash, dstHash, StringComparison.Ordinal))
                    throw new IOException($"迁移校验失败（SHA-256 不一致）：{item.Entry.FileName}");

                File.Move(dstTemp, dstFinal, overwrite: true);
                tempFiles.Remove(dstTemp);
                finalMovedFiles.Add(dstFinal);
                completedCount++;
                progress?.Report(new CacheMigrationProgress(
                    completedCount, filesToMigrate.Count, copiedBytes, totalBytes,
                    $"正在迁移伴奏缓存 ({completedCount}/{filesToMigrate.Count})…"));
            }

            // Atomically write index to targetDir and switch active directory.
            var newDoc = new CacheIndexDocument
            {
                Entries = snapshotEntries,
                FileFingerprints = snapshotFingerprints
            };
            WriteIndexFile(targetDir, newDoc);

            lock (gate)
            {
                cacheDirectory = targetDir;
                index = newDoc;
            }

            // Cleanup old files after target is verified and active.
            var deferred = new List<string>();
            foreach (var item in filesToMigrate)
            {
                if (!TryDeleteFile(item.SourcePath))
                    deferred.Add(item.SourcePath);
            }
            TryDeleteFile(Path.Combine(sourceDir, IndexFileName));

            progress?.Report(new CacheMigrationProgress(completedCount, filesToMigrate.Count, copiedBytes, totalBytes, "缓存迁移完成"));
            return new CacheMigrationResult(true, completedCount, copiedBytes, deferred);
        }
        catch (Exception ex)
        {
            foreach (string tmp in tempFiles) DeleteBestEffort(tmp);
            foreach (string moved in finalMovedFiles) DeleteBestEffort(moved);
            DeleteBestEffort(Path.Combine(targetDir, IndexFileName));
            return new CacheMigrationResult(false, 0, 0, [],
                ex is OperationCanceledException ? "已取消缓存迁移，原缓存目录保留不变。" : $"缓存迁移失败：{ex.Message}");
        }
    }

    private void LoadIndexLocked()
    {
        string indexPath = Path.Combine(cacheDirectory, IndexFileName);
        if (!File.Exists(indexPath))
        {
            index = new CacheIndexDocument();
            return;
        }
        try
        {
            string json = File.ReadAllText(indexPath);
            index = JsonSerializer.Deserialize<CacheIndexDocument>(json) ?? new CacheIndexDocument();
            index.Entries ??= [];
            index.FileFingerprints ??= new(StringComparer.OrdinalIgnoreCase);
            if (PruneMissingEntriesLocked()) SaveIndexLocked();
        }
        catch
        {
            index = new CacheIndexDocument();
        }
    }

    private bool PruneMissingEntriesLocked()
    {
        bool changed = false;
        for (int i = index.Entries.Count - 1; i >= 0; i--)
        {
            string full = Path.Combine(cacheDirectory, index.Entries[i].FileName);
            if (!IsValidFlacFile(full, out _))
            {
                index.Entries.RemoveAt(i);
                changed = true;
            }
        }
        return changed;
    }

    private void DeleteOrphanFlacFilesLocked(string? protectedFull)
    {
        if (!Directory.Exists(cacheDirectory)) return;
        var tracked = index.Entries.Select(e => e.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.EnumerateFiles(cacheDirectory, "*.flac", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(file);
            if (tracked.Contains(name)) continue;
            string full = Path.GetFullPath(file);
            if (protectedFull is not null && string.Equals(full, protectedFull, StringComparison.OrdinalIgnoreCase))
                continue;
            DeleteBestEffort(full);
        }
    }

    private void SaveIndexLocked() => WriteIndexFile(cacheDirectory, index);

    private static void WriteIndexFile(string directory, CacheIndexDocument doc)
    {
        Directory.CreateDirectory(directory);
        string indexPath = Path.Combine(directory, IndexFileName);
        string tmpPath = indexPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            string json = JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, indexPath, overwrite: true);
        }
        finally
        {
            DeleteBestEffort(tmpPath);
        }
    }

    private static bool IsValidFlacFile(string path, out long sizeBytes)
    {
        sizeBytes = 0;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0) return false;
            sizeBytes = info.Length;
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static void DeleteBestEffort(string path) => TryDeleteFile(path);
}
