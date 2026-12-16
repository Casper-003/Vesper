using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vesper.Core;

public static class EnrichmentRetryPolicy
{
    /// <summary>Persistent cooldown for deterministic missing results (HTTP 404/410, NotFound, no lyrics/cover/artist).</summary>
    public static readonly TimeSpan DeterministicMissingCooldown = TimeSpan.FromDays(14);

    /// <summary>Persistent cooldown for confirmed completed results (30 days).</summary>
    public static readonly TimeSpan CompletedCooldown = TimeSpan.FromDays(30);

    /// <summary>Maximum automatic retries per session for transient failures (offline, timeout, 5xx, Unavailable).</summary>
    public const int MaxTransientRetriesPerSession = 2;

    /// <summary>Exponential backoff intervals for transient retries: 2 minutes, then 10 minutes.</summary>
    public static readonly IReadOnlyList<TimeSpan> TransientBackoffDelays =
    [
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(10)
    ];

    /// <summary>
    /// Returns the backoff delay for the Nth transient failure (1-based), or null once retries are exhausted for this session.
    /// </summary>
    public static TimeSpan? GetTransientBackoff(int failureCount)
    {
        if (failureCount <= 0) return TransientBackoffDelays[0];
        if (failureCount > MaxTransientRetriesPerSession) return null;
        return TransientBackoffDelays[Math.Min(failureCount - 1, TransientBackoffDelays.Count - 1)];
    }
}

public sealed record CachedArtistProfile(MusicExternalId Identity, ArtistProfile? Profile, DateTimeOffset CheckedAt, bool Unavailable = false)
{
    // v3 升级艺人类型（团体/个人）解析：对已有 MusicBrainz 缓存中缺失 ArtistType 的记录自动重抓一次。
    public const int CurrentImageLookupVersion = 3;
    public int ImageLookupVersion { get; init; }

    [JsonIgnore]
    public int FailureCount { get; init; }

    public bool IsDeterministicMissing => !Unavailable && Profile is null;
    public bool IsSessionRetryExhausted => Unavailable && FailureCount > EnrichmentRetryPolicy.MaxTransientRetriesPerSession;

    public static string Key(MusicExternalId id) => id.Provider.ToLowerInvariant() + ":" + id.Kind + ":" + id.Value;

    public CachedArtistProfile WithNextAttempt(ArtistProfile? profile, DateTimeOffset checkedAt, bool unavailable)
    {
        int nextFailures = unavailable
            ? (Unavailable ? Math.Max(1, FailureCount) + 1 : 1)
            : 0;
        return new(Identity, unavailable ? (profile ?? Profile) : profile, checkedAt, unavailable)
        {
            ImageLookupVersion = CurrentImageLookupVersion,
            FailureCount = nextFailures
        };
    }

    public bool ShouldRefresh(DateTimeOffset now)
    {
        if (Unavailable)
        {
            int failures = Math.Max(1, FailureCount);
            return EnrichmentRetryPolicy.GetTransientBackoff(failures) is { } delay && now - CheckedAt >= delay;
        }

        if (Profile is { LogoLookupComplete: false }
            || ImageLookupVersion < 2
                && (Profile is { ImageUrl.Length: 0 }
                    || Profile is { ImageUrl: { Length: > 0 } url } && url.Contains("wikimedia.org", StringComparison.OrdinalIgnoreCase))
            || ImageLookupVersion < CurrentImageLookupVersion
                && string.Equals(Identity.Provider, "musicbrainz", StringComparison.OrdinalIgnoreCase)
                && Profile is { ArtistType.Length: 0 })
        {
            return true;
        }

        return now - CheckedAt >= (Profile is null
            ? EnrichmentRetryPolicy.DeterministicMissingCooldown
            : EnrichmentRetryPolicy.CompletedCooldown);
    }
}

public sealed record SongAssetState(string Key, DateTimeOffset CheckedAt, bool Unavailable)
{
    public bool MissingArtwork { get; init; }
    public DateTimeOffset? CreditsCheckedAt { get; init; }

    [JsonIgnore]
    public int FailureCount { get; init; }

    public bool IsDeterministicMissing => !Unavailable && MissingArtwork;
    public bool IsTransientFailure => Unavailable;
    public bool IsSessionRetryExhausted => Unavailable && FailureCount > EnrichmentRetryPolicy.MaxTransientRetriesPerSession;

    public SongAssetState WithNextAttempt(string key, DateTimeOffset checkedAt, bool unavailable, bool missingArtwork, DateTimeOffset? creditsCheckedAt = null)
    {
        int nextFailures = unavailable
            ? (key == Key && Unavailable ? Math.Max(1, FailureCount) + 1 : 1)
            : 0;
        return new(key, checkedAt, unavailable)
        {
            MissingArtwork = missingArtwork,
            CreditsCheckedAt = creditsCheckedAt ?? (key == Key ? CreditsCheckedAt : null),
            FailureCount = nextFailures
        };
    }

    public bool ShouldRefresh(string key, DateTimeOffset now)
    {
        if (key != Key) return true;
        if (Unavailable)
        {
            int failures = Math.Max(1, FailureCount);
            return EnrichmentRetryPolicy.GetTransientBackoff(failures) is { } delay && now - CheckedAt >= delay;
        }
        return now - CheckedAt >= (MissingArtwork
            ? EnrichmentRetryPolicy.DeterministicMissingCooldown
            : EnrichmentRetryPolicy.CompletedCooldown);
    }

    public static string Identity(SongLookupInput input)
    {
        var metadata = input.Details.Effective("");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            Version = 1,
            input.Key,
            metadata.Title,
            metadata.Artist,
            metadata.Album,
            metadata.CoverUrl,
            metadata.ExternalIds,
            metadata.ArtistCredits
        }))));
    }
}
