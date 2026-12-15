namespace Vesper.Core;

public sealed record AlbumArtworkCandidate(string SongId, string LocalIdentity, bool CanReadEmbedded)
{
    public string CoverUrl { get; init; } = "";
    /// <summary>True when embedded cover is confirmed present, false when confirmed missing, null when unchecked.</summary>
    public bool? HasConfirmedEmbeddedCover { get; init; }
    public string LocalAudioPath { get; init; } = "";
}

public sealed record AlbumArtworkSource(string Key, string CoverUrl = "", string SongId = "", string LocalIdentity = "")
{
    public string AlbumId { get; init; } = "";
    public string LocalAudioPath { get; init; } = "";
    public bool IsSharedFromAlbum { get; init; }
    public bool IsRemote => CoverUrl.Length > 0;
    public bool IsLocal => SongId.Length > 0 && CoverUrl.Length == 0;
}

/// <summary>
/// Deterministic album-wide artwork selection and song cover sharing across list, details, album, and search views.
/// </summary>
public static class AlbumArtwork
{
    public static AlbumArtworkSource? Choose(CatalogAlbum album, IEnumerable<AlbumArtworkCandidate> candidates) =>
        Choose(album, candidates, preferOnlineOverLocal: true);

    public static AlbumArtworkSource? Choose(CatalogAlbum album, IEnumerable<AlbumArtworkCandidate> candidates, bool preferOnlineOverLocal)
    {
        var list = candidates as IReadOnlyList<AlbumArtworkCandidate> ?? candidates.ToArray();
        Uri? albumUrl = TryParseAllowedUrl(album.CoverUrl, out var parsedAlbumUrl) ? parsedAlbumUrl : null;
        Uri? candidateUrl = list
            .Where(c => TryParseAllowedUrl(c.CoverUrl, out _))
            .OrderBy(c => c.SongId, StringComparer.Ordinal)
            .Select(c => new Uri(c.CoverUrl))
            .FirstOrDefault();
        var confirmedLocal = list
            .Where(c => c.CanReadEmbedded && c.HasConfirmedEmbeddedCover == true)
            .OrderBy(c => c.SongId, StringComparer.Ordinal)
            .FirstOrDefault();
        var unconfirmedLocal = list
            .Where(c => c.CanReadEmbedded && c.HasConfirmedEmbeddedCover is null)
            .OrderBy(c => c.SongId, StringComparer.Ordinal)
            .FirstOrDefault();

        if (!preferOnlineOverLocal)
        {
            if (confirmedLocal is not null) return CreateAlbumLocalSource(album.Id, confirmedLocal, shared: false);
            if (albumUrl is not null) return CreateAlbumRemoteSource(album.Id, albumUrl, shared: false);
            if (candidateUrl is not null) return CreateAlbumRemoteSource(album.Id, candidateUrl, shared: false);
            if (unconfirmedLocal is not null) return CreateAlbumLocalSource(album.Id, unconfirmedLocal, shared: false);
            return null;
        }

        if (albumUrl is not null) return CreateAlbumRemoteSource(album.Id, albumUrl, shared: false);
        if (candidateUrl is not null) return CreateAlbumRemoteSource(album.Id, candidateUrl, shared: false);
        if (confirmedLocal is not null) return CreateAlbumLocalSource(album.Id, confirmedLocal, shared: false);
        if (unconfirmedLocal is not null) return CreateAlbumLocalSource(album.Id, unconfirmedLocal, shared: false);
        return null;
    }

