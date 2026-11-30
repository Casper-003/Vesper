using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Vesper.Core;

public sealed record CachedArtistProfile(MusicExternalId Identity, ArtistProfile? Profile, DateTimeOffset CheckedAt, bool Unavailable = false)
{
    // v3 升级艺人类型（团体/个人）解析：对已有 MusicBrainz 缓存中缺失 ArtistType 的记录自动重抓一次。
    public const int CurrentImageLookupVersion = 3;
    public int ImageLookupVersion { get; init; }
    public static string Key(MusicExternalId id) => id.Provider.ToLowerInvariant() + ":" + id.Kind + ":" + id.Value;
    public bool ShouldRefresh(DateTimeOffset now) => !Unavailable && (Profile is { LogoLookupComplete: false }
        || ImageLookupVersion < 2
            && (Profile is { ImageUrl.Length: 0 }
                || Profile is { ImageUrl: { Length: > 0 } url } && url.Contains("wikimedia.org", StringComparison.OrdinalIgnoreCase))
        || ImageLookupVersion < CurrentImageLookupVersion
            && string.Equals(Identity.Provider, "musicbrainz", StringComparison.OrdinalIgnoreCase)
            && Profile is { ArtistType.Length: 0 })
        || now - CheckedAt >= (Unavailable ? TimeSpan.FromMinutes(1)
        : Profile is null ? TimeSpan.FromDays(1) : TimeSpan.FromDays(30));
}

public sealed record SongAssetState(string Key, DateTimeOffset CheckedAt, bool Unavailable)
{
    public bool MissingArtwork { get; init; }
    public DateTimeOffset? CreditsCheckedAt { get; init; }
    public bool ShouldRefresh(string key, DateTimeOffset now) => key != Key
        || now - CheckedAt >= (Unavailable ? TimeSpan.FromMinutes(1) : MissingArtwork ? TimeSpan.FromDays(1) : TimeSpan.FromDays(30));
    public static string Identity(SongLookupInput input)
    {
        var metadata = input.Details.Effective("");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        { Version = 1, input.Key, metadata.Title, metadata.Artist, metadata.Album, metadata.CoverUrl,
            metadata.ExternalIds, metadata.ArtistCredits }))));
    }
}
