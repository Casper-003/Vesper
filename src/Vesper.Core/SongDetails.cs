namespace Vesper.Core;

public sealed record SongMetadata(string Title = "", string Artist = "", string Album = "",
    string Publisher = "", string Year = "", string Lyrics = "", string SourceUrl = "", string CoverUrl = "",
    double DurationSeconds = 0)
{
    public string AlbumArtist { get; init; } = "";
    public int? DiscNumber { get; init; }
    public int? TrackNumber { get; init; }
    public IReadOnlyList<MusicExternalId> ExternalIds { get; init; } = [];
    public IReadOnlyList<MusicArtistCredit> ArtistCredits { get; init; } = [];
}

public sealed record MusicExternalId(string Provider, string Kind, string Value);
public sealed record MusicArtistCredit(string Name, string Role = "performer", IReadOnlyList<MusicExternalId>? ExternalIds = null)
{
    public static MusicArtistCredit[] FromTags(string artist, string composer) =>
        ArtistNameSplitter.Split(artist).Select(name => new MusicArtistCredit(name))
            .Concat(ArtistNameSplitter.Split(composer).Select(name => new MusicArtistCredit(name, "composer")))
            .ToArray();
}

public sealed record SongCorrections(string Title, string Artist, string Album, DateTimeOffset ModifiedAt);

public enum AccompanimentMode { Original = 0, Accompaniment = 1, GuideVocal25 = 2 }
public enum AccompanimentSourceKind { Auto = 0, ManualLocal = 1, AutoLocal = 2, AudioTrack = 3, Channel = 4, AiCache = 5 }
public enum StereoChannelMode { Stereo = 0, LeftOnly = 1, RightOnly = 2 }

public sealed record SongAudioPreferences(
    string? ManualInstrumentalPath = null,
    bool AutoInstrumentalDismissed = false,
    AccompanimentSourceKind PreferredSource = AccompanimentSourceKind.Auto,
    int? PreferredOriginalTrackIndex = null,
    int? PreferredAccompanimentTrackIndex = null,
    StereoChannelMode PreferredChannelMode = StereoChannelMode.Stereo,
    bool? RememberedAccompanimentOn = null,
    bool RememberKeyShift = false,
    int SavedSemitones = 0,
    AccompanimentMode? PreferredAccompanimentTier = null);

