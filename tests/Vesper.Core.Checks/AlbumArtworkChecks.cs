using Vesper.Core;

internal static class AlbumArtworkChecks
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        const string coverA = "https://p1.music.126.net/persisted-album-a.jpg";
        const string coverB = "https://cdn-images.dzcdn.net/another-track-release-b.jpg";
        var album = new CatalogAlbum("album:stable", "Album", "Singer") { CoverUrl = coverA };
        AlbumArtworkCandidate[] candidates = [new("second", "local-b", true), new("first", "local-a", true)];
        var selected = AlbumArtwork.Choose(album, candidates);
        check(selected?.CoverUrl == coverA && selected.SongId.Length == 0,
            "专辑封面取持久专辑图片，不从已加载歌曲或其他发行版本中重新选择");
        check(AlbumArtwork.Choose(album, candidates.Reverse()) == selected
            && AlbumArtwork.Choose(album, []) == selected,
            "歌曲加载顺序、排序及当前筛选变化不替换已有专辑封面");
        check(AlbumArtwork.Choose(album with { Name = "Renamed Album", Artist = "Renamed Singer" }, candidates) == selected,
            "专辑或艺人显示名称变化不使同一图片身份失效");
        check(AlbumArtwork.Choose(album with { CoverUrl = coverB }, candidates)?.Key != selected!.Key,
            "明确替换专辑权威图片时才创建新的图片身份");

        var localAlbum = album with { CoverUrl = "" };
        var local = AlbumArtwork.Choose(localAlbum, candidates);
        check(local?.SongId == "first" && AlbumArtwork.Choose(localAlbum, candidates.Reverse()) == local,
            "无联网专辑图时固定按SongId选本地内嵌来源，不按标题或完成先后跳图");
        check(AlbumArtwork.Choose(localAlbum, [new("first", "changed-file", true), candidates[0]])?.Key != local!.Key,
            "本地来源文件身份改变会使旧排队图片失效");
        check(AlbumArtwork.Choose(localAlbum, [new("first", "video", false), candidates[0]])?.SongId == "second"
            && AlbumArtwork.Choose(localAlbum, [new("first", "video", false)]) is null,
            "本地回退只选择可读取内嵌图的音频来源，不用视频帧冒充专辑图");

        var state = new LibraryState
        {
            Songs = [new("a", "First", []), new("b", "Second", [])],
            Details = new()
            {
                ["a"] = new(Online: new("First", "Singer", "Album", CoverUrl: coverA)),
                ["b"] = new(Online: new("Second", "Singer", "Album", CoverUrl: coverB))
            }
        };
        state.Catalog.Reconcile(state);
        var original = state.Catalog.GetSongAlbum("a")!;
        state.Songs.Reverse();
        state.Details["a"] = state.Details["a"] with
        { Online = state.Details["a"].Online! with { CoverUrl = "https://p1.music.126.net/later-result-c.jpg" } };
        state.Catalog.Reconcile(state);
        check(state.Catalog.GetSongAlbum("a") is { } retained && retained.Id == original.Id && retained.CoverUrl == coverA,
            "其他歌曲或后到资料带来不同封面时，已接纳的专辑图片保持不变");
        var store = new LibraryStore(Path.Combine(root, "stable-album-artwork.json"));
        await store.SaveAsync(state);
        var restored = await store.LoadAsync();
        restored.Catalog.Reconcile(restored);
        var restoredAlbum = restored.Catalog.GetSongAlbum("a")!;
        check(restoredAlbum.Id == original.Id && restoredAlbum.CoverUrl == coverA
            && AlbumArtwork.Choose(restoredAlbum, candidates)?.CoverUrl == coverA,
            "重启保留同一专辑的图片选择，不因扫描顺序或较新曲目结果换图");

        // Batch B: local-first priority, PreferOnlineArtworkOverLocal toggle, and same-album shared cover resolution
        var songWithEmbedded = new AlbumArtworkCandidate("s1", "id-s1", CanReadEmbedded: true)
        {
            CoverUrl = coverA,
            HasConfirmedEmbeddedCover = true,
            LocalAudioPath = "C:\\Music\\track1.flac"
        };
        var untaggedAudio = new AlbumArtworkCandidate("s2", "id-s2", CanReadEmbedded: true)
        {
            HasConfirmedEmbeddedCover = false,
            LocalAudioPath = "C:\\Music\\track2.mp3"
        };
        var mvTrack = new AlbumArtworkCandidate("s3", "id-s3", CanReadEmbedded: false);
        AlbumArtworkCandidate[] albumGroup = [songWithEmbedded, untaggedAudio, mvTrack];

        var localFirstSelf = AlbumArtwork.ResolveForSong(songWithEmbedded, album, albumGroup, preferOnlineOverLocal: false);
        check(localFirstSelf is { IsLocal: true, SongId: "s1", IsSharedFromAlbum: false, LocalAudioPath: "C:\\Music\\track1.flac" },
            "默认本地优先模式：歌曲自身含有效内嵌封面时直接使用本地封面，不联网覆盖");

        var onlinePreferredSelf = AlbumArtwork.ResolveForSong(songWithEmbedded, album, albumGroup, preferOnlineOverLocal: true);
        check(onlinePreferredSelf is { IsRemote: true, CoverUrl: coverA, IsSharedFromAlbum: false },
            "开启在线高清优先开关后允许使用在线高清封面替换本地内嵌图");

        var sharedForMv = AlbumArtwork.ResolveForSong(mvTrack, album with { CoverUrl = "" }, albumGroup, preferOnlineOverLocal: false);
        var sharedForUntagged = AlbumArtwork.ResolveForSong(untaggedAudio, album with { CoverUrl = "" }, albumGroup, preferOnlineOverLocal: false);
        check(sharedForMv is { IsLocal: true, SongId: "s1", IsSharedFromAlbum: true, AlbumId: "album:stable" }
            && sharedForUntagged is { IsLocal: true, SongId: "s1", IsSharedFromAlbum: true }
            && AlbumArtwork.GetNormalizedCacheKey(localFirstSelf!) == AlbumArtwork.GetNormalizedCacheKey(sharedForMv!)
            && AlbumArtwork.GetNormalizedCacheKey(sharedForMv!) == AlbumArtwork.GetNormalizedCacheKey(sharedForUntagged!),
            "同专辑下 MV 或无图单曲自动共享同专辑曲目的有效本地内嵌封面，并命中同一跨视图规范化缓存键");

        var onlineOnlyGroup = new[]
        {
            untaggedAudio with { CoverUrl = "https://coverartarchive.org/release/shared/front-1200" },
            mvTrack
        };
        var sharedOnlineForMv = AlbumArtwork.ResolveForSong(mvTrack, album with { CoverUrl = "" }, onlineOnlyGroup, preferOnlineOverLocal: false);
        check(sharedOnlineForMv is { IsRemote: true, IsSharedFromAlbum: true }
            && AlbumArtwork.GetNormalizedCacheKey(sharedOnlineForMv!) == "url\nhttps://coverartarchive.org/release/shared/front-500",
            "同专辑曲目拥有联网封面时，同专辑无图 MV 可共享该封面并规范化缩略图缓存键");

        var albumLocalFirst = AlbumArtwork.Choose(album, albumGroup, preferOnlineOverLocal: false);
        var albumOnlineFirst = AlbumArtwork.Choose(album, albumGroup, preferOnlineOverLocal: true);
        check(albumLocalFirst is { IsLocal: true, SongId: "s1" } && albumOnlineFirst is { IsRemote: true, CoverUrl: coverA },
            "专辑视图同样遵守本地优先与在线高清优先开关，且自动跳过已确认无封面的音轨");

        var sharedIds = AlbumArtwork.GetSharedAlbumSongIds(state.Catalog, "a");
        check(sharedIds.Count == 2 && sharedIds.Contains("a") && sharedIds.Contains("b"),
            "同专辑歌曲 ID 列表可供列表、详情、专辑与搜索视图联动唤醒回补封面");
    }
}
