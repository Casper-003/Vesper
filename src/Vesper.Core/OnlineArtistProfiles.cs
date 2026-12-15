using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vesper.Core;

public sealed record ArtistProfile(string Name, string Description, string ImageUrl, string SourceUrl)
{
    public string ImageSourceUrl { get; init; } = "";
    public string LogoUrl { get; init; } = "";
    public string LogoSourceUrl { get; init; } = "";
    public bool LogoLookupComplete { get; init; }
    public string ArtistType { get; init; } = "";
    public bool IsGroupLike => ArtistType is "Group" or "Orchestra" or "Choir";
    public bool IsSoloLike => ArtistType is "Person" or "Character";
}

public sealed record ArtistProfileResolution(
    MusicExternalId? Identity,
    ArtistProfile? Profile,
    bool IsUnavailable,
    bool UsedOverseasFallback);

/// <summary>Fetch a known artist's profile without guessing identities from a display name.</summary>
public sealed class ArtistProfileClient(HttpClient client, MusicBrainzClient musicBrainz)
{
    private const int MaximumJsonBytes = 2 * 1024 * 1024;
    private const int PhotoMaxDimension = 1600;
    private const int LogoMaxDimension = 512;
    private static readonly string[] PortraitBoostKeywords =
    [
        "portrait", "headshot", "promo", "press", "studio", "official", "profile", "closeup", "face"
    ];
    private static readonly string[] GroupBoostKeywords =
    [
        "band", "group", "members", "promo", "press", "official", "studio"
    ];
    private static readonly string[] NonPortraitPenaltyKeywords =
    [
        "live", "concert", "stage", "performing", "festival", "tour", "crowd", "audience",
        "venue", "stadium", "arena", "bandstand", "signature", "autograph", "logo", "emblem"
    ];
    private static readonly string[] GroupHardPenaltyKeywords =
    [
        "signature", "autograph", "logo", "emblem", "crowd", "audience", "venue", "stadium", "arena"
    ];
    private static readonly string[] GroupSoftPenaltyKeywords =
    [
        "live", "concert", "stage", "performing", "festival", "tour"
    ];
    private static readonly HashSet<string> WikidataGroupIds = new(StringComparer.Ordinal)
    {
        "Q215380", "Q2088357", "Q5741069", "Q641066", "Q216337",
        "Q9212979", "Q281643", "Q42998", "Q131186", "Q25391823", "Q32178211"
    };

