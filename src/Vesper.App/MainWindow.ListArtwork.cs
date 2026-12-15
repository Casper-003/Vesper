using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Vesper.Core;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private sealed class ThumbnailCacheEntry(string key, BitmapImage image)
    {
        internal readonly string Key = key;
        internal readonly BitmapImage Image = image;
        internal readonly HashSet<LibrarySongItem> Holders = [];
    }

    private sealed class ListCoverTarget(LibrarySongItem song, string identity, bool allowOffscreenPrefetch, bool allowQueue)
    {
        internal LibrarySongItem Song { get; } = song;
        internal string Identity { get; } = identity;
        internal bool AllowOffscreenPrefetch { get; set; } = allowOffscreenPrefetch;
        internal bool AllowQueue { get; set; } = allowQueue;
    }

    private sealed class ListCoverOperation(string sourceKey)
    {
        internal string SourceKey { get; } = sourceKey;
        internal CancellationTokenSource DecodeCts { get; } = new();
        internal CancellationTokenSource HydrationCts { get; } = new();
        internal Dictionary<LibrarySongItem, ListCoverTarget> Targets { get; } = [];
        internal Task Work { get; set; } = Task.CompletedTask;
        internal volatile bool DiskHydrationStarted;
        internal volatile bool IsRemoteNetworkFetch;
    }

    private sealed record CoverRetryState(DateTimeOffset RetryAt, int TransientFailures, bool DeterministicMissing);

    private readonly Dictionary<FrameworkElement, (LibrarySongItem Song, PropertyChangedEventHandler Handler)> artworkRows = [];
    private readonly Dictionary<string, ListCoverOperation> listCoverLoads = [];
    private readonly Dictionary<string, CoverRetryState> listCoverRetries = [];
    private readonly LinkedList<ThumbnailCacheEntry> sharedThumbnailLru = new();
    private readonly Dictionary<string, LinkedListNode<ThumbnailCacheEntry>> sharedThumbnailMap = [];
    private readonly Dictionary<Image, Storyboard> activeCoverFadeIns = [];
    private readonly DispatcherTimer listCoverRetryTimer = new();
    private bool listCoverRetryTimerInitialized;
    private bool startupWarmupStarted;
    private LibraryCatalog? artworkCatalogSnapshot;
    private long artworkCatalogRevision = -1;
    private int artworkResolutionGeneration;
    private int cachedArtworkResolutionGeneration = -1;
    private readonly Dictionary<string, string> songToAlbumIdCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CatalogAlbum> albumByIdCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> albumToSongIdsCache = new(StringComparer.Ordinal);
    private const int ListCoverCacheCapacity = 512;
    private const int ListCoverDecodeWidth = 128;

    private void EnsureArtworkCatalogCache()
    {
        long revision = viewModel.IndexRevision;
        if (artworkCatalogSnapshot is not null
            && artworkCatalogRevision == revision
            && cachedArtworkResolutionGeneration == artworkResolutionGeneration)
            return;

        var catalog = viewModel.GetCatalogSnapshot();
        artworkCatalogSnapshot = catalog;
        artworkCatalogRevision = revision;
        cachedArtworkResolutionGeneration = artworkResolutionGeneration;
        songToAlbumIdCache.Clear();
        albumByIdCache.Clear();
        albumToSongIdsCache.Clear();

        foreach (var album in catalog.Albums)
            albumByIdCache[album.Id] = album;

        foreach (var track in catalog.Tracks)
        {
            if (string.IsNullOrWhiteSpace(track.SongId) || string.IsNullOrWhiteSpace(track.AlbumId)) continue;
            songToAlbumIdCache.TryAdd(track.SongId, track.AlbumId);
            if (!albumToSongIdsCache.TryGetValue(track.AlbumId, out var list))
                albumToSongIdsCache[track.AlbumId] = list = [];
            if (!list.Contains(track.SongId))
                list.Add(track.SongId);
        }

        foreach (var pair in catalog.SongAssociations)
        {
            if (pair.Value.AlbumId is not { Length: > 0 } albumId) continue;
            songToAlbumIdCache.TryAdd(pair.Key, albumId);
            if (!albumToSongIdsCache.TryGetValue(albumId, out var list))
                albumToSongIdsCache[albumId] = list = [];
            if (!list.Contains(pair.Key))
                list.Add(pair.Key);
        }
    }

    private AlbumArtworkCandidate BuildAlbumArtworkCandidate(LibrarySongItem song)
    {
        string? localAudioPath = song.IsAvailable
            ? song.Song.Sources.FirstOrDefault(path => !IsVideoFile(path))
            : null;
        return new AlbumArtworkCandidate(song.Song.Id, song.ArtworkIdentity, localAudioPath is not null)
        {
            CoverUrl = song.CoverUrl,
            HasConfirmedEmbeddedCover = TryGetKnownLocalEmbeddedState(localAudioPath),
            LocalAudioPath = localAudioPath ?? ""
        };
    }

    private AlbumArtworkSource? ResolveSongArtworkSource(LibrarySongItem song)
    {
        EnsureArtworkCatalogCache();
        CatalogAlbum? album = null;
        IEnumerable<AlbumArtworkCandidate> albumCandidates = [];
        if (songToAlbumIdCache.TryGetValue(song.Song.Id, out string? albumId)
            && albumByIdCache.TryGetValue(albumId, out var foundAlbum))
        {
            album = foundAlbum;
            if (albumToSongIdsCache.TryGetValue(albumId, out var siblingIds) && siblingIds.Count > 0)
            {
                var candidates = new List<AlbumArtworkCandidate>(siblingIds.Count);
                foreach (string siblingId in siblingIds)
                {
                    if (viewModel.FindSong(siblingId) is { } sibling)
                        candidates.Add(BuildAlbumArtworkCandidate(sibling));
                }
                albumCandidates = candidates;
            }
        }
        return AlbumArtwork.ResolveForSong(BuildAlbumArtworkCandidate(song), album, albumCandidates, preferOnlineArtworkOverLocal);
    }

    private (string[] LocalPaths, Uri? RemoteUri) GetAlbumSharedCoverFallbacks(LibrarySongItem song)
    {
        EnsureArtworkCatalogCache();
        if (!songToAlbumIdCache.TryGetValue(song.Song.Id, out string? albumId))
            return ([], null);

        var localPaths = new List<string>();
        Uri? remoteUri = null;
        if (albumByIdCache.TryGetValue(albumId, out var album)
            && Uri.TryCreate(album.CoverUrl, UriKind.Absolute, out var albumUri)
            && ArtworkDiskCache.IsAllowed(albumUri))
        {
            remoteUri = albumUri;
        }

        if (albumToSongIdsCache.TryGetValue(albumId, out var siblingIds))
        {
            foreach (string siblingId in siblingIds)
            {
                if (siblingId == song.Song.Id || viewModel.FindSong(siblingId) is not { } sibling) continue;
                if (remoteUri is null && Uri.TryCreate(sibling.CoverUrl, UriKind.Absolute, out var sibUri) && ArtworkDiskCache.IsAllowed(sibUri))
                    remoteUri = sibUri;
                if (sibling.IsAvailable && sibling.Song.Sources.FirstOrDefault(path => !IsVideoFile(path)) is { } audioPath)
                {
                    if (TryGetKnownLocalEmbeddedState(audioPath) != false)
                        localPaths.Add(audioPath);
                }
            }
        }
        return (localPaths.ToArray(), remoteUri);
    }

    private void ObserveSongRowArtwork(FrameworkElement row)
    {
        if (!row.IsLoaded) { ForgetSongRowArtwork(row); return; }
        var song = row.DataContext as LibrarySongItem ?? (row.DataContext as SearchResultRow)?.Song;
        if (artworkRows.TryGetValue(row, out var previous) && ReferenceEquals(previous.Song, song)) return;
        ForgetSongRowArtwork(row);
        ResetRowCoverAnimation(row);
        if (song is null) return;
        PropertyChangedEventHandler handler = (sender, args) =>
        {
            if (args.PropertyName is nameof(LibrarySongItem.ArtworkIdentity) or nameof(LibrarySongItem.CoverUrl))
            {
                if (TryGetNormalizedThumbnailKey(song, out string key, out _, out _))
                    listCoverRetries.Remove(key);
                QueueVisibleRowMetadata(row);
            }
        };
        artworkRows[row] = (song, handler);
        song.PropertyChanged += handler;
    }

    private void ForgetSongRowArtwork(FrameworkElement row)
    {
        ResetRowCoverAnimation(row);
        if (artworkRows.Remove(row, out var previous)) previous.Song.PropertyChanged -= previous.Handler;
    }

    private void OnSongRowUnloaded(object sender, RoutedEventArgs args)
    { if (sender is FrameworkElement row) ForgetSongRowArtwork(row); }

    private void QueueVisibleArtworkForSong(string songId)
    {
        if (closed) return;
        EnsureArtworkCatalogCache();
        var affectedIds = new HashSet<string>(StringComparer.Ordinal) { songId };
        if (artworkCatalogSnapshot is { } catalog)
        {
            foreach (string siblingId in AlbumArtwork.GetSharedAlbumSongIds(catalog, songId))
                affectedIds.Add(siblingId);
        }

        var affectedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in affectedIds)
        {
            if (viewModel.FindSong(id) is { } s && TryGetNormalizedThumbnailKey(s, out string k, out _, out _))
                affectedKeys.Add(k);
        }
        foreach (string key in affectedKeys)
            listCoverRetries.Remove(key);

        var queuedSongIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in artworkRows)
        {
            if (!pair.Key.IsLoaded) continue;
            var rowSong = pair.Value.Song;
            bool match = affectedIds.Contains(rowSong.Song.Id)
                || (rowSong.ListCover is null
                    && TryGetNormalizedThumbnailKey(rowSong, out string rowKey, out _, out _)
                    && affectedKeys.Contains(rowKey));
            if (!match) continue;
            if (TryGetNormalizedThumbnailKey(rowSong, out string k, out _, out _))
                listCoverRetries.Remove(k);
            QueueVisibleRowMetadata(pair.Key);
            queuedSongIds.Add(rowSong.Song.Id);
        }

        foreach (string id in affectedIds)
        {
            if (queuedSongIds.Contains(id)) continue;
            if (viewModel.FindSong(id) is { } song && IsSongInActiveQueue(song))
            {
                if (TryGetNormalizedThumbnailKey(song, out string k, out _, out _))
                    listCoverRetries.Remove(k);
                LoadQueueRowThumbnail(song);
            }
        }

        if (songToAlbumIdCache.TryGetValue(songId, out string? albumId))
        {
            if (albumArtworkEntries.TryGetValue(albumId, out var albumEntry))
                albumEntry.RetryAt = default;
            RequestEntityRefresh();
        }
    }

    private void QueueVisibleArtworkForAlbum(string albumId)
    {
        if (closed || string.IsNullOrWhiteSpace(albumId)) return;
        EnsureArtworkCatalogCache();
        if (!albumToSongIdsCache.TryGetValue(albumId, out var songIds) || songIds.Count == 0) return;
        var idSet = new HashSet<string>(songIds, StringComparer.Ordinal);
        foreach (string id in idSet)
        {
            if (viewModel.FindSong(id) is { } s && TryGetNormalizedThumbnailKey(s, out string k, out _, out _))
                listCoverRetries.Remove(k);
        }
        foreach (var pair in artworkRows)
        {
            if (!pair.Key.IsLoaded || !idSet.Contains(pair.Value.Song.Song.Id)) continue;
            if (pair.Value.Song.ListCover is null)
                QueueVisibleRowMetadata(pair.Key);
        }
        foreach (string id in idSet)
        {
            if (viewModel.FindSong(id) is { } song && song.ListCover is null && IsSongInActiveQueue(song))
                LoadQueueRowThumbnail(song);
        }
    }

    private bool TryGetNormalizedThumbnailKey(LibrarySongItem song, out string key, out Uri? remoteUri, out string? localAudioPath)
    {
        var source = ResolveSongArtworkSource(song);
        if (source is null)
        {
            remoteUri = null;
            localAudioPath = null;
            key = "";
            return false;
        }

        key = AlbumArtwork.GetNormalizedCacheKey(source);
        if (source.IsRemote && Uri.TryCreate(source.CoverUrl, UriKind.Absolute, out var url) && ArtworkDiskCache.IsAllowed(url))
        {
            remoteUri = NormalizeThumbnailUri(url);
            localAudioPath = null;
            return true;
        }
        if (source.IsLocal && !string.IsNullOrWhiteSpace(source.LocalAudioPath))
        {
            remoteUri = null;
            localAudioPath = source.LocalAudioPath;
            return true;
        }
        remoteUri = null;
        localAudioPath = null;
        key = "";
        return false;
    }

    internal bool TryAssignCachedThumbnail(LibrarySongItem song)
    {
        if (closed) return false;
        if (!TryGetNormalizedThumbnailKey(song, out string key, out _, out _)) return false;
        if (!sharedThumbnailMap.TryGetValue(key, out var node)) return false;
        sharedThumbnailLru.Remove(node);
        sharedThumbnailLru.AddLast(node);
        node.Value.Holders.Add(song);
        if (!ReferenceEquals(song.Thumbnail, node.Value.Image))
        {
            ClearCoverOpacityForSong(song);
            song.Thumbnail = node.Value.Image;
        }
        return true;
    }

    private void TouchCachedThumbnail(LibrarySongItem song)
    {
        if (closed || song.Thumbnail is null) return;
        if (!TryGetNormalizedThumbnailKey(song, out string key, out _, out _)) return;
        if (sharedThumbnailMap.TryGetValue(key, out var node))
        {
            sharedThumbnailLru.Remove(node);
            sharedThumbnailLru.AddLast(node);
            node.Value.Holders.Add(song);
        }
    }

    private bool HasCachedThumbnailOnDisk(LibrarySongItem song)
    {
        if (!TryGetNormalizedThumbnailKey(song, out _, out Uri? remoteUri, out string? localAudioPath))
            return false;
        if (remoteUri is not null)
        {
            if (artworkCache.TryGetCachedThumbnailPath(remoteUri, out _) || ArtworkDiskCache.IsCachedPath(artworkCache.GetCachePath(remoteUri)))
                return true;
            if (remoteUri.AbsoluteUri.EndsWith("/front-500", StringComparison.Ordinal))
            {
                string largePath = artworkCache.GetCachePath(new Uri(remoteUri.AbsoluteUri[..^3] + "1200"));
                if (ArtworkDiskCache.IsCachedPath(largePath)) return true;
            }
            return false;
        }
        if (localAudioPath is not null)
        {
            try
            {
                var info = new FileInfo(localAudioPath);
                if (info.Exists)
                    return artworkCache.TryGetCachedLocalThumbnailPath(localAudioPath, info.Length, info.LastWriteTimeUtc.Ticks, out _);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return false;
    }

    private Task LoadListCoverAsync(LibrarySongItem song, bool allowOffscreenPrefetch = false, bool allowQueue = false, CancellationToken token = default)
    {
        if (closed) return Task.CompletedTask;
        if (!allowOffscreenPrefetch && !allowQueue && !IsSongInActiveWindow(song)) return Task.CompletedTask;
        if (TryAssignCachedThumbnail(song)) return Task.CompletedTask;
        if (song.ListCover is not null) return Task.CompletedTask;
        if (!TryGetNormalizedThumbnailKey(song, out string sourceKey, out Uri? remoteUri, out string? localAudioPath))
            return Task.CompletedTask;

        if (listCoverRetries.TryGetValue(sourceKey, out var retry))
        {
            if (retry.RetryAt > DateTimeOffset.UtcNow)
            {
                // If the file arrived on disk via another view/background task, wake immediately.
                if (!HasCachedThumbnailOnDisk(song))
                    return Task.CompletedTask;
                listCoverRetries.Remove(sourceKey);
            }
            else if (!retry.DeterministicMissing)
            {
                listCoverRetries.Remove(sourceKey);
            }
        }

        string identity = song.ArtworkIdentity;
        if (listCoverLoads.TryGetValue(sourceKey, out var pending) && !pending.DecodeCts.IsCancellationRequested)
        {
            if (pending.Targets.TryGetValue(song, out var target))
            {
                if (target.Identity != identity)
                {
                    pending.Targets[song] = new(song, identity, allowOffscreenPrefetch, allowQueue);
                }
                else
                {
                    target.AllowOffscreenPrefetch |= allowOffscreenPrefetch;
                    target.AllowQueue |= allowQueue;
                }
            }
            else
            {
                pending.Targets[song] = new(song, identity, allowOffscreenPrefetch, allowQueue);
            }
            return token.CanBeCanceled ? pending.Work.WaitAsync(token) : pending.Work;
        }

        var op = new ListCoverOperation(sourceKey);
        op.Targets[song] = new(song, identity, allowOffscreenPrefetch, allowQueue);
        listCoverLoads[sourceKey] = op;
        op.Work = ReadListCoverOperationAsync(op, remoteUri, localAudioPath);
        _ = ForgetListCoverLoadAsync(sourceKey, op);
        return token.CanBeCanceled ? op.Work.WaitAsync(token) : op.Work;
    }

    private async Task ForgetListCoverLoadAsync(string sourceKey, ListCoverOperation op)
    {
        try { await op.Work; }
        catch (Exception) { }
        finally
        {
            if (listCoverLoads.GetValueOrDefault(sourceKey) == op) listCoverLoads.Remove(sourceKey);
            op.DecodeCts.Dispose();
            op.HydrationCts.Dispose();
        }
    }

    private async Task ReadListCoverOperationAsync(ListCoverOperation op, Uri? remoteUri, string? localAudioPath)
    {
        using var decodeLinked = CancellationTokenSource.CreateLinkedTokenSource(metadataCancellation.Token, op.DecodeCts.Token);
        using var hydrationLinked = CancellationTokenSource.CreateLinkedTokenSource(metadataCancellation.Token, op.HydrationCts.Token);
        var decodeToken = decodeLinked.Token;
        var hydrationToken = hydrationLinked.Token;
        bool HasValidTarget() => !closed && !decodeToken.IsCancellationRequested
            && op.Targets.Values.Any(target => target.Song.ArtworkIdentity == target.Identity && IsTargetRelevant(target));
        bool enteredDecode = false;
        try
        {
            if (!HasValidTarget()) return;
            byte[]? bytes = null;
            if (remoteUri is not null)
            {
                string thumbPath = artworkCache.GetThumbnailCachePath(remoteUri);
                if (ArtworkDiskCache.IsCachedPath(thumbPath))
                {
                    bytes = await File.ReadAllBytesAsync(thumbPath, decodeToken);
                }
                else
                {
                    string rawPath = artworkCache.GetCachePath(remoteUri);
                    string? existingRaw = ArtworkDiskCache.IsCachedPath(rawPath) ? rawPath : null;
                    if (existingRaw is null && remoteUri.AbsoluteUri.EndsWith("/front-500", StringComparison.Ordinal))
                    {
                        string largePath = artworkCache.GetCachePath(new Uri(remoteUri.AbsoluteUri[..^3] + "1200"));
                        if (ArtworkDiskCache.IsCachedPath(largePath)) existingRaw = largePath;
                    }
                    if (existingRaw is not null)
                    {
                        op.DiskHydrationStarted = true;
                        await EnsureDiskThumbnailFromFileAsync(existingRaw, thumbPath, hydrationToken);
                    }
                    else
                    {
                        if (IsOfflineMode)
                        {
                            // Offline mode: never issue network download; fall back to local embedded cover if available.
                            TryFallbackTargetsToLocalEmbedded(op.Targets.Values);
                            return;
                        }
                        if (artworkCache.IsKnownMissing(remoteUri))
                        {
                            RecordCoverDeterministicMissing(op.SourceKey);
                            TryFallbackTargetsToLocalEmbedded(op.Targets.Values);
                            return;
                        }
                        op.IsRemoteNetworkFetch = true;
                        op.DiskHydrationStarted = true;
                        using var onlineLink = CreateOnlineLinkedCancellation(hydrationToken);
                        using var fg = foregroundPriorityGate.EnterForeground();
                        string downloadedPath = await artworkCache.GetAsync(remoteUri, ArtworkDownloadPriority.Foreground, onlineLink.Token);
                        await EnsureDiskThumbnailFromFileAsync(downloadedPath, thumbPath, onlineLink.Token);
                    }
                    if (!HasValidTarget()) return;
                    if (ArtworkDiskCache.IsCachedPath(thumbPath))
                        bytes = await File.ReadAllBytesAsync(thumbPath, decodeToken);
                    else if (ArtworkDiskCache.IsCachedPath(rawPath))
                        bytes = await File.ReadAllBytesAsync(rawPath, decodeToken);
                }
            }
            else if (localAudioPath is not null)
            {
                op.DiskHydrationStarted = true;
                string? resolvedPath = await Task.Run(() => File.Exists(localAudioPath) ? localAudioPath : null, hydrationToken);
                if (resolvedPath is null) return;
                string? thumbPath = await EnsureLocalEmbeddedThumbnailAsync(resolvedPath, hydrationToken);
                if (thumbPath is null)
                {
                    if (!closed)
                    {
                        foreach (var target in op.Targets.Values.ToArray())
                        {
                            if (target.Song.ListCover is not null || !IsTargetRelevant(target)) continue;
                            if (TryGetNormalizedThumbnailKey(target.Song, out string fallbackKey, out _, out _)
                                && !string.Equals(fallbackKey, op.SourceKey, StringComparison.Ordinal))
                            {
                                _ = LoadListCoverAsync(target.Song, target.AllowOffscreenPrefetch, target.AllowQueue);
                            }
                            else if (target.Song.MetadataLoaded && IsSongVisible(target.Song))
                            {
                                QueueViewportForegroundLookup(target.Song);
                            }
                        }
                    }
                    return;
                }
                if (!HasValidTarget()) return;
                bytes = await File.ReadAllBytesAsync(thumbPath, decodeToken);
            }

            if (bytes is null || bytes.Length == 0 || !HasValidTarget()) return;

            await localThumbDecodeSlots.WaitAsync(decodeToken);
            enteredDecode = true;
            if (!HasValidTarget()) return;

            using var stream = new MemoryStream(bytes).AsRandomAccessStream();
            var image = new BitmapImage { DecodePixelWidth = ListCoverDecodeWidth, DecodePixelHeight = ListCoverDecodeWidth };
            await image.SetSourceAsync(stream).AsTask(decodeToken);
            if (!HasValidTarget()) return;

            var validTargets = op.Targets.Values
                .Where(target => target.Song.ArtworkIdentity == target.Identity && IsTargetRelevant(target))
                .ToArray();
            if (validTargets.Length == 0) return;

            RememberSharedThumbnail(op.SourceKey, image, validTargets.Select(target => target.Song));
            listCoverRetries.Remove(op.SourceKey);

            var wokenAlbums = new HashSet<string>(StringComparer.Ordinal);
            foreach (var target in validTargets)
            {
                if (target.Song.ListCover is not null) continue;
                bool visibleRow = IsSongVisible(target.Song);
                target.Song.Thumbnail = image;
                if (visibleRow) AnimateAsyncCoverArrival(target.Song);
                if (songToAlbumIdCache.TryGetValue(target.Song.Song.Id, out string? albumId))
                    wokenAlbums.Add(albumId);
            }
            foreach (string albumId in wokenAlbums)
                QueueVisibleArtworkForAlbum(albumId);
        }
        catch (OperationCanceledException) { }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
        {
            RecordCoverDeterministicMissing(op.SourceKey);
            if (!closed) TryFallbackTargetsToLocalEmbedded(op.Targets.Values);
        }
        catch (Exception) when (!decodeToken.IsCancellationRequested && !IsOfflineMode)
        {
            RecordCoverTransientFailure(op.SourceKey);
        }
        finally
        {
            if (enteredDecode) localThumbDecodeSlots.Release();
        }
    }

    private void TryFallbackTargetsToLocalEmbedded(IEnumerable<ListCoverTarget> targets)
    {
        if (closed) return;
        foreach (var target in targets.ToArray())
        {
            if (target.Song.ListCover is not null || !IsTargetRelevant(target)) continue;
            string? ownLocal = target.Song.IsAvailable
                ? target.Song.Song.Sources.FirstOrDefault(path => !IsVideoFile(path))
                : null;
            if (ownLocal is not null && TryGetKnownLocalEmbeddedState(ownLocal) != false)
            {
                _ = LoadLocalFallbackThumbnailAsync(target.Song, ownLocal, target.Identity);
                continue;
            }
            var (siblingLocals, _) = GetAlbumSharedCoverFallbacks(target.Song);
            if (siblingLocals.Length > 0)
                _ = LoadLocalFallbackThumbnailAsync(target.Song, siblingLocals[0], target.Identity);
        }
    }

    private async Task LoadLocalFallbackThumbnailAsync(LibrarySongItem song, string audioPath, string expectedIdentity)
    {
        if (closed || song.ListCover is not null) return;
        try
        {
            string? thumbPath = await EnsureLocalEmbeddedThumbnailAsync(audioPath, metadataCancellation.Token);
            if (thumbPath is null || closed || song.ListCover is not null || song.ArtworkIdentity != expectedIdentity)
                return;
            if (!IsSongInActiveWindowOrQueue(song)) return;
            string localKey = "local-fallback\n" + audioPath.ToUpperInvariant();
            if (sharedThumbnailMap.TryGetValue(localKey, out var cachedNode))
            {
                cachedNode.Value.Holders.Add(song);
                song.Thumbnail = cachedNode.Value.Image;
                return;
            }
            byte[] bytes = await File.ReadAllBytesAsync(thumbPath, metadataCancellation.Token);
            if (bytes.Length == 0 || closed || song.ListCover is not null || !IsSongInActiveWindowOrQueue(song)) return;
            bool entered = false;
            try
            {
                await localThumbDecodeSlots.WaitAsync(metadataCancellation.Token);
                entered = true;
                if (closed || song.ListCover is not null || song.ArtworkIdentity != expectedIdentity || !IsSongInActiveWindowOrQueue(song)) return;
                using var stream = new MemoryStream(bytes).AsRandomAccessStream();
                var image = new BitmapImage { DecodePixelWidth = ListCoverDecodeWidth, DecodePixelHeight = ListCoverDecodeWidth };
                await image.SetSourceAsync(stream).AsTask(metadataCancellation.Token);
                if (closed || song.ListCover is not null || song.ArtworkIdentity != expectedIdentity) return;
                RememberSharedThumbnail(localKey, image, [song]);
                bool visibleRow = IsSongVisible(song);
                song.Thumbnail = image;
                if (visibleRow) AnimateAsyncCoverArrival(song);
            }
            finally { if (entered) localThumbDecodeSlots.Release(); }
        }
        catch (Exception) { }
    }

    private void RecordCoverDeterministicMissing(string sourceKey)
    {
        if (listCoverRetries.Count >= ListCoverCacheCapacity) listCoverRetries.Remove(listCoverRetries.Keys.First());
        listCoverRetries[sourceKey] = new(DateTimeOffset.UtcNow + EnrichmentRetryPolicy.DeterministicMissingCooldown, 0, DeterministicMissing: true);
    }

    private void RecordCoverTransientFailure(string sourceKey)
    {
        if (listCoverRetries.Count >= ListCoverCacheCapacity && !listCoverRetries.ContainsKey(sourceKey))
            listCoverRetries.Remove(listCoverRetries.Keys.First());
        int failures = listCoverRetries.TryGetValue(sourceKey, out var previous) ? previous.TransientFailures + 1 : 1;
        TimeSpan delay = failures switch
        {
            1 => TimeSpan.FromSeconds(5),
            2 => TimeSpan.FromSeconds(20),
            _ => TimeSpan.FromMinutes(2)
        };
        listCoverRetries[sourceKey] = new(DateTimeOffset.UtcNow + delay, failures, DeterministicMissing: false);
        if (failures <= 2) ScheduleListCoverRetryTimer(delay);
    }

    private void ScheduleListCoverRetryTimer(TimeSpan delay)
    {
        if (closed || IsOfflineMode) return;
        if (!listCoverRetryTimerInitialized)
        {
            listCoverRetryTimerInitialized = true;
            listCoverRetryTimer.Tick += OnListCoverRetryTimerTick;
        }
        TimeSpan clamped = delay < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : delay;
        if (!listCoverRetryTimer.IsEnabled || listCoverRetryTimer.Interval > clamped)
        {
            listCoverRetryTimer.Interval = clamped + TimeSpan.FromMilliseconds(250);
            listCoverRetryTimer.Start();
        }
    }

    private void OnListCoverRetryTimerTick(object? sender, object e)
    {
        listCoverRetryTimer.Stop();
        if (closed || IsOfflineMode) return;
        var now = DateTimeOffset.UtcNow;
        bool anyExpired = false;
        DateTimeOffset? nextUpcoming = null;
        foreach (var pair in listCoverRetries.ToArray())
        {
            if (pair.Value.DeterministicMissing) continue;
            if (pair.Value.RetryAt <= now)
            {
                listCoverRetries.Remove(pair.Key);
                anyExpired = true;
            }
            else if (pair.Value.TransientFailures <= 2 && (nextUpcoming is null || pair.Value.RetryAt < nextUpcoming.Value))
            {
                nextUpcoming = pair.Value.RetryAt;
            }
        }
        if (anyExpired)
        {
            SweepViewportArtwork();
            foreach (var row in queueRows)
                if (row.Song is { ListCover: null } qSong) LoadQueueRowThumbnail(qSong);
            if (currentQueueRow?.Song is { ListCover: null } curSong) LoadQueueRowThumbnail(curSong);
        }
        if (nextUpcoming is { } upcoming)
            ScheduleListCoverRetryTimer(upcoming - now);
    }

    private bool IsTargetRelevant(ListCoverTarget target) =>
        target.AllowOffscreenPrefetch ? IsSongInActiveWindow(target.Song)
        : target.AllowQueue ? IsSongInActiveQueue(target.Song) || IsSongInActiveWindow(target.Song)
        : IsSongInActiveWindow(target.Song);

    private void RememberSharedThumbnail(string key, BitmapImage image, IEnumerable<LibrarySongItem> holders)
    {
        if (sharedThumbnailMap.TryGetValue(key, out var existing))
        {
            sharedThumbnailLru.Remove(existing);
            sharedThumbnailMap.Remove(key);
        }
        var entry = new ThumbnailCacheEntry(key, image);
        foreach (var holder in holders) entry.Holders.Add(holder);
        var node = sharedThumbnailLru.AddLast(entry);
        sharedThumbnailMap[key] = node;
        TrimListCoverCache();
    }

    private void CancelOffscreenListCoverLoads(HashSet<string> graceWindowKeys)
    {
        foreach (var pair in listCoverLoads.ToArray())
        {
            var op = pair.Value;
            if (graceWindowKeys.Contains(pair.Key)) continue;
            if (op.Targets.Values.Any(target => target.AllowQueue && IsSongInActiveQueue(target.Song))) continue;
            // Cancel UI bitmap decode/assignment for far-offscreen rows, but let already-started
            // disk downloads/thumbnails finish writing to disk instead of discarding near-complete work.
            op.DecodeCts.Cancel();
            if (!op.DiskHydrationStarted)
                op.HydrationCts.Cancel();
            if (listCoverLoads.GetValueOrDefault(pair.Key) == op) listCoverLoads.Remove(pair.Key);
        }
    }

    private void CancelOnlineListCoverLoads()
    {
        listCoverRetryTimer.Stop();
        foreach (var pair in listCoverLoads.ToArray())
        {
            var op = pair.Value;
            if (!op.IsRemoteNetworkFetch) continue;
            op.DecodeCts.Cancel();
            op.HydrationCts.Cancel();
            if (listCoverLoads.GetValueOrDefault(pair.Key) == op) listCoverLoads.Remove(pair.Key);
        }
    }

    private void ClearArtworkRetryCooldowns()
    {
        listCoverRetries.Clear();
        artistImageRetries.Clear();
        foreach (var entry in albumArtworkEntries.Values)
        {
            entry.RetryAt = default;
            entry.TransientFailures = 0;
        }
    }

    private void RefreshArtworkForLocalPriorityToggle()
    {
        artworkResolutionGeneration++;
        listCoverRetryTimer.Stop();
        foreach (var op in listCoverLoads.Values.ToArray())
        {
            op.DecodeCts.Cancel();
            op.HydrationCts.Cancel();
        }
        listCoverLoads.Clear();
        listCoverRetries.Clear();
        foreach (var node in sharedThumbnailLru)
        {
            foreach (var holder in node.Holders)
                if (ReferenceEquals(holder.Thumbnail, node.Image)) holder.Thumbnail = null;
        }
        sharedThumbnailLru.Clear();
        sharedThumbnailMap.Clear();
        albumArtworkEntries.Clear();
        albumArtworkCache.Clear();

        foreach (var song in viewModel.Results)
        {
            if (song.ListCover is not null || song.Cover is not null)
                song.InvalidateRenderedArtwork();
        }
        foreach (var row in queueRows)
            if (row.Song is { } qSong) LoadQueueRowThumbnail(qSong);
        if (currentQueueRow?.Song is { } curSong) LoadQueueRowThumbnail(curSong);

        ScheduleViewportArtworkSweep();
        RequestEntityRefresh();
        if ((ContentFrame.Content as ShellPage)?.PageKey is { } pageKey
            && pageContent.GetValueOrDefault(pageKey) is SongDetailsView detailsView
            && detailsView.DataContext is LibrarySongItem detailSong)
        {
            _ = LoadCoverAsync(detailSong);
        }
        if (!IsOfflineMode) libraryEnrichment?.RequestRefresh();
    }

    private void OnArtworkDiskCacheCleared()
    {
        artworkResolutionGeneration++;
        localEmbeddedProbeCache.Clear();
        listCoverRetries.Clear();
        artistImageRetries.Clear();
        sharedThumbnailLru.Clear();
        sharedThumbnailMap.Clear();
        albumArtworkEntries.Clear();
        albumArtworkCache.Clear();
        artistImages.Clear();
        artistImageLru.Clear();
        ScheduleViewportArtworkSweep();
        RequestEntityRefresh();
    }

    private bool IsSongInActiveWindowOrQueue(LibrarySongItem song) => IsSongInActiveWindow(song) || IsSongInActiveQueue(song);

    private bool IsSongInActiveQueue(LibrarySongItem song)
    {
        bool queueVisible = queuePanelOpen || (ContentFrame.Content as ShellPage)?.PageKey == "首页";
        if (!queueVisible) return false;
        if (currentQueueRow is { Song: { } current } && ReferenceEquals(current, song)) return true;
        return queueRows.Any(row => ReferenceEquals(row.Song, song));
    }

    private void TrimListCoverCache()
    {
        var node = sharedThumbnailLru.First;
        while (sharedThumbnailLru.Count > ListCoverCacheCapacity && node is not null)
        {
            var next = node.Next;
            if (!node.Value.Holders.Any(IsSongInActiveWindowOrQueue))
            {
                foreach (var holder in node.Value.Holders)
                {
                    if (ReferenceEquals(holder.Thumbnail, node.Value.Image)) holder.Thumbnail = null;
                }
                sharedThumbnailMap.Remove(node.Value.Key);
                sharedThumbnailLru.Remove(node);
            }
            node = next;
        }
    }

    private void LoadQueueRowThumbnail(LibrarySongItem song)
    {
        if (closed) return;
        if (song.ListCover is not null) { TouchCachedThumbnail(song); return; }
        if (!TryAssignCachedThumbnail(song))
            _ = LoadListCoverAsync(song, allowQueue: true);
    }

    private async void StartStartupArtworkWarmup()
    {
        if (startupWarmupStarted || closed || IsIsolatedUiCheck()) return;
        startupWarmupStarted = true;
        var candidates = new List<LibrarySongItem>();
        var seen = new HashSet<LibrarySongItem>();
        void AddCandidate(LibrarySongItem? song)
        {
            if (song is not null && seen.Add(song)) candidates.Add(song);
        }

        if (viewModel.Queue.Current is { } current) AddCandidate(viewModel.FindSong(current.SongId));
        foreach (var entry in viewModel.Queue.Pending) AddCandidate(viewModel.FindSong(entry.SongId));

        int nonQueueBudget = 24;
        int added = 0;
        foreach (var song in viewModel.Results)
        {
            if (added >= nonQueueBudget) break;
            if (seen.Add(song)) { candidates.Add(song); added++; }
        }
        int favBudget = 12;
        foreach (var song in viewModel.FavoriteResults)
        {
            if (favBudget <= 0 || added >= nonQueueBudget) break;
            if (seen.Add(song)) { candidates.Add(song); added++; favBudget--; }
        }

        if (candidates.Count == 0) return;
        var token = metadataCancellation.Token;
        foreach (var song in candidates)
        {
            if (closed || token.IsCancellationRequested) break;
            if (song.ListCover is not null || TryAssignCachedThumbnail(song)) continue;
            if (!TryGetNormalizedThumbnailKey(song, out string sourceKey, out Uri? remoteUri, out string? localAudioPath))
                continue;
            if (sharedThumbnailMap.ContainsKey(sourceKey)) { TryAssignCachedThumbnail(song); continue; }
            try
            {
                byte[]? bytes = null;
                if (remoteUri is not null)
                {
                    string thumbPath = artworkCache.GetThumbnailCachePath(remoteUri);
                    if (ArtworkDiskCache.IsCachedPath(thumbPath))
                        bytes = await File.ReadAllBytesAsync(thumbPath, token);
                    else
                    {
                        string rawPath = artworkCache.GetCachePath(remoteUri);
                        if (ArtworkDiskCache.IsCachedPath(rawPath))
                        {
                            await EnsureDiskThumbnailFromFileAsync(rawPath, thumbPath, token);
                            if (ArtworkDiskCache.IsCachedPath(thumbPath))
                                bytes = await File.ReadAllBytesAsync(thumbPath, token);
                        }
                    }
                }
                else if (localAudioPath is not null)
                {
                    var (exists, length, ticks) = await Task.Run(() =>
                    {
                        try
                        {
                            var info = new FileInfo(localAudioPath);
                            return info.Exists ? (true, info.Length, info.LastWriteTimeUtc.Ticks) : (false, 0L, 0L);
                        }
                        catch (IOException) { return (false, 0L, 0L); }
                        catch (UnauthorizedAccessException) { return (false, 0L, 0L); }
                    }, token);
                    if (exists && artworkCache.TryGetCachedLocalThumbnailPath(localAudioPath, length, ticks, out string localThumb))
                    {
                        RecordLocalEmbeddedProbe(localAudioPath, length, ticks, hasEmbedded: true);
                        bytes = await File.ReadAllBytesAsync(localThumb, token);
                    }
                    else if (exists && artworkCache.HasLocalThumbnailMissingMarker(localAudioPath, length, ticks))
                    {
                        RecordLocalEmbeddedProbe(localAudioPath, length, ticks, hasEmbedded: false);
                        if (TryGetNormalizedThumbnailKey(song, out string fallbackKey, out Uri? fallbackRemote, out _)
                            && fallbackRemote is not null && !sharedThumbnailMap.ContainsKey(fallbackKey))
                        {
                            sourceKey = fallbackKey;
                            string thumbPath = artworkCache.GetThumbnailCachePath(fallbackRemote);
                            if (ArtworkDiskCache.IsCachedPath(thumbPath))
                                bytes = await File.ReadAllBytesAsync(thumbPath, token);
                            else
                            {
                                string rawPath = artworkCache.GetCachePath(fallbackRemote);
                                if (ArtworkDiskCache.IsCachedPath(rawPath))
                                {
                                    await EnsureDiskThumbnailFromFileAsync(rawPath, thumbPath, token);
                                    if (ArtworkDiskCache.IsCachedPath(thumbPath))
                                        bytes = await File.ReadAllBytesAsync(thumbPath, token);
                                }
                            }
                        }
                    }
                }
                if (bytes is null || bytes.Length == 0 || closed || token.IsCancellationRequested) continue;
                bool entered = false;
                try
                {
                    await localThumbDecodeSlots.WaitAsync(token);
                    entered = true;
                    if (closed || token.IsCancellationRequested) break;
                    if (sharedThumbnailMap.ContainsKey(sourceKey)) { TryAssignCachedThumbnail(song); continue; }
                    using var stream = new MemoryStream(bytes).AsRandomAccessStream();
                    var image = new BitmapImage { DecodePixelWidth = ListCoverDecodeWidth, DecodePixelHeight = ListCoverDecodeWidth };
                    await image.SetSourceAsync(stream).AsTask(token);
                    if (closed || token.IsCancellationRequested) break;
                    RememberSharedThumbnail(sourceKey, image, [song]);
                    if (song.ListCover is null) song.Thumbnail = image;
                }
                finally { if (entered) localThumbDecodeSlots.Release(); }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception) { }
        }
    }

    private void AnimateAsyncCoverArrival(LibrarySongItem song)
    {
        if (closed || !systemUi.AnimationsEnabled) return;
        foreach (var pair in artworkRows)
        {
            if (!pair.Key.IsLoaded || !ReferenceEquals(pair.Value.Song, song)) continue;
            if (FindRowCoverImage(pair.Key) is { } image) StartCoverFadeIn(image);
        }
        foreach (var surface in RealizedQueueRowSurfaces())
        {
            if (surface.IsLoaded && surface.DataContext is QueueSongItem q && ReferenceEquals(q.Song, song)
                && FindRowCoverImage(surface) is { } image)
                StartCoverFadeIn(image);
        }
    }

    private void ClearCoverOpacityForSong(LibrarySongItem song)
    {
        foreach (var pair in artworkRows)
        {
            if (!ReferenceEquals(pair.Value.Song, song)) continue;
            ResetRowCoverAnimation(pair.Key);
        }
        foreach (var surface in RealizedQueueRowSurfaces())
        {
            if (surface.DataContext is QueueSongItem q && ReferenceEquals(q.Song, song))
                ResetRowCoverAnimation(surface);
        }
    }

    private void StartCoverFadeIn(Image image)
    {
        StopCoverFadeIn(image);
        image.Opacity = 0;
        var animation = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(120),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        Storyboard.SetTarget(animation, image);
        Storyboard.SetTargetProperty(animation, "Opacity");
        storyboard.Completed += (_, _) =>
        {
            if (activeCoverFadeIns.TryGetValue(image, out var current) && ReferenceEquals(current, storyboard))
                activeCoverFadeIns.Remove(image);
            image.Opacity = 1;
        };
        activeCoverFadeIns[image] = storyboard;
        storyboard.Begin();
    }

    private void StopCoverFadeIn(Image image)
    {
        if (activeCoverFadeIns.Remove(image, out var existing)) existing.Stop();
        image.Opacity = 1;
    }

    private void ResetRowCoverAnimation(FrameworkElement row)
    {
        if (FindRowCoverImage(row) is { } image) StopCoverFadeIn(image);
    }

    private static Image? FindRowCoverImage(FrameworkElement row) => FindChild<Image>(row);

    private void CloseListArtwork()
    {
        listCoverRetryTimer.Stop();
        foreach (var op in listCoverLoads.Values.ToArray())
        {
            op.DecodeCts.Cancel();
            op.HydrationCts.Cancel();
        }
        listCoverLoads.Clear();
        foreach (var sb in activeCoverFadeIns.Values.ToArray()) sb.Stop();
        activeCoverFadeIns.Clear();
        foreach (var row in artworkRows.Keys.ToArray()) ForgetSongRowArtwork(row);
        foreach (var node in sharedThumbnailLru)
        {
            foreach (var holder in node.Holders)
                if (ReferenceEquals(holder.Thumbnail, node.Image)) holder.Thumbnail = null;
        }
        sharedThumbnailLru.Clear();
        sharedThumbnailMap.Clear();
        listCoverRetries.Clear();
    }
}
