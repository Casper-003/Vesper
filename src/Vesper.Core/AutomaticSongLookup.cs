using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vesper.Core;

public enum LookupOutcome { Matched, NotFound, NeedsChoice, Unavailable }

public sealed record SongLookupState(string Key, DateTimeOffset CheckedAt, LookupOutcome Metadata, LookupOutcome Lyrics)
{
    [JsonIgnore]
    public int TransientFailureCount { get; init; }

    public bool HasTransientFailure => Metadata == LookupOutcome.Unavailable || Lyrics == LookupOutcome.Unavailable;
    public bool IsDeterministicMissing => !HasTransientFailure
        && (Metadata is LookupOutcome.NotFound or LookupOutcome.NeedsChoice
            || Lyrics is LookupOutcome.NotFound or LookupOutcome.NeedsChoice);
    public bool IsFullyMatched => Metadata == LookupOutcome.Matched && Lyrics == LookupOutcome.Matched;
    public bool IsSessionRetryExhausted => HasTransientFailure
        && TransientFailureCount > EnrichmentRetryPolicy.MaxTransientRetriesPerSession;

    public SongLookupState WithNextAttempt(string key, DateTimeOffset checkedAt, LookupOutcome metadata, LookupOutcome lyrics)
    {
        bool failed = metadata == LookupOutcome.Unavailable || lyrics == LookupOutcome.Unavailable;
        int nextFailures = failed
            ? (key == Key && HasTransientFailure ? Math.Max(1, TransientFailureCount) + 1 : 1)
            : 0;
        return new(key, checkedAt, metadata, lyrics) { TransientFailureCount = nextFailures };
    }
}

public sealed record SongLookupResult(SongMetadata? Metadata, SongLyrics? Lyrics, LookupOutcome MetadataOutcome, LookupOutcome LyricsOutcome);

public sealed record SongLookupInput(string FileName, SongDetails Details)
{
    public string Key => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
    {
        Providers = 2,
        FileName,
        Details.Local?.Title,
        Artist = Details.Local?.Artist,
        Duration = Details.Local?.DurationSeconds,
        Details.Corrections
    }))));

    public bool ShouldLookup(DateTimeOffset now)
    {
        if (Details.Lookup is not { } saved || saved.Key != Key) return true;
        if (saved.IsFullyMatched) return false;
        if (saved.HasTransientFailure)
        {
            int failures = Math.Max(1, saved.TransientFailureCount);
            return EnrichmentRetryPolicy.GetTransientBackoff(failures) is { } delay && now - saved.CheckedAt >= delay;
        }
        return now - saved.CheckedAt >= EnrichmentRetryPolicy.DeterministicMissingCooldown;
    }
}

public sealed class AutomaticSongLookup
{
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<SongMatch>>> searchMetadata;
    private readonly Func<SongMatch, CancellationToken, Task<SongMetadata>> getMetadata;
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<LyricsCandidate>>> searchLyrics;
    private readonly Func<string, string, CancellationToken, Task<IReadOnlyList<LyricsCandidate>>>? searchLyricsWithArtist;
    private readonly Func<string, string, CancellationToken, Task<IReadOnlyList<SongMatch>>>? searchMetadataOverseas;
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<LyricsCandidate>>>? searchLyricsOverseas;

    public AutomaticSongLookup(
        Func<string, CancellationToken, Task<IReadOnlyList<SongMatch>>> searchMetadata,
        Func<SongMatch, CancellationToken, Task<SongMetadata>> getMetadata,
        Func<string, CancellationToken, Task<IReadOnlyList<LyricsCandidate>>> searchLyrics,
        Func<string, string, CancellationToken, Task<IReadOnlyList<LyricsCandidate>>>? searchLyricsWithArtist = null)
    {
        this.searchMetadata = searchMetadata;
        this.getMetadata = getMetadata;
        this.searchLyrics = searchLyrics;
        this.searchLyricsWithArtist = searchLyricsWithArtist;
    }

    /// <summary>
    /// Creates a two-tier lookup: domestic fast sources (Netease / Kugou) first with hit-and-stop,
    /// calling overseas slow sources (Deezer / MusicBrainz / LRCLIB) strictly on demand per missing field.
    /// </summary>
    public AutomaticSongLookup(AdditionalSongSources sources)
        : this(
            sources.SearchMetadataDomesticAsync,
            sources.GetMetadata,
            (title, token) => sources.SearchLyricsDomesticAsync(title, "", token),
            sources.SearchLyricsDomesticAsync,
            sources.SearchMetadataOverseasAsync,
            sources.SearchLyricsOverseasAsync)
    {
    }

