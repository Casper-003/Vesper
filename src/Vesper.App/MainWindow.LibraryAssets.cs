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
        SongLookupInput? input = null;
        bool Current() => !closed && ticket.IsCurrent && viewModel.GetEnrichmentSourceKey(ticket.SongId) == sourceKey;
        await DispatchEnrichmentAsync(() =>
        {
            if (Current() && viewModel.GetLookupInput(ticket.SongId) is { } current
                && ticket.Key.StartsWith(sourceKey + "\n" + current.Key + "\n", StringComparison.Ordinal)) input = current;
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        if (input is null) return LibraryEnrichmentOutcome.Completed;
        var token = ticket.CancellationToken;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var now = DateTimeOffset.UtcNow;
        bool due = input.Details.Assets?.ShouldRefresh(SongAssetState.Identity(input), now) != false;
        if (!due && input.Details.Assets is { } savedState && (savedState.Unavailable || savedState.MissingArtwork))
            return LibraryEnrichmentOutcome.Retry;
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
            // 1. Prioritize album cover + 128px thumbnail and wake any visible row immediately.
            if (metadata.CoverUrl.Length > 0)
            {
                string cover = metadata.CoverUrl;
                if (cover.EndsWith("/front-500", StringComparison.Ordinal))
                {
                    var thumbUri = NormalizeThumbnailUri(new Uri(cover));
                    try
                    {
                        string cachedPath = await artworkCache.GetAsync(new Uri(cover[..^3] + "1200"),
                            ArtworkDownloadPriority.Background, deadline.Token).ConfigureAwait(false);
                        await EnsureDiskThumbnailFromFileAsync(cachedPath, artworkCache.GetThumbnailCachePath(thumbUri), deadline.Token).ConfigureAwait(false);
                        coverReady = true;
                    }
                    catch (Exception) when (!token.IsCancellationRequested)
                    {
                        coverReady = await CacheCoverWithThumbnailAsync(cover);
                    }
                }
                else coverReady = await CacheCoverWithThumbnailAsync(cover);

                if (coverReady)
                {
                    await DispatchEnrichmentAsync(() =>
                    {
                        if (Current()) QueueVisibleArtworkForSong(ticket.SongId);
                        return Task.CompletedTask;
                    }).ConfigureAwait(false);
                }
            }

            // 2. Fetch performer artist profiles and portraits/logos.
            var handledArtists = new HashSet<MusicExternalId>();
            var primaryIdentities = metadata.ArtistCredits.SelectMany(credit => credit.ExternalIds ?? [])
                .Concat(metadata.ExternalIds.Where(id => id.Kind == "artist")).Where(id => id.Kind == "artist").Distinct().ToArray();
            foreach (var identity in primaryIdentities)
            {
                handledArtists.Add(identity);
                await SyncArtistIdentityAsync(identity);
            }

            // 3. Fetch MusicBrainz recording credits (composers/lyricists) and any new artist profiles.
            if (due && (creditsCheckedAt is null || now - creditsCheckedAt >= TimeSpan.FromDays(30))
                && metadata.ExternalIds.FirstOrDefault(id => id.Provider == "musicbrainz" && id.Kind == "recording") is { } recording)
            {
                try
                {
                    credits.AddRange((await SongLookup.GetRecordingCreditsAsync(recording.Value, deadline.Token).ConfigureAwait(false))
                        .Where(credit => credit.Role != "performer"));
                    creditsCheckedAt = now;
                }
                catch (Exception) when (!token.IsCancellationRequested) { failed = true; }
            }
            var creditIdentities = credits.SelectMany(credit => credit.ExternalIds ?? [])
                .Where(id => id.Kind == "artist" && handledArtists.Add(id)).Distinct().ToArray();
            foreach (var identity in creditIdentities)
                await SyncArtistIdentityAsync(identity);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { failed = true; }
        token.ThrowIfCancellationRequested();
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
        return failed || missingArtwork || writeNeeded && !published ? LibraryEnrichmentOutcome.Retry : LibraryEnrichmentOutcome.Completed;

        async Task SyncArtistIdentityAsync(MusicExternalId identity)
        {
            token.ThrowIfCancellationRequested();
            var saved = viewModel.GetCachedArtistProfile(identity);
            if (saved is null || saved.ShouldRefresh(now))
            {
                try
                {
                    var profile = await artistProfileClient!.GetAsync(identity, deadline.Token).ConfigureAwait(false);
                    saved = new(identity, profile, now) { ImageLookupVersion = CachedArtistProfile.CurrentImageLookupVersion };
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    saved = new(identity, saved?.Profile, now, Unavailable: true)
                    { ImageLookupVersion = CachedArtistProfile.CurrentImageLookupVersion };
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
            if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || !ArtworkDiskCache.IsAllowed(url)) return false;
            try
            {
                string cachedPath = await artworkCache.GetAsync(url, ArtworkDownloadPriority.Background, deadline.Token).ConfigureAwait(false);
                await EnsureDiskThumbnailFromFileAsync(cachedPath, artworkCache.GetThumbnailCachePath(NormalizeThumbnailUri(url)), deadline.Token).ConfigureAwait(false);
                return true;
            }
            catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
            { missingArtwork = true; }
            catch (Exception) when (!token.IsCancellationRequested) { failed = true; }
            return false;
        }

        async Task<bool> CacheImageAsync(string value)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || !ArtworkDiskCache.IsAllowed(url)) return false;
            try { await artworkCache.GetAsync(url, ArtworkDownloadPriority.Background, deadline.Token).ConfigureAwait(false); return true; }
            catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
            { missingArtwork = true; }
            catch (Exception) when (!token.IsCancellationRequested) { failed = true; }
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