    private static readonly string[] NeteaseGroupKeywords =
    [
        "乐队", "音乐团队", "原创音乐团队", "制作团队", "音乐组合", "偶像组合",
        "唱片", "厂牌", "工作室", "交响乐团", "管弦乐团", "合唱团",
        "band", "musical group", "music label", "sound team"
    ];
    private static readonly string[] NeteasePersonKeywords =
    [
        "男歌手", "女歌手", "独立音乐人", "唱作人", "声优", "p主", "solo artist"
    ];
    private static readonly string[] NeteasePlaceholderIds =
    [
        "5639395138885805", "109951163250233892", "109951165375175452"
    ];
    private static readonly HashSet<string> VocaDbGroupTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Circle", "Label", "Band", "OtherGroup"
    };
    private static readonly HashSet<string> VocaDbPersonTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Producer", "Animator", "Illustrator", "Lyricist", "Vocaloid", "UTAU",
        "CeVIO", "SynthesizerV", "Utaite", "OtherVocalist", "OtherIndividual"
    };

    public static int ProviderPriority(string provider) => provider.Trim().ToLowerInvariant() switch
    {
        "netease" => 0,
        "deezer" => 1,
        "vocadb" => 2,
        "musicbrainz" => 3,
        _ => 4
    };

    public static bool IsDomesticProvider(string provider) =>
        string.Equals(provider.Trim(), "netease", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<MusicExternalId> OrderIdentitiesFastFirst(IEnumerable<MusicExternalId> identities) =>
        identities
            .Where(id => string.Equals(id.Kind, "artist", StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .OrderBy(id => ProviderPriority(id.Provider))
            .ThenBy(id => id.Provider, StringComparer.OrdinalIgnoreCase)
            .ThenBy(id => id.Value, StringComparer.Ordinal)
            .ToArray();

    public Task<ArtistProfile?> GetAsync(MusicExternalId identity, CancellationToken token = default) =>
        GetAsync(identity, null, token);

    public Task<ArtistProfile?> GetAsync(MusicExternalId identity, IReadOnlyCollection<string>? excludedImageUrls, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (identity.Kind != "artist") return Task.FromResult<ArtistProfile?>(null);
        return identity.Provider.ToLowerInvariant() switch
        {
            "musicbrainz" when Guid.TryParse(identity.Value, out _) => GetMusicBrainzAsync(identity.Value, excludedImageUrls, token),
            "deezer" when long.TryParse(identity.Value, out long id) && id > 0 => GetDeezerAsync(id, excludedImageUrls, token),
            "netease" when long.TryParse(identity.Value, out long id) && id > 0 => GetNeteaseAsync(id, excludedImageUrls, token),
            "vocadb" when long.TryParse(identity.Value, out long id) && id > 0 => GetVocaDbAsync(id, excludedImageUrls, token),
            _ => Task.FromResult<ArtistProfile?>(null)
        };
    }

    /// <summary>
    /// Domestic fast-source-first artist resolution with hit-and-stop.
    /// Queries Netease first (known ID or exact name); only calls overseas slow sources
    /// (Deezer / VocaDB / MusicBrainz / Wikidata / Wikimedia Commons) on demand when
    /// image, artist solo/group type, or high-res group banner is missing.
    /// </summary>
    public async Task<ArtistProfileResolution> ResolveFastFirstAsync(
        IEnumerable<MusicExternalId> identities,
        string? artistName = null,
        IReadOnlyCollection<string>? excludedImageUrls = null,
        bool needArtistTypeOrBannerFallback = false,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var ordered = OrderIdentitiesFastFirst(identities);
        var domesticIds = ordered.Where(id => IsDomesticProvider(id.Provider)).ToArray();
        var overseasIds = ordered.Where(id => !IsDomesticProvider(id.Provider)).ToArray();

        string targetName = artistName?.Trim() ?? "";
        string targetKey = targetName.Length > 0 ? NormalizeExactKey(targetName) : "";

        MusicExternalId? bestId = null;
        ArtistProfile? bestProfile = null;
        bool hadTransientError = false;
        bool usedOverseas = false;

        bool IsSatisfied(ArtistProfile? profile) =>
            profile is { ImageUrl.Length: > 0 }
            && (!needArtistTypeOrBannerFallback || profile.ArtistType.Length > 0);

        ArtistProfile MergeProfiles(ArtistProfile primary, ArtistProfile secondary)
        {
            bool adoptSecondaryImage = primary.ImageUrl.Length == 0
                || (needArtistTypeOrBannerFallback && primary.ArtistType.Length == 0
                    && secondary.IsGroupLike && secondary.ImageUrl.Length > 0);
            return primary with
            {
                Description = primary.Description.Length > 0 ? primary.Description : secondary.Description,
                ImageUrl = adoptSecondaryImage ? secondary.ImageUrl : primary.ImageUrl,
                ImageSourceUrl = adoptSecondaryImage ? secondary.ImageSourceUrl : primary.ImageSourceUrl,
                LogoUrl = primary.LogoUrl.Length > 0 ? primary.LogoUrl : secondary.LogoUrl,
                LogoSourceUrl = primary.LogoSourceUrl.Length > 0 ? primary.LogoSourceUrl : secondary.LogoSourceUrl,
                LogoLookupComplete = primary.LogoLookupComplete || secondary.LogoLookupComplete,
                ArtistType = primary.ArtistType.Length > 0 ? primary.ArtistType : secondary.ArtistType
            };
        }

        // 1. Domestic fast source: Netease known IDs first.
        foreach (var id in domesticIds)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var profile = await GetAsync(id, excludedImageUrls, token).ConfigureAwait(false);
                if (profile is not null)
                {
                    bestId ??= id;
                    bestProfile = bestProfile is null ? profile : MergeProfiles(bestProfile, profile);
                    if (IsSatisfied(bestProfile))
                        return new(bestId, bestProfile, IsUnavailable: false, UsedOverseasFallback: false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { hadTransientError = true; }
        }

        // 2. Domestic fast source: Netease exact-name discovery when domestic IDs missed or lacked image.
        if (!IsSatisfied(bestProfile) && targetKey.Length > 0 && bestProfile?.ImageUrl.Length is null or 0)
        {
            try
            {
                var found = await SearchNeteaseArtistAsync(targetName, targetKey, excludedImageUrls, token).ConfigureAwait(false);
                if (found is { } hit)
                {
                    bestId = bestProfile is null || hit.Profile.ImageUrl.Length > 0 ? hit.Identity : bestId;
                    bestProfile = bestProfile is null ? hit.Profile : MergeProfiles(bestProfile, hit.Profile);
                    if (IsSatisfied(bestProfile))
                        return new(bestId, bestProfile, IsUnavailable: false, UsedOverseasFallback: false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { hadTransientError = true; }
        }

        // 3. Overseas slow fallback: known IDs (Deezer -> VocaDB -> MusicBrainz/Wikidata/Commons).
        foreach (var id in overseasIds)
        {
            token.ThrowIfCancellationRequested();
            usedOverseas = true;
            try
            {
                var profile = await GetAsync(id, excludedImageUrls, token).ConfigureAwait(false);
                if (profile is not null)
                {
                    if (bestProfile is null)
                    {
                        bestId = id;
                        bestProfile = profile;
                    }
                    else
                    {
                        bestProfile = MergeProfiles(bestProfile, profile);
                        if (bestId is null) bestId = id;
                    }
                    if (IsSatisfied(bestProfile))
                        return new(bestId, bestProfile, IsUnavailable: false, UsedOverseasFallback: true);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { hadTransientError = true; }
        }

        // 4. Overseas exact-name fallback (VocaDB -> Deezer) only when image is still missing.
        if (!IsSatisfied(bestProfile) && targetKey.Length > 0 && bestProfile?.ImageUrl.Length is null or 0)
        {
            usedOverseas = true;
            try
            {
                var voca = await SearchVocaDbArtistAsync(targetName, targetKey, excludedImageUrls, token).ConfigureAwait(false);
                if (voca is { } hit)
                {
                    bestId = bestProfile is null || hit.Profile.ImageUrl.Length > 0 ? hit.Identity : bestId;
                    bestProfile = bestProfile is null ? hit.Profile : MergeProfiles(bestProfile, hit.Profile);
                    if (IsSatisfied(bestProfile))
                        return new(bestId, bestProfile, IsUnavailable: false, UsedOverseasFallback: true);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { hadTransientError = true; }

            if (!IsSatisfied(bestProfile))
            {
                try
                {
                    var deezer = await SearchDeezerArtistAsync(targetName, targetKey, excludedImageUrls, token).ConfigureAwait(false);
                    if (deezer is { } hit)
                    {
                        bestId = bestProfile is null || hit.Profile.ImageUrl.Length > 0 ? hit.Identity : bestId;
                        bestProfile = bestProfile is null ? hit.Profile : MergeProfiles(bestProfile, hit.Profile);
                        if (IsSatisfied(bestProfile))
                            return new(bestId, bestProfile, IsUnavailable: false, UsedOverseasFallback: true);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception) { hadTransientError = true; }
            }
        }

        if (bestProfile is not null)
            return new(bestId, bestProfile, IsUnavailable: false, UsedOverseasFallback: usedOverseas);
        return new(null, null, IsUnavailable: hadTransientError, UsedOverseasFallback: usedOverseas);
    }

    public async Task<(MusicExternalId Identity, ArtistProfile Profile)?> DiscoverByNameAsync(
        string artistName,
        IReadOnlyCollection<string>? excludedImageUrls,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        string target = artistName.Trim();
        if (target.Length == 0) return null;
        string targetKey = NormalizeExactKey(target);
        if (targetKey.Length == 0) return null;

        (MusicExternalId Identity, ArtistProfile Profile)? fallback = null;
        bool hadTransientError = false;

        try
        {
            var netease = await SearchNeteaseArtistAsync(target, targetKey, excludedImageUrls, token).ConfigureAwait(false);
            if (netease is { Profile.ImageUrl.Length: > 0 }) return netease;
            if (netease is not null) fallback ??= netease;
        }
        catch (Exception) when (!token.IsCancellationRequested) { hadTransientError = true; }

        try
        {
            var vocadb = await SearchVocaDbArtistAsync(target, targetKey, excludedImageUrls, token).ConfigureAwait(false);
            if (vocadb is { Profile.ImageUrl.Length: > 0 }) return vocadb;
            if (vocadb is not null) fallback ??= vocadb;
        }
        catch (Exception) when (!token.IsCancellationRequested) { hadTransientError = true; }

        try
        {
            var deezer = await SearchDeezerArtistAsync(target, targetKey, excludedImageUrls, token).ConfigureAwait(false);
            if (deezer is { Profile.ImageUrl.Length: > 0 }) return deezer;
            if (deezer is not null) fallback ??= deezer;
        }
        catch (Exception) when (!token.IsCancellationRequested) { hadTransientError = true; }

        if (fallback is not null) return fallback;
        if (hadTransientError) throw new HttpRequestException("艺人多源查询暂不可用。");
        return null;
    }

    private async Task<ArtistProfile?> GetMusicBrainzAsync(string id, IReadOnlyCollection<string>? excludedImageUrls, CancellationToken token)
    {
        JsonDocument artist;
        try
        {
            artist = await musicBrainz.GetAsync($"artist/{id}?fmt=json&inc=url-rels", token).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return null;
        }
        using var artistDoc = artist;
        var entry = artistDoc.RootElement;
        if (!string.Equals(MusicBrainzClient.Text(entry, "id"), id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("艺人资料身份不一致。");
        string name = Limit(MusicBrainzClient.Text(entry, "name"), 512);
        if (name.Length == 0) return null;
        string artistType = NormalizeArtistType(MusicBrainzClient.Text(entry, "type"));
        string description = Limit(MusicBrainzClient.Text(entry, "disambiguation"), 2000);
        string source = "https://musicbrainz.org/artist/" + id;
        string imageUrl = "", imageSource = "", logoUrl = "", logoSource = "";

        if (entry.TryGetProperty("relations", out var relations) && relations.ValueKind == JsonValueKind.Array)
        {
            long? linkedDeezerId = relations.EnumerateArray()
                .Where(relation => relation.TryGetProperty("url", out _))
                .Select(relation => DeezerArtistId(MusicBrainzClient.Text(relation.GetProperty("url"), "resource")))
                .FirstOrDefault(value => value is > 0);

            if (linkedDeezerId is { } deezerId)
            {
                try
                {
                    var deezer = await GetDeezerAsync(deezerId, excludedImageUrls, token).ConfigureAwait(false);
                    if (deezer is { ImageUrl.Length: > 0 })
                    {
                        imageUrl = deezer.ImageUrl;
                        imageSource = deezer.ImageSourceUrl;
                    }
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    // 挂接的 Deezer 失败时平稳回退 Wikidata/Commons 肖像链
                }
            }

            string? wikidataId = relations.EnumerateArray().Where(relation => MusicBrainzClient.Text(relation, "type") == "wikidata"
                    && relation.TryGetProperty("url", out _))
                .Select(relation => WikidataId(MusicBrainzClient.Text(relation.GetProperty("url"), "resource")))
                .FirstOrDefault(value => value is not null);

            if (wikidataId is not null)
            {
                using var data = await GetJsonAsync("https://www.wikidata.org/w/api.php?action=wbgetentities&format=json&props=descriptions%7Cclaims"
                    + "&languages=zh-hans%7Czh%7Cen&ids=" + wikidataId, token).ConfigureAwait(false);
                if (data.RootElement.TryGetProperty("entities", out var entities)
                    && entities.TryGetProperty(wikidataId, out var entity) && !entity.TryGetProperty("missing", out _))
                {
                    if (entity.TryGetProperty("descriptions", out var descriptions))
                        foreach (string language in new[] { "zh-hans", "zh", "en" })
                            if (descriptions.TryGetProperty(language, out var localized)
                                && MusicBrainzClient.Text(localized, "value") is { Length: > 0 } text)
                            { description = Limit(text, 2000); source = "https://www.wikidata.org/wiki/" + wikidataId; break; }

                    bool hasClaims = entity.TryGetProperty("claims", out var claims);
                    if (artistType.Length == 0 && hasClaims && claims.TryGetProperty("P31", out var instanceOf)
                        && instanceOf.ValueKind == JsonValueKind.Array)
                    {
                        artistType = InferArtistTypeFromWikidata(instanceOf);
                    }

                    bool preferWideBanner = artistType is "Group" or "Orchestra" or "Choir";
                    if (imageUrl.Length == 0 && hasClaims && claims.TryGetProperty("P18", out var images)
                        && images.ValueKind == JsonValueKind.Array)
                    {
                        (imageUrl, imageSource) = await PickBestCommonsPortraitAsync(images, excludedImageUrls, preferWideBanner, token).ConfigureAwait(false);
                    }

                    if (hasClaims && claims.TryGetProperty("P154", out var logos)
                        && logos.ValueKind == JsonValueKind.Array)
                    {
                        string logo = logos.EnumerateArray().Where(value => MusicBrainzClient.Text(value, "rank") != "deprecated")
                            .OrderByDescending(value => MusicBrainzClient.Text(value, "rank") == "preferred")
                            .Select(ImageFile).FirstOrDefault(value => value.Length > 0) ?? "";
                        if (logo.Length > 0)
                        {
                            var logoResult = await GetCommonsImageAsync(logo, LogoMaxDimension, LogoMaxDimension, token).ConfigureAwait(false);
                            logoUrl = logoResult.Url;
                            logoSource = logoResult.Source;
                        }
                    }
                }
            }
        }
        return new(name, description, imageUrl, source)
        {
            ImageSourceUrl = imageSource,
            LogoUrl = logoUrl,
            LogoSourceUrl = logoSource,
            LogoLookupComplete = true,
            ArtistType = artistType
        };
    }

    private async Task<(string Url, string Source)> PickBestCommonsPortraitAsync(
        JsonElement images,
        IReadOnlyCollection<string>? excludedImageUrls,
        bool preferWideBanner,
        CancellationToken token)
    {
        var candidates = images.EnumerateArray()
            .Select(image => (Rank: MusicBrainzClient.Text(image, "rank"), File: ImageFile(image)))
            .Where(item => item.Rank != "deprecated" && item.File.Length > 0)
            .DistinctBy(item => item.File, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(item => ScoreCommonsFilename(item.File, item.Rank == "preferred", preferWideBanner))
            .Take(6)
            .ToArray();

        (string Url, string Source, int QualityScore)? fallback = null;
        foreach (var candidate in candidates)
        {
            var info = await GetCommonsImageAsync(candidate.File, PhotoMaxDimension, PhotoMaxDimension, token).ConfigureAwait(false);
            if (info.Url.Length == 0) continue;
            if (excludedImageUrls is not null && excludedImageUrls.Contains(info.Url)) continue;

            int score = ScoreCommonsCandidate(candidate.File, candidate.Rank == "preferred", info.Width, info.Height, preferWideBanner);
            if (score >= 0) return (info.Url, info.Source);
            if (fallback is null || score > fallback.Value.QualityScore)
                fallback = (info.Url, info.Source, score);
        }

        return fallback is { } best ? (best.Url, best.Source) : ("", "");
    }

    private static int ScoreCommonsFilename(string file, bool preferred, bool preferWideBanner)
    {
        string lower = file.ToLowerInvariant();
        if (lower.EndsWith(".svg", StringComparison.Ordinal)) return -500;
        int score = preferred ? 40 : 0;
        if (preferWideBanner)
        {
            if (GroupBoostKeywords.Any(lower.Contains)) score += 30;
            if (GroupHardPenaltyKeywords.Any(lower.Contains)) score -= 45;
            if (GroupSoftPenaltyKeywords.Any(lower.Contains)) score -= 10;
            return score;
        }
        if (PortraitBoostKeywords.Any(lower.Contains)) score += 35;
        if (NonPortraitPenaltyKeywords.Any(lower.Contains)) score -= 45;
        return score;
    }

    private static int ScoreCommonsCandidate(string file, bool preferred, int width, int height, bool preferWideBanner)
    {
        int score = ScoreCommonsFilename(file, preferred, preferWideBanner);
        if (width > 0 && height > 0)
        {
            double aspect = (double)width / height;
            if (preferWideBanner)
            {
                if (width < 500) score -= 60;
                else if (width >= 1000) score += 25;

                if (aspect >= 1.3 && aspect <= 2.6) score += 30;
                else if (aspect > 2.6) score += 10;
                else if (aspect < 0.85) score -= 25;
                return score;
            }

            int minSide = Math.Min(width, height);
            if (minSide < 300) score -= 60;
            else if (minSide >= 600) score += 20;

            if (aspect >= 0.65 && aspect <= 1.25) score += 25;
            else if (aspect > 1.75) score -= 50;
        }
        return score;
    }

    private static string NormalizeArtistType(string value) => value.Trim().ToLowerInvariant() switch
    {
        "person" => "Person",
        "character" => "Character",
        "group" => "Group",
        "orchestra" => "Orchestra",
        "choir" => "Choir",
        "other" => "Other",
        _ => ""
    };

    private static string InferArtistTypeFromWikidata(JsonElement claims)
    {
        bool sawPerson = false;
        foreach (var item in claims.EnumerateArray())
        {
            if (MusicBrainzClient.Text(item, "rank") == "deprecated") continue;
            if (!item.TryGetProperty("mainsnak", out var snak)
                || MusicBrainzClient.Text(snak, "snaktype") != "value"
                || !snak.TryGetProperty("datavalue", out var data)
                || !data.TryGetProperty("value", out var value))
                continue;
            string qid = MusicBrainzClient.Text(value, "id");
            if (WikidataGroupIds.Contains(qid)) return "Group";
            if (string.Equals(qid, "Q5", StringComparison.Ordinal)) sawPerson = true;
        }
        return sawPerson ? "Person" : "";
    }

    private async Task<ArtistProfile?> GetDeezerAsync(long id, IReadOnlyCollection<string>? excludedImageUrls, CancellationToken token)
    {
        using var json = await TryGetJsonAsync("https://api.deezer.com/artist/" + id, token).ConfigureAwait(false);
        if (json is null) return null;
        var entry = json.RootElement;
        if (!entry.TryGetProperty("id", out var returnedId) || !returnedId.TryGetInt64(out long actual) || actual != id)
            throw new InvalidDataException("艺人资料身份不一致。");
        string name = Limit(MusicBrainzClient.Text(entry, "name"), 512);
        if (name.Length == 0) return null;
        string image = new[] { "picture_xl", "picture_big", "picture_medium", "picture" }
            .Select(key => Https(MusicBrainzClient.Text(entry, key)))
            .FirstOrDefault(value => value.Length > 0 && !IsDeezerPlaceholder(value)) ?? "";
        if (excludedImageUrls is not null && image.Length > 0 && excludedImageUrls.Contains(image))
            image = "";
        string source = "https://www.deezer.com/artist/" + id;
        return new(name, "", image, source) { ImageSourceUrl = source, LogoLookupComplete = true };
    }

    private async Task<ArtistProfile?> GetNeteaseAsync(long id, IReadOnlyCollection<string>? excludedImageUrls, CancellationToken token)
    {
        using var json = await TryGetJsonAsync($"https://music.163.com/api/v1/artist/{id}", token).ConfigureAwait(false);
        if (json is null) return null;
        if (json.RootElement.TryGetProperty("code", out var codeProp) && codeProp.TryGetInt32(out int code))
        {
            if (code == 404) return null;
            if (code != 200) throw new HttpRequestException("网易云艺人服务暂不可用。");
        }
        if (!json.RootElement.TryGetProperty("artist", out var entry) || entry.ValueKind != JsonValueKind.Object)
            return null;
        if (entry.TryGetProperty("id", out var idProp) && idProp.TryGetInt64(out long actual) && actual != id)
            throw new InvalidDataException("艺人资料身份不一致。");
        string name = Limit(MusicBrainzClient.Text(entry, "name"), 512);
        if (name.Length == 0) return null;
        string description = Limit(MusicBrainzClient.Text(entry, "briefDesc"), 2000);
        string image = new[] { "picUrl", "img1v1Url" }
            .Select(key => Https(ToHttps(MusicBrainzClient.Text(entry, key))))
            .FirstOrDefault(value => value.Length > 0
                && !IsNeteasePlaceholder(value)
                && (excludedImageUrls is null || !excludedImageUrls.Contains(value))) ?? "";
        string source = "https://music.163.com/artist?id=" + id;
        string artistType = InferNeteaseArtistType(name, description);
        return new(name, description, image, source)
        {
            ImageSourceUrl = image.Length > 0 ? source : "",
            LogoLookupComplete = true,
            ArtistType = artistType
        };
    }

    private async Task<ArtistProfile?> GetVocaDbAsync(long id, IReadOnlyCollection<string>? excludedImageUrls, CancellationToken token)
    {
        using var json = await TryGetJsonAsync($"https://vocadb.net/api/artists/{id}?fields=MainPicture,Description", token).ConfigureAwait(false);
        if (json is null) return null;
        var entry = json.RootElement;
        if (entry.TryGetProperty("id", out var idProp) && idProp.TryGetInt64(out long actual) && actual != id)
            throw new InvalidDataException("艺人资料身份不一致。");
        return ParseVocaDbArtist(entry, excludedImageUrls);
    }

    private async Task<(MusicExternalId Identity, ArtistProfile Profile)?> SearchNeteaseArtistAsync(
        string query,
        string targetKey,
        IReadOnlyCollection<string>? excludedImageUrls,
        CancellationToken token)
    {
        using var json = await GetJsonAsync("https://music.163.com/api/cloudsearch/pc?s=" + Uri.EscapeDataString(query) + "&type=100&limit=5", token).ConfigureAwait(false);
        if (json.RootElement.TryGetProperty("code", out var codeProp) && codeProp.TryGetInt32(out int code) && code != 200)
            throw new HttpRequestException("网易云艺人搜索暂不可用。");
        if (!json.RootElement.TryGetProperty("result", out var result)
            || !result.TryGetProperty("artists", out var artists)
            || artists.ValueKind != JsonValueKind.Array)
            return null;

        long matchedId = 0;
        foreach (var candidate in artists.EnumerateArray())
        {
            if (!candidate.TryGetProperty("id", out var idProp) || !idProp.TryGetInt64(out long cid) || cid <= 0)
                continue;
            if (IsNeteaseExactMatch(candidate, targetKey))
            {
                matchedId = cid;
                break;
            }
        }
        if (matchedId <= 0) return null;
        var profile = await GetNeteaseAsync(matchedId, excludedImageUrls, token).ConfigureAwait(false);
        return profile is null ? null : (new("netease", "artist", matchedId.ToString()), profile);
    }

    private async Task<(MusicExternalId Identity, ArtistProfile Profile)?> SearchVocaDbArtistAsync(
        string query,
        string targetKey,
        IReadOnlyCollection<string>? excludedImageUrls,
        CancellationToken token)
    {
        using var json = await GetJsonAsync("https://vocadb.net/api/artists?query=" + Uri.EscapeDataString(query)
            + "&nameMatchMode=Exact&maxResults=5&fields=MainPicture,Description", token).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var entry in items.EnumerateArray())
        {
            if (!entry.TryGetProperty("id", out var idProp) || !idProp.TryGetInt64(out long cid) || cid <= 0)
                continue;
            string name = MusicBrainzClient.Text(entry, "name");
            string additionalNames = MusicBrainzClient.Text(entry, "additionalNames");
            bool exact = string.Equals(NormalizeExactKey(name), targetKey, StringComparison.Ordinal)
                || additionalNames.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Any(alias => string.Equals(NormalizeExactKey(alias), targetKey, StringComparison.Ordinal));
            if (!exact) continue;
            var profile = ParseVocaDbArtist(entry, excludedImageUrls);
            if (profile is not null)
                return (new("vocadb", "artist", cid.ToString()), profile);
        }
        return null;
    }

    private async Task<(MusicExternalId Identity, ArtistProfile Profile)?> SearchDeezerArtistAsync(
        string query,
        string targetKey,
        IReadOnlyCollection<string>? excludedImageUrls,
        CancellationToken token)
    {
        using var json = await GetJsonAsync("https://api.deezer.com/search/artist?limit=5&q=" + Uri.EscapeDataString(query), token).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("data", out var items) || items.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var entry in items.EnumerateArray())
        {
            if (!entry.TryGetProperty("id", out var idProp) || !idProp.TryGetInt64(out long cid) || cid <= 0)
                continue;
            if (!string.Equals(NormalizeExactKey(MusicBrainzClient.Text(entry, "name")), targetKey, StringComparison.Ordinal))
                continue;
            var profile = await GetDeezerAsync(cid, excludedImageUrls, token).ConfigureAwait(false);
            if (profile is not null)
                return (new("deezer", "artist", cid.ToString()), profile);
        }
        return null;
    }

    private static ArtistProfile? ParseVocaDbArtist(JsonElement entry, IReadOnlyCollection<string>? excludedImageUrls)
    {
        if (!entry.TryGetProperty("id", out var idProp) || !idProp.TryGetInt64(out long id) || id <= 0)
            return null;
        string name = Limit(MusicBrainzClient.Text(entry, "name"), 512);
        if (name.Length == 0) return null;
        string description = Limit(MusicBrainzClient.Text(entry, "description"), 2000);
        string rawType = MusicBrainzClient.Text(entry, "artistType");
        string artistType = VocaDbGroupTypes.Contains(rawType) ? "Group"
            : VocaDbPersonTypes.Contains(rawType) ? "Person"
            : "";
        string image = "";
        if (entry.TryGetProperty("mainPicture", out var pic) && pic.ValueKind == JsonValueKind.Object)
        {
            image = new[] { "urlOriginal", "urlThumb", "urlSmallThumb" }
                .Select(key => Https(ToHttps(MusicBrainzClient.Text(pic, key))))
                .FirstOrDefault(value => value.Length > 0 && (excludedImageUrls is null || !excludedImageUrls.Contains(value))) ?? "";
        }
        string source = "https://vocadb.net/Ar/" + id;
        return new(name, description, image, source)
        {
            ImageSourceUrl = image.Length > 0 ? source : "",
            LogoLookupComplete = true,
            ArtistType = artistType
        };
    }

    private static bool IsNeteaseExactMatch(JsonElement candidate, string targetKey)
    {
        if (string.Equals(NormalizeExactKey(MusicBrainzClient.Text(candidate, "name")), targetKey, StringComparison.Ordinal))
            return true;
        if (candidate.TryGetProperty("alias", out var aliases) && aliases.ValueKind == JsonValueKind.Array)
            foreach (var alias in aliases.EnumerateArray())
                if (alias.ValueKind == JsonValueKind.String
                    && string.Equals(NormalizeExactKey(alias.GetString() ?? ""), targetKey, StringComparison.Ordinal))
                    return true;
        if (candidate.TryGetProperty("transNames", out var trans) && trans.ValueKind == JsonValueKind.Array)
            foreach (var alias in trans.EnumerateArray())
                if (alias.ValueKind == JsonValueKind.String
                    && string.Equals(NormalizeExactKey(alias.GetString() ?? ""), targetKey, StringComparison.Ordinal))
                    return true;
        return false;
    }

    private static string InferNeteaseArtistType(string name, string description)
    {
        string text = (name + " " + description).ToLowerInvariant();
        if (NeteaseGroupKeywords.Any(text.Contains)) return "Group";
        if (NeteasePersonKeywords.Any(text.Contains)) return "Person";
        return "";
    }

    private static string NormalizeExactKey(string value) =>
        SongNameMatching.Normalize(value).Trim();

    private static bool IsNeteasePlaceholder(string url) =>
        NeteasePlaceholderIds.Any(id => url.Contains(id, StringComparison.OrdinalIgnoreCase));

    private static string ToHttps(string url) =>
        url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "https://" + url[7..] : url;

    private static bool IsDeezerPlaceholder(string url) =>
        url.Contains("/images/artist//", StringComparison.OrdinalIgnoreCase)
        || url.Contains("d41d8cd98f00b204e9800998ecf8427e", StringComparison.OrdinalIgnoreCase);

    private async Task<(string Url, string Source, int Width, int Height)> GetCommonsImageAsync(string file, int maxWidth, int maxHeight, CancellationToken token)
    {
        using var json = await GetJsonAsync($"https://commons.wikimedia.org/w/api.php?action=query&format=json&formatversion=2"
            + $"&prop=imageinfo&iiprop=url%7Csize&iiurlwidth={maxWidth}&iiurlheight={maxHeight}&titles=" + Uri.EscapeDataString("File:" + file), token).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("query", out var query) || !query.TryGetProperty("pages", out var pages)
            || pages.ValueKind != JsonValueKind.Array) return ("", "", 0, 0);
        foreach (var page in pages.EnumerateArray())
        {
            if (!page.TryGetProperty("imageinfo", out var info) || info.ValueKind != JsonValueKind.Array || info.GetArrayLength() == 0) continue;
            // Do not fall back to an unbounded original photograph when thumbnail generation fails.
            string url = Https(MusicBrainzClient.Text(info[0], "thumburl"));
            if (Uri.TryCreate(url, UriKind.Absolute, out var image)
                && image.Host is "upload.wikimedia.org" or "thumb.wikimedia.org")
            {
                int width = info[0].TryGetProperty("width", out var wProp) && wProp.TryGetInt32(out int w) ? w : 0;
                int height = info[0].TryGetProperty("height", out var hProp) && hProp.TryGetInt32(out int h) ? h : 0;
                return (url, "https://commons.wikimedia.org/wiki/File:" + Uri.EscapeDataString(file), width, height);
            }
        }
        return ("", "", 0, 0);
    }

    private async Task<JsonDocument?> TryGetJsonAsync(string url, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        bool isNetease = request.RequestUri?.Host.Equals("music.163.com", StringComparison.OrdinalIgnoreCase) == true;
        if (isNetease) request.Headers.Referrer = new("https://music.163.com/");
        request.Headers.UserAgent.ParseAdd("Vesper/0.1 (+https://github.com/Casper-003/Vesper)");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(isNetease ? TimeSpan.FromSeconds(8) : TimeSpan.FromSeconds(12));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            return null;
        response.EnsureSuccessStatusCode();
        var json = await ReadJsonAsync(response, timeout.Token).ConfigureAwait(false);
        if (json.RootElement.TryGetProperty("error", out var error))
        {
            bool deezerMissing = error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("code", out var errCode)
                && errCode.TryGetInt32(out int code)
                && code == 800;
            json.Dispose();
            if (deezerMissing) return null;
            throw new HttpRequestException("艺人资料服务暂不可用。");
        }
        return json;
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken token)
    {
        var json = await TryGetJsonAsync(url, token).ConfigureAwait(false);
        return json ?? throw new HttpRequestException("艺人资料不存在。", null, HttpStatusCode.NotFound);
    }

    internal static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > MaximumJsonBytes) throw new InvalidDataException("资料响应过大。");
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, token).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaximumJsonBytes) throw new InvalidDataException("资料响应过大。");
            buffer.Write(chunk, 0, read);
        }
        buffer.Position = 0;
        return await JsonDocument.ParseAsync(buffer, cancellationToken: token).ConfigureAwait(false);
    }

    private static long? DeezerArtistId(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url)
            || url.Scheme is not ("https" or "http")
            || !(url.IdnHost.Equals("deezer.com", StringComparison.OrdinalIgnoreCase)
                 || url.IdnHost.EndsWith(".deezer.com", StringComparison.OrdinalIgnoreCase)))
            return null;
        var match = Regex.Match(url.AbsolutePath, @"^/(?:[a-z]{2}/)?artist/([1-9][0-9]{0,14})(?:/|$)", RegexOptions.CultureInvariant);
        return match.Success && long.TryParse(match.Groups[1].Value, out long id) ? id : null;
    }

    private static string? WikidataId(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Host != "www.wikidata.org"
            || url.Scheme is not ("https" or "http")) return null;
        string path = url.AbsolutePath;
        if (!path.StartsWith("/wiki/", StringComparison.Ordinal) && !path.StartsWith("/entity/", StringComparison.Ordinal)) return null;
        string id = path[(path.LastIndexOf('/') + 1)..];
        return Regex.IsMatch(id, "^Q[1-9][0-9]{0,14}$", RegexOptions.CultureInvariant) ? id : null;
    }

    private static string ImageFile(JsonElement image)
    {
        if (!image.TryGetProperty("mainsnak", out var snak) || MusicBrainzClient.Text(snak, "snaktype") != "value"
            || !snak.TryGetProperty("datavalue", out var data)) return "";
        string file = MusicBrainzClient.Text(data, "value");
        return file.Length is > 0 and <= 512 ? file : "";
    }

    private static string Https(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == "https" && value.Length <= 4096 ? value : "";
    private static string Limit(string value, int length) => value.Length <= length ? value : value[..length];
}