// 资料与扫描得到的文件记录分开保存，扫描快照不能覆盖用户刚刚完成的修正。
public sealed record SongDetails(SongMetadata? Local = null, SongMetadata? Online = null,
    SongCorrections? Corrections = null, MusicVideoMatch? Video = null, SongLyrics? OnlineLyrics = null, SongLookupState? Lookup = null)
{
    public string LocalReadKey { get; init; } = "";
    public string LocalResolution { get; init; } = "";
    public SongAssetState? Assets { get; init; }
    public SongVideoLookupState? VideoLookup { get; init; }
    public SongAudioPreferences? Audio { get; init; }
    public int LyricsOffsetMs { get; init; }
    public bool LyricsManualOverride { get; init; }
    public SongMetadata Effective(string fallbackTitle)
    {
        var local = Local ?? new();
        var online = Online ?? new();
        static string Text(string? value) => value?.Trim() ?? "";
        static string First(params string?[] values) => values.Select(Text).FirstOrDefault(value => value.Length > 0) ?? "";
        var result = new SongMetadata(
            First(Corrections?.Title, online.Title, local.Title, fallbackTitle),
            Corrections is { } edit ? Text(edit.Artist) : First(online.Artist, local.Artist),
            Corrections is { } correction ? Text(correction.Album) : First(online.Album, local.Album),
            First(online.Publisher, local.Publisher), First(online.Year, local.Year),
            First(local.Lyrics, OnlineLyrics?.PlainText), Text(online.SourceUrl), Text(online.CoverUrl), local.DurationSeconds);

        static bool Same(string left, string right) => string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
        // A correction changes this song's attribution, not the old release's track position.
        // Never transfer numbering or an external identity solely because it was cached before an edit.
        bool artistEdited = Corrections is not null && !Same(result.Artist, First(online.Artist, local.Artist));
        bool albumEdited = Corrections is not null && !Same(result.Album, First(online.Album, local.Album));
        SongMetadata? albumSource = null;
        if (!artistEdited && !albumEdited && result.Album.Length > 0)
        {
            bool localAttribution = local.Artist.Length == 0 || Same(result.Artist, local.Artist);
            if (localAttribution && Same(result.Album, local.Album) && (local.TrackNumber is > 0 || local.DiscNumber is > 0
                || local.AlbumArtist.Length > 0 || local.ExternalIds.Any(id => id.Kind is "release" or "release-group"))) albumSource = local;
            else if (Same(result.Album, online.Album)) albumSource = online;
            else if (localAttribution && Same(result.Album, local.Album)) albumSource = local;
        }
        var identitySource = Same(result.Title, online.Title) && Same(result.Artist, online.Artist) ? online
            : Same(result.Title, local.Title) && Same(result.Artist, local.Artist) ? local : null;
        var artistSource = !artistEdited && Same(result.Artist, local.Artist) && local.ExternalIds.Any(id => id.Kind == "artist") ? local
            : !artistEdited && Same(result.Artist, online.Artist) ? online : null;
        var ids = (identitySource?.ExternalIds ?? []).Where(id => id.Kind is not ("artist" or "release" or "release-group" or "album-artist"))
            .Concat((artistSource?.ExternalIds ?? []).Where(id => id.Kind == "artist"))
            .Concat((albumSource?.ExternalIds ?? []).Where(id => id.Kind is "release" or "release-group" or "album-artist"))
            .Distinct().ToArray();
        if (ReferenceEquals(albumSource, local) && Same(result.Album, online.Album) && Same(result.Artist, online.Artist))
        {
            // Only explicit structured release identities can enrich local membership.
            // Automatic descriptive candidates deliberately never supply these identities.
            var accepted = online.ExternalIds.Where(id => id.Kind is "release" or "release-group" or "album-artist")
                .Where(id => !ids.Any(old => old.Provider == id.Provider && old.Kind == id.Kind && old.Value != id.Value));
            ids = ids.Concat(accepted).Distinct().ToArray();
        }
        var creditSource = !artistEdited && Same(result.Artist, local.Artist) && local.ArtistCredits.Any(credit => credit.Role == "performer") ? local
            : !artistEdited && Same(result.Artist, online.Artist) ? online : null;
        // Composer tags belong to the recording even if online performer spelling wins.
        var credits = (creditSource?.ArtistCredits ?? []).Where(credit => credit.Role != "composer")
            .Concat(local.ArtistCredits.Where(credit => credit.Role == "composer"))
            .Where(credit => !string.IsNullOrWhiteSpace(credit.Name)).ToList();
        bool sameArtist = Same(result.Artist, online.Artist);
        if (!artistEdited && (sameArtist || string.IsNullOrWhiteSpace(online.Artist)))
        {
            // A composer-only enrichment may carry no performer field.
            var supplemental = online.ArtistCredits.Where(credit => !string.IsNullOrWhiteSpace(credit.Name)
                && (sameArtist ? credit.Role != "performer" : credit.Role == "composer"));
            foreach (var credit in supplemental)
                if (!credits.Any(old => Same(old.Name, credit.Name) && old.Role == credit.Role
                    && !(old.ExternalIds ?? []).Any(prior => (credit.ExternalIds ?? []).Any(next =>
                        prior.Provider == next.Provider && prior.Kind == next.Kind && prior.Value != next.Value)))) credits.Add(credit);
            for (int i = 0; i < credits.Count; i++)
            {
                var credit = credits[i];
                if (!sameArtist && credit.Role != "composer") continue;
                var matching = online.ArtistCredits.Where(other => Same(other.Name, credit.Name) && other.Role == credit.Role).ToArray();
                if (matching.Length != 1) continue;
                var prior = credit.ExternalIds ?? [];
                var accepted = (matching[0].ExternalIds ?? []).Where(id => !prior.Any(old => old.Provider == id.Provider
                    && old.Kind == id.Kind && old.Value != id.Value));
                credits[i] = credit with { ExternalIds = prior.Concat(accepted).Distinct().ToArray() };
            }
        }
        if (!credits.Any(credit => credit.Role == "performer") && result.Artist.Length > 0)
        {
            var performers = ArtistNameSplitter.Split(result.Artist);
            if (performers.Count <= 1)
                credits.Add(new(performers.Count == 1 ? performers[0] : result.Artist, ExternalIds: ids.Where(id => id.Kind == "artist").ToArray()));
            else
                foreach (string performer in performers)
                    credits.Add(new(performer));
        }
        return result with
        {
            AlbumArtist = albumSource?.AlbumArtist ?? "",
            CoverUrl = albumEdited || artistEdited ? "" : result.CoverUrl,
            DiscNumber = albumSource?.DiscNumber is > 0 ? albumSource.DiscNumber : null,
            TrackNumber = albumSource?.TrackNumber is > 0 ? albumSource.TrackNumber : null,
            ExternalIds = ids, ArtistCredits = credits.ToArray()
        };
    }

    public SongDetails Merge(SongDetails other) => new(Local ?? other.Local, Online ?? other.Online,
        Corrections is null || other.Corrections?.ModifiedAt > Corrections.ModifiedAt ? other.Corrections : Corrections,
        Video ?? other.Video,
        LyricsManualOverride ? OnlineLyrics : other.LyricsManualOverride ? other.OnlineLyrics : OnlineLyrics ?? other.OnlineLyrics,
        Lookup ?? other.Lookup)
    {
        LocalReadKey = LocalReadKey.Length > 0 ? LocalReadKey : other.LocalReadKey,
        LocalResolution = LocalResolution.Length > 0 ? LocalResolution : other.LocalResolution,
        Assets = Assets ?? other.Assets,
        VideoLookup = VideoLookup ?? other.VideoLookup,
        Audio = Audio ?? other.Audio,
        LyricsOffsetMs = LyricsOffsetMs != 0 ? LyricsOffsetMs : other.LyricsOffsetMs,
        LyricsManualOverride = LyricsManualOverride || other.LyricsManualOverride
    };
}
