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
        internal CancellationTokenSource Cts { get; } = new();
        internal Dictionary<LibrarySongItem, ListCoverTarget> Targets { get; } = [];
        internal Task Work { get; set; } = Task.CompletedTask;
    }

    private readonly Dictionary<FrameworkElement, (LibrarySongItem Song, PropertyChangedEventHandler Handler)> artworkRows = [];
    private readonly Dictionary<string, ListCoverOperation> listCoverLoads = [];
    private readonly Dictionary<string, DateTimeOffset> listCoverRetries = [];
    private readonly LinkedList<ThumbnailCacheEntry> sharedThumbnailLru = new();
    private readonly Dictionary<string, LinkedListNode<ThumbnailCacheEntry>> sharedThumbnailMap = [];
    private readonly Dictionary<Image, Storyboard> activeCoverFadeIns = [];
    private bool startupWarmupStarted;
    private const int ListCoverCacheCapacity = 512;
    private const int ListCoverDecodeWidth = 128;

    private void ObserveSongRowArtwork(FrameworkElement row)
    {
        if (!row.IsLoaded) { ForgetSongRowArtwork(row); return; }
        var song = row.DataContext as LibrarySongItem ?? (row.DataContext as SearchResultRow)?.Song;
        if (artworkRows.TryGetValue(row, out var previous) && ReferenceEquals(previous.Song, song)) return;
        ForgetSongRowArtwork(row);
        ResetRowCoverAnimation(row);
        if (song is null) return;
        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (args.PropertyName is nameof(LibrarySongItem.ArtworkIdentity) or nameof(LibrarySongItem.CoverUrl))
            {
                listCoverRetries.Clear();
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
        bool queued = false;
        foreach (var pair in artworkRows)
        {
            if (!pair.Key.IsLoaded || pair.Value.Song.Song.Id != songId) continue;
            if (TryGetNormalizedThumbnailKey(pair.Value.Song, out string key, out _, out _))
                listCoverRetries.Remove(key);
            QueueVisibleRowMetadata(pair.Key);
            queued = true;
        }
        if (!queued && viewModel.FindSong(songId) is { } song && IsSongInActiveQueue(song))
        {
            if (TryGetNormalizedThumbnailKey(song, out string key, out _, out _))
                listCoverRetries.Remove(key);
            LoadQueueRowThumbnail(song);
        }
    }

    private bool TryGetNormalizedThumbnailKey(LibrarySongItem song, out string key, out Uri? remoteUri, out string? localAudioPath)
    {
        if (Uri.TryCreate(song.CoverUrl, UriKind.Absolute, out var url) && ArtworkDiskCache.IsAllowed(url))
        {
            remoteUri = NormalizeThumbnailUri(url);
            localAudioPath = null;
            key = "url\n" + remoteUri.AbsoluteUri;
            return true;
        }
        remoteUri = null;
        if (song.IsAvailable && song.Song.Sources.FirstOrDefault(path => !IsVideoFile(path)) is { } candidatePath)
        {
            localAudioPath = candidatePath;
            key = song.ArtworkIdentity;
            return true;
        }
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
            return artworkCache.TryGetCachedThumbnailPath(remoteUri, out _) || ArtworkDiskCache.IsCachedPath(artworkCache.GetCachePath(remoteUri));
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
        if (listCoverRetries.TryGetValue(sourceKey, out var retryAt) && retryAt > DateTimeOffset.UtcNow)
            return Task.CompletedTask;

        string identity = song.ArtworkIdentity;
        if (listCoverLoads.TryGetValue(sourceKey, out var pending) && !pending.Cts.IsCancellationRequested)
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
            op.Cts.Dispose();
        }
    }

    private async Task ReadListCoverOperationAsync(ListCoverOperation op, Uri? remoteUri, string? localAudioPath)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(metadataCancellation.Token, op.Cts.Token);
        var readToken = linked.Token;
        bool HasValidTarget() => !closed && !readToken.IsCancellationRequested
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
                    bytes = await File.ReadAllBytesAsync(thumbPath, readToken);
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
                        await EnsureDiskThumbnailFromFileAsync(existingRaw, thumbPath, readToken);
                    }
                    else
                    {
                        string downloadedPath = await artworkCache.GetAsync(remoteUri, ArtworkDownloadPriority.Foreground, readToken);
                        await EnsureDiskThumbnailFromFileAsync(downloadedPath, thumbPath, readToken);
                    }
                    if (!HasValidTarget()) return;
                    if (ArtworkDiskCache.IsCachedPath(thumbPath))
                        bytes = await File.ReadAllBytesAsync(thumbPath, readToken);
                    else if (ArtworkDiskCache.IsCachedPath(rawPath))
                        bytes = await File.ReadAllBytesAsync(rawPath, readToken);
                }
            }
            else if (localAudioPath is not null)
            {
                string? resolvedPath = await Task.Run(() => File.Exists(localAudioPath) ? localAudioPath : null, readToken);
                if (resolvedPath is null) return;
                string? thumbPath = await EnsureLocalEmbeddedThumbnailAsync(resolvedPath, readToken);
                if (thumbPath is null || !HasValidTarget()) return;
                bytes = await File.ReadAllBytesAsync(thumbPath, readToken);
            }

            if (bytes is null || bytes.Length == 0 || !HasValidTarget()) return;

            await localThumbDecodeSlots.WaitAsync(readToken);
            enteredDecode = true;
            if (!HasValidTarget()) return;

            using var stream = new MemoryStream(bytes).AsRandomAccessStream();
            var image = new BitmapImage { DecodePixelWidth = ListCoverDecodeWidth, DecodePixelHeight = ListCoverDecodeWidth };
            await image.SetSourceAsync(stream).AsTask(readToken);
            if (!HasValidTarget()) return;

            var validTargets = op.Targets.Values
                .Where(target => target.Song.ArtworkIdentity == target.Identity && IsTargetRelevant(target))
                .ToArray();
            if (validTargets.Length == 0) return;

            RememberSharedThumbnail(op.SourceKey, image, validTargets.Select(target => target.Song));
            listCoverRetries.Remove(op.SourceKey);

            foreach (var target in validTargets)
            {
                if (target.Song.ListCover is not null) continue;
                bool visibleRow = IsSongVisible(target.Song);
                target.Song.Thumbnail = image;
                if (visibleRow) AnimateAsyncCoverArrival(target.Song);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) when (!readToken.IsCancellationRequested)
        {
            if (listCoverRetries.Count >= ListCoverCacheCapacity) listCoverRetries.Remove(listCoverRetries.Keys.First());
            listCoverRetries[op.SourceKey] = DateTimeOffset.UtcNow.AddMinutes(1);
        }
        finally
        {
            if (enteredDecode) localThumbDecodeSlots.Release();
        }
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

    private void CancelOffscreenListCoverLoads(HashSet<string> activeWindowKeys)
    {
        foreach (var pair in listCoverLoads.ToArray())
        {
            var op = pair.Value;
            if (activeWindowKeys.Contains(pair.Key)) continue;
            if (op.Targets.Values.Any(target => target.AllowQueue && IsSongInActiveQueue(target.Song))) continue;
            op.Cts.Cancel();
            if (listCoverLoads.GetValueOrDefault(pair.Key) == op) listCoverLoads.Remove(pair.Key);
        }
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
                        var info = new FileInfo(localAudioPath);
                        return info.Exists ? (true, info.Length, info.LastWriteTimeUtc.Ticks) : (false, 0L, 0L);
                    }, token);
                    if (exists && artworkCache.TryGetCachedLocalThumbnailPath(localAudioPath, length, ticks, out string localThumb))
                        bytes = await File.ReadAllBytesAsync(localThumb, token);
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
        foreach (var op in listCoverLoads.Values.ToArray()) op.Cts.Cancel();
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