    public AutomaticSongLookup(
        Func<string, CancellationToken, Task<IReadOnlyList<SongMatch>>> searchMetadataDomestic,
        Func<SongMatch, CancellationToken, Task<SongMetadata>> getMetadata,
        Func<string, CancellationToken, Task<IReadOnlyList<LyricsCandidate>>> searchLyricsDomestic,
        Func<string, string, CancellationToken, Task<IReadOnlyList<LyricsCandidate>>>? searchLyricsDomesticWithArtist,
        Func<string, string, CancellationToken, Task<IReadOnlyList<SongMatch>>>? searchMetadataOverseas,
        Func<string, CancellationToken, Task<IReadOnlyList<LyricsCandidate>>>? searchLyricsOverseas)
        : this(searchMetadataDomestic, getMetadata, searchLyricsDomestic, searchLyricsDomesticWithArtist)
    {
        this.searchMetadataOverseas = searchMetadataOverseas;
        this.searchLyricsOverseas = searchLyricsOverseas;
    }

    public async Task<SongLookupResult> LookupAsync(SongLookupInput input, CancellationToken token = default)
    {
        SongMetadata known = input.Details.Effective("");
        bool needMetadata = input.Details.Online is null || input.Details.Online.SourceUrl.Contains("lrclib.net", StringComparison.OrdinalIgnoreCase);
        bool needLyrics = string.IsNullOrWhiteSpace(known.Lyrics);
        var queries = SongNameMatching.Plan(input.FileName, known.Title, known.Artist);
        var songs = new List<SongMatch>();
        var lyrics = new List<LyricsCandidate>();
        bool metadataFailed = false, lyricsFailed = false;

        foreach (var query in queries)
        {
            token.ThrowIfCancellationRequested();
            // 国内快源优先，歌名检索配合本地艺人核对；同歌名并发请求共享网易缓存。
            async Task SearchMetadata()
            {
                if (!needMetadata) return;
                try { songs.AddRange(await searchMetadata(query.Title, token).ConfigureAwait(false)); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { metadataFailed = true; }
                catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or JsonException) { metadataFailed = true; }
            }
            async Task SearchLyrics()
            {
                if (!needLyrics) return;
                try
                {
                    lyrics.AddRange(await (searchLyricsWithArtist is null
                        ? searchLyrics(query.Title, token)
                        : searchLyricsWithArtist(query.Title, known.Artist.Length > 0 ? known.Artist : query.ArtistHint, token)).ConfigureAwait(false));
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { lyricsFailed = true; }
                catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or JsonException) { lyricsFailed = true; }
            }
            await Task.WhenAll(SearchMetadata(), SearchLyrics()).ConfigureAwait(false);
            var early = SongNameMatching.ChooseMetadata(songs, queries, known.Artist, input.FileName, lyrics);
            string artist = early?.Artist ?? known.Artist;
            var lyric = LrcLibClient.Choose(lyrics, queries, artist, known.Album, known.DurationSeconds);
            bool artistConfirmed = artist.Length > 0 && (known.Artist.Length > 0 || queries.Any(q => SongNameMatching.SameArtist(artist, q.ArtistHint)));
            if ((!needMetadata || early is not null) && (!needLyrics || lyric is not null) && (queries.Count == 1 || artistConfirmed)) break;
        }

        var chosen = needMetadata ? SongNameMatching.ChooseMetadata(songs, queries, known.Artist, input.FileName, lyrics) : null;
        string expectedArtist = known.Artist.Length > 0 ? known.Artist : chosen?.Artist ?? "";
        var lyricMatch = needLyrics ? LrcLibClient.Choose(lyrics, queries, expectedArtist, chosen?.Album ?? known.Album, known.DurationSeconds) : null;

        // 按需海外兜底：仅当国内快源缺失对应字段（无资料、缺封面或无歌词）时顺延调用海外慢源。
        if (searchMetadataOverseas is not null && needMetadata)
        {
            if (chosen is null)
            {
                foreach (var query in queries)
                {
                    token.ThrowIfCancellationRequested();
                    string hint = known.Artist.Length > 0 ? known.Artist : query.ArtistHint;
                    try { songs.AddRange(await searchMetadataOverseas(query.Title, hint, token).ConfigureAwait(false)); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { metadataFailed = true; }
                    catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or JsonException) { metadataFailed = true; }
                    chosen = SongNameMatching.ChooseMetadata(songs, queries, known.Artist, input.FileName, lyrics);
                    if (chosen is not null) break;
                }
            }
            else if (string.IsNullOrWhiteSpace(chosen.CoverUrl))
            {
                // 国内快源已确认曲目身份但缺封面时，仅用海外源尝试补齐封面字段，失败不影响已命中资料。
                try
                {
                    var overseasCoverCandidates = await searchMetadataOverseas(chosen.Title, chosen.Artist, token).ConfigureAwait(false);
                    var coverDonor = SongNameMatching.ChooseMetadata(
                        overseasCoverCandidates.Where(c => !string.IsNullOrWhiteSpace(c.CoverUrl)),
                        queries, chosen.Artist, input.FileName, lyrics);
                    if (coverDonor is { CoverUrl.Length: > 0 })
                        chosen = chosen with { CoverUrl = coverDonor.CoverUrl };
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception) { /* Preserve domestic metadata hit when overseas cover backfill fails. */ }
            }
        }

        if (searchLyricsOverseas is not null && needLyrics && lyricMatch is null)
        {
            string overseasArtist = known.Artist.Length > 0 ? known.Artist : chosen?.Artist ?? "";
            foreach (var query in queries)
            {
                token.ThrowIfCancellationRequested();
                try { lyrics.AddRange(await searchLyricsOverseas(query.Title, token).ConfigureAwait(false)); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { lyricsFailed = true; }
                catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or JsonException) { lyricsFailed = true; }
                lyricMatch = LrcLibClient.Choose(lyrics, queries, overseasArtist, chosen?.Album ?? known.Album, known.DurationSeconds);
                if (lyricMatch is not null) break;
            }
        }

        SongMetadata? metadata = null;
        LookupOutcome metadataOutcome = LookupOutcome.Matched;
        if (needMetadata)
        {
            if (chosen is not null)
            {
                try { metadata = await getMetadata(chosen, token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException
                    || ex is OperationCanceledException && !token.IsCancellationRequested)
                {
                    // 标签接口暂不可用时，搜索已确认的基本资料仍可使用。
                    metadata = new(chosen.Title, chosen.Artist, chosen.Album, Year: chosen.Year.Length >= 4 ? chosen.Year[..4] : chosen.Year,
                        SourceUrl: "https://musicbrainz.org/recording/" + chosen.RecordingId,
                        CoverUrl: chosen.ReleaseId.Length > 0 ? "https://coverartarchive.org/release/" + chosen.ReleaseId + "/front-500" : "")
                    { ExternalIds = [new("musicbrainz", "recording", chosen.RecordingId)], ArtistCredits = chosen.ArtistCredits };
                }
            }
            else
            {
                metadataOutcome = metadataFailed ? LookupOutcome.Unavailable
                    : songs.Any(song => queries.Any(query => SongNameMatching.Same(song.Title, query.Title))) ? LookupOutcome.NeedsChoice : LookupOutcome.NotFound;
            }
        }

        string finalArtist = known.Artist.Length > 0 ? known.Artist : metadata?.Artist ?? "";
        lyricMatch ??= needLyrics ? LrcLibClient.Choose(lyrics, queries, finalArtist, metadata?.Album ?? known.Album, known.DurationSeconds) : null;
        var resultLyrics = lyricMatch is not null ? LrcLibClient.ToLyrics(lyricMatch, known.DurationSeconds, input.FileName) : null;
        LookupOutcome lyricOutcome = !needLyrics || lyricMatch is not null ? LookupOutcome.Matched : lyricsFailed ? LookupOutcome.Unavailable
            : lyrics.Any(lyric => queries.Any(query => SongNameMatching.Same(lyric.Title, query.Title))) ? LookupOutcome.NeedsChoice : LookupOutcome.NotFound;

        // 资料库未收录时，可靠的歌词曲目身份仍能提供歌名、艺人；不复制不可靠的专辑广告字段。
        if (needMetadata && metadata is null && lyricMatch is not null)
        {
            metadata = new(lyricMatch.Title, lyricMatch.Artist, SourceUrl: resultLyrics!.SourceUrl);
            metadataOutcome = LookupOutcome.Matched;
        }
        return new(metadata, resultLyrics, metadataOutcome, lyricOutcome);
    }
}
