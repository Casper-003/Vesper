using System.ComponentModel;
using System.Runtime.CompilerServices;
using Vesper.Core;

namespace Vesper.App;

public sealed class LibraryDirectoryItem(string path)
{
    public string Path { get; } = path;
    public string Name => System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(Path)) is { Length: > 0 } name ? name : Path;
    public string Availability => Directory.Exists(Path) ? "可用" : "目录不可用";
    public string AvailabilityGlyph => Directory.Exists(Path) ? "\uE73E" : "\uE7BA";
}

public sealed class LibrarySongItem(Song song) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private bool favorite;
    private string resolution = "";
    private string artist = "未知艺人";
    private SongDetails details = new();
    private object? cover;
    private object? thumbnail;
    private bool lookupPending;
    private string displayLyrics = "";
    private SongMetadata? effective;
    private string? artworkIdentity;
    private SongMetadata Effective => effective ??= details.Effective(Song.Title);
    private uint coverColor = 0xFF48545C;
    public uint CoverColor { get => coverColor; set { if (coverColor == value) return; coverColor = value; Notify(); } }
    public Song Song { get; private set; } = song;
    public string Title => Effective.Title;
    public string Artist
    {
        get => ArtistDetail.Length > 0 ? ArtistDetail : artist;
        set { if (artist == value) return; artist = value; Notify(); }
    }
    public string ArtistDetail => Effective.Artist;
    public IReadOnlyList<MusicArtistCredit> Credits => Effective.ArtistCredits;
    public string Album => Effective.Album;
    public string AlbumDisplay => string.IsNullOrWhiteSpace(Album) ? "—" : Album.Trim();
    public string DurationText
    {
        get
        {
            if (DurationSeconds <= 0 || !double.IsFinite(DurationSeconds) || DurationSeconds >= long.MaxValue) return "—";
            long seconds = (long)DurationSeconds;
            return seconds >= 3600
                ? FormattableString.Invariant($"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}")
                : FormattableString.Invariant($"{seconds / 60}:{seconds % 60:00}");
        }
    }
    public string Badge => IsUnavailable ? "不可用" : Resolution;
    public bool HasBadge => Badge.Length > 0;
    public string Publisher => Effective.Publisher;
    public string Year => Effective.Year;
    public string Lyrics => displayLyrics;
    public string SourceUrl => Effective.SourceUrl;
    public string CoverUrl => Effective.CoverUrl;
    internal string ArtworkIdentity => artworkIdentity ??= CoverUrl.Length > 0 ? "url\n" + CoverUrl
        : "local\n" + details.LocalReadKey + "\n" + string.Join('\n', Song.Sources.Select(path => path.ToUpperInvariant()));
    public double DurationSeconds => details.Local?.DurationSeconds ?? 0;
    public string MatchedVideoUrl => details.Video?.Url ?? "";
    public bool HasMatchedVideo => details.Video is not null;
    public bool HasArtist => ArtistDetail.Length > 0;
    public bool HasAlbum => Album.Length > 0;
    public bool HasPublisher => Publisher.Length > 0;
    public bool HasYear => Year.Length > 0;
    public bool HasLyrics => Lyrics.Length > 0;
    public bool HasNoLyrics => !HasLyrics && !LookupPending;
    public bool HasSource => SourceUrl.Length > 0;
    public string SourceLabel => SourceUrl.Contains("musicbrainz.org", StringComparison.OrdinalIgnoreCase) ? "资料来源：MusicBrainz" : SourceUrl.Contains("music.163.com") ? "资料来源：网易云音乐" : SourceUrl.Contains("deezer.com") ? "资料来源：Deezer" : "资料来源：LRCLIB";
    public string LyricsSourceLabel => LyricsSourceUrl.Contains("y.qq.com", StringComparison.OrdinalIgnoreCase) ? "歌词来源：QQ 音乐"
        : LyricsSourceUrl.Contains("music.163.com", StringComparison.OrdinalIgnoreCase) ? "歌词来源：网易云音乐"
        : LyricsSourceUrl.Contains("kugou.com", StringComparison.OrdinalIgnoreCase) ? "歌词来源：酷狗音乐"
        : "歌词来源：LRCLIB";
    public string LyricsSourceUrl => details.OnlineLyrics?.SourceUrl ?? "";
    public bool HasLyricsSource => LyricsSourceUrl.Length > 0;
    public bool LookupPending { get => lookupPending; set { if (lookupPending == value) return; lookupPending = value; Notify(); NotifyLookup(); } }
    public string LookupMessage => LookupPending ? ""
        : details.Lookup is { Metadata: LookupOutcome.NeedsChoice or LookupOutcome.NotFound } ? "歌曲资料未能自动匹配，可手动检索或修改。"
        : details.Lookup is { Metadata: LookupOutcome.Unavailable } ? "资料服务暂不可用，稍后打开时会重试。"
        : details.Lookup is { Lyrics: LookupOutcome.Unavailable } ? "歌词服务暂不可用，稍后打开时会重试。"
        : details.Lookup is { Lyrics: LookupOutcome.NeedsChoice } ? "歌词存在多个匹配，已保留待处理。"
        : "";
    public bool HasLookupMessage => LookupMessage.Length > 0;
    public bool HasNoDetails => !LookupPending && !HasArtist && !HasAlbum && !HasPublisher && !HasYear;
    public object? Cover
    {
        get => cover;
        set
        {
            if (ReferenceEquals(cover, value)) return;
            var previous = ListCover;
            var previousDetail = DetailCover;
            cover = value;
            Notify(); Notify(nameof(HasCover)); Notify(nameof(HasNoCover));
            NotifyListCover(previous);
            NotifyDetailCover(previousDetail);
        }
    }
    // A row thumbnail can be evicted independently of the detail page's full-size cover.
    public object? Thumbnail
    {
        get => thumbnail;
        set
        {
            if (ReferenceEquals(thumbnail, value)) return;
            var previous = ListCover;
            var previousDetail = DetailCover;
            thumbnail = value;
            Notify();
            NotifyListCover(previous);
            NotifyDetailCover(previousDetail);
        }
    }
    public object? ListCover => thumbnail ?? cover;
    public bool HasListCover => ListCover is not null;
    public bool HasNoListCover => !HasListCover;
    public object? DetailCover => cover ?? thumbnail;
    public bool HasDetailCover => DetailCover is not null;
    public bool HasNoDetailCover => !HasDetailCover;
    private void NotifyListCover(object? previous)
    {
        if (ReferenceEquals(previous, ListCover)) return;
        Notify(nameof(ListCover));
        if ((previous is null) != (ListCover is null)) { Notify(nameof(HasListCover)); Notify(nameof(HasNoListCover)); }
    }
    private void NotifyDetailCover(object? previous)
    {
        if (ReferenceEquals(previous, DetailCover)) return;
        Notify(nameof(DetailCover));
        if ((previous is null) != (DetailCover is null)) { Notify(nameof(HasDetailCover)); Notify(nameof(HasNoDetailCover)); }
    }
    internal void InvalidateRenderedArtwork() => InvalidateArtwork();

    private void InvalidateArtwork()
    {
        var previous = ListCover;
        var previousDetail = DetailCover;
        bool hadCover = cover is not null, hadThumbnail = thumbnail is not null;
        cover = thumbnail = null;
        CoverColor = 0xFF48545C;
        if (hadCover) { Notify(nameof(Cover)); Notify(nameof(HasCover)); Notify(nameof(HasNoCover)); }
        if (hadThumbnail) Notify(nameof(Thumbnail));
        NotifyListCover(previous);
        NotifyDetailCover(previousDetail);
        Notify(nameof(ArtworkIdentity));
    }
    public bool HasCover => Cover is not null;
    public bool HasNoCover => !HasCover;
    public void ApplyDetails(SongDetails value)
    {
        if (details == value) return;
        var old = Effective;
        double oldDuration = DurationSeconds;
        string previousArtwork = ArtworkIdentity;
        string oldLyrics = displayLyrics, oldLyricsSource = LyricsSourceUrl, oldMessage = LookupMessage;
        bool oldHasNoDetails = HasNoDetails;
        var oldVideo = details.Video;
        details = value;
        effective = value.Effective(Song.Title);
        artworkIdentity = null;
        if (previousArtwork != ArtworkIdentity) InvalidateArtwork();
        if (old.Lyrics != Effective.Lyrics) displayLyrics = LyricsDisplay.Clean(Effective.Lyrics);
        Changed(old.Title, Title, nameof(Title));
        if (!old.ArtistCredits.SequenceEqual(Credits)) Notify(nameof(Credits));
        Changed(old.Artist, ArtistDetail, nameof(ArtistDetail));
        Changed(old.Artist.Length > 0 ? old.Artist : artist, Artist, nameof(Artist));
        Changed(old.Album, Album, nameof(Album)); Changed(old.Publisher, Publisher, nameof(Publisher));
        Changed(old.Year, Year, nameof(Year)); Changed(oldLyrics, Lyrics, nameof(Lyrics));
        Changed(old.SourceUrl, SourceUrl, nameof(SourceUrl)); Changed(old.CoverUrl, CoverUrl, nameof(CoverUrl));
        Changed(old.Artist.Length > 0, HasArtist, nameof(HasArtist)); Changed(old.Album.Length > 0, HasAlbum, nameof(HasAlbum));
        Changed(old.Publisher.Length > 0, HasPublisher, nameof(HasPublisher)); Changed(old.Year.Length > 0, HasYear, nameof(HasYear));
        Changed(oldLyrics.Length > 0, HasLyrics, nameof(HasLyrics));
        Changed(oldLyrics.Length == 0 && !LookupPending, HasNoLyrics, nameof(HasNoLyrics));
        Changed(old.SourceUrl.Length > 0, HasSource, nameof(HasSource)); Changed(oldHasNoDetails, HasNoDetails, nameof(HasNoDetails));
        if (old.SourceUrl != SourceUrl) Notify(nameof(SourceLabel));
        Changed(oldLyricsSource, LyricsSourceUrl, nameof(LyricsSourceUrl));
        Changed(oldLyricsSource.Length > 0, HasLyricsSource, nameof(HasLyricsSource));
        if (oldLyricsSource != LyricsSourceUrl) Notify(nameof(LyricsSourceLabel));
        Changed(oldDuration, DurationSeconds, nameof(DurationSeconds));
        if (oldDuration != DurationSeconds) Notify(nameof(DurationText));
        if (old.Album != Album) Notify(nameof(AlbumDisplay));
        Changed(oldVideo?.Url ?? "", MatchedVideoUrl, nameof(MatchedVideoUrl));
        Changed(oldVideo is not null, HasMatchedVideo, nameof(HasMatchedVideo));
        Changed(oldMessage, LookupMessage, nameof(LookupMessage));
        Changed(oldMessage.Length > 0, HasLookupMessage, nameof(HasLookupMessage));
    }
    private void Changed<T>(T before, T after, string property)
    { if (!EqualityComparer<T>.Default.Equals(before, after)) Notify(property); }
    private void NotifyLookup() { Notify(nameof(LookupMessage)); Notify(nameof(HasLookupMessage)); Notify(nameof(HasNoDetails)); Notify(nameof(HasNoLyrics)); }
    public string Resolution { get => resolution; set { if (resolution == value) return; resolution = value; Notify(); Notify(nameof(HasResolution)); Notify(nameof(Badge)); Notify(nameof(HasBadge)); } }
    public bool HasResolution => Resolution.Length > 0;
    public bool IsAvailable { get; private set; } = song.Sources.Count > 0;
    public bool IsUnavailable => !IsAvailable;
    public double RowOpacity => IsAvailable ? 1 : 0.5;
    public string UnavailableLabel => IsAvailable ? "" : "文件不可用";
    public bool MetadataLoaded { get; set; }
    public bool MetadataLoading { get; set; }
    public DateTimeOffset MetadataRetryAfter { get; set; }
    public bool IsFavorite
    {
        get => favorite;
        set { if (favorite == value) return; favorite = value; Notify(); Notify(nameof(FavoriteGlyph)); Notify(nameof(FavoriteHint)); }
    }
    public string FavoriteGlyph => IsFavorite ? "\uE735" : "\uE734";
    public string FavoriteHint => IsFavorite ? "取消星标" : "添加星标";
    public void Update(Song song, bool isFavorite, bool available)
    {
        string previousArtwork = ArtworkIdentity;
        bool titleChanged = Song.Title != song.Title;
        bool availabilityChanged = IsAvailable != available;
        if (!Song.Sources.SequenceEqual(song.Sources, StringComparer.OrdinalIgnoreCase)) { MetadataLoaded = false; MetadataRetryAfter = default; }
        Song = song;
        artworkIdentity = null;
        if (titleChanged) effective = null;
        if (previousArtwork != ArtworkIdentity) InvalidateArtwork();
        IsAvailable = available;
        IsFavorite = isFavorite;
        if (titleChanged) Notify(nameof(Title));
        if (availabilityChanged) { Notify(nameof(IsAvailable)); Notify(nameof(IsUnavailable)); Notify(nameof(RowOpacity)); Notify(nameof(UnavailableLabel)); Notify(nameof(Badge)); Notify(nameof(HasBadge)); }
    }
    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}