    /// <summary>
    /// Resolves the authoritative cover source for an individual song, respecting local-first priority
    /// and sharing any valid cover (local embedded or online) from siblings in the same album.
    /// </summary>
    public static AlbumArtworkSource? ResolveForSong(
        AlbumArtworkCandidate song,
        CatalogAlbum? album,
        IEnumerable<AlbumArtworkCandidate>? albumCandidates,
        bool preferOnlineOverLocal = false)
    {
        string albumId = album?.Id ?? "";
        bool selfConfirmedLocal = song.CanReadEmbedded && song.HasConfirmedEmbeddedCover == true;
        bool selfUnconfirmedLocal = song.CanReadEmbedded && song.HasConfirmedEmbeddedCover is null;
        Uri? selfUrl = TryParseAllowedUrl(song.CoverUrl, out var parsedSelfUrl) ? parsedSelfUrl : null;

        AlbumArtworkCandidate[] siblings = album is null || albumCandidates is null
            ? []
            : albumCandidates.Where(c => !string.Equals(c.SongId, song.SongId, StringComparison.Ordinal)).ToArray();

        Uri? albumUrl = album is not null && TryParseAllowedUrl(album.CoverUrl, out var parsedAlbumUrl) ? parsedAlbumUrl : null;
        Uri? siblingUrl = album is null ? null : siblings
            .Where(c => TryParseAllowedUrl(c.CoverUrl, out _))
            .OrderBy(c => c.SongId, StringComparer.Ordinal)
            .Select(c => new Uri(c.CoverUrl))
            .FirstOrDefault();
        var siblingConfirmedLocal = album is null ? null : siblings
            .Where(c => c.CanReadEmbedded && c.HasConfirmedEmbeddedCover == true)
            .OrderBy(c => c.SongId, StringComparer.Ordinal)
            .FirstOrDefault();
        var siblingUnconfirmedLocal = album is null ? null : siblings
            .Where(c => c.CanReadEmbedded && c.HasConfirmedEmbeddedCover is null)
            .OrderBy(c => c.SongId, StringComparer.Ordinal)
            .FirstOrDefault();

        if (!preferOnlineOverLocal)
        {
            if (selfConfirmedLocal) return CreateSongLocalSource(song, albumId);
            if (selfUnconfirmedLocal) return CreateSongLocalSource(song, albumId);
            if (selfUrl is not null) return CreateSongRemoteSource(selfUrl, albumId);
            if (siblingConfirmedLocal is not null) return CreateAlbumLocalSource(albumId, siblingConfirmedLocal, shared: true);
            if (albumUrl is not null) return CreateAlbumRemoteSource(albumId, albumUrl, shared: true);
            if (siblingUrl is not null) return CreateAlbumRemoteSource(albumId, siblingUrl, shared: true);
            if (siblingUnconfirmedLocal is not null) return CreateAlbumLocalSource(albumId, siblingUnconfirmedLocal, shared: true);
            return null;
        }

        if (selfUrl is not null) return CreateSongRemoteSource(selfUrl, albumId);
        if (albumUrl is not null) return CreateAlbumRemoteSource(albumId, albumUrl, shared: true);
        if (siblingUrl is not null) return CreateAlbumRemoteSource(albumId, siblingUrl, shared: true);
        if (selfConfirmedLocal || selfUnconfirmedLocal) return CreateSongLocalSource(song, albumId);
        if (siblingConfirmedLocal is not null) return CreateAlbumLocalSource(albumId, siblingConfirmedLocal, shared: true);
        if (siblingUnconfirmedLocal is not null) return CreateAlbumLocalSource(albumId, siblingUnconfirmedLocal, shared: true);
        return null;
    }

    public static Uri NormalizeThumbnailUri(Uri url)
    {
        string raw = url.AbsoluteUri;
        if (raw.EndsWith("/front-1200", StringComparison.Ordinal))
            return new Uri(raw[..^4] + "500");
        return url;
    }

    public static string GetNormalizedCacheKey(AlbumArtworkSource source)
    {
        if (source.IsRemote && TryParseAllowedUrl(source.CoverUrl, out var url))
            return "url\n" + NormalizeThumbnailUri(url!).AbsoluteUri;
        if (source.IsLocal)
            return "local\n" + source.SongId + "\n" + source.LocalIdentity;
        return source.Key;
    }

    public static IReadOnlyList<string> GetSharedAlbumSongIds(LibraryCatalog catalog, string songId)
    {
        if (string.IsNullOrWhiteSpace(songId)) return [];
        var album = catalog.GetSongAlbum(songId);
        if (album is null) return [songId];
        return catalog.GetAlbumTracks(album.Id)
            .Select(track => track.SongId)
            .Prepend(songId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static bool TryParseAllowedUrl(string? raw, out Uri? url)
    {
        if (!string.IsNullOrWhiteSpace(raw) && Uri.TryCreate(raw, UriKind.Absolute, out url) && ArtworkDiskCache.IsAllowed(url))
            return true;
        url = null;
        return false;
    }

    private static AlbumArtworkSource CreateAlbumRemoteSource(string albumId, Uri url, bool shared) =>
        new(albumId + "\nurl\n" + url.AbsoluteUri, CoverUrl: url.AbsoluteUri)
        {
            AlbumId = albumId,
            IsSharedFromAlbum = shared
        };

    private static AlbumArtworkSource CreateAlbumLocalSource(string albumId, AlbumArtworkCandidate candidate, bool shared) =>
        new(albumId + "\nlocal\n" + candidate.SongId + "\n" + candidate.LocalIdentity,
            SongId: candidate.SongId, LocalIdentity: candidate.LocalIdentity)
        {
            AlbumId = albumId,
            LocalAudioPath = candidate.LocalAudioPath,
            IsSharedFromAlbum = shared
        };

    private static AlbumArtworkSource CreateSongRemoteSource(Uri url, string albumId) =>
        new("song\nurl\n" + url.AbsoluteUri, CoverUrl: url.AbsoluteUri)
        {
            AlbumId = albumId,
            IsSharedFromAlbum = false
        };

    private static AlbumArtworkSource CreateSongLocalSource(AlbumArtworkCandidate song, string albumId) =>
        new("song\nlocal\n" + song.SongId + "\n" + song.LocalIdentity,
            SongId: song.SongId, LocalIdentity: song.LocalIdentity)
        {
            AlbumId = albumId,
            LocalAudioPath = song.LocalAudioPath,
            IsSharedFromAlbum = false
        };
}
