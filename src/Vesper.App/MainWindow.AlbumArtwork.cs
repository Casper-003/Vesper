using Microsoft.UI.Xaml.Media.Imaging;
using Vesper.Core;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private sealed class AlbumArtworkEntry(AlbumArtworkSource source)
    {
        internal readonly AlbumArtworkSource Source = source;
        internal WeakReference<BitmapImage>? Image;
        internal Task<BitmapImage?>? Pending;
        internal DateTimeOffset RetryAt;
        internal int TransientFailures;
    }

    private readonly Dictionary<string, AlbumArtworkEntry> albumArtworkEntries = [];
    private readonly LinkedList<(string AlbumId, BitmapImage Image)> albumArtworkCache = new();
    private const int AlbumArtworkCacheCapacity = 48;

    private AlbumArtworkSource? GetAlbumArtworkSource(CatalogAlbum album, IReadOnlyList<CatalogTrack> tracks) =>
        AlbumArtwork.Choose(
            album,
            tracks.Select(track => viewModel.FindSong(track.SongId))
                .OfType<LibrarySongItem>()
                .DistinctBy(song => song.Song.Id)
                .Select(BuildAlbumArtworkCandidate),
            preferOnlineArtworkOverLocal);

    private BitmapImage? GetAlbumImage(CatalogAlbum album, IReadOnlyList<CatalogTrack> tracks)
    {
        var pending = EnsureAlbumArtworkAsync(album, tracks);
        return pending.IsCompletedSuccessfully ? pending.Result : null;
    }

    // Call on the UI dispatcher. Cancellation belongs to the page's wait, while an
    // identical active album request remains shared until the window lifetime ends.
    private Task<BitmapImage?> EnsureAlbumArtworkAsync(CatalogAlbum album, IReadOnlyList<CatalogTrack> tracks,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (closed || GetAlbumArtworkSource(album, tracks) is not { } source) return Task.FromResult<BitmapImage?>(null);
        if (!albumArtworkEntries.TryGetValue(album.Id, out var entry) || entry.Source.Key != source.Key)
        {
            entry = new(source);
            albumArtworkEntries[album.Id] = entry;
            RemoveStrongAlbumImage(album.Id);
        }
        if (entry.Image?.TryGetTarget(out var image) == true)
        {
            RememberAlbumImage(album.Id, image);
            return Task.FromResult<BitmapImage?>(image);
        }
        if (entry.Pending is { } active) return token.CanBeCanceled ? active.WaitAsync(token) : active;
        if (entry.RetryAt > DateTimeOffset.UtcNow) return Task.FromResult<BitmapImage?>(null);
        var task = ReadAlbumArtworkAsync(album, tracks, entry);
        entry.Pending = task;
        _ = ForgetAlbumArtworkLoadAsync(entry, task);
        return token.CanBeCanceled ? task.WaitAsync(token) : task;
    }

    private async Task ForgetAlbumArtworkLoadAsync(AlbumArtworkEntry entry, Task<BitmapImage?> task)
    {
        await task;
        if (ReferenceEquals(entry.Pending, task)) entry.Pending = null;
        // Keep weak handles for bitmaps already owned by a page/card, preventing a
        // harmless refresh from replacing a still-painted cover with a placeholder.
        if (albumArtworkEntries.Count <= 128) return;
        foreach (string id in albumArtworkEntries.Where(pair => pair.Value.Pending is null
            && pair.Value.Image?.TryGetTarget(out _) != true && pair.Value.RetryAt <= DateTimeOffset.UtcNow)
            .Select(pair => pair.Key).ToArray()) albumArtworkEntries.Remove(id);
    }

    private async Task<BitmapImage?> ReadAlbumArtworkAsync(CatalogAlbum album, IReadOnlyList<CatalogTrack> tracks, AlbumArtworkEntry entry)
    {
        string albumId = album.Id;
        bool Current() => !closed && ReferenceEquals(albumArtworkEntries.GetValueOrDefault(albumId), entry);
        var fallbackLocalPaths = tracks
            .Select(track => viewModel.FindSong(track.SongId))
            .OfType<LibrarySongItem>()
            .DistinctBy(song => song.Song.Id)
            .Where(song => song.IsAvailable)
            .Select(song => song.Song.Sources.FirstOrDefault(path => !IsVideoFile(path)))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Uri? fallbackRemoteUri = Uri.TryCreate(album.CoverUrl, UriKind.Absolute, out var albumUri) && ArtworkDiskCache.IsAllowed(albumUri)
            ? albumUri
            : tracks.Select(track => viewModel.FindSong(track.SongId)?.CoverUrl)
                .Where(url => !string.IsNullOrWhiteSpace(url))
                .Select(url => Uri.TryCreate(url, UriKind.Absolute, out var u) && ArtworkDiskCache.IsAllowed(u) ? u : null)
                .FirstOrDefault(u => u is not null);

        using var fg = foregroundPriorityGate.EnterForeground();
        try
        {
            if (!Current()) return null;
            byte[]? bytes = null;
            var triedLocal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            async Task<byte[]?> TryLocalAsync(string? path)
            {
                if (string.IsNullOrWhiteSpace(path) || !triedLocal.Add(path) || !Current()) return null;
                var (localBytes, length, ticks, exists) = await TryReadLocalEmbeddedArtworkBytesAsync(path, 600, metadataCancellation.Token);
                if (!exists || localBytes is not { Length: > 0 }) return null;
                await EnsureDiskThumbnailFromBytesAsync(
                    artworkCache.GetLocalThumbnailCachePath(path, length, ticks),
                    localBytes,
                    metadataCancellation.Token);
                return localBytes;
            }

            if (entry.Source.IsRemote && Uri.TryCreate(entry.Source.CoverUrl, UriKind.Absolute, out var remoteUri) && ArtworkDiskCache.IsAllowed(remoteUri))
            {
                bytes = await TryReadCachedOrOnlineRemoteCoverBytesAsync(remoteUri, ArtworkDownloadPriority.Foreground, metadataCancellation.Token);
                if (bytes is null)
                {
                    foreach (string localPath in fallbackLocalPaths)
                    {
                        bytes = await TryLocalAsync(localPath);
                        if (bytes is not null) break;
                    }
                    if (bytes is null)
                    {
                        // Offline with uncached remote cover and no local cover: keep retry clear so going online immediately loads.
                        if (!IsOfflineMode)
                        {
                            entry.TransientFailures++;
                            entry.RetryAt = EnrichmentRetryPolicy.GetTransientBackoff(entry.TransientFailures) is { } delay
                                ? DateTimeOffset.UtcNow + delay
                                : DateTimeOffset.MaxValue;
                        }
                        return null;
                    }
                }
            }
            else
            {
                string? primaryLocalPath = !string.IsNullOrWhiteSpace(entry.Source.LocalAudioPath)
                    ? entry.Source.LocalAudioPath
                    : viewModel.FindSong(entry.Source.SongId)?.Song.Sources.FirstOrDefault(path => !IsVideoFile(path));
                bytes = await TryLocalAsync(primaryLocalPath);
                if (bytes is null)
                {
                    foreach (string localPath in fallbackLocalPaths)
                    {
                        bytes = await TryLocalAsync(localPath);
                        if (bytes is not null) break;
                    }
                }
                if (bytes is null && fallbackRemoteUri is not null)
                    bytes = await TryReadCachedOrOnlineRemoteCoverBytesAsync(fallbackRemoteUri, ArtworkDownloadPriority.Foreground, metadataCancellation.Token);
                if (bytes is null)
                {
                    if (!IsOfflineMode)
                        entry.RetryAt = DateTimeOffset.UtcNow + EnrichmentRetryPolicy.DeterministicMissingCooldown;
                    return null;
                }
            }

            if (bytes is null || bytes.Length == 0 || !Current()) return null;
            bool entered = false;
            try
            {
                await highResArtworkSlots.WaitAsync(metadataCancellation.Token); entered = true;
                if (!Current()) return null;
                var (swatch, pixelWidth, pixelHeight) = await ReadArtworkSwatchAsync(bytes, metadataCancellation.Token);
                if (!Current()) return null;
                using var imageStream = new MemoryStream(bytes).AsRandomAccessStream();
                var image = new BitmapImage { DecodePixelWidth = 600, DecodePixelHeight = 600 };
                await image.SetSourceAsync(imageStream);
                if (!Current()) return null;
                RememberArtworkSwatch(image, swatch, pixelWidth, pixelHeight);
                entry.Image = new(image);
                entry.TransientFailures = 0;
                entry.RetryAt = default;
                RememberAlbumImage(albumId, image);
                QueueVisibleArtworkForAlbum(albumId);
                RequestEntityRefresh();
                return image;
            }
            finally { if (entered) highResArtworkSlots.Release(); }
        }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
        { entry.RetryAt = DateTimeOffset.UtcNow + EnrichmentRetryPolicy.DeterministicMissingCooldown; }
        catch (OperationCanceledException) { }
        catch (Exception) when (!metadataCancellation.IsCancellationRequested && !IsOfflineMode)
        {
            entry.TransientFailures++;
            entry.RetryAt = EnrichmentRetryPolicy.GetTransientBackoff(entry.TransientFailures) is { } delay
                ? DateTimeOffset.UtcNow + delay
                : DateTimeOffset.MaxValue;
        }
        return null;
    }

    private void RememberAlbumImage(string albumId, BitmapImage image)
    {
        RemoveStrongAlbumImage(albumId);
        albumArtworkCache.AddLast((albumId, image));
        while (albumArtworkCache.Count > AlbumArtworkCacheCapacity) albumArtworkCache.RemoveFirst();
    }

    private void RemoveStrongAlbumImage(string albumId)
    {
        for (var node = albumArtworkCache.First; node is not null; node = node.Next)
            if (node.Value.AlbumId == albumId) { albumArtworkCache.Remove(node); return; }
    }
}
