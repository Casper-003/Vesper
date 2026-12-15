using System.Security.Cryptography;
using System.Text;
using System.Globalization;
using System.Net;

namespace Vesper.Core;

public enum ArtworkDownloadPriority
{
    Foreground,
    Background
}

/// <summary>
/// Stores encoded artwork without retaining image bytes or decoded bitmaps in memory.
/// Share one instance between foreground artwork and background prefetching.
/// </summary>
public sealed class ArtworkDiskCache(HttpClient client, string directory, TimeProvider? timeProvider = null,
    int foregroundConcurrency = 4, int backgroundConcurrency = 2)
{
    public const long MaximumBytes = 8 * 1024 * 1024;
    public const long DefaultMaxBytes = 512L * 1024 * 1024;
    public static readonly TimeSpan MissingCacheCooldown = TimeSpan.FromDays(14);
    private const int BufferSize = 16 * 1024;
    private readonly DownloadGate downloadGate = new(foregroundConcurrency, backgroundConcurrency);
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    // A fixed number of locks coalesces identical URLs without growing a task/key cache
    // for every image in a large library. Collisions only delay another download.
    private readonly SemaphoreSlim[] stripes = Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public string DirectoryPath => directory;

    private sealed class DownloadGate
    {
        private sealed class Waiter(ArtworkDownloadPriority priority)
        {
            public ArtworkDownloadPriority Priority { get; } = priority;
            public TaskCompletionSource Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool Completed;
        }

        private readonly object gate = new();
        private readonly int foregroundLimit;
        private readonly int backgroundLimit;
        private readonly Queue<Waiter> foregroundWaiters = new();
        private readonly Queue<Waiter> backgroundWaiters = new();
        private int activeForeground;
        private int activeBackground;

        public DownloadGate(int foregroundLimit, int backgroundLimit)
        {
            if (foregroundLimit <= 0) throw new ArgumentOutOfRangeException(nameof(foregroundLimit));
            if (backgroundLimit <= 0) throw new ArgumentOutOfRangeException(nameof(backgroundLimit));
            this.foregroundLimit = foregroundLimit;
            this.backgroundLimit = backgroundLimit;
        }

        public async Task WaitAsync(ArtworkDownloadPriority priority, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Waiter? waiter = null;
            lock (gate)
            {
                if (priority == ArtworkDownloadPriority.Foreground)
                {
                    if (activeForeground + activeBackground < foregroundLimit)
                    {
                        activeForeground++;
                        return;
                    }
                    waiter = new(priority);
                    foregroundWaiters.Enqueue(waiter);
                }
                else
                {
                    PruneCompletedLocked(foregroundWaiters);
                    if (activeForeground == 0 && foregroundWaiters.Count == 0 && activeBackground < backgroundLimit)
                    {
                        activeBackground++;
                        return;
                    }
                    waiter = new(priority);
                    backgroundWaiters.Enqueue(waiter);
                }
            }

            CancellationTokenRegistration registration = default;
            if (token.CanBeCanceled)
            {
                registration = token.Register(static state =>
                {
                    var (self, target, ct) = ((DownloadGate, Waiter, CancellationToken))state!;
                    self.CancelWaiter(target, ct);
                }, (this, waiter, token));
            }
            try
            {
                await waiter.Tcs.Task.ConfigureAwait(false);
            }
            finally
            {
                await registration.DisposeAsync().ConfigureAwait(false);
            }
        }

        public void Release(ArtworkDownloadPriority priority)
        {
            List<TaskCompletionSource>? toWake = null;
            lock (gate)
            {
                if (priority == ArtworkDownloadPriority.Foreground) activeForeground--;
                else activeBackground--;
                toWake = PumpLocked();
            }
            WakeWaiters(toWake);
        }

        private void CancelWaiter(Waiter waiter, CancellationToken token)
        {
            List<TaskCompletionSource>? toWake = null;
            bool shouldCancel;
            lock (gate)
            {
                shouldCancel = !waiter.Completed;
                if (shouldCancel)
                {
                    waiter.Completed = true;
                    toWake = PumpLocked();
                }
            }
            if (shouldCancel) waiter.Tcs.TrySetCanceled(token);
            WakeWaiters(toWake);
        }

        private static void PruneCompletedLocked(Queue<Waiter> queue)
        {
            while (queue.TryPeek(out var head) && head.Completed) queue.Dequeue();
        }

        private List<TaskCompletionSource>? PumpLocked()
        {
            List<TaskCompletionSource>? toWake = null;
            while (activeForeground + activeBackground < foregroundLimit && foregroundWaiters.TryDequeue(out var fg))
            {
                if (fg.Completed) continue;
                fg.Completed = true;
                activeForeground++;
                (toWake ??= []).Add(fg.Tcs);
            }
            PruneCompletedLocked(foregroundWaiters);
            while (activeForeground == 0 && foregroundWaiters.Count == 0 && activeBackground < backgroundLimit && backgroundWaiters.TryDequeue(out var bg))
            {
                if (bg.Completed) continue;
                bg.Completed = true;
                activeBackground++;
                (toWake ??= []).Add(bg.Tcs);
            }
            return toWake;
        }

        private static void WakeWaiters(List<TaskCompletionSource>? toWake)
        {
            if (toWake is null) return;
            foreach (var tcs in toWake) tcs.TrySetResult();
        }
    }

    public static bool IsAllowed(Uri url)
    {
        if (!url.IsAbsoluteUri || url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || url.UserInfo.Length > 0) return false;
        string host = url.IdnHost;
        return host.Equals("coverartarchive.org", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".music.126.net", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".dzcdn.net", StringComparison.OrdinalIgnoreCase)
            || host.Equals("static.vocadb.net", StringComparison.OrdinalIgnoreCase)
            || host.Equals("commons.wikimedia.org", StringComparison.OrdinalIgnoreCase)
            || host.Equals("thumb.wikimedia.org", StringComparison.OrdinalIgnoreCase)
            || host.Equals("upload.wikimedia.org", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAllowedRedirectTarget(Uri initialUrl, Uri? finalUrl)
    {
        if (finalUrl is not { IsAbsoluteUri: true }
            || finalUrl.Scheme != Uri.UriSchemeHttps
            || !finalUrl.IsDefaultPort
            || finalUrl.UserInfo.Length > 0)
        {
            return false;
        }

        if (IsAllowed(finalUrl)) return true;

        if (initialUrl.IsAbsoluteUri
            && initialUrl.IdnHost.Equals("coverartarchive.org", StringComparison.OrdinalIgnoreCase))
        {
            string finalHost = finalUrl.IdnHost;
            return finalHost.Equals("archive.org", StringComparison.OrdinalIgnoreCase)
                || finalHost.EndsWith(".archive.org", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    public static bool HasSupportedImageSignature(ReadOnlySpan<byte> header)
    {
        // JPEG
        if (header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
            return true;
        // PNG
        if (header.Length >= 8
            && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47
            && header[4] == 0x0D && header[5] == 0x0A && header[6] == 0x1A && header[7] == 0x0A)
            return true;
        // WebP (RIFF....WEBP)
        if (header.Length >= 12
            && header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F'
            && header[8] == (byte)'W' && header[9] == (byte)'E' && header[10] == (byte)'B' && header[11] == (byte)'P')
            return true;
        return false;
    }

    public string GetCachePath(Uri url)
    {
        if (!IsAllowed(url)) throw new ArgumentException("Unsupported artwork URL.", nameof(url));
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url.AbsoluteUri)));
        return Path.Combine(directory, key + ".image");
    }

    public string GetThumbnailCachePath(Uri url)
    {
        if (!IsAllowed(url)) throw new ArgumentException("Unsupported artwork URL.", nameof(url));
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url.AbsoluteUri)));
        return Path.Combine(directory, "thumbs", key + ".thumb128.jpg");
    }

    public string GetLocalThumbnailCachePath(string filePath, long fileLength, long modifiedUtcTicks)
    {
        string raw = $"{filePath.ToUpperInvariant()}|{fileLength}|{modifiedUtcTicks}";
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
        return Path.Combine(directory, "thumbs", "local-" + key + ".thumb128.jpg");
    }

    public string GetLocalThumbnailMissingPath(string filePath, long fileLength, long modifiedUtcTicks)
        => GetLocalThumbnailCachePath(filePath, fileLength, modifiedUtcTicks) + ".none";

    public static bool IsCachedPath(string path) => IsCached(path);

    public bool TryGetCachedThumbnailPath(Uri url, out string path)
    {
        path = GetThumbnailCachePath(url);
        if (!IsCached(path)) return false;
        TouchWriteTimeIfStale(path);
        return true;
    }

    public bool TryGetCachedLocalThumbnailPath(string filePath, long fileLength, long modifiedUtcTicks, out string path)
    {
        path = GetLocalThumbnailCachePath(filePath, fileLength, modifiedUtcTicks);
        if (!IsCached(path)) return false;
        TouchWriteTimeIfStale(path);
        return true;
    }

    public bool HasLocalThumbnailMissingMarker(string filePath, long fileLength, long modifiedUtcTicks)
    {
        string path = GetLocalThumbnailMissingPath(filePath, fileLength, modifiedUtcTicks);
        try { return File.Exists(path); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public void ClearLocalThumbnailMissingMarker(string filePath, long fileLength, long modifiedUtcTicks)
    {
        DeleteBestEffort(GetLocalThumbnailMissingPath(filePath, fileLength, modifiedUtcTicks));
    }

    public bool IsKnownMissing(Uri url)
    {
        string path = GetCachePath(url);
        if (IsCached(path)) return false;
        string missing = path + ".missing";
        try
        {
            if (!File.Exists(missing)) return false;
            if (new FileInfo(missing).Length is > 0 and <= 64)
            {
                string[] fields = File.ReadAllText(missing).Split('|');
                if (fields.Length == 2 && int.TryParse(fields[0], CultureInfo.InvariantCulture, out int status)
                    && status is 404 or 410 && long.TryParse(fields[1], CultureInfo.InvariantCulture, out long seconds)
                    && seconds >= DateTimeOffset.MinValue.ToUnixTimeSeconds() && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                {
                    var checkedAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
                    var now = clock.GetUtcNow();
                    if (checkedAt <= now && now - checkedAt < MissingCacheCooldown)
                        return true;
                }
            }
            DeleteBestEffort(missing);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }

    public void ClearMissingMarker(Uri url)
    {
        DeleteBestEffort(GetCachePath(url) + ".missing");
    }

    public async Task WriteFileAtomicallyAsync(string targetPath, byte[] bytes, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        string? parent = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        string temporary = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await output.WriteAsync(bytes, token).ConfigureAwait(false);
                await output.FlushAsync(token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, targetPath, overwrite: true);
            DeleteBestEffort(targetPath + ".none");
        }
        finally
        {
            DeleteBestEffort(temporary);
        }
    }

    public async Task WriteLocalThumbnailMissingMarkerAsync(string filePath, long fileLength, long modifiedUtcTicks, CancellationToken token = default)
    {
        string missing = GetLocalThumbnailMissingPath(filePath, fileLength, modifiedUtcTicks);
        string? parent = Path.GetDirectoryName(missing);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        string temporary = missing + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, "none", token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, missing, overwrite: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally { DeleteBestEffort(temporary); }
    }

    public Task<string> GetAsync(Uri url, CancellationToken token = default)
        => GetAsync(url, ArtworkDownloadPriority.Foreground, token);

    public async Task<string> GetAsync(Uri url, ArtworkDownloadPriority priority, CancellationToken token = default)
    {
        string path = GetCachePath(url);
        token.ThrowIfCancellationRequested();
        if (IsCached(path))
        {
            TouchWriteTimeIfStale(path);
            return path;
        }
        // Acquire the priority gate before the lock stripe so waiting background
        // work never causes priority inversion for foreground downloads.
        await downloadGate.WaitAsync(priority, token).ConfigureAwait(false);
        try
        {
            // The filename is the SHA256, so its first byte gives a stable lock stripe.
            var stripe = stripes[Convert.ToByte(Path.GetFileName(path)[..2], 16) % stripes.Length];
            await stripe.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                if (IsCached(path)) return path;
                await CheckMissingAsync(path, token).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                return await DownloadAsync(url, path, deadline.Token).ConfigureAwait(false);
            }
            finally { stripe.Release(); }
        }
        finally { downloadGate.Release(priority); }
    }

    private static bool IsCached(string path)
    {
        try { return new FileInfo(path).Length is > 0 and <= MaximumBytes; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private async Task<string> DownloadAsync(Uri url, string path, CancellationToken token)
    {
        const int maxRedirects = 5;
        Uri currentUri = url;
        HttpResponseMessage? response = null;
        try
        {
            for (int hop = 0; ; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
                request.Headers.UserAgent.ParseAdd("Vesper/0.1 (+https://github.com/Casper-003/Vesper)");
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.MovedPermanently
                    or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther
                    or HttpStatusCode.TemporaryRedirect
                    or HttpStatusCode.PermanentRedirect
                    && response.Headers.Location is { } location)
                {
                    if (hop >= maxRedirects)
                        throw new InvalidDataException("Artwork exceeded maximum redirect hops.");
                    Uri nextUri = new(currentUri, location);
                    if (!IsAllowedRedirectTarget(url, nextUri))
                        throw new InvalidDataException("Artwork redirected to disallowed host.");
                    response.Dispose();
                    response = null;
                    currentUri = nextUri;
                    continue;
                }
                break;
            }

            Uri finalUri = response.RequestMessage?.RequestUri ?? currentUri;
            if (!IsAllowedRedirectTarget(url, finalUri))
                throw new InvalidDataException("Artwork redirected to disallowed host.");

            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                await SaveMissingAsync(path, response.StatusCode, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            string? mediaType = response.Content.Headers.ContentType?.MediaType;
            if (mediaType is not null && !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                && !mediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Artwork response is not an image.");
            if (response.Content.Headers.ContentLength is > MaximumBytes or 0)
                throw new InvalidDataException("Artwork is empty or too large.");
            Directory.CreateDirectory(directory);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    byte[] buffer = new byte[BufferSize];
                    byte[] header = new byte[12];
                    int headerLen = 0;
                    bool signatureChecked = false;
                    long total = 0;
                    int count;
                    while ((count = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                    {
                        total += count;
                        if (total > MaximumBytes) throw new InvalidDataException("Artwork is too large.");
                        if (headerLen < header.Length)
                        {
                            int copy = Math.Min(count, header.Length - headerLen);
                            buffer.AsSpan(0, copy).CopyTo(header.AsSpan(headerLen));
                            headerLen += copy;
                            if (headerLen == header.Length)
                            {
                                signatureChecked = true;
                                if (!HasSupportedImageSignature(header))
                                    throw new InvalidDataException("Artwork payload is not a supported image format.");
                            }
                        }
                        await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    }
                    if (total == 0) throw new InvalidDataException("Artwork is empty.");
                    if (!signatureChecked && !HasSupportedImageSignature(header.AsSpan(0, headerLen)))
                        throw new InvalidDataException("Artwork payload is not a supported image format.");
                    await output.FlushAsync(token).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
                File.Move(temporary, path, overwrite: true);
                DeleteBestEffort(path + ".missing");
                return path;
            }
            finally
            {
                DeleteBestEffort(temporary);
            }
        }
        finally
        {
            response?.Dispose();
        }
    }

    private async Task CheckMissingAsync(string path, CancellationToken token)
    {
        string missing = path + ".missing";
        try
        {
            // A negative entry is a tiny status/timestamp record, never an image
            // response or another task retained in memory for every library URL.
            if (!File.Exists(missing)) return;
            if (new FileInfo(missing).Length is > 0 and <= 64)
            {
                string[] fields = (await File.ReadAllTextAsync(missing, token).ConfigureAwait(false)).Split('|');
                if (fields.Length == 2 && int.TryParse(fields[0], CultureInfo.InvariantCulture, out int status)
                    && status is 404 or 410 && long.TryParse(fields[1], CultureInfo.InvariantCulture, out long seconds)
                    && seconds >= DateTimeOffset.MinValue.ToUnixTimeSeconds() && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                {
                    var checkedAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
                    var now = clock.GetUtcNow();
                    if (checkedAt <= now && now - checkedAt < MissingCacheCooldown)
                        throw new HttpRequestException("Artwork is not available (cached).", null, (HttpStatusCode)status);
                }
            }
            DeleteBestEffort(missing);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async Task SaveMissingAsync(string path, HttpStatusCode status, CancellationToken token)
    {
        string missing = path + ".missing";
        string temporary = missing + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(directory);
            string value = ((int)status).ToString(CultureInfo.InvariantCulture) + "|"
                + clock.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            await File.WriteAllTextAsync(temporary, value, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, missing, overwrite: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally { DeleteBestEffort(temporary); }
    }

    private static void DeleteBestEffort(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void TouchWriteTimeIfStale(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return;
            DateTime nowUtc = clock.GetUtcNow().UtcDateTime;
            if (nowUtc - info.LastWriteTimeUtc >= TimeSpan.FromHours(1))
                info.LastWriteTimeUtc = nowUtc;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public (long TotalBytes, int FileCount) GetUsageStats()
    {
        if (!Directory.Exists(directory)) return (0, 0);
        long total = 0;
        int count = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var info = new FileInfo(file);
                    if (info.Exists)
                    {
                        total += info.Length;
                        count++;
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return (total, count);
    }

    public (long FreedBytes, int DeletedFiles) EnforceLruLimit(long maxBytes = DefaultMaxBytes)
    {
        if (maxBytes <= 0 || !Directory.Exists(directory)) return (0, 0);
        var entries = new List<(string Path, long Length, DateTime LastWriteUtc)>();
        long total = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var info = new FileInfo(file);
                    if (!info.Exists) continue;
                    total += info.Length;
                    entries.Add((file, info.Length, info.LastWriteTimeUtc));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { return (0, 0); }
        catch (UnauthorizedAccessException) { return (0, 0); }

        if (total <= maxBytes) return (0, 0);

        long freed = 0;
        int deleted = 0;
        foreach (var item in entries.OrderBy(e => e.LastWriteUtc))
        {
            if (total <= maxBytes) break;
            try
            {
                File.Delete(item.Path);
                total -= item.Length;
                freed += item.Length;
                deleted++;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return (freed, deleted);
    }

    public (long FreedBytes, int DeletedFiles) ClearAll()
    {
        if (!Directory.Exists(directory)) return (0, 0);
        long freed = 0;
        int deleted = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    long len = new FileInfo(file).Length;
                    File.Delete(file);
                    freed += len;
                    deleted++;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return (freed, deleted);
    }
}
