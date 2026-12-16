using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Vesper.Core;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private readonly Dictionary<ListView, EntityDetailsView> entityOverviews = [];
    private readonly Dictionary<EntityDetailsView, (string Id, bool Album)> entityIdentities = [];
    private readonly DispatcherTimer entityRefreshTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private void InitializeEntityDetailsPresentation() => entityRefreshTimer.Tick += (_, _) =>
    {
        string? key = (ContentFrame.Content as ShellPage)?.PageKey;
        if (closed || key is null)
        { entityRefreshTimer.Stop(); return; }
        if (key == "搜索")
        {
            if (overviewScrolling || searchResults?.IsInteracting == true) return;
            entityRefreshTimer.Stop();
            searchResults?.RefreshEntityArtwork();
            return;
        }
        if (pageContent.GetValueOrDefault(key) is not EntityDetailsView view)
        { entityRefreshTimer.Stop(); return; }
        if (overviewScrolling || view.IsInteracting) return;
        entityRefreshTimer.Stop();
        RefreshCurrentEntityDetails();
    };
    private void RequestEntityRefresh(bool artistAssetsChanged = false)
    {
        string? key = (ContentFrame.Content as ShellPage)?.PageKey;
        if (!closed && key is not null
            && (key == "搜索" || pageContent.GetValueOrDefault(key) is EntityDetailsView)
            && !entityRefreshTimer.IsEnabled) entityRefreshTimer.Start();
    }
    internal DataTemplate EntitySongTemplate => (DataTemplate)Root.Resources["SongRowTemplate"];

    internal void OpenArtist(string id) => OpenCatalogEntity(id, false);
    internal void OpenAlbum(string id) => OpenCatalogEntity(id, true);
    private void OpenCatalogEntity(string id, bool isAlbum)
    {
        if (closed) return;
        var catalog = viewModel.GetCatalogSnapshot();
        bool exists = isAlbum ? catalog.Albums.Any(album => album.Id == id) : catalog.Artists.Any(artist => artist.Id == id);
        if (!exists) { viewModel.ReportNotice("资料已更新，请重新搜索。"); return; }
        string key = (isAlbum ? "专辑:" : "艺人:") + id;
        if ((ContentFrame.Content as ShellPage)?.PageKey == key) return;
        NavigateShell(new ShellNavigationRequest(key, this, EntityId: id, IsAlbum: isAlbum));
    }

    internal void OpenEntitySong(string id)
    {
        if (viewModel.FindSong(id) is null) return;
        NavigateShell(new ShellNavigationRequest("歌曲详情:" + id, this, id));
    }

    private EntityDetailsView CreateEntityDetails(string key, string id, bool album)
    {
        var view = new EntityDetailsView(this, album);
        entityIdentities[view] = (id, album);
        entityOverviews[view.SongList] = view;
        return view;
    }

    internal void RegisterEntityOverview(EntityDetailsView view)
    {
        if (!entityOverviews.ContainsKey(view.SongList)) entityOverviews[view.SongList] = view;
        view.SongList.ContainerContentChanging -= OnOverviewContainerChanging;
        view.SongList.ContainerContentChanging += OnOverviewContainerChanging;
        ConfigureOverview(view.SongList, rebind: true);
    }
    internal void ConfigureEntityOverview(EntityDetailsView view) => ConfigureOverview(view.SongList);

    private readonly Dictionary<string, HashSet<string>> excludedArtistPhotos = new(StringComparer.Ordinal);

    internal async Task RefreshArtistPhotoAsync(EntityDetailsView view)
    {
        if (closed || viewModel.ReadOnly || !entityIdentities.TryGetValue(view, out var identity) || identity.Album)
            return;
        if (IsOfflineMode)
        {
            ReportOfflineModeBlocked();
            return;
        }
        var catalog = viewModel.GetCatalogSnapshot();
        var artist = catalog.Artists.FirstOrDefault(value => value.Id == identity.Id);
        if (artist is null)
        {
            viewModel.ReportNotice("未找到该艺人信息，无法刷新头像。");
            return;
        }

        if (!excludedArtistPhotos.TryGetValue(artist.Id, out var excluded))
        {
            excluded = new HashSet<string>(StringComparer.Ordinal);
            excludedArtistPhotos[artist.Id] = excluded;
        }

        foreach (var cached in GetAllCachedArtistProfiles(artist))
        {
            if (cached.Profile?.ImageUrl is { Length: > 0 } currentUrl)
                excluded.Add(currentUrl);
        }

        artistProfileClient ??= new(lookupHttp, SongLookup);
        var updatedProfiles = new List<CachedArtistProfile>();
        var now = DateTimeOffset.UtcNow;
        bool downloadedNew = false;

        viewModel.BeginMetadataRead();
        using var fg = foregroundPriorityGate.EnterForeground();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var onlineLink = CreateOnlineLinkedCancellation(timeout.Token);
        var orderedIds = ArtistProfileClient.OrderIdentitiesFastFirst(artist.ExternalIds).ToArray();

        async Task<bool> TryFetchProfileAsync(MusicExternalId targetId, ArtistProfile? profile)
        {
            if (IsOfflineMode || profile is not { ImageUrl.Length: > 0 }
                || !Uri.TryCreate(profile.ImageUrl, UriKind.Absolute, out var uri)
                || !ArtworkDiskCache.IsAllowed(uri))
                return false;
            artworkCache.ClearMissingMarker(uri);
            await artworkCache.GetAsync(uri, ArtworkDownloadPriority.Foreground, onlineLink.Token);
            string cachePath = artworkCache.GetCachePath(uri);
            RemoveArtistImage(cachePath);
            artistImageRetries.Remove(cachePath);
            updatedProfiles.Add(new(targetId, profile, now)
            {
                ImageLookupVersion = CachedArtistProfile.CurrentImageLookupVersion
            });
            return true;
        }

        async Task<bool> TryPassAsync(IReadOnlyCollection<string>? passExcluded)
        {
            foreach (var id in orderedIds)
            {
                if (closed || IsOfflineMode) return false;
                try
                {
                    var profile = await artistProfileClient.GetAsync(id, passExcluded, onlineLink.Token);
                    if (await TryFetchProfileAsync(id, profile)) return true;
                }
                catch (OperationCanceledException) when (IsOfflineMode || closed) { return false; }
                catch (Exception) when (!closed && !IsOfflineMode) { }
            }
            if (closed || IsOfflineMode) return false;
            try
            {
                var discovered = await artistProfileClient.DiscoverByNameAsync(artist.Name, passExcluded, onlineLink.Token);
                if (discovered is { } found && await TryFetchProfileAsync(DiscoveredArtistKey(artist.Id), found.Profile))
                    return true;
            }
            catch (OperationCanceledException) when (IsOfflineMode || closed) { return false; }
            catch (Exception) when (!closed && !IsOfflineMode) { }
            return false;
        }

        try
        {
            downloadedNew = await TryPassAsync(excluded);
            if (!downloadedNew && !closed && !IsOfflineMode)
            {
                excluded.Clear();
                downloadedNew = await TryPassAsync(null);
            }
        }
        finally
        {
            viewModel.EndMetadataRead();
        }

        if (closed) return;
        if (IsOfflineMode)
        {
            ReportOfflineModeBlocked();
            return;
        }
        if (updatedProfiles.Count > 0)
        {
            await viewModel.SaveArtistProfilesAsync(updatedProfiles);
            RefreshEntityDetails(view, artist.Id, isAlbum: false);
        }
        else if (!downloadedNew)
        {
            viewModel.ReportNotice("暂未找到该艺人的可用照片，请稍后重试。");
        }
    }

    private void RefreshCurrentEntityDetails()
    {
        string? key = (ContentFrame.Content as ShellPage)?.PageKey;
        if (key is null || pageContent.GetValueOrDefault(key) is not EntityDetailsView view
            || !entityIdentities.TryGetValue(view, out var identity)) return;
        RefreshEntityDetails(view, identity.Id, identity.Album);
    }

    private void RefreshEntityDetails(EntityDetailsView view, string id, bool isAlbum)
    {
        var catalog = viewModel.GetCatalogSnapshot();
        bool Visible(LibrarySongItem? song) => song is not null && (!viewModel.HideUnavailable || song.IsAvailable);
        if (isAlbum)
        {
            var album = catalog.Albums.FirstOrDefault(value => value.Id == id);
            if (album is null) { view.Apply("专辑", "", null, [], []); return; }
            var albumTracks = catalog.GetAlbumTracks(id);
            var tracks = albumTracks.Where(track => Visible(viewModel.FindSong(track.SongId)))
                .OrderBy(track => track.DiscNumber is > 0 ? track.DiscNumber.Value : int.MaxValue)
                .ThenBy(track => track.TrackNumber is > 0 ? track.TrackNumber.Value : int.MaxValue)
                .ThenBy(track => viewModel.FindSong(track.SongId)?.Title, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(track => track.Id, StringComparer.Ordinal).ToArray();
            var rows = tracks.Select(track => new EntitySongRow(viewModel.FindSong(track.SongId)!, "",
                discNumber: track.DiscNumber, trackNumber: track.TrackNumber)).ToArray();
            object? cover = GetAlbumImage(album, albumTracks);
            view.Apply(album.Name, string.Join(" · ", new[] { album.Artist, album.Year }.Where(value => value.Length > 0)), cover, rows, []);
        }
        else
        {
            var artist = catalog.Artists.FirstOrDefault(value => value.Id == id);
            var rows = catalog.GetArtistSongIds(id).Select(viewModel.FindSong).Where(Visible).OfType<LibrarySongItem>()
                .OrderBy(song => song.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(song => song.Song.Id, StringComparer.Ordinal)
                .Select(song => new EntitySongRow(song, "")).ToArray();
            var tracksByAlbum = catalog.Tracks.ToLookup(track => track.AlbumId, StringComparer.Ordinal);
            var albums = catalog.GetArtistAlbums(id).Where(album => tracksByAlbum[album.Id].Any(track => Visible(viewModel.FindSong(track.SongId))))
                .OrderBy(album => album.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(album => album.Id, StringComparer.Ordinal)
                .Select(album => new EntityAlbumCard(album.Id, album.Name, album.Artist,
                    GetAlbumImage(album, tracksByAlbum[album.Id].ToArray()))).ToArray();
            object? cover = artist is null ? null : GetArtistImage(artist);
            bool bannerHero = false;
            int pixelWidth = 0, pixelHeight = 0;
            BannerSubject? bannerSubject = null;
            Microsoft.UI.Xaml.Media.ImageSource? bannerAmbient = null;
            Microsoft.UI.Xaml.Media.ImageSource? bannerFeathered = null;
            if (cover is not null)
                TryGetArtworkFraming(cover, out pixelWidth, out pixelHeight, out bannerSubject, out bannerAmbient, out bannerFeathered);
            if (artist is not null)
            {
                var profiles = GetAllCachedArtistProfiles(artist)
                    .Select(cached => cached.Profile)
                    .OfType<ArtistProfile>()
                    .ToArray();
                if (profiles.Any(profile => profile.IsGroupLike)) bannerHero = true;
                else if (profiles.Any(profile => profile.IsSoloLike)) bannerHero = false;
                else if (cover is not null && pixelHeight > 0 && (double)pixelWidth / pixelHeight >= 1.35)
                    bannerHero = true;

                EnsureCurrentArtistProfileRefresh(artist);
            }
            view.Apply(artist?.Name ?? "艺人", "", cover, rows, albums, bannerHero, pixelWidth, pixelHeight,
                bannerSubject, bannerAmbient, bannerFeathered);
        }
        if (view.IsLoaded) ConfigureOverview(view.SongList);
    }

    private readonly HashSet<string> foregroundArtistSyncs = new(StringComparer.Ordinal);

    private void EnsureCurrentArtistProfileRefresh(CatalogArtist artist)
    {
        if (closed || viewModel.ReadOnly || libraryEnrichment is null || IsOfflineMode)
            return;
        var now = DateTimeOffset.UtcNow;
        var staleIds = ArtistProfileClient.OrderIdentitiesFastFirst(
            artist.ExternalIds.Where(id =>
            {
                var saved = viewModel.GetCachedArtistProfile(id);
                return saved is null || saved.ShouldRefresh(now);
            })).ToArray();
        bool hasAnyImage = GetAllCachedArtistProfiles(artist)
            .Any(cached => cached.Profile?.ImageUrl is { Length: > 0 });
        var discoveredKey = DiscoveredArtistKey(artist.Id);
        var discoveredSaved = viewModel.GetCachedArtistProfile(discoveredKey);
        bool needsDiscovery = !hasAnyImage && (discoveredSaved is null || discoveredSaved.ShouldRefresh(now));
        if ((staleIds.Length == 0 && !needsDiscovery) || !foregroundArtistSyncs.Add(artist.Id))
            return;
        _ = SyncArtistProfileOnDemandAsync(artist.Id, artist.Name, staleIds, needsDiscovery);
    }

    private async Task SyncArtistProfileOnDemandAsync(string artistId, string artistName, MusicExternalId[] staleIds, bool needsDiscovery)
    {
        using var fg = foregroundPriorityGate.EnterForeground();
        try
        {
            if (closed || IsOfflineMode) return;
            artistProfileClient ??= new(lookupHttp, SongLookup);
            var updatedProfiles = new List<CachedArtistProfile>();
            var now = DateTimeOffset.UtcNow;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            using var onlineLink = CreateOnlineLinkedCancellation(timeout.Token);
            bool gotImage = false;
            foreach (var id in staleIds)
            {
                if (closed || IsOfflineMode) return;
                var previous = viewModel.GetCachedArtistProfile(id);
                try
                {
                    var profile = await artistProfileClient.GetAsync(id, onlineLink.Token);
                    if (profile is { ImageUrl.Length: > 0 }
                        && Uri.TryCreate(profile.ImageUrl, UriKind.Absolute, out var uri)
                        && ArtworkDiskCache.IsAllowed(uri)
                        && !IsOfflineMode)
                    {
                        try
                        {
                            await artworkCache.GetAsync(uri, ArtworkDownloadPriority.Foreground, onlineLink.Token);
                            string cachePath = artworkCache.GetCachePath(uri);
                            artistImageRetries.Remove(cachePath);
                            gotImage = true;
                        }
                        catch (OperationCanceledException) when (IsOfflineMode || closed) { return; }
                        catch (Exception) when (!closed && !IsOfflineMode) { }
                    }
                    updatedProfiles.Add(new(id, profile, now)
                    {
                        ImageLookupVersion = CachedArtistProfile.CurrentImageLookupVersion
                    });
                    if (gotImage && profile is { ArtistType.Length: > 0 })
                        break;
                }
                catch (OperationCanceledException) when (IsOfflineMode || closed) { return; }
                catch (Exception) when (!closed && !IsOfflineMode)
                {
                    updatedProfiles.Add(previous is not null
                        ? previous.WithNextAttempt(previous.Profile, now, unavailable: true)
                        : new(id, null, now, Unavailable: true) { ImageLookupVersion = CachedArtistProfile.CurrentImageLookupVersion, FailureCount = 1 });
                }
            }
            if (needsDiscovery && !gotImage && !closed && !IsOfflineMode && artistName.Trim().Length > 0)
            {
                var discoveredKey = DiscoveredArtistKey(artistId);
                var previous = viewModel.GetCachedArtistProfile(discoveredKey);
                try
                {
                    var discovered = await artistProfileClient.DiscoverByNameAsync(artistName, null, onlineLink.Token);
                    var profile = discovered?.Profile;
                    if (profile is { ImageUrl.Length: > 0 }
                        && Uri.TryCreate(profile.ImageUrl, UriKind.Absolute, out var uri)
                        && ArtworkDiskCache.IsAllowed(uri)
                        && !IsOfflineMode)
                    {
                        try
                        {
                            await artworkCache.GetAsync(uri, ArtworkDownloadPriority.Foreground, onlineLink.Token);
                            string cachePath = artworkCache.GetCachePath(uri);
                            artistImageRetries.Remove(cachePath);
                        }
                        catch (OperationCanceledException) when (IsOfflineMode || closed) { return; }
                        catch (Exception) when (!closed && !IsOfflineMode) { }
                    }
                    updatedProfiles.Add(new(discoveredKey, profile, now)
                    {
                        ImageLookupVersion = CachedArtistProfile.CurrentImageLookupVersion
                    });
                }
                catch (OperationCanceledException) when (IsOfflineMode || closed) { return; }
                catch (Exception) when (!closed && !IsOfflineMode)
                {
                    updatedProfiles.Add(previous is not null
                        ? previous.WithNextAttempt(previous.Profile, now, unavailable: true)
                        : new(discoveredKey, null, now, Unavailable: true) { ImageLookupVersion = CachedArtistProfile.CurrentImageLookupVersion, FailureCount = 1 });
                }
            }
            if (closed || IsOfflineMode || updatedProfiles.Count == 0) return;
            await viewModel.SaveArtistProfilesAsync(updatedProfiles);
            RequestEntityRefresh(artistAssetsChanged: true);
        }
        finally
        {
            foregroundArtistSyncs.Remove(artistId);
        }
    }

}
