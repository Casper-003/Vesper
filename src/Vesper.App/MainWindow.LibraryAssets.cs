using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Vesper.Core;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private ArtistProfileClient? artistProfileClient;
    private readonly Dictionary<string, BitmapImage> artistImages = [];
    private readonly LinkedList<string> artistImageLru = new();
    private const int ArtistImageCacheCapacity = 48;
    private readonly Dictionary<string, Task> artistImageLoads = [];
    private readonly Dictionary<string, DateTimeOffset> artistImageRetries = [];

    private async Task<LibraryEnrichmentOutcome> SynchronizeLibraryAssetsAsync(LibraryEnrichmentTicket ticket, string sourceKey)
    {
        if (IsOfflineMode) return LibraryEnrichmentOutcome.Completed;
        SongLookupInput? input = null;
        string? localAudioPath = null;
        bool Current() => !closed && !IsOfflineMode && ticket.IsCurrent && viewModel.GetEnrichmentSourceKey(ticket.SongId) == sourceKey;
        await DispatchEnrichmentAsync(() =>
        {
            if (Current() && viewModel.GetLookupInput(ticket.SongId) is { } current
                && ticket.Key.StartsWith(sourceKey + "\n" + current.Key + "\n", StringComparison.Ordinal))
            {
                input = current;
                var song = viewModel.FindSong(ticket.SongId);
                if (song is { IsAvailable: true })
                    localAudioPath = song.Song.Sources.FirstOrDefault(path => !IsVideoFile(path));
            }
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        if (input is null || IsOfflineMode) return LibraryEnrichmentOutcome.Completed;
        var token = ticket.CancellationToken;
        using var onlineLink = CreateOnlineLinkedCancellation(token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(onlineLink.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var now = DateTimeOffset.UtcNow;
        bool due = input.Details.Assets?.ShouldRefresh(SongAssetState.Identity(input), now) != false;
        if (!due && input.Details.Assets is { } savedState)
        {
            if (savedState.Unavailable) return LibraryEnrichmentOutcome.Retry;
            if (savedState.MissingArtwork) return LibraryEnrichmentOutcome.DeterministicMissing;
        }

        // Tier 2 silent prewarm yields whenever Tier 1 foreground tasks are active.
        await foregroundPriorityGate.WaitForForegroundIdleAsync(deadline.Token, TimeSpan.FromMilliseconds(120)).ConfigureAwait(false);

        bool failed = false;
        bool missingArtwork = false;
        bool coverReady = false;
        bool artistArtworkReady = false;
        DateTimeOffset? creditsCheckedAt = input.Details.Assets?.Key == SongAssetState.Identity(input)
            ? input.Details.Assets.CreditsCheckedAt : null;
        var credits = new List<MusicArtistCredit>();
        var profiles = new List<CachedArtistProfile>();
        var metadata = input.Details.Effective("");
        try
        {
            // 1. Local-first cover check: when local embedded cover exists and PreferOnlineArtworkOverLocal is OFF,
            // extract/persist 128px local thumbnail and skip downloading online cover artwork.
            bool usedLocalEmbeddedCover = false;
            if (!preferOnlineArtworkOverLocal && !string.IsNullOrWhiteSpace(localAudioPath))
            {
                try
                {
                    string? localThumb = await EnsureLocalEmbeddedThumbnailAsync(localAudioPath, deadline.Token).ConfigureAwait(false);
                    if (localThumb is not null)
                    {
                        usedLocalEmbeddedCover = true;
                        coverReady = true;
                    }
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested) { throw; }
                catch (Exception) { }
            }

            if (!usedLocalEmbeddedCover && metadata.CoverUrl.Length > 0 && !IsOfflineMode)
            {
                string cover = metadata.CoverUrl;
                if (cover.EndsWith("/front-500", StringComparison.Ordinal))
                {
                    var thumbUri = NormalizeThumbnailUri(new Uri(cover));
                    var largeUri = new Uri(cover[..^3] + "1200");
                    if (artworkCache.IsKnownMissing(largeUri))
                    {
                        coverReady = await CacheCoverWithThumbnailAsync(cover);
                    }
                    else
                    {
                        try
                        {
                            string cachedPath = await artworkCache.GetAsync(largeUri,
                                ArtworkDownloadPriority.Background, deadline.Token).ConfigureAwait(false);
                            await EnsureDiskThumbnailFromFileAsync(cachedPath, artworkCache.GetThumbnailCachePath(thumbUri), deadline.Token).ConfigureAwait(false);
                            coverReady = true;
                        }
                        catch (Exception) when (!onlineLink.IsCancellationRequested && !IsOfflineMode)
                        {
                            coverReady = await CacheCoverWithThumbnailAsync(cover);
                        }
                    }
                }
                else coverReady = await CacheCoverWithThumbnailAsync(cover);
            }

            if (coverReady)
            {
                await DispatchEnrichmentAsync(() =>
                {
                    if (Current()) QueueVisibleArtworkForSong(ticket.SongId);
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
            }

            // 2. Yield to foreground, then fetch performer artist profiles (domestic fast sources first) and portraits/logos.
            await foregroundPriorityGate.WaitForForegroundIdleAsync(deadline.Token, TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
            var handledArtists = new HashSet<MusicExternalId>();
            var primaryIdentities = ArtistProfileClient.OrderIdentitiesFastFirst(
                metadata.ArtistCredits.SelectMany(credit => credit.ExternalIds ?? [])
                    .Concat(metadata.ExternalIds.Where(id => id.Kind == "artist"))
                    .Where(id => id.Kind == "artist")
                    .Distinct()).ToArray();
            foreach (var identity in primaryIdentities)
            {
                handledArtists.Add(identity);
                await SyncArtistIdentityAsync(identity);
            }

            // 3. Yield to foreground, then fetch MusicBrainz recording credits (composers/lyricists) when due.
            await foregroundPriorityGate.WaitForForegroundIdleAsync(deadline.Token, TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
            if (due && (creditsCheckedAt is null || now - creditsCheckedAt >= TimeSpan.FromDays(30))
                && metadata.ExternalIds.FirstOrDefault(id => id.Provider == "musicbrainz" && id.Kind == "recording") is { } recording)
            {
                try
                {
                    credits.AddRange((await SongLookup.GetRecordingCreditsAsync(recording.Value, deadline.Token).ConfigureAwait(false))
                        .Where(credit => credit.Role != "performer"));
                    creditsCheckedAt = now;
                }
                catch (OperationCanceledException) when (onlineLink.IsCancellationRequested || IsOfflineMode) { throw; }
                catch (Exception) when (!onlineLink.IsCancellationRequested && !IsOfflineMode) { failed = true; }
            }
            var creditIdentities = ArtistProfileClient.OrderIdentitiesFastFirst(
                credits.SelectMany(credit => credit.ExternalIds ?? [])
                    .Where(id => id.Kind == "artist" && handledArtists.Add(id))
                    .Distinct()).ToArray();
            foreach (var identity in creditIdentities)
                await SyncArtistIdentityAsync(identity);
        }
        catch (OperationCanceledException) when (onlineLink.IsCancellationRequested || IsOfflineMode)
        {
            if (token.IsCancellationRequested) throw;
            return LibraryEnrichmentOutcome.Completed;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !IsOfflineMode) { failed = true; }
        token.ThrowIfCancellationRequested();
        if (IsOfflineMode) return LibraryEnrichmentOutcome.Completed;
        bool published = false;
        bool writeNeeded = due || profiles.Count > 0 || failed || missingArtwork;
        // Timestamp-only cached hits require no model write or UI notification.
        if (writeNeeded)
            await DispatchEnrichmentAsync(async () =>
            {
                published = await viewModel.SaveBackgroundAssetsAsync(ticket.SongId, sourceKey, input, credits, profiles, failed, Current,
                    creditsCheckedAt, missingArtwork);
                if (published && coverReady) QueueVisibleArtworkForSong(ticket.SongId);
                if (published && (profiles.Count > 0 || artistArtworkReady)) RequestEntityRefresh(artistAssetsChanged: true);
            }).ConfigureAwait(false);
        else if (coverReady || artistArtworkReady)
            await DispatchEnrichmentAsync(() =>
            {
                if (Current())
                {
                    if (coverReady) QueueVisibleArtworkForSong(ticket.SongId);
                    if (artistArtworkReady) RequestEntityRefresh(artistAssetsChanged: true);
                }
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        if (failed || (writeNeeded && !published)) return LibraryEnrichmentOutcome.Retry;
        if (missingArtwork) return LibraryEnrichmentOutcome.DeterministicMissing;
        return LibraryEnrichmentOutcome.Completed;

        async Task SyncArtistIdentityAsync(MusicExternalId identity)
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (IsOfflineMode) return;
            var saved = viewModel.GetCachedArtistProfile(identity);
            if (saved is null || saved.ShouldRefresh(now))
            {
                try
                {
                    var profile = await artistProfileClient!.GetAsync(identity, deadline.Token).ConfigureAwait(false);
                    saved = new(identity, profile, now) { ImageLookupVersion = CachedArtistProfile.CurrentImageLookupVersion };
                }
                catch (OperationCanceledException) when (onlineLink.IsCancellationRequested || IsOfflineMode) { throw; }
                catch (Exception) when (!onlineLink.IsCancellationRequested && !IsOfflineMode)
                {
                    saved = saved is not null
                        ? saved.WithNextAttempt(saved.Profile, now, unavailable: true)
                        : new(identity, null, now, Unavailable: true) { ImageLookupVersion = CachedArtistProfile.CurrentImageLookupVersion, FailureCount = 1 };
                }
                profiles.Add(saved);
            }
            failed |= saved.Unavailable;
            if (saved.Profile?.ImageUrl is { Length: > 0 } image)
                artistArtworkReady |= await CacheImageAsync(image);
            if (saved.Profile?.LogoUrl is { Length: > 0 } logo)
                artistArtworkReady |= await CacheImageAsync(logo);
        }

        async Task<bool> CacheCoverWithThumbnailAsync(string value)
        {
            if (IsOfflineMode || !Uri.TryCreate(value, UriKind.Absolute, out var url) || !ArtworkDiskCache.IsAllowed(url)) return false;
            if (artworkCache.IsKnownMissing(url)) { missingArtwork = true; return false; }
            try
            {
                string cachedPath = await artworkCache.GetAsync(url, ArtworkDownloadPriority.Background, deadline.Token).ConfigureAwait(false);
                await EnsureDiskThumbnailFromFileAsync(cachedPath, artworkCache.GetThumbnailCachePath(NormalizeThumbnailUri(url)), deadline.Token).ConfigureAwait(false);
                return true;
            }
            catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
            { missingArtwork = true; }
            catch (OperationCanceledException) when (onlineLink.IsCancellationRequested || IsOfflineMode) { throw; }
            catch (Exception) when (!onlineLink.IsCancellationRequested && !IsOfflineMode) { failed = true; }
            return false;
        }

        async Task<bool> CacheImageAsync(string value)
        {
            if (IsOfflineMode || !Uri.TryCreate(value, UriKind.Absolute, out var url) || !ArtworkDiskCache.IsAllowed(url)) return false;
            if (artworkCache.IsKnownMissing(url)) { missingArtwork = true; return false; }
            try { await artworkCache.GetAsync(url, ArtworkDownloadPriority.Background, deadline.Token).ConfigureAwait(false); return true; }
            catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
            { missingArtwork = true; }
            catch (OperationCanceledException) when (onlineLink.IsCancellationRequested || IsOfflineMode) { throw; }
            catch (Exception) when (!onlineLink.IsCancellationRequested && !IsOfflineMode) { failed = true; }
            return false;
        }
    }

    private static MusicExternalId DiscoveredArtistKey(string artistId) => new("vesper", "artist", artistId);

    private CachedArtistProfile[] GetAllCachedArtistProfiles(CatalogArtist artist) =>
        artist.ExternalIds.Append(DiscoveredArtistKey(artist.Id))
            .Select(viewModel.GetCachedArtistProfile)
            .OfType<CachedArtistProfile>()
            .OrderByDescending(cached => cached.CheckedAt)
            .ThenByDescending(cached => cached.ImageLookupVersion)
            .ToArray();

    private object? GetArtistImage(CatalogArtist artist, bool preferLogo = false) => GetArtistImage(artist, preferLogo, out _);

    private object? GetArtistImage(CatalogArtist artist, bool preferLogo, out bool isLogo)
    {
        isLogo = false;
        var profiles = GetAllCachedArtistProfiles(artist)
            .Select(cached => cached.Profile)
            .OfType<ArtistProfile>()
            .ToArray();
        var candidates = (preferLogo ? profiles.Select(profile => (Url: profile.LogoUrl, Logo: true)) : [])
            .Concat(profiles.Select(profile => (Url: profile.ImageUrl, Logo: false)));
        bool requested = false;
        foreach (var candidate in candidates)
        {
            if (!Uri.TryCreate(candidate.Url, UriKind.Absolute, out var url) || !ArtworkDiskCache.IsAllowed(url)) continue;
            string path = artworkCache.GetCachePath(url);
            if (artistImages.TryGetValue(path, out var image)) { TouchArtistImage(path); isLogo = candidate.Logo; return image; }
            if (!requested && (!artistImageRetries.TryGetValue(path, out var retry) || retry <= DateTimeOffset.UtcNow) && File.Exists(path))
            { requested = true; _ = LoadArtistImageAsync(path); }
        }
        return null;
    }

    private Task LoadArtistImageAsync(string path)
    {
        if (closed || artistImages.ContainsKey(path)) return Task.CompletedTask;
        if (artistImageLoads.TryGetValue(path, out var pending)) return pending;
        var work = ReadArtistImageAsync(path); artistImageLoads[path] = work;
        _ = ForgetArtistImageAsync(path, work); return work;
    }
    private async Task ForgetArtistImageAsync(string path, Task work)
    { await work; if (artistImageLoads.GetValueOrDefault(path) == work) artistImageLoads.Remove(path); }

    private async Task ReadArtistImageAsync(string path)
    {
        if (closed || artistImages.ContainsKey(path)) return;
        bool entered = false;
        try
        {
            if (!await Task.Run(() => File.Exists(path) && new FileInfo(path).Length is > 0 and <= ArtworkDiskCache.MaximumBytes)) return;
            byte[] bytes = await File.ReadAllBytesAsync(path, metadataCancellation.Token);
            // Only a visible entity asks for a bitmap. Background synchronization never decodes.
            await highResArtworkSlots.WaitAsync(metadataCancellation.Token); entered = true;
            if (closed || artistImages.ContainsKey(path)) return;
            var analysis = await AnalyzeArtistArtworkAsync(bytes, path + ".analysis.v1.json", metadataCancellation.Token);
            var image = new BitmapImage();
            if (analysis.PixelWidth >= analysis.PixelHeight && analysis.PixelWidth > 1600) image.DecodePixelWidth = 1600;
            else if (analysis.PixelHeight > 1600) image.DecodePixelHeight = 1600;
            using var source = new MemoryStream(bytes).AsRandomAccessStream();
            await image.SetSourceAsync(source);
            if (closed) return;
            var ambient = analysis.AmbientBgra is { Length: > 0 }
                ? CreateWriteableBitmap(analysis.AmbientBgra, analysis.AmbientWidth, analysis.AmbientHeight)
                : null;
            var feathered = analysis.FeatheredBgra is { Length: > 0 }
                ? CreateWriteableBitmap(analysis.FeatheredBgra, analysis.FeatheredWidth, analysis.FeatheredHeight)
                : null;
            RememberArtworkSwatch(image, analysis.Swatch, analysis.PixelWidth, analysis.PixelHeight,
                analysis.Subject, ambient, feathered);
            RememberArtistImage(path, image);
            artistImageRetries.Remove(path);
            RequestEntityRefresh();
        }
        catch (Exception)
        {
            if (artistImageRetries.Count >= 64) artistImageRetries.Remove(artistImageRetries.Keys.First());
            artistImageRetries[path] = DateTimeOffset.UtcNow.AddMinutes(1);
            RequestEntityRefresh();
        }
        finally
        {
            if (entered) highResArtworkSlots.Release();
        }
    }

    private void TouchArtistImage(string path)
    {
        if (artistImageLru.Remove(path)) artistImageLru.AddLast(path);
    }

    private void RememberArtistImage(string path, BitmapImage image)
    {
        artistImages[path] = image;
        artistImageLru.Remove(path);
        artistImageLru.AddLast(path);
        while (artistImageLru.Count > ArtistImageCacheCapacity && artistImageLru.First is { } oldest)
        {
            artistImageLru.RemoveFirst();
            artistImages.Remove(oldest.Value);
        }
    }

    private void RemoveArtistImage(string path)
    {
        artistImages.Remove(path);
        artistImageLru.Remove(path);
    }
}
