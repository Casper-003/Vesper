using System.Collections.Concurrent;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;
using Vesper.Core;

namespace Vesper.App;

public sealed class CoverColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        uint color = value is uint argb ? argb : 0xFF48545C;
        return new SolidColorBrush(Windows.UI.Color.FromArgb(255, (byte)(color >> 16), (byte)(color >> 8), (byte)color));
    }
    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}

public sealed partial class MainWindow
{
    private sealed class CoverRead(Task work, CancellationToken owner)
    {
        internal Task Work { get; } = work;
        internal CancellationToken Owner { get; } = owner;
    }
    private readonly Dictionary<string, CoverRead> coverLoads = [];
    private readonly SemaphoreSlim localThumbDecodeSlots = new(6, 6);
    private readonly SemaphoreSlim localEmbeddedReadSlots = new(4, 4);
    private readonly SemaphoreSlim diskThumbEncodeSlots = new(2, 2);
    private readonly SemaphoreSlim localShellSlots = new(2, 2);
    private readonly SemaphoreSlim highResArtworkSlots = new(2, 2);
    private readonly ConcurrentDictionary<string, (long Length, long ModifiedUtcTicks, bool HasEmbedded)> localEmbeddedProbeCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> knownDiskThumbCache = new(StringComparer.Ordinal);
    private int localEmbeddedProbeGeneration;
    private static readonly HttpClient artworkHttp = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };
    private readonly ArtworkDiskCache artworkCache = new(artworkHttp, ArtworkCacheDirectory());
    private static string ArtworkCacheDirectory()
    {
        string? report = Environment.GetEnvironmentVariable("VESPER_ARTWORK_CHECK_PATH")
            ?? Environment.GetEnvironmentVariable("VESPER_PAGE_CHECK_PATH")
            ?? Environment.GetEnvironmentVariable("VESPER_COLOR_CHECK_PATH");
        if (report is { Length: > 0 })
            return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(report))!, "artwork-check-cache-" + Environment.ProcessId);
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vesper", "Artwork");
    }

    internal static Uri NormalizeThumbnailUri(Uri url) => AlbumArtwork.NormalizeThumbnailUri(url);

    private bool? TryGetKnownLocalEmbeddedState(string? audioPath)
    {
        if (string.IsNullOrWhiteSpace(audioPath) || IsVideoFile(audioPath)) return null;
        return localEmbeddedProbeCache.TryGetValue(audioPath, out var entry) ? entry.HasEmbedded : null;
    }

    private void RecordLocalEmbeddedProbe(string audioPath, long length, long ticks, bool hasEmbedded)
    {
        if (string.IsNullOrWhiteSpace(audioPath)) return;
        bool changed = !localEmbeddedProbeCache.TryGetValue(audioPath, out var existing)
            || existing.HasEmbedded != hasEmbedded
            || existing.Length != length
            || existing.ModifiedUtcTicks != ticks;
        localEmbeddedProbeCache[audioPath] = (length, ticks, hasEmbedded);
        if (changed) Interlocked.Increment(ref localEmbeddedProbeGeneration);
    }

    private void MarkKnownDiskThumbnail(string sourceKey)
    {
        if (string.IsNullOrWhiteSpace(sourceKey)) return;
        if (knownDiskThumbCache.Count >= 4096) knownDiskThumbCache.Clear();
        knownDiskThumbCache[sourceKey] = true;
    }

    private bool HasKnownDiskThumbnailKey(string sourceKey) =>
        !string.IsNullOrWhiteSpace(sourceKey) && knownDiskThumbCache.ContainsKey(sourceKey);

    private async Task LoadCoverAsync(LibrarySongItem song, CancellationToken token = default)
    {
        for (int generation = 0; generation < 3; generation++)
        {
            token.ThrowIfCancellationRequested();
            if (closed || song.Cover is not null) return;
            string identity = song.ArtworkIdentity;
            string key = $"{song.Song.Id}\n{identity}\n{(preferOnlineArtworkOverLocal ? "1" : "0")}";
            if (coverLoads.TryGetValue(key, out var pending))
            {
                // The waiter only cancels its own wait. The existing owner's read
                // continues unless that owner's navigation or window is canceled.
                try { await pending.Work.WaitAsync(token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                token.ThrowIfCancellationRequested();
                if (song.ArtworkIdentity != identity) continue;
                if (song.Cover is not null || !pending.Owner.IsCancellationRequested) return;
                // A canceled page preparation may finish without producing art.
                // It must not make the next owner treat the missing bitmap as ready.
                if (coverLoads.GetValueOrDefault(key) == pending) coverLoads.Remove(key);
            }
            var read = new CoverRead(ReadCoverAsync(song, identity, token), token);
            coverLoads[key] = read;
            _ = ForgetCoverLoadAsync(key, read);
            await read.Work.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            if (song.ArtworkIdentity != identity) continue;
            // An unillustrated video or absent embedded image is a settled placeholder.
            return;
        }
    }
    private async Task ForgetCoverLoadAsync(string key, CoverRead read)
    {
        await read.Work;
        if (coverLoads.GetValueOrDefault(key) == read) coverLoads.Remove(key);
    }

    private async Task ReadCoverAsync(LibrarySongItem song, string identity, CancellationToken token)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(metadataCancellation.Token, token);
        var readToken = operation.Token;
        bool preferOnline = preferOnlineArtworkOverLocal;
        Uri? ownRemoteUri = Uri.TryCreate(song.CoverUrl, UriKind.Absolute, out var parsedOwnUrl) && ArtworkDiskCache.IsAllowed(parsedOwnUrl)
            ? parsedOwnUrl : null;
        string? ownLocalAudioPath = song.IsAvailable
            ? song.Song.Sources.FirstOrDefault(path => !IsVideoFile(path))
            : null;
        var resolvedSource = ResolveSongArtworkSource(song);
        var (sharedLocalPaths, sharedRemoteUri) = GetAlbumSharedCoverFallbacks(song);
        bool Current() => !closed && !readToken.IsCancellationRequested
            && song.ArtworkIdentity == identity && preferOnlineArtworkOverLocal == preferOnline;
        using var fg = foregroundPriorityGate.EnterForeground();
        try
        {
            if (!Current() || song.Cover is not null) return;
            byte[]? bytes = null;
            var triedLocal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            async Task<byte[]?> TryLocalAsync(string? candidatePath)
            {
                if (string.IsNullOrWhiteSpace(candidatePath) || !triedLocal.Add(candidatePath) || !Current())
                    return null;
                var (localBytes, length, ticks, exists) = await TryReadLocalEmbeddedArtworkBytesAsync(candidatePath, 600, readToken);
                if (!exists || localBytes is not { Length: > 0 }) return null;
                string thumbPath = artworkCache.GetLocalThumbnailCachePath(candidatePath, length, ticks);
                await EnsureDiskThumbnailFromBytesAsync(thumbPath, localBytes, readToken);
                return localBytes;
            }

            async Task<byte[]?> TryRemoteAsync(Uri? candidateUri)
            {
                if (candidateUri is null || !Current()) return null;
                try
                {
                    return await TryReadCachedOrOnlineRemoteCoverBytesAsync(candidateUri, ArtworkDownloadPriority.Foreground, readToken);
                }
                catch (OperationCanceledException) when (readToken.IsCancellationRequested) { throw; }
                catch (Exception) { return null; }
            }

            if (!preferOnline)
            {
                bytes = await TryLocalAsync(ownLocalAudioPath);
                if (bytes is null && resolvedSource is { IsLocal: true, LocalAudioPath.Length: > 0 })
                    bytes = await TryLocalAsync(resolvedSource.LocalAudioPath);
                if (bytes is null)
                {
                    foreach (string siblingLocal in sharedLocalPaths)
                    {
                        bytes = await TryLocalAsync(siblingLocal);
                        if (bytes is not null) break;
                    }
                }
                if (bytes is null)
                    bytes = await TryRemoteAsync(ownRemoteUri);
                if (bytes is null && resolvedSource is { IsRemote: true }
                    && Uri.TryCreate(resolvedSource.CoverUrl, UriKind.Absolute, out var resolvedRemote)
                    && ArtworkDiskCache.IsAllowed(resolvedRemote) && resolvedRemote != ownRemoteUri)
                {
                    bytes = await TryRemoteAsync(resolvedRemote);
                }
                if (bytes is null && sharedRemoteUri is not null && sharedRemoteUri != ownRemoteUri)
                    bytes = await TryRemoteAsync(sharedRemoteUri);
            }
            else
            {
                bytes = await TryRemoteAsync(ownRemoteUri);
                if (bytes is null && resolvedSource is { IsRemote: true }
                    && Uri.TryCreate(resolvedSource.CoverUrl, UriKind.Absolute, out var resolvedRemote)
                    && ArtworkDiskCache.IsAllowed(resolvedRemote) && resolvedRemote != ownRemoteUri)
                {
                    bytes = await TryRemoteAsync(resolvedRemote);
                }
                if (bytes is null && sharedRemoteUri is not null && sharedRemoteUri != ownRemoteUri)
                    bytes = await TryRemoteAsync(sharedRemoteUri);
                if (bytes is null)
                    bytes = await TryLocalAsync(ownLocalAudioPath);
                if (bytes is null)
                {
                    foreach (string siblingLocal in sharedLocalPaths)
                    {
                        bytes = await TryLocalAsync(siblingLocal);
                        if (bytes is not null) break;
                    }
                }
            }

            if (bytes is null || !Current()) return;
            bool entered = false;
            try
            {
                await highResArtworkSlots.WaitAsync(readToken); entered = true;
                if (!Current() || song.Cover is not null) return;
                // Download once: the same bytes feed a tiny palette decode and the displayed artwork.
                uint color = await Task.Run(async () =>
                {
                    using var stream = new MemoryStream(bytes).AsRandomAccessStream();
                    var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(readToken);
                    var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                        new BitmapTransform { ScaledWidth = 64, ScaledHeight = 64 }, ExifOrientationMode.IgnoreExifOrientation,
                        ColorManagementMode.DoNotColorManage).AsTask(readToken);
                    return CoverPalette.DominantArgb(pixels.DetachPixelData());
                }, readToken);
                if (!Current()) return;
                using var imageStream = new MemoryStream(bytes).AsRandomAccessStream();
                var image = new BitmapImage { DecodePixelWidth = 1200 };
                await image.SetSourceAsync(imageStream).AsTask(readToken);
                if (Current())
                {
                    RememberArtworkSwatch(image, color);
                    song.CoverColor = color; song.Cover = image;
                    QueueVisibleArtworkForSong(song.Song.Id);
                }
            }
            finally { if (entered) highResArtworkSlots.Release(); }
        }
        catch (Exception) { /* Failed artwork keeps a neutral header and the existing placeholder. */ }
    }

    private async Task<byte[]?> TryReadCachedOrOnlineRemoteCoverBytesAsync(Uri url, ArtworkDownloadPriority priority, CancellationToken token)
    {
        var larger = url.AbsoluteUri.EndsWith("/front-500", StringComparison.Ordinal) ? new Uri(url.AbsoluteUri[..^3] + "1200") : url;
        string? cachedPath = null;
        if (larger != url)
        {
            string largePath = artworkCache.GetCachePath(larger);
            if (ArtworkDiskCache.IsCachedPath(largePath)) cachedPath = largePath;
        }
        if (cachedPath is null)
        {
            string basePath = artworkCache.GetCachePath(url);
            if (ArtworkDiskCache.IsCachedPath(basePath)) cachedPath = basePath;
        }
        if (cachedPath is not null)
        {
            byte[] cachedBytes = await File.ReadAllBytesAsync(cachedPath, token).ConfigureAwait(false);
            if (cachedBytes.Length > 0)
            {
                await EnsureDiskThumbnailFromBytesAsync(artworkCache.GetThumbnailCachePath(NormalizeThumbnailUri(url)), cachedBytes, token).ConfigureAwait(false);
                return cachedBytes;
            }
        }
        if (IsOfflineMode) return null;

        using var onlineLink = CreateOnlineLinkedCancellation(token);
        var onlineToken = onlineLink.Token;
        byte[] bytes;
        try { bytes = await DownloadCoverAsync(larger, priority, onlineToken).ConfigureAwait(false); }
        catch (Exception) when (larger != url && !onlineToken.IsCancellationRequested && !IsOfflineMode)
        { bytes = await DownloadCoverAsync(url, priority, onlineToken).ConfigureAwait(false); }
        if (bytes.Length > 0)
            await EnsureDiskThumbnailFromBytesAsync(artworkCache.GetThumbnailCachePath(NormalizeThumbnailUri(url)), bytes, onlineToken).ConfigureAwait(false);
        return bytes;
    }

    private Task<byte[]> DownloadCoverAsync(Uri url)
        => DownloadCoverAsync(url, ArtworkDownloadPriority.Foreground, metadataCancellation.Token);
    private Task<byte[]> DownloadCoverAsync(Uri url, CancellationToken token)
        => DownloadCoverAsync(url, ArtworkDownloadPriority.Foreground, token);
    private async Task<byte[]> DownloadCoverAsync(Uri url, ArtworkDownloadPriority priority, CancellationToken token)
    {
        if (IsOfflineMode && !ArtworkDiskCache.IsCachedPath(artworkCache.GetCachePath(url)))
            throw new OperationCanceledException(token);
        string path = await artworkCache.GetAsync(url, priority, token).ConfigureAwait(false);
        return await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
    }

    private static (bool Exists, long Length, long ModifiedUtcTicks) ProbeFileMetadata(string audioPath)
    {
        try
        {
            var info = new FileInfo(audioPath);
            return info.Exists ? (true, info.Length, info.LastWriteTimeUtc.Ticks) : (false, 0L, 0L);
        }
        catch (IOException) { return (false, 0L, 0L); }
        catch (UnauthorizedAccessException) { return (false, 0L, 0L); }
    }

    private async Task<(byte[]? Bytes, long Length, long ModifiedUtcTicks, bool FileExists)> TryReadLocalEmbeddedArtworkBytesAsync(
        string audioPath, uint shellMaxDimension, CancellationToken token, Action? onWorkStarted = null)
    {
        if (string.IsNullOrWhiteSpace(audioPath) || IsVideoFile(audioPath))
            return (null, 0L, 0L, false);

        var (exists, length, ticks) = DispatcherQueue.HasThreadAccess
            ? await Task.Run(() => ProbeFileMetadata(audioPath), token).ConfigureAwait(false)
            : ProbeFileMetadata(audioPath);
        if (!exists) return (null, 0L, 0L, false);

        return await TryReadLocalEmbeddedArtworkBytesCoreAsync(audioPath, length, ticks, shellMaxDimension, token, onWorkStarted).ConfigureAwait(false);
    }

    private async Task<(byte[]? Bytes, long Length, long ModifiedUtcTicks, bool FileExists)> TryReadLocalEmbeddedArtworkBytesCoreAsync(
        string audioPath, long length, long ticks, uint shellMaxDimension, CancellationToken token, Action? onWorkStarted = null)
    {
        if (artworkCache.HasLocalThumbnailMissingMarker(audioPath, length, ticks))
        {
            RecordLocalEmbeddedProbe(audioPath, length, ticks, hasEmbedded: false);
            return (null, length, ticks, true);
        }

        // Fast pure-managed container parser first (MP3/FLAC/M4A/AAC/OGG/Opus) without blocking on Windows Shell.
        if (EmbeddedAudioArtwork.IsSupportedExtension(audioPath))
        {
            bool managedEntered = false;
            try
            {
                await localEmbeddedReadSlots.WaitAsync(token).ConfigureAwait(false);
                managedEntered = true;
                token.ThrowIfCancellationRequested();
                onWorkStarted?.Invoke();
                if (artworkCache.HasLocalThumbnailMissingMarker(audioPath, length, ticks))
                {
                    RecordLocalEmbeddedProbe(audioPath, length, ticks, hasEmbedded: false);
                    return (null, length, ticks, true);
                }
                var embedded = DispatcherQueue.HasThreadAccess
                    ? await EmbeddedAudioArtwork.TryReadFromFileAsync(audioPath, token).ConfigureAwait(false)
                    : EmbeddedAudioArtwork.TryReadFromFile(audioPath);
                token.ThrowIfCancellationRequested();
                if (embedded is { Bytes.Length: > 0 })
                {
                    RecordLocalEmbeddedProbe(audioPath, length, ticks, hasEmbedded: true);
                    return (embedded.Bytes, length, ticks, true);
                }
                RecordLocalEmbeddedProbe(audioPath, length, ticks, hasEmbedded: false);
                await artworkCache.WriteLocalThumbnailMissingMarkerAsync(audioPath, length, ticks, token).ConfigureAwait(false);
                return (null, length, ticks, true);
            }
            finally { if (managedEntered) localEmbeddedReadSlots.Release(); }
        }

        // Fallback safely to Windows Shell thumbnail only for unsupported audio container formats (bounded timeout).
        bool shellEntered = false;
        try
        {
            await localShellSlots.WaitAsync(token).ConfigureAwait(false);
            shellEntered = true;
            token.ThrowIfCancellationRequested();
            onWorkStarted?.Invoke();
            if (artworkCache.HasLocalThumbnailMissingMarker(audioPath, length, ticks))
            {
                RecordLocalEmbeddedProbe(audioPath, length, ticks, hasEmbedded: false);
                return (null, length, ticks, true);
            }
            using var shellTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            shellTimeout.CancelAfter(TimeSpan.FromSeconds(3));
            var shellToken = shellTimeout.Token;
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(audioPath).AsTask(shellToken).WaitAsync(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
                var options = shellMaxDimension <= ListCoverDecodeWidth
                    ? ThumbnailOptions.ResizeThumbnail
                    : ThumbnailOptions.UseCurrentScale;
                using var thumbnail = await file.GetThumbnailAsync(ThumbnailMode.MusicView, shellMaxDimension, options)
                    .AsTask(shellToken).WaitAsync(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
                if (thumbnail is null || thumbnail.Type != ThumbnailType.Image)
                {
                    RecordLocalEmbeddedProbe(audioPath, length, ticks, hasEmbedded: false);
                    await artworkCache.WriteLocalThumbnailMissingMarkerAsync(audioPath, length, ticks, token).ConfigureAwait(false);
                    return (null, length, ticks, true);
                }
                using var source = thumbnail.AsStreamForRead();
                byte[] bytes = await ReadCoverBytesAsync(source, shellToken).ConfigureAwait(false);
                bool hasBytes = bytes.Length > 0;
                RecordLocalEmbeddedProbe(audioPath, length, ticks, hasBytes);
                if (!hasBytes)
                    await artworkCache.WriteLocalThumbnailMissingMarkerAsync(audioPath, length, ticks, token).ConfigureAwait(false);
                return (hasBytes ? bytes : null, length, ticks, true);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                RecordLocalEmbeddedProbe(audioPath, length, ticks, hasEmbedded: false);
                return (null, length, ticks, true);
            }
            catch (TimeoutException)
            {
                RecordLocalEmbeddedProbe(audioPath, length, ticks, hasEmbedded: false);
                return (null, length, ticks, true);
            }
        }
        finally { if (shellEntered) localShellSlots.Release(); }
    }

    private async Task EnsureDiskThumbnailFromFileAsync(string sourcePath, string thumbPath, CancellationToken token)
    {
        if (ArtworkDiskCache.IsCachedPath(thumbPath)) return;
        byte[] bytes = await File.ReadAllBytesAsync(sourcePath, token).ConfigureAwait(false);
        await EnsureDiskThumbnailFromBytesAsync(thumbPath, bytes, token).ConfigureAwait(false);
    }

    private async Task EnsureDiskThumbnailFromBytesAsync(string thumbPath, byte[] sourceBytes, CancellationToken token)
    {
        if (ArtworkDiskCache.IsCachedPath(thumbPath) || sourceBytes.Length == 0) return;
        token.ThrowIfCancellationRequested();
        bool entered = false;
        try
        {
            await diskThumbEncodeSlots.WaitAsync(token).ConfigureAwait(false);
            entered = true;
            token.ThrowIfCancellationRequested();
            if (ArtworkDiskCache.IsCachedPath(thumbPath)) return;

            static async Task<byte[]> EncodeAsync(byte[] bytes, CancellationToken ct)
            {
                using var input = new MemoryStream(bytes).AsRandomAccessStream();
                var decoder = await BitmapDecoder.CreateAsync(input).AsTask(ct).ConfigureAwait(false);
                int srcW = Math.Max(1, (int)decoder.OrientedPixelWidth);
                int srcH = Math.Max(1, (int)decoder.OrientedPixelHeight);
                double scale = Math.Min(1.0, (double)ListCoverDecodeWidth / Math.Max(srcW, srcH));
                int dstW = Math.Max(1, (int)Math.Round(srcW * scale));
                int dstH = Math.Max(1, (int)Math.Round(srcH * scale));
                var pixels = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Ignore,
                    ScaledOrientedTransform(decoder, dstW, dstH),
                    ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.DoNotColorManage).AsTask(ct).ConfigureAwait(false);
                byte[] bgra = pixels.DetachPixelData();
                using var output = new InMemoryRandomAccessStream();
                var props = new BitmapPropertySet
                {
                    ["ImageQuality"] = new BitmapTypedValue(0.88f, Windows.Foundation.PropertyType.Single)
                };
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output, props).AsTask(ct).ConfigureAwait(false);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)dstW, (uint)dstH, 96, 96, bgra);
                await encoder.FlushAsync().AsTask(ct).ConfigureAwait(false);
                byte[] result = new byte[output.Size];
                output.Seek(0);
                using var reader = output.AsStreamForRead();
                await reader.ReadExactlyAsync(result, ct).ConfigureAwait(false);
                return result;
            }

            byte[] encoded = DispatcherQueue.HasThreadAccess
                ? await Task.Run(() => EncodeAsync(sourceBytes, token), token).ConfigureAwait(false)
                : await EncodeAsync(sourceBytes, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!ArtworkDiskCache.IsCachedPath(thumbPath))
                await artworkCache.WriteFileAtomicallyAsync(thumbPath, encoded, token).ConfigureAwait(false);
        }
        catch (Exception) when (!token.IsCancellationRequested) { /* Best-effort disk thumbnail generation. */ }
        finally { if (entered) diskThumbEncodeSlots.Release(); }
    }

    private async Task<string?> EnsureLocalEmbeddedThumbnailAsync(string audioPath, CancellationToken token, Action? onWorkStarted = null)
    {
        if (string.IsNullOrWhiteSpace(audioPath) || IsVideoFile(audioPath)) return null;
        token.ThrowIfCancellationRequested();
        var (exists, length, ticks) = DispatcherQueue.HasThreadAccess
            ? await Task.Run(() => ProbeFileMetadata(audioPath), token).ConfigureAwait(false)
            : ProbeFileMetadata(audioPath);
        if (!exists) return null;
        token.ThrowIfCancellationRequested();
        if (artworkCache.TryGetCachedLocalThumbnailPath(audioPath, length, ticks, out string existing))
        {
            RecordLocalEmbeddedProbe(audioPath, length, ticks, hasEmbedded: true);
            return existing;
        }
        if (artworkCache.HasLocalThumbnailMissingMarker(audioPath, length, ticks))
        {
            RecordLocalEmbeddedProbe(audioPath, length, ticks, hasEmbedded: false);
            return null;
        }
        var (bytes, _, _, _) = await TryReadLocalEmbeddedArtworkBytesCoreAsync(audioPath, length, ticks, ListCoverDecodeWidth, token, onWorkStarted).ConfigureAwait(false);
        if (bytes is null || bytes.Length == 0) return null;
        string targetPath = artworkCache.GetLocalThumbnailCachePath(audioPath, length, ticks);
        await EnsureDiskThumbnailFromBytesAsync(targetPath, bytes, token).ConfigureAwait(false);
        if (ArtworkDiskCache.IsCachedPath(targetPath))
            return targetPath;
        // Embedded bytes were present but unencodable/corrupted; prevent infinite retry loops.
        RecordLocalEmbeddedProbe(audioPath, length, ticks, hasEmbedded: false);
        await artworkCache.WriteLocalThumbnailMissingMarkerAsync(audioPath, length, ticks, token).ConfigureAwait(false);
        return null;
    }

    private static async Task<byte[]> ReadCoverBytesAsync(Stream stream, CancellationToken token)
    {
        using var output = new MemoryStream();
        byte[] buffer = new byte[16384]; int count;
        while ((count = await stream.ReadAsync(buffer, token)) > 0)
        {
            if (output.Length + count > 8 * 1024 * 1024) throw new InvalidDataException("Artwork too large.");
            await output.WriteAsync(buffer.AsMemory(0, count), token);
        }
        return output.ToArray();
    }
}
