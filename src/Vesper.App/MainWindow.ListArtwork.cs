using System.Collections.Concurrent;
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
        private readonly object ctsGate = new();
        private readonly CancellationTokenSource decodeCts = new();
        private readonly CancellationTokenSource hydrationCts = new();
        private bool decodeCanceled;
        private bool hydrationCanceled;
        private bool workCompleted;
        private int activeCancels;
        private bool disposed;

        internal string SourceKey { get; } = sourceKey;
        internal Dictionary<LibrarySongItem, ListCoverTarget> Targets { get; } = [];
        internal Task Work { get; set; } = Task.CompletedTask;
        internal volatile bool DiskHydrationStarted;
        internal volatile bool IsRemoteNetworkFetch;
        internal volatile bool RemovedFromMap;
        internal volatile bool WasDetached;

        internal bool IsDecodeCanceled => Volatile.Read(ref decodeCanceled);

        internal bool TryCreateLinkedTokens(
            CancellationToken parent,
            out CancellationTokenSource? decodeLinked,
            out CancellationTokenSource? hydrationLinked)
        {
            lock (ctsGate)
            {
                if (disposed || decodeCanceled)
                {
                    decodeLinked = null;
                    hydrationLinked = null;
                    return false;
                }
                decodeLinked = CancellationTokenSource.CreateLinkedTokenSource(parent, decodeCts.Token);
                hydrationLinked = CancellationTokenSource.CreateLinkedTokenSource(parent, hydrationCts.Token);
                return true;
            }
        }

        internal void Cancel(bool cancelHydration)
        {
            CancellationTokenSource? decodeToCancel = null;
            CancellationTokenSource? hydrationToCancel = null;
            lock (ctsGate)
            {
                if (disposed) return;
                activeCancels++;
                if (!decodeCanceled)
                {
                    decodeCanceled = true;
                    decodeToCancel = decodeCts;
                }
                if (cancelHydration && !hydrationCanceled)
                {
                    hydrationCanceled = true;
                    hydrationToCancel = hydrationCts;
                }
            }
            try
            {
                try { decodeToCancel?.Cancel(); }
                catch (ObjectDisposedException) { }
                try { hydrationToCancel?.Cancel(); }
                catch (ObjectDisposedException) { }
            }
            finally
            {
                bool shouldDispose = false;
                lock (ctsGate)
                {
                    activeCancels--;
                    if (activeCancels == 0 && workCompleted && !disposed)
                    {
                        disposed = true;
                        shouldDispose = true;
                    }
                }
                if (shouldDispose)
                {
                    decodeCts.Dispose();
                    hydrationCts.Dispose();
                }
            }
        }

        internal void MarkWorkCompletedAndDispose()
        {
            bool shouldDispose = false;
            lock (ctsGate)
            {
                workCompleted = true;
                if (activeCancels == 0 && !disposed)
                {
                    disposed = true;
                    shouldDispose = true;
                }
            }
            if (shouldDispose)
            {
                decodeCts.Dispose();
                hydrationCts.Dispose();
            }
        }
    }

    private sealed record CoverRetryState(DateTimeOffset RetryAt, int TransientFailures, bool DeterministicMissing);

    private sealed record ArtworkCatalogIndex(
        long Revision,
        Dictionary<string, string> SongToAlbumId,
        Dictionary<string, CatalogAlbum> AlbumById,
        Dictionary<string, string[]> AlbumToSongIds);

    private sealed record AlbumSharedSummary(
        string AlbumId,
        Uri? AlbumUrl,
        string? FirstUrlSongId,
        Uri? FirstSiblingUrl,
        string? SecondUrlSongId,
        Uri? SecondSiblingUrl,
        AlbumArtworkCandidate? FirstConfirmedLocal,
        AlbumArtworkCandidate? SecondConfirmedLocal,
        AlbumArtworkCandidate? FirstUnconfirmedLocal,
        AlbumArtworkCandidate? SecondUnconfirmedLocal);

    private sealed record ListCoverHydrationResult(
        byte[]? Bytes,
        bool DeterministicMissing = false,
        bool TransientFailure = false,
        bool LocalMissing = false,
        bool OfflineBlocked = false);

    private readonly Dictionary<FrameworkElement, (LibrarySongItem Song, PropertyChangedEventHandler Handler)> artworkRows = [];
    private readonly Dictionary<string, ListCoverOperation> listCoverLoads = [];
    private readonly ConcurrentDictionary<string, byte> detachedHydrations = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim listCoverHydrationSlots = new(6, 6);
    private readonly Dictionary<string, CoverRetryState> listCoverRetries = [];
    private readonly LinkedList<ThumbnailCacheEntry> sharedThumbnailLru = new();
    private readonly Dictionary<string, LinkedListNode<ThumbnailCacheEntry>> sharedThumbnailMap = [];
    private readonly Dictionary<Image, Storyboard> activeCoverFadeIns = [];
    private readonly DispatcherTimer listCoverRetryTimer = new();
    private bool listCoverRetryTimerInitialized;
    private bool startupWarmupStarted;
    private ArtworkCatalogIndex? artworkCatalogIndex;
    private bool catalogRefreshInFlight;
    private bool catalogRefreshPending;
    private int artworkResolutionGeneration;
    private int cachedSummaryResolutionGeneration = -1;
    private int cachedSummaryProbeGeneration = -1;
    private long cachedSummaryCatalogRevision = -1;
    private readonly Dictionary<string, AlbumSharedSummary> albumSharedSummaryCache = new(StringComparer.Ordinal);
    private const int ListCoverCacheCapacity = 512;
    private const int ListCoverRetryCapacity = 4096;
    private const int MaxDetachedRemoteHydrations = 4;
    private const int ListCoverDecodeWidth = 128;

    private void RequestArtworkCatalogCacheRefresh()
    {
        if (closed) return;
        long targetRevision = viewModel.IndexRevision;
        if (artworkCatalogIndex is { } existing && existing.Revision == targetRevision) return;
        if (catalogRefreshInFlight)
        {
            catalogRefreshPending = true;
            return;
        }
        catalogRefreshInFlight = true;
        catalogRefreshPending = false;
        _ = RefreshArtworkCatalogCacheAsync();
    }

    private async Task RefreshArtworkCatalogCacheAsync()
    {
        try
        {
            while (!closed)
            {
                long targetRevision = viewModel.IndexRevision;
                var built = await Task.Run(() => BuildArtworkCatalogIndex(targetRevision), metadataCancellation.Token).ConfigureAwait(false);
                if (closed) return;

                var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    try
                    {
                        if (!closed)
                        {
                            artworkCatalogIndex = built;
                            albumSharedSummaryCache.Clear();
                            cachedSummaryCatalogRevision = built.Revision;
                            if (!overviewScrolling) ScheduleViewportArtworkSweep();
                        }
                    }
                    finally { applied.TrySetResult(); }
                }))
                {
                    return;
                }
                await applied.Task.ConfigureAwait(false);

                if (closed) return;
                if (!catalogRefreshPending && viewModel.IndexRevision == built.Revision)
                    break;
                catalogRefreshPending = false;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
        finally
        {
            catalogRefreshInFlight = false;
        }
    }

    private ArtworkCatalogIndex BuildArtworkCatalogIndex(long revision)
    {
        var catalog = viewModel.GetCatalogSnapshot();
        var albumById = new Dictionary<string, CatalogAlbum>(catalog.Albums.Count, StringComparer.Ordinal);
        foreach (var album in catalog.Albums)
            albumById[album.Id] = album;

        var songToAlbumId = new Dictionary<string, string>(catalog.Tracks.Count + catalog.SongAssociations.Count, StringComparer.Ordinal);
        var albumSongSets = new Dictionary<string, HashSet<string>>(catalog.Albums.Count, StringComparer.Ordinal);

        static void AddAlbumSong(Dictionary<string, HashSet<string>> map, string albumId, string songId)
        {
            if (!map.TryGetValue(albumId, out var set))
                map[albumId] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(songId);
        }

        foreach (var track in catalog.Tracks)
        {
            if (string.IsNullOrWhiteSpace(track.SongId) || string.IsNullOrWhiteSpace(track.AlbumId)) continue;
            songToAlbumId.TryAdd(track.SongId, track.AlbumId);
            AddAlbumSong(albumSongSets, track.AlbumId, track.SongId);
        }

        foreach (var pair in catalog.SongAssociations)
        {
            if (pair.Value.AlbumId is not { Length: > 0 } albumId) continue;
            songToAlbumId.TryAdd(pair.Key, albumId);
            AddAlbumSong(albumSongSets, albumId, pair.Key);
        }

        var albumToSongIds = new Dictionary<string, string[]>(albumSongSets.Count, StringComparer.Ordinal);
        foreach (var pair in albumSongSets)
        {
            var ids = pair.Value.ToArray();
            Array.Sort(ids, StringComparer.Ordinal);
            albumToSongIds[pair.Key] = ids;
        }

        return new ArtworkCatalogIndex(revision, songToAlbumId, albumById, albumToSongIds);
    }

    private void EnsureArtworkCatalogCacheNonBlocking()
    {
        int probeGen = Volatile.Read(ref localEmbeddedProbeGeneration);
        long indexRevision = artworkCatalogIndex?.Revision ?? -1;
        bool structuralChange = cachedSummaryResolutionGeneration != artworkResolutionGeneration
            || cachedSummaryCatalogRevision != indexRevision;
        if (structuralChange || (!overviewScrolling && cachedSummaryProbeGeneration != probeGen))
        {
            albumSharedSummaryCache.Clear();
            cachedSummaryResolutionGeneration = artworkResolutionGeneration;
            cachedSummaryProbeGeneration = probeGen;
            cachedSummaryCatalogRevision = indexRevision;
        }

        if (!overviewScrolling && (artworkCatalogIndex is null || artworkCatalogIndex.Revision != viewModel.IndexRevision))
            RequestArtworkCatalogCacheRefresh();
    }

    private AlbumArtworkCandidate BuildAlbumArtworkCandidate(LibrarySongItem song)
    {
        string? localAudioPath = GetFirstLocalAudioPath(song);
        return new AlbumArtworkCandidate(song.Song.Id, song.ArtworkIdentity, localAudioPath is not null)
        {
            CoverUrl = song.CoverUrl,
            HasConfirmedEmbeddedCover = TryGetKnownLocalEmbeddedState(localAudioPath),
            LocalAudioPath = localAudioPath ?? ""
        };
    }

    private static string? GetFirstLocalAudioPath(LibrarySongItem song)
    {
        if (!song.IsAvailable) return null;
        var sources = song.Song.Sources;
        for (int i = 0; i < sources.Count; i++)
        {
            string path = sources[i];
            if (!IsVideoFile(path)) return path;
        }
        return null;
    }

    private static bool TryParseAllowedCoverUri(string? raw, out Uri? url)
    {
        if (!string.IsNullOrWhiteSpace(raw) && Uri.TryCreate(raw, UriKind.Absolute, out url) && ArtworkDiskCache.IsAllowed(url))
            return true;
        url = null;
        return false;
    }

    private AlbumSharedSummary? GetOrBuildAlbumSharedSummary(ArtworkCatalogIndex index, string albumId)
    {
        if (albumSharedSummaryCache.TryGetValue(albumId, out var cached))
            return cached;
        if (!index.AlbumById.TryGetValue(albumId, out var album))
            return null;

        TryParseAllowedCoverUri(album.CoverUrl, out var albumUrl);
        string? firstUrlSongId = null, secondUrlSongId = null;
        Uri? firstUrl = null, secondUrl = null;
        AlbumArtworkCandidate? firstConfirmed = null, secondConfirmed = null;
        AlbumArtworkCandidate? firstUnconfirmed = null, secondUnconfirmed = null;

        if (index.AlbumToSongIds.TryGetValue(albumId, out var siblingIds))
        {
            // siblingIds is pre-sorted by SongId (Ordinal), matching AlbumArtwork.ResolveForSong deterministic order.
            for (int i = 0; i < siblingIds.Length; i++)
            {
                if (viewModel.FindSong(siblingIds[i]) is not { } sibling) continue;
                if (firstUrl is null || secondUrl is null)
                {
                    if (TryParseAllowedCoverUri(sibling.CoverUrl, out var sibUri))
                    {
                        if (firstUrl is null) { firstUrlSongId = sibling.Song.Id; firstUrl = sibUri; }
                        else if (secondUrl is null) { secondUrlSongId = sibling.Song.Id; secondUrl = sibUri; }
                    }
                }
                if (firstConfirmed is null || secondConfirmed is null || firstUnconfirmed is null || secondUnconfirmed is null)
                {
                    string? audioPath = GetFirstLocalAudioPath(sibling);
                    if (audioPath is not null)
                    {
                        bool? embeddedState = TryGetKnownLocalEmbeddedState(audioPath);
                        if (embeddedState == true && (firstConfirmed is null || secondConfirmed is null))
                        {
                            var cand = new AlbumArtworkCandidate(sibling.Song.Id, sibling.ArtworkIdentity, true)
                            {
                                CoverUrl = sibling.CoverUrl,
                                HasConfirmedEmbeddedCover = true,
                                LocalAudioPath = audioPath
                            };
                            if (firstConfirmed is null) firstConfirmed = cand;
                            else secondConfirmed = cand;
                        }
                        else if (embeddedState is null && (firstUnconfirmed is null || secondUnconfirmed is null))
                        {
                            var cand = new AlbumArtworkCandidate(sibling.Song.Id, sibling.ArtworkIdentity, true)
                            {
                                CoverUrl = sibling.CoverUrl,
                                HasConfirmedEmbeddedCover = null,
                                LocalAudioPath = audioPath
                            };
                            if (firstUnconfirmed is null) firstUnconfirmed = cand;
                            else secondUnconfirmed = cand;
                        }
                    }
                }
                if (secondUrl is not null && secondConfirmed is not null && secondUnconfirmed is not null)
                    break;
            }
        }

        var summary = new AlbumSharedSummary(
            albumId, albumUrl,
            firstUrlSongId, firstUrl, secondUrlSongId, secondUrl,
            firstConfirmed, secondConfirmed,
            firstUnconfirmed, secondUnconfirmed);
        albumSharedSummaryCache[albumId] = summary;
        return summary;
    }

    private AlbumArtworkSource? ResolveSongArtworkSource(LibrarySongItem song)
    {
        EnsureArtworkCatalogCacheNonBlocking();
        string? ownLocalPath = GetFirstLocalAudioPath(song);
        bool? ownEmbedded = TryGetKnownLocalEmbeddedState(ownLocalPath);
        bool selfConfirmedLocal = ownLocalPath is not null && ownEmbedded == true;
        bool selfUnconfirmedLocal = ownLocalPath is not null && ownEmbedded is null;
        bool hasSelfUrl = TryParseAllowedCoverUri(song.CoverUrl, out var selfUrl);

        string albumId = "";
        AlbumSharedSummary? summary = null;
        if (artworkCatalogIndex is { } index && index.SongToAlbumId.TryGetValue(song.Song.Id, out string? foundAlbumId))
        {
            albumId = foundAlbumId;
            summary = GetOrBuildAlbumSharedSummary(index, foundAlbumId);
        }

        Uri? albumUrl = summary?.AlbumUrl;
        Uri? siblingUrl = summary is null ? null
            : !string.Equals(summary.FirstUrlSongId, song.Song.Id, StringComparison.Ordinal) ? summary.FirstSiblingUrl
            : summary.SecondSiblingUrl;
        AlbumArtworkCandidate? siblingConfirmed = summary is null ? null
            : summary.FirstConfirmedLocal is { } fc && !string.Equals(fc.SongId, song.Song.Id, StringComparison.Ordinal) ? fc
            : summary.SecondConfirmedLocal;
        AlbumArtworkCandidate? siblingUnconfirmed = summary is null ? null
            : summary.FirstUnconfirmedLocal is { } fu && !string.Equals(fu.SongId, song.Song.Id, StringComparison.Ordinal) ? fu
            : summary.SecondUnconfirmedLocal;

        static AlbumArtworkSource SongLocal(LibrarySongItem s, string path, string aId) =>
            new("song\nlocal\n" + s.Song.Id + "\n" + s.ArtworkIdentity, SongId: s.Song.Id, LocalIdentity: s.ArtworkIdentity)
            { AlbumId = aId, LocalAudioPath = path, IsSharedFromAlbum = false };

        static AlbumArtworkSource SongRemote(Uri u, string aId) =>
            new("song\nurl\n" + u.AbsoluteUri, CoverUrl: u.AbsoluteUri)
            { AlbumId = aId, IsSharedFromAlbum = false };

        static AlbumArtworkSource AlbumLocal(AlbumArtworkCandidate c, string aId) =>
            new(aId + "\nlocal\n" + c.SongId + "\n" + c.LocalIdentity, SongId: c.SongId, LocalIdentity: c.LocalIdentity)
            { AlbumId = aId, LocalAudioPath = c.LocalAudioPath, IsSharedFromAlbum = true };

        static AlbumArtworkSource AlbumRemote(Uri u, string aId) =>
            new(aId + "\nurl\n" + u.AbsoluteUri, CoverUrl: u.AbsoluteUri)
            { AlbumId = aId, IsSharedFromAlbum = true };

        if (!preferOnlineArtworkOverLocal)
        {
            if (selfConfirmedLocal) return SongLocal(song, ownLocalPath!, albumId);
            if (selfUnconfirmedLocal) return SongLocal(song, ownLocalPath!, albumId);
            if (hasSelfUrl) return SongRemote(selfUrl!, albumId);
            if (siblingConfirmed is not null) return AlbumLocal(siblingConfirmed, albumId);
            if (albumUrl is not null) return AlbumRemote(albumUrl, albumId);
            if (siblingUrl is not null) return AlbumRemote(siblingUrl, albumId);
            if (siblingUnconfirmed is not null) return AlbumLocal(siblingUnconfirmed, albumId);
            return null;
        }

        if (hasSelfUrl) return SongRemote(selfUrl!, albumId);
        if (albumUrl is not null) return AlbumRemote(albumUrl, albumId);
        if (siblingUrl is not null) return AlbumRemote(siblingUrl, albumId);
        if (selfConfirmedLocal || selfUnconfirmedLocal) return SongLocal(song, ownLocalPath!, albumId);
        if (siblingConfirmed is not null) return AlbumLocal(siblingConfirmed, albumId);
        if (siblingUnconfirmed is not null) return AlbumLocal(siblingUnconfirmed, albumId);
        return null;
    }

    private (string[] LocalPaths, Uri? RemoteUri) GetAlbumSharedCoverFallbacks(LibrarySongItem song)
    {
        EnsureArtworkCatalogCacheNonBlocking();
        if (artworkCatalogIndex is not { } index || !index.SongToAlbumId.TryGetValue(song.Song.Id, out string? albumId))
            return ([], null);

        var localPaths = new List<string>(4);
        Uri? remoteUri = null;
        if (index.AlbumById.TryGetValue(albumId, out var album) && TryParseAllowedCoverUri(album.CoverUrl, out var albumUri))
            remoteUri = albumUri;

        if (index.AlbumToSongIds.TryGetValue(albumId, out var siblingIds))
        {
            for (int i = 0; i < siblingIds.Length && (localPaths.Count < 4 || remoteUri is null); i++)
            {
                string siblingId = siblingIds[i];
                if (siblingId == song.Song.Id || viewModel.FindSong(siblingId) is not { } sibling) continue;
                if (remoteUri is null && TryParseAllowedCoverUri(sibling.CoverUrl, out var sibUri))
                    remoteUri = sibUri;
                if (localPaths.Count < 4 && GetFirstLocalAudioPath(sibling) is { } audioPath
                    && TryGetKnownLocalEmbeddedState(audioPath) != false)
                {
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
        EnsureArtworkCatalogCacheNonBlocking();
        string? albumId = null;
        var affectedIds = new HashSet<string>(StringComparer.Ordinal) { songId };
        if (artworkCatalogIndex is { } index
            && index.SongToAlbumId.TryGetValue(songId, out albumId))
        {
            albumSharedSummaryCache.Remove(albumId);
            if (index.AlbumToSongIds.TryGetValue(albumId, out var siblingIds))
            {
                for (int i = 0; i < siblingIds.Length; i++)
                    affectedIds.Add(siblingIds[i]);
            }
        }

        bool needSweep = false;
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in artworkRows)
        {
            if (!pair.Key.IsLoaded) continue;
            var rowSong = pair.Value.Song;
            if (!affectedIds.Contains(rowSong.Song.Id)) continue;
            if (TryGetNormalizedThumbnailKey(rowSong, out string k, out _, out string? localPath))
            {
                bool blockedByMissing = listCoverRetries.TryGetValue(k, out var retry)
                    && retry.RetryAt > now
                    && retry.DeterministicMissing
                    && !HasKnownDiskThumbnailKey(k)
                    && !(localPath is not null && TryGetKnownLocalEmbeddedState(localPath) == true);
                if (blockedByMissing) continue;
                listCoverRetries.Remove(k);
                if (rowSong.ListCover is null && !TryAssignCachedThumbnailByKey(rowSong, k))
                    needSweep = true;
            }
        }

        foreach (string id in affectedIds)
        {
            if (viewModel.FindSong(id) is { } song && IsSongInActiveQueue(song))
            {
                if (TryGetNormalizedThumbnailKey(song, out string k, out _, out _))
                    listCoverRetries.Remove(k);
                LoadQueueRowThumbnail(song);
            }
        }

        if (needSweep)
            ScheduleViewportArtworkSweep();

        if (albumId is not null)
        {
            if (albumArtworkEntries.TryGetValue(albumId, out var albumEntry))
                albumEntry.RetryAt = default;
            RequestEntityRefresh();
        }
    }

    private void QueueVisibleArtworkForAlbum(string albumId)
    {
        if (closed || string.IsNullOrWhiteSpace(albumId)) return;
        EnsureArtworkCatalogCacheNonBlocking();
        albumSharedSummaryCache.Remove(albumId);
        if (artworkCatalogIndex is not { } index
            || !index.AlbumToSongIds.TryGetValue(albumId, out var songIds)
            || songIds.Length == 0)
            return;

        var idSet = new HashSet<string>(songIds, StringComparer.Ordinal);
        bool needSweep = false;
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in artworkRows)
        {
            if (!pair.Key.IsLoaded || !idSet.Contains(pair.Value.Song.Song.Id)) continue;
            var rowSong = pair.Value.Song;
            if (rowSong.ListCover is not null) continue;
            if (TryGetNormalizedThumbnailKey(rowSong, out string k, out _, out string? localPath))
            {
                bool blockedByMissing = listCoverRetries.TryGetValue(k, out var retry)
                    && retry.RetryAt > now
                    && retry.DeterministicMissing
                    && !HasKnownDiskThumbnailKey(k)
                    && !(localPath is not null && TryGetKnownLocalEmbeddedState(localPath) == true);
                if (blockedByMissing) continue;
                listCoverRetries.Remove(k);
                if (!TryAssignCachedThumbnailByKey(rowSong, k) && !listCoverLoads.ContainsKey(k))
                    needSweep = true;
            }
        }
        foreach (string id in idSet)
        {
            if (viewModel.FindSong(id) is { } song && song.ListCover is null && IsSongInActiveQueue(song))
                LoadQueueRowThumbnail(song);
        }
        if (needSweep)
            ScheduleViewportArtworkSweep();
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
        return TryAssignCachedThumbnailByKey(song, key);
    }

    private bool TryAssignCachedThumbnailByKey(LibrarySongItem song, string key)
    {
        if (closed || key.Length == 0) return false;
        if (!sharedThumbnailMap.TryGetValue(key, out var node)) return false;
        sharedThumbnailLru.Remove(node);
        sharedThumbnailLru.AddLast(node);
        node.Value.Holders.Add(song);
        if (thumbnailSwatchCache.TryGetValue(key, out uint cachedSwatch))
            RecordSongCoverSwatch(song, cachedSwatch);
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
        TouchCachedThumbnailByKey(song, key);
    }

    private void TouchCachedThumbnailByKey(LibrarySongItem song, string key)
    {
        if (closed || song.Thumbnail is null || key.Length == 0) return;
        if (sharedThumbnailMap.TryGetValue(key, out var node))
        {
            sharedThumbnailLru.Remove(node);
            sharedThumbnailLru.AddLast(node);
            node.Value.Holders.Add(song);
        }
    }

    private Task LoadListCoverAsync(LibrarySongItem song, bool allowOffscreenPrefetch = false, bool allowQueue = false, CancellationToken token = default)
    {
        if (closed) return Task.CompletedTask;
        if (!allowOffscreenPrefetch && !allowQueue && !IsSongInActiveWindow(song)) return Task.CompletedTask;
        if (song.ListCover is not null) return Task.CompletedTask;
        if (!TryGetNormalizedThumbnailKey(song, out string sourceKey, out Uri? remoteUri, out string? localAudioPath))
            return Task.CompletedTask;
        if (TryAssignCachedThumbnailByKey(song, sourceKey)) return Task.CompletedTask;
        return LoadListCoverResolvedAsync(song, sourceKey, remoteUri, localAudioPath, allowOffscreenPrefetch, allowQueue, token);
    }

    private Task LoadListCoverResolvedAsync(
        LibrarySongItem song,
        string sourceKey,
        Uri? remoteUri,
        string? localAudioPath,
        bool allowOffscreenPrefetch,
        bool allowQueue,
        CancellationToken token = default,
        bool allowSiblingFallback = true)
    {
        if (closed || song.ListCover is not null || sourceKey.Length == 0) return Task.CompletedTask;
        if (TryAssignCachedThumbnailByKey(song, sourceKey)) return Task.CompletedTask;

        if (listCoverRetries.TryGetValue(sourceKey, out var retry))
        {
            if (retry.RetryAt > DateTimeOffset.UtcNow)
            {
                if (!HasKnownDiskThumbnailKey(sourceKey))
                    return Task.CompletedTask;
                listCoverRetries.Remove(sourceKey);
            }
            else if (!retry.DeterministicMissing)
            {
                listCoverRetries.Remove(sourceKey);
            }
        }

        string identity = song.ArtworkIdentity;
        if (listCoverLoads.TryGetValue(sourceKey, out var pending) && !pending.IsDecodeCanceled)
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

        // If a near-complete detached remote hydration for this exact key is already writing to disk,
        // wait briefly via next sweep instead of spawning duplicate concurrent downloads.
        if (detachedHydrations.ContainsKey(sourceKey))
            return Task.CompletedTask;

        var op = new ListCoverOperation(sourceKey);
        op.Targets[song] = new(song, identity, allowOffscreenPrefetch, allowQueue);
        listCoverLoads[sourceKey] = op;
        op.Work = ReadListCoverOperationAsync(op, remoteUri, localAudioPath, allowSiblingFallback);
        _ = ForgetListCoverLoadAsync(sourceKey, op);
        return token.CanBeCanceled ? op.Work.WaitAsync(token) : op.Work;
    }

    private async Task ForgetListCoverLoadAsync(string sourceKey, ListCoverOperation op)
    {
        try { await op.Work.ConfigureAwait(false); }
        catch (Exception) { }
        finally
        {
            detachedHydrations.TryRemove(sourceKey, out _);
            op.MarkWorkCompletedAndDispose();
            if (!op.RemovedFromMap)
            {
                if (DispatcherQueue.HasThreadAccess)
                {
                    if (listCoverLoads.GetValueOrDefault(sourceKey) == op)
                        listCoverLoads.Remove(sourceKey);
                    op.RemovedFromMap = true;
                }
                else
                {
                    DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                    {
                        if (listCoverLoads.GetValueOrDefault(sourceKey) == op)
                            listCoverLoads.Remove(sourceKey);
                        op.RemovedFromMap = true;
                    });
                }
            }
        }
    }

    private async Task<ListCoverHydrationResult> HydrateListCoverBytesOffUiAsync(
        ListCoverOperation op,
        Uri? remoteUri,
        string? localAudioPath,
        CancellationToken decodeToken,
        CancellationToken hydrationToken)
    {
        if (remoteUri is not null)
        {
            string thumbPath = artworkCache.GetThumbnailCachePath(remoteUri);
            string rawPath = artworkCache.GetCachePath(remoteUri);
            string? existingRaw = null;
            bool enteredLocal = false;
            try
            {
                await listCoverHydrationSlots.WaitAsync(hydrationToken).ConfigureAwait(false);
                enteredLocal = true;
                if (ArtworkDiskCache.IsCachedPath(thumbPath))
                {
                    MarkKnownDiskThumbnail(op.SourceKey);
                    if (decodeToken.IsCancellationRequested) return new(null);
                    return new(await File.ReadAllBytesAsync(thumbPath, decodeToken).ConfigureAwait(false));
                }

                existingRaw = ArtworkDiskCache.IsCachedPath(rawPath) ? rawPath : null;
                if (existingRaw is null && remoteUri.AbsoluteUri.EndsWith("/front-500", StringComparison.Ordinal))
                {
                    string largePath = artworkCache.GetCachePath(new Uri(remoteUri.AbsoluteUri[..^3] + "1200"));
                    if (ArtworkDiskCache.IsCachedPath(largePath)) existingRaw = largePath;
                }
                if (existingRaw is not null)
                {
                    await EnsureDiskThumbnailFromFileAsync(existingRaw, thumbPath, hydrationToken).ConfigureAwait(false);
                    if (ArtworkDiskCache.IsCachedPath(thumbPath))
                    {
                        MarkKnownDiskThumbnail(op.SourceKey);
                        if (decodeToken.IsCancellationRequested) return new(null);
                        return new(await File.ReadAllBytesAsync(thumbPath, decodeToken).ConfigureAwait(false));
                    }
                    if (ArtworkDiskCache.IsCachedPath(rawPath))
                    {
                        MarkKnownDiskThumbnail(op.SourceKey);
                        if (decodeToken.IsCancellationRequested) return new(null);
                        return new(await File.ReadAllBytesAsync(rawPath, decodeToken).ConfigureAwait(false));
                    }
                    return new(null, TransientFailure: true);
                }
            }
            finally { if (enteredLocal) listCoverHydrationSlots.Release(); }

            if (IsOfflineMode)
                return new(null, OfflineBlocked: true);
            if (artworkCache.IsKnownMissing(remoteUri))
                return new(null, DeterministicMissing: true);

            op.IsRemoteNetworkFetch = true;
            using var onlineLink = CreateOnlineLinkedCancellation(hydrationToken);
            using var fg = foregroundPriorityGate.EnterForeground();
            op.DiskHydrationStarted = true;
            string downloadedPath = await artworkCache.GetAsync(remoteUri, ArtworkDownloadPriority.Foreground, onlineLink.Token).ConfigureAwait(false);
            await EnsureDiskThumbnailFromFileAsync(downloadedPath, thumbPath, onlineLink.Token).ConfigureAwait(false);

            if (ArtworkDiskCache.IsCachedPath(thumbPath))
            {
                MarkKnownDiskThumbnail(op.SourceKey);
                if (decodeToken.IsCancellationRequested) return new(null);
                return new(await File.ReadAllBytesAsync(thumbPath, decodeToken).ConfigureAwait(false));
            }
            if (ArtworkDiskCache.IsCachedPath(rawPath))
            {
                MarkKnownDiskThumbnail(op.SourceKey);
                if (decodeToken.IsCancellationRequested) return new(null);
                return new(await File.ReadAllBytesAsync(rawPath, decodeToken).ConfigureAwait(false));
            }
            return new(null, TransientFailure: true);
        }

        if (localAudioPath is not null)
        {
            bool enteredLocal = false;
            try
            {
                await listCoverHydrationSlots.WaitAsync(hydrationToken).ConfigureAwait(false);
                enteredLocal = true;
                string? thumbPath = await EnsureLocalEmbeddedThumbnailAsync(
                    localAudioPath,
                    hydrationToken).ConfigureAwait(false);
                if (thumbPath is null)
                    return new(null, LocalMissing: true);

                MarkKnownDiskThumbnail(op.SourceKey);
                if (decodeToken.IsCancellationRequested) return new(null);
                return new(await File.ReadAllBytesAsync(thumbPath, decodeToken).ConfigureAwait(false));
            }
            finally { if (enteredLocal) listCoverHydrationSlots.Release(); }
        }

        return new(null);
    }

    private Task RunOnUiForListCoverAsync(Func<Task> action)
    {
        if (closed) return Task.CompletedTask;
        if (DispatcherQueue.HasThreadAccess) return action();
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, async () =>
        {
            try
            {
                if (!closed) await action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }))
        {
            tcs.TrySetResult();
        }
        return tcs.Task;
    }

    private async Task ReadListCoverOperationAsync(ListCoverOperation op, Uri? remoteUri, string? localAudioPath, bool allowSiblingFallback)
    {
        if (closed || !op.TryCreateLinkedTokens(metadataCancellation.Token, out var decodeLinked, out var hydrationLinked)
            || decodeLinked is null || hydrationLinked is null)
        {
            if (DispatcherQueue.HasThreadAccess && listCoverLoads.GetValueOrDefault(op.SourceKey) == op)
            {
                listCoverLoads.Remove(op.SourceKey);
                op.RemovedFromMap = true;
            }
            return;
        }
        using var decodeScope = decodeLinked;
        using var hydrationScope = hydrationLinked;
        var decodeToken = decodeScope.Token;
        var hydrationToken = hydrationScope.Token;

        bool HasValidTargetOnUi() => !closed && !decodeToken.IsCancellationRequested
            && op.Targets.Values.Any(target => target.Song.ArtworkIdentity == target.Identity && IsTargetRelevant(target));

        try
        {
            if (!HasValidTargetOnUi())
            {
                if (listCoverLoads.GetValueOrDefault(op.SourceKey) == op)
                {
                    listCoverLoads.Remove(op.SourceKey);
                    op.RemovedFromMap = true;
                }
                return;
            }

            var hydration = await Task.Run(
                () => HydrateListCoverBytesOffUiAsync(op, remoteUri, localAudioPath, decodeToken, hydrationToken),
                hydrationToken).ConfigureAwait(false);

            if (closed) return;

            // Offscreen-canceled loads exit strictly on the worker thread without posting to the UI queue.
            if (decodeToken.IsCancellationRequested)
            {
                if (detachedHydrations.TryRemove(op.SourceKey, out _) && HasKnownDiskThumbnailKey(op.SourceKey))
                {
                    DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                    {
                        if (!closed && !overviewScrolling) ScheduleViewportArtworkSweep();
                    });
                }
                return;
            }

            await RunOnUiForListCoverAsync(() => ApplyListCoverHydrationOnUiAsync(op, hydration, allowSiblingFallback, decodeToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
        {
            if (!closed)
            {
                await RunOnUiForListCoverAsync(() =>
                {
                    RecordCoverDeterministicMissing(op.SourceKey);
                    if (!decodeToken.IsCancellationRequested) TryFallbackTargetsToLocalEmbedded(op.Targets.Values);
                    if (listCoverLoads.GetValueOrDefault(op.SourceKey) == op)
                    {
                        listCoverLoads.Remove(op.SourceKey);
                        op.RemovedFromMap = true;
                    }
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            if (!closed && !decodeToken.IsCancellationRequested && !IsOfflineMode)
            {
                await RunOnUiForListCoverAsync(() =>
                {
                    if (!decodeToken.IsCancellationRequested && !IsOfflineMode)
                        RecordCoverTransientFailure(op.SourceKey);
                    if (listCoverLoads.GetValueOrDefault(op.SourceKey) == op)
                    {
                        listCoverLoads.Remove(op.SourceKey);
                        op.RemovedFromMap = true;
                    }
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
            }
        }
    }

    private async Task ApplyListCoverHydrationOnUiAsync(
        ListCoverOperation op,
        ListCoverHydrationResult hydration,
        bool allowSiblingFallback,
        CancellationToken decodeToken)
    {
        bool HasValidTarget() => !closed && !decodeToken.IsCancellationRequested
            && op.Targets.Values.Any(target => target.Song.ArtworkIdentity == target.Identity && IsTargetRelevant(target));
        bool enteredDecode = false;
        try
        {
            if (closed) return;

            if (detachedHydrations.TryRemove(op.SourceKey, out _) && HasKnownDiskThumbnailKey(op.SourceKey) && !overviewScrolling)
                ScheduleViewportArtworkSweep();

            if (hydration.OfflineBlocked)
            {
                if (!decodeToken.IsCancellationRequested)
                    TryFallbackTargetsToLocalEmbedded(op.Targets.Values);
                return;
            }
            if (hydration.DeterministicMissing)
            {
                RecordCoverDeterministicMissing(op.SourceKey);
                if (!decodeToken.IsCancellationRequested)
                    TryFallbackTargetsToLocalEmbedded(op.Targets.Values);
                return;
            }
            if (hydration.TransientFailure)
            {
                RecordCoverTransientFailure(op.SourceKey);
                return;
            }
            if (hydration.LocalMissing)
            {
                // Local embedded cover absent/unreadable: prevent repeated re-probing of the same sourceKey.
                RecordCoverDeterministicMissing(op.SourceKey);
                if (decodeToken.IsCancellationRequested) return;
                EnsureArtworkCatalogCacheNonBlocking();
                foreach (var target in op.Targets.Values.ToArray())
                {
                    if (target.Song.ListCover is not null || !IsTargetRelevant(target)) continue;
                    if (TryGetNormalizedThumbnailKey(target.Song, out string fallbackKey, out Uri? fbRemote, out string? fbLocal)
                        && !string.Equals(fallbackKey, op.SourceKey, StringComparison.Ordinal))
                    {
                        if (!TryAssignCachedThumbnailByKey(target.Song, fallbackKey) && (fbRemote is not null || allowSiblingFallback))
                            _ = LoadListCoverResolvedAsync(target.Song, fallbackKey, fbRemote, fbLocal, target.AllowOffscreenPrefetch, target.AllowQueue, allowSiblingFallback: false);
                    }
                    else if (!overviewScrolling && target.Song.MetadataLoaded && IsSongVisible(target.Song))
                    {
                        QueueViewportForegroundLookup(target.Song);
                    }
                }
                return;
            }

            byte[]? bytes = hydration.Bytes;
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
            if (thumbnailSwatchCache.TryGetValue(op.SourceKey, out uint existingSwatch))
            {
                foreach (var target in validTargets) RecordSongCoverSwatch(target.Song, existingSwatch);
            }
            else if (!overviewFastScrolling)
            {
                _ = SampleAndRecordThumbnailSwatchAsync(op.SourceKey, bytes, validTargets.Select(target => target.Song).ToArray(), metadataCancellation.Token);
            }

            HashSet<string>? wokenAlbums = null;
            foreach (var target in validTargets)
            {
                if (target.Song.ListCover is not null) continue;
                bool visibleRow = IsSongVisible(target.Song);
                target.Song.Thumbnail = image;
                if (visibleRow && !overviewFastScrolling) AnimateAsyncCoverArrival(target.Song);
                if (!overviewScrolling && artworkCatalogIndex is { } index
                    && index.SongToAlbumId.TryGetValue(target.Song.Song.Id, out string? albumId))
                {
                    (wokenAlbums ??= new HashSet<string>(StringComparer.Ordinal)).Add(albumId);
                }
            }
            if (wokenAlbums is not null)
            {
                foreach (string albumId in wokenAlbums)
                    QueueVisibleArtworkForAlbum(albumId);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!decodeToken.IsCancellationRequested && !closed && !IsOfflineMode)
                RecordCoverTransientFailure(op.SourceKey);
        }
        finally
        {
            if (enteredDecode) localThumbDecodeSlots.Release();
            if (listCoverLoads.GetValueOrDefault(op.SourceKey) == op)
            {
                listCoverLoads.Remove(op.SourceKey);
                op.RemovedFromMap = true;
            }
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
                if (thumbnailSwatchCache.TryGetValue(localKey, out uint existingLocalSwatch))
                    RecordSongCoverSwatch(song, existingLocalSwatch);
                else if (!overviewFastScrolling)
                    _ = SampleAndRecordThumbnailSwatchAsync(localKey, bytes, [song], metadataCancellation.Token);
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
        if (listCoverRetries.Count >= ListCoverRetryCapacity && !listCoverRetries.ContainsKey(sourceKey))
            listCoverRetries.Remove(listCoverRetries.Keys.First());
        listCoverRetries[sourceKey] = new(DateTimeOffset.UtcNow + EnrichmentRetryPolicy.DeterministicMissingCooldown, 0, DeterministicMissing: true);
    }

    private void RecordCoverTransientFailure(string sourceKey)
    {
        if (listCoverRetries.Count >= ListCoverRetryCapacity && !listCoverRetries.ContainsKey(sourceKey))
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
        if (listCoverLoads.Count == 0) return;
        foreach (var pair in listCoverLoads.ToArray())
        {
            var op = pair.Value;
            if (graceWindowKeys.Contains(pair.Key)) continue;
            if (op.Targets.Values.Any(target => target.AllowQueue && IsSongInActiveQueue(target.Song))) continue;
            // Remove from active map BEFORE canceling so any synchronous completion never races.
            if (listCoverLoads.GetValueOrDefault(pair.Key) == op)
            {
                listCoverLoads.Remove(pair.Key);
                op.RemovedFromMap = true;
            }
            // Only keep up to a small bounded number of in-flight remote network downloads finishing to disk.
            // Local file reads/encodes and queued work cancel immediately so fast scrolling never piles up.
            bool detachRemote = op.IsRemoteNetworkFetch
                && op.DiskHydrationStarted
                && detachedHydrations.Count < MaxDetachedRemoteHydrations;
            if (detachRemote)
            {
                op.WasDetached = true;
                detachedHydrations[pair.Key] = 0;
            }
            op.Cancel(cancelHydration: !detachRemote);
        }
    }

    private void CancelOnlineListCoverLoads()
    {
        listCoverRetryTimer.Stop();
        if (listCoverLoads.Count == 0) return;
        foreach (var pair in listCoverLoads.ToArray())
        {
            var op = pair.Value;
            if (!op.IsRemoteNetworkFetch) continue;
            if (listCoverLoads.GetValueOrDefault(pair.Key) == op)
            {
                listCoverLoads.Remove(pair.Key);
                op.RemovedFromMap = true;
            }
            op.Cancel(cancelHydration: true);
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
        var activeOps = listCoverLoads.Values.ToArray();
        listCoverLoads.Clear();
        foreach (var op in activeOps)
        {
            op.RemovedFromMap = true;
            op.Cancel(cancelHydration: true);
        }
        detachedHydrations.Clear();
        albumSharedSummaryCache.Clear();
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
        knownDiskThumbCache.Clear();
        albumSharedSummaryCache.Clear();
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

    private void TrimListCoverCache(HashSet<LibrarySongItem>? activeWindowSongs = null)
    {
        if (sharedThumbnailLru.Count <= ListCoverCacheCapacity) return;

        HashSet<LibrarySongItem>? protectedSongs = null;
        if (activeWindowSongs is not null)
        {
            protectedSongs = activeWindowSongs;
        }
        else if (ActiveOverviewSongList() is { } list && TryGetViewportBounds(list, out _, out _, out int windowStart, out int windowEnd))
        {
            protectedSongs = new HashSet<LibrarySongItem>();
            for (int i = windowStart; i <= windowEnd; i++)
            {
                var item = list.Items[i] switch
                {
                    LibrarySongItem s => s,
                    EntitySongRow row => row.Song,
                    SearchResultRow searchRow => searchRow.Song,
                    _ => null
                };
                if (item is not null) protectedSongs.Add(item);
            }
        }

        if (queuePanelOpen || (ContentFrame.Content as ShellPage)?.PageKey == "首页")
        {
            protectedSongs ??= new HashSet<LibrarySongItem>();
            if (currentQueueRow?.Song is { } cur) protectedSongs.Add(cur);
            foreach (var row in queueRows)
                if (row.Song is { } qSong) protectedSongs.Add(qSong);
        }

        var node = sharedThumbnailLru.First;
        while (sharedThumbnailLru.Count > ListCoverCacheCapacity && node is not null)
        {
            var next = node.Next;
            bool inUse = protectedSongs is not null && node.Value.Holders.Any(protectedSongs.Contains);
            if (!inUse)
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
        RequestArtworkCatalogCacheRefresh();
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
                byte[]? bytes = await ReadStartupWarmupCoverBytesOffUiAsync(sourceKey, remoteUri, localAudioPath, token);
                if (bytes is null && !closed && !token.IsCancellationRequested && localAudioPath is not null
                    && TryGetKnownLocalEmbeddedState(localAudioPath) == false
                    && TryGetNormalizedThumbnailKey(song, out string fallbackKey, out Uri? fallbackRemote, out _)
                    && fallbackRemote is not null && !sharedThumbnailMap.ContainsKey(fallbackKey))
                {
                    sourceKey = fallbackKey;
                    bytes = await ReadStartupWarmupCoverBytesOffUiAsync(sourceKey, fallbackRemote, null, token);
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
                    if (thumbnailSwatchCache.TryGetValue(sourceKey, out uint existingWarmSwatch))
                        RecordSongCoverSwatch(song, existingWarmSwatch);
                    else
                        _ = SampleAndRecordThumbnailSwatchAsync(sourceKey, bytes, [song], token);
                    if (song.ListCover is null) song.Thumbnail = image;
                }
                finally { if (entered) localThumbDecodeSlots.Release(); }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception) { }
        }
        _ = StartCatalogSwatchDiskWarmupAsync();
    }

    private Task<byte[]?> ReadStartupWarmupCoverBytesOffUiAsync(
        string sourceKey,
        Uri? remoteUri,
        string? localAudioPath,
        CancellationToken token) => Task.Run(async () =>
    {
        if (remoteUri is not null)
        {
            string thumbPath = artworkCache.GetThumbnailCachePath(remoteUri);
            if (ArtworkDiskCache.IsCachedPath(thumbPath))
            {
                MarkKnownDiskThumbnail(sourceKey);
                return await File.ReadAllBytesAsync(thumbPath, token).ConfigureAwait(false);
            }
            string rawPath = artworkCache.GetCachePath(remoteUri);
            if (ArtworkDiskCache.IsCachedPath(rawPath))
            {
                await EnsureDiskThumbnailFromFileAsync(rawPath, thumbPath, token).ConfigureAwait(false);
                if (ArtworkDiskCache.IsCachedPath(thumbPath))
                {
                    MarkKnownDiskThumbnail(sourceKey);
                    return await File.ReadAllBytesAsync(thumbPath, token).ConfigureAwait(false);
                }
            }
            return (byte[]?)null;
        }
        if (localAudioPath is not null)
        {
            long length = 0, ticks = 0;
            bool exists = false;
            try
            {
                var info = new FileInfo(localAudioPath);
                if (info.Exists) { exists = true; length = info.Length; ticks = info.LastWriteTimeUtc.Ticks; }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            if (!exists) return null;
            if (artworkCache.TryGetCachedLocalThumbnailPath(localAudioPath, length, ticks, out string localThumb))
            {
                RecordLocalEmbeddedProbe(localAudioPath, length, ticks, hasEmbedded: true);
                MarkKnownDiskThumbnail(sourceKey);
                return await File.ReadAllBytesAsync(localThumb, token).ConfigureAwait(false);
            }
            if (artworkCache.HasLocalThumbnailMissingMarker(localAudioPath, length, ticks))
                RecordLocalEmbeddedProbe(localAudioPath, length, ticks, hasEmbedded: false);
        }
        return null;
    }, token);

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
        if (activeCoverFadeIns.Count == 0) return;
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
        if (activeCoverFadeIns.Count == 0) return;
        if (FindRowCoverImage(row) is { } image) StopCoverFadeIn(image);
    }

    private static Image? FindRowCoverImage(FrameworkElement row)
    {
        if (row is SongRowSurface surface)
            return surface.CoverImageCache ??= FindChild<Image>(surface);
        return FindChild<Image>(row);
    }

    private void CloseListArtwork()
    {
        listCoverRetryTimer.Stop();
        var activeOps = listCoverLoads.Values.ToArray();
        listCoverLoads.Clear();
        foreach (var op in activeOps)
        {
            op.RemovedFromMap = true;
            op.Cancel(cancelHydration: true);
        }
        detachedHydrations.Clear();
        albumSharedSummaryCache.Clear();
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
