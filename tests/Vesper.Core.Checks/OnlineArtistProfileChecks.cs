using System.Net;
using System.Text;
using Vesper.Core;

internal static class OnlineArtistProfileChecks
{
    private const string ArtistId = "00000000-0000-0000-0000-000000000001";
    private const string ComposerId = "00000000-0000-0000-0000-000000000002";
    private const string RecordingId = "00000000-0000-0000-0000-000000000003";
    private const string WorkId = "00000000-0000-0000-0000-000000000004";

    public static async Task RunAsync(Action<bool, string> check)
    {
        using var handler = new Handler();
        using var http = new HttpClient(handler);
        var musicBrainz = new MusicBrainzClient(http);
        var profiles = new ArtistProfileClient(http, musicBrainz);
        check(await profiles.GetAsync(new("musicbrainz", "artist", "not-an-id")) is null
            && await profiles.GetAsync(new("musicbrainz", "recording", RecordingId)) is null && handler.Requests.Count == 0,
            "艺人资料只查询已确认的艺人外部身份，无可靠 ID 不凭名称猜测");
        var profile = await profiles.GetAsync(new("musicbrainz", "artist", ArtistId));
        check(profile is { Name: "测试歌手", Description: "中文简介" }
            && profile.ImageUrl == "https://upload.wikimedia.org/test/512px-profile.jpg"
            && profile.SourceUrl == "https://www.wikidata.org/wiki/Q123"
            && profile.ImageSourceUrl.Contains("commons.wikimedia.org/wiki/File:"),
            "精确艺人身份沿 Wikidata 关系读取中文简介及图片并保留资料与图片出处");
        check(handler.Requests.Any(uri => uri.Host == "commons.wikimedia.org"
            && uri.Query.Contains("iiurlwidth=1600") && uri.Query.Contains("iiurlheight=1600")
            && Uri.UnescapeDataString(uri.Query).Contains("Preferred.jpg")),
            "艺人照片选择非弃用的优先 P18 图片，仅请求限尺寸缩略图");
        handler.ThumbnailHost = "thumb.wikimedia.org";
        profile = await profiles.GetAsync(new("musicbrainz", "artist", ArtistId));
        check(profile?.ImageUrl == "https://thumb.wikimedia.org/test/512px-profile.jpg"
            && ArtworkDiskCache.IsAllowed(new Uri(profile.ImageUrl)) && profile.ImageSourceUrl.Contains("commons.wikimedia.org/wiki/File:"),
            "Commons 新缩略图 CDN 被资料解析和图片缓存共同接纳，仍保留文件出处");
        handler.ThumbnailHost = "thumb.wikimedia.org.example.com";
        profile = await profiles.GetAsync(new("musicbrainz", "artist", ArtistId));
        check(profile?.ImageUrl == "" && profile.Description == "中文简介",
            "Commons 返回相似未知域名时拒绝图片，但保留已确认身份与简介");
        handler.ThumbnailHost = "upload.wikimedia.org";
        handler.WithLogo = true;
        profile = await profiles.GetAsync(new("musicbrainz", "artist", ArtistId));
        check(profile?.LogoUrl == "https://upload.wikimedia.org/test/512px-logo.png"
            && profile.ImageUrl == "https://upload.wikimedia.org/test/512px-profile.jpg"
            && profile.LogoSourceUrl.Contains("Logo.png"),
            "艺人 Logo 按已确认身份的 P154 关系单独获取，不替换艺人页照片并保留出处");
        handler.WithLogo = false;
        var deezer = await profiles.GetAsync(new("deezer", "artist", "42"));
        check(deezer?.ImageUrl == "https://cdn-images.dzcdn.net/artist/1000x1000.jpg"
            && deezer.SourceUrl == "https://www.deezer.com/artist/42",
            "备用资料源优先选用高清 picture_xl 并按精确艺人 ID 取得图片，不查询同名候选");
        handler.UseLinkedDeezer = true;
        var linked = await profiles.GetAsync(new("musicbrainz", "artist", ArtistId));
        check(linked is { Description: "中文简介" }
            && linked.ImageUrl == "https://cdn-images.dzcdn.net/artist/1000x1000.jpg"
            && linked.ImageSourceUrl == "https://www.deezer.com/artist/42",
            "MusicBrainz 挂有官方 Deezer 关系时优先采用高清 Deezer 肖像，同时保留 Wikidata 中文简介");
        var excluded = await profiles.GetAsync(new("musicbrainz", "artist", ArtistId),
            ["https://cdn-images.dzcdn.net/artist/1000x1000.jpg", "https://upload.wikimedia.org/test/512px-profile.jpg"]);
        check(excluded is { ImageUrl: "https://upload.wikimedia.org/test/512px-portrait.jpg" },
            "重新选图传入排除集时跳过已用图片并优先选择肖像图而非现场远景图");
        handler.UseLinkedDeezer = false;
        handler.LinkedDeezerUrl = "https://notdeezer.com/artist/12345";
        int beforeSpoofedDeezer = handler.Requests.Count;
        var spoofedDeezer = await profiles.GetAsync(new("musicbrainz", "artist", ArtistId));
        check(spoofedDeezer is { ImageUrl: "https://upload.wikimedia.org/test/512px-profile.jpg" }
            && !handler.Requests.Skip(beforeSpoofedDeezer).Any(uri => uri.Host == "api.deezer.com"),
            "MusicBrainz 外部关系指向相似域名 notdeezer.com 时按主机边界忽略，不触发 Deezer API 请求");
        handler.LinkedDeezerUrl = "https://deezer.com/artist/12345";
        int beforeApexDeezer = handler.Requests.Count;
        var apexDeezer = await profiles.GetAsync(new("musicbrainz", "artist", ArtistId));
        check(apexDeezer is { ImageUrl: "https://cdn-images.dzcdn.net/artist/1000x1000.jpg", ImageSourceUrl: "https://www.deezer.com/artist/12345" }
            && handler.Requests.Skip(beforeApexDeezer).Any(uri => uri.Host == "api.deezer.com" && uri.AbsolutePath == "/artist/12345"),
            "MusicBrainz 外部关系指向根域名 deezer.com 时正常匹配并拉取 Deezer 资料");
        handler.LinkedDeezerUrl = "https://www.deezer.com/artist/12345";
        int beforeSubDeezer = handler.Requests.Count;
        var subDeezer = await profiles.GetAsync(new("musicbrainz", "artist", ArtistId));
        check(subDeezer is { ImageUrl: "https://cdn-images.dzcdn.net/artist/1000x1000.jpg", ImageSourceUrl: "https://www.deezer.com/artist/12345" }
            && handler.Requests.Skip(beforeSubDeezer).Any(uri => uri.Host == "api.deezer.com" && uri.AbsolutePath == "/artist/12345"),
            "MusicBrainz 外部关系指向子域名 www.deezer.com 时正常匹配并拉取 Deezer 资料");
        handler.LinkedDeezerUrl = null;
        handler.ArtistTypeField = "Person";
        var solo = await profiles.GetAsync(new("musicbrainz", "artist", ArtistId));
        check(solo is { ArtistType: "Person", IsSoloLike: true, IsGroupLike: false },
            "MusicBrainz Person 类型正确解析为单人歌手");
        handler.ArtistTypeField = "Group";
        var groupProfile = await profiles.GetAsync(new("musicbrainz", "artist", ArtistId),
            ["https://upload.wikimedia.org/test/512px-profile.jpg"]);
        check(groupProfile is { ArtistType: "Group", IsGroupLike: true, IsSoloLike: false }
            && groupProfile.ImageUrl == "https://upload.wikimedia.org/test/512px-live.jpg",
            "MusicBrainz Group 类型解析为乐队团体并在排除原图后优先选择高清宽幅横图");
        handler.ArtistTypeField = "";
        handler.WikidataInstanceId = "Q215380";
        var inferredGroup = await profiles.GetAsync(new("musicbrainz", "artist", ArtistId));
        check(inferredGroup is { ArtistType: "Group", IsGroupLike: true },
            "MusicBrainz 缺失 type 时沿 Wikidata P31 正确补判为音乐团体");
        handler.WikidataInstanceId = "";

        // NetEase artist profile + team type inference
        var netease = await profiles.GetAsync(new("netease", "artist", "12487174"));
        check(netease is { Name: "HOYO-MiX", ArtistType: "Group", IsGroupLike: true }
            && netease.ImageUrl == "https://p1.music.126.net/hoyomix-banner.jpg"
            && ArtworkDiskCache.IsAllowed(new Uri(netease.ImageUrl))
            && netease.SourceUrl == "https://music.163.com/artist?id=12487174",
            "网易云艺人资料解析真实头像与团队类型，并保留出处链接");

        // VocaDB artist profile + Producer type inference
        var vocadb = await profiles.GetAsync(new("vocadb", "artist", "144555"));
        check(vocadb is { Name: "東京真中", ArtistType: "Person", IsSoloLike: true }
            && vocadb.ImageUrl == "https://static.vocadb.net/img/Artist/mainOrig/144555-11.jpg"
            && ArtworkDiskCache.IsAllowed(new Uri(vocadb.ImageUrl))
            && vocadb.SourceUrl == "https://vocadb.net/Ar/144555",
            "VocaDB 艺人资料解析 P主类型与官方头像并被磁盘缓存接纳");

        // Multi-source exact name discovery + cross-source exclusion fallback
        var discoveredNetease = await profiles.DiscoverByNameAsync("HOYO-MiX", null);
        check(discoveredNetease is { Identity: { Provider: "netease", Value: "12487174" }, Profile.IsGroupLike: true },
            "无外部 ID 艺人按精确规范化名优先命中网易云并保留团队类型");

        var discoveredVoca = await profiles.DiscoverByNameAsync("東京真中",
            ["https://p1.music.126.net/manaka.jpg", "https://p1.music.126.net/manaka-sq.jpg"]);
        check(discoveredVoca is { Identity: { Provider: "vocadb", Value: "144555" }, Profile.ImageUrl: "https://static.vocadb.net/img/Artist/mainOrig/144555-11.jpg" },
            "排除网易云已有图片后，精确名发现自动切换到 VocaDB 图源");

        var missingDiscovery = await profiles.DiscoverByNameAsync("完全不存在的测试艺人", null);
        check(missingDiscovery is null, "模糊或未知名称不误绑其他艺人资料");
        var credits = await musicBrainz.GetRecordingCreditsAsync(RecordingId);
        check(credits.Count == 2 && credits.Single(credit => credit.Role == "performer").Name == "测试歌手"
            && credits.Single(credit => credit.Role == "composer").ExternalIds?.Single().Value == ComposerId
            && handler.Requests.Count(uri => uri.AbsolutePath.Contains("/work/")) == 1,
            "作曲家按录音与作品关系取得并去重，演唱者和作曲角色独立保存");
        handler.MismatchedIdentity = true;
        bool rejected = false;
        try { await profiles.GetAsync(new("musicbrainz", "artist", ArtistId)); }
        catch (InvalidDataException) { rejected = true; }
        check(rejected, "艺人资料响应身份不一致时拒绝绑定图片和简介");
        handler.MismatchedIdentity = false;
        handler.Oversized = true;
        rejected = false;
        try { await profiles.GetAsync(new("deezer", "artist", "42")); }
        catch (InvalidDataException) { rejected = true; }
        check(rejected, "后台艺人响应超过两 MiB 时提前停止，避免无界 JSON 缓冲");
        handler.Oversized = false;
        handler.NoThumbnail = true;
        profile = await profiles.GetAsync(new("musicbrainz", "artist", ArtistId));
        check(profile?.ImageUrl == "" && profile.Description == "中文简介",
            "无缩略图时保留简介，不回退下载无界原始照片");
        handler.FailRecording = true;
        int requestsBeforeMetadata = handler.Requests.Count;
        var metadata = await musicBrainz.GetMetadataAsync(new(RecordingId, "", "测试歌曲", "测试歌手", "", "", ""));
        check(metadata.Title == "测试歌曲" && metadata.Artist == "测试歌手" && handler.Requests.Count == requestsBeforeMetadata,
            "前台歌曲资料不额外查询作曲关系，作者资料由后台阶段独立补全");
        bool unavailable = false;
        try { await musicBrainz.GetRecordingCreditsAsync(RecordingId); }
        catch (HttpRequestException) { unavailable = true; }
        check(unavailable, "作曲关系服务失败向后台传播，以便冷却重试而非标记为查无资料");
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        bool stopped = false;
        try { await profiles.GetAsync(new("deezer", "artist", "42"), canceled.Token); }
        catch (OperationCanceledException) { stopped = true; }
        check(stopped, "后台艺人资料查询响应取消，不继续发出请求");

        // Batch B: Domestic fast-source-first hit-and-stop, on-demand overseas fallback, and 404/800 deterministic missing
        var orderedIds = ArtistProfileClient.OrderIdentitiesFastFirst([
            new("musicbrainz", "artist", ArtistId),
            new("deezer", "artist", "42"),
            new("vocadb", "artist", "144555"),
            new("netease", "artist", "12487174")
        ]);
        check(orderedIds.Select(id => id.Provider).SequenceEqual(["netease", "deezer", "vocadb", "musicbrainz"]),
            "艺人外部身份按国内快源优先（网易云 > Deezer > VocaDB > MusicBrainz）排序");

        int beforeFastHit = handler.Requests.Count;
        var fastResolved = await profiles.ResolveFastFirstAsync(
            [new("musicbrainz", "artist", ArtistId), new("netease", "artist", "12487174")],
            artistName: "HOYO-MiX",
            needArtistTypeOrBannerFallback: true);
        var fastRequests = handler.Requests.Skip(beforeFastHit).ToArray();
        check(!fastResolved.IsUnavailable && !fastResolved.UsedOverseasFallback
            && fastResolved.Profile is { Name: "HOYO-MiX", ArtistType: "Group", ImageUrl: "https://p1.music.126.net/hoyomix-banner.jpg" }
            && fastRequests.All(uri => uri.Host == "music.163.com"),
            "艺人资料国内快源网易云命中头像与团体类型即止，不发任何海外 MusicBrainz/Wikidata/Commons 请求");

        // Netease hit lacks ArtistType: fast mode stops immediately; banner/type fallback enriches from MusicBrainz on demand
        int beforeNoTypeFast = handler.Requests.Count;
        var noTypeFast = await profiles.ResolveFastFirstAsync(
            [new("musicbrainz", "artist", ArtistId), new("netease", "artist", "9999")],
            artistName: "星尘样本",
            needArtistTypeOrBannerFallback: false);
        check(!noTypeFast.UsedOverseasFallback && noTypeFast.Profile is { ImageUrl: "https://p1.music.126.net/notype.jpg", ArtistType: "" }
            && handler.Requests.Skip(beforeNoTypeFast).All(uri => uri.Host == "music.163.com"),
            "后台快车道仅需头像时网易云有图即止，不因缺团体类型额外等待海外源");

        handler.ArtistTypeField = "Group";
        int beforeTypeFallback = handler.Requests.Count;
        var enrichedWithType = await profiles.ResolveFastFirstAsync(
            [new("musicbrainz", "artist", ArtistId), new("netease", "artist", "9999")],
            artistName: "星尘样本",
            needArtistTypeOrBannerFallback: true);
        handler.ArtistTypeField = "";
        check(enrichedWithType.UsedOverseasFallback
            && enrichedWithType.Profile is { ArtistType: "Group", IsGroupLike: true }
            && handler.Requests.Skip(beforeTypeFallback).Any(uri => uri.Host == "musicbrainz.org"),
            "艺人页需要补判团体/个人类型或横栏合照时，网易云缺失该字段才按需顺延调用海外源补齐");

        // Deterministic 404 / Deezer code 800 returns null (missing), never throws transient Unavailable
        handler.NotFoundArtist = true;
        var missingMb = await profiles.GetAsync(new("musicbrainz", "artist", ArtistId));
        var missingDeezer = await profiles.GetAsync(new("deezer", "artist", "42"));
        var resolvedMissing = await profiles.ResolveFastFirstAsync([new("deezer", "artist", "42"), new("musicbrainz", "artist", ArtistId)]);
        handler.NotFoundArtist = false;
        check(missingMb is null && missingDeezer is null
            && resolvedMissing is { Profile: null, IsUnavailable: false },
            "艺人接口返回 HTTP 404 或 Deezer 800 无数据时识别为确定性缺失，不误判为瞬时网络故障");
    }

    private sealed class Handler : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        public bool MismatchedIdentity, Oversized, NoThumbnail, FailRecording, WithLogo, UseLinkedDeezer, NotFoundArtist;
        public string ThumbnailHost = "upload.wikimedia.org";
        public string? LinkedDeezerUrl;
        public string ArtistTypeField = "";
        public string WikidataInstanceId = "";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!; Requests.Add(uri);
            if (NotFoundArtist && uri.Host == "musicbrainz.org")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (NotFoundArtist && uri.Host == "api.deezer.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("""{"error":{"type":"DataException","message":"no data","code":800}}""", Encoding.UTF8, "application/json") });
            if (FailRecording && uri.AbsolutePath.Contains("/recording/"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            string wikidataJson = """{"entities":{"Q123":{"descriptions":{"en":{"value":"English description"},"zh-hans":{"value":"中文简介"}},"claims":{"P18":[{"rank":"deprecated","mainsnak":{"snaktype":"value","datavalue":{"value":"Deprecated.jpg"}}},{"rank":"normal","mainsnak":{"snaktype":"value","datavalue":{"value":"Live_concert_stage.jpg"}}},{"rank":"normal","mainsnak":{"snaktype":"value","datavalue":{"value":"Singer_portrait.jpg"}}},{"rank":"preferred","mainsnak":{"snaktype":"value","datavalue":{"value":"Preferred.jpg"}}}]}}}}""";
            string commonsQuery = Uri.UnescapeDataString(uri.Query);
            string commonsBody = NoThumbnail
                ? """{"query":{"pages":[{"imageinfo":[{"url":"https://upload.wikimedia.org/huge-original.jpg"}]}]}}"""
                : commonsQuery.Contains("File:Singer_portrait.jpg")
                    ? """{"query":{"pages":[{"imageinfo":[{"width":900,"height":1100,"thumburl":"https://THUMBNAIL_HOST/test/512px-portrait.jpg"}]}]}}""".Replace("THUMBNAIL_HOST", ThumbnailHost)
                    : commonsQuery.Contains("File:Live_concert_stage.jpg")
                        ? """{"query":{"pages":[{"imageinfo":[{"width":1600,"height":700,"thumburl":"https://THUMBNAIL_HOST/test/512px-live.jpg"}]}]}}""".Replace("THUMBNAIL_HOST", ThumbnailHost)
                        : """{"query":{"pages":[{"imageinfo":[{"thumburl":"https://THUMBNAIL_HOST/test/512px-profile.jpg","descriptionurl":"https://commons.wikimedia.org/wiki/File:Preferred.jpg"}]}]}}""".Replace("THUMBNAIL_HOST", ThumbnailHost);
            string body = uri.Host switch
            {
                "www.wikidata.org" => wikidataJson,
                "commons.wikimedia.org" => commonsBody,
                "api.deezer.com" when uri.AbsolutePath.Contains("/search/artist") => """{"data":[]}""",
                "api.deezer.com" when uri.AbsolutePath.EndsWith("/artist/12345", StringComparison.Ordinal) => """{"id":12345,"name":"测试歌手","picture_xl":"https://cdn-images.dzcdn.net/artist/1000x1000.jpg","picture_big":"https://cdn-images.dzcdn.net/artist/500x500.jpg"}""",
                "api.deezer.com" => """{"id":42,"name":"测试歌手","picture_xl":"https://cdn-images.dzcdn.net/artist/1000x1000.jpg","picture_big":"https://cdn-images.dzcdn.net/artist/500x500.jpg"}""",
                "music.163.com" when uri.AbsolutePath.Contains("/cloudsearch/pc") => Uri.UnescapeDataString(uri.Query).Contains("HOYO-MiX")
                    ? """{"code":200,"result":{"artists":[{"id":12487174,"name":"HOYO-MiX"}]}}"""
                    : Uri.UnescapeDataString(uri.Query).Contains("東京真中")
                        ? """{"code":200,"result":{"artists":[{"id":61230613,"name":"東京真中"}]}}"""
                        : """{"code":200,"result":{"artists":[]}}""",
                "music.163.com" when uri.AbsolutePath.Contains("/v1/artist/12487174") => """{"code":200,"artist":{"id":12487174,"name":"HOYO-MiX","briefDesc":"HOYO-MiX，原创音乐团队。","picUrl":"http://p1.music.126.net/hoyomix-banner.jpg","img1v1Url":"http://p1.music.126.net/hoyomix-sq.jpg"}}""",
                "music.163.com" when uri.AbsolutePath.Contains("/v1/artist/61230613") => """{"code":200,"artist":{"id":61230613,"name":"東京真中","briefDesc":"日本独立音乐人。","picUrl":"https://p1.music.126.net/manaka.jpg","img1v1Url":"https://p1.music.126.net/manaka-sq.jpg"}}""",
                "music.163.com" when uri.AbsolutePath.Contains("/v1/artist/9999") => """{"code":200,"artist":{"id":9999,"name":"星尘样本","briefDesc":"","picUrl":"https://p1.music.126.net/notype.jpg"}}""",
                "vocadb.net" when uri.AbsolutePath.Contains("/api/artists/144555") => """{"id":144555,"name":"東京真中","artistType":"Producer","description":"Vocaloid P","mainPicture":{"urlOriginal":"https://static.vocadb.net/img/Artist/mainOrig/144555-11.jpg","urlThumb":"https://static.vocadb.net/img/Artist/mainThumb/144555-11.jpg"}}""",
                "vocadb.net" => Uri.UnescapeDataString(uri.Query).Contains("東京真中")
                    ? """{"items":[{"id":144555,"name":"東京真中","artistType":"Producer","description":"Vocaloid P","mainPicture":{"urlOriginal":"https://static.vocadb.net/img/Artist/mainOrig/144555-11.jpg"}}]}"""
                    : """{"items":[]}""",
                _ when uri.AbsolutePath.Contains("/work/") => $$$$"""{"id":"{{{{WorkId}}}}","relations":[{"target-type":"artist","type":"composer","artist":{"id":"{{{{ComposerId}}}}","name":"测试作曲家"}},{"target-type":"artist","type":"composer","artist":{"id":"{{{{ComposerId}}}}","name":"测试作曲家"}},{"target-type":"artist","type":"lyricist","artist":{"id":"{{{{ArtistId}}}}","name":"测试词作者"}}]}""",
                _ when uri.AbsolutePath.Contains("/recording/") => $$$$"""{"id":"{{{{RecordingId}}}}","artist-credit":[{"name":"测试歌手","artist":{"id":"{{{{ArtistId}}}}","name":"测试歌手"}}],"relations":[{"target-type":"work","type":"performance","work":{"id":"{{{{WorkId}}}}"}},{"target-type":"work","type":"performance","work":{"id":"{{{{WorkId}}}}"}}]}""",
                _ => (LinkedDeezerUrl ?? (UseLinkedDeezer ? "https://www.deezer.com/artist/42" : null)) is { Length: > 0 } deezerUrl
                    ? $$$$"""{"id":"{{{{(MismatchedIdentity ? ComposerId : ArtistId)}}}}","name":"测试歌手","disambiguation":"简短介绍","relations":[{"target-type":"url","type":"wikidata","url":{"resource":"https://www.wikidata.org/wiki/Q123"}},{"target-type":"url","type":"streaming","url":{"resource":"{{{{deezerUrl}}}}"}}]}"""
                    : $$$$"""{"id":"{{{{(MismatchedIdentity ? ComposerId : ArtistId)}}}}","name":"测试歌手","disambiguation":"简短介绍","relations":[{"target-type":"url","type":"wikidata","url":{"resource":"https://www.wikidata.org/wiki/Q123"}}]}"""
            };
            if (uri.Host == "www.wikidata.org" && (WithLogo || WikidataInstanceId.Length > 0))
            {
                var data = System.Text.Json.Nodes.JsonNode.Parse(body)!;
                if (WithLogo)
                    data["entities"]!["Q123"]!["claims"]!["P154"] = System.Text.Json.Nodes.JsonNode.Parse("""[{"rank":"preferred","mainsnak":{"snaktype":"value","datavalue":{"value":"Logo.png"}}}]""");
                if (WikidataInstanceId.Length > 0)
                    data["entities"]!["Q123"]!["claims"]!["P31"] = System.Text.Json.Nodes.JsonNode.Parse("[{\"rank\":\"normal\",\"mainsnak\":{\"snaktype\":\"value\",\"datavalue\":{\"value\":{\"id\":\"" + WikidataInstanceId + "\"}}}}]");
                body = data.ToJsonString();
            }
            if (uri.Host == "musicbrainz.org" && ArtistTypeField.Length > 0 && uri.AbsolutePath.Contains("/artist/"))
            {
                var mb = System.Text.Json.Nodes.JsonNode.Parse(body)!;
                mb["type"] = ArtistTypeField;
                body = mb.ToJsonString();
            }
            if (uri.Host == "commons.wikimedia.org" && Uri.UnescapeDataString(uri.Query).Contains("File:Logo.png"))
                body = body.Replace("512px-profile.jpg", "512px-logo.png");
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (Oversized) response.Content.Headers.ContentLength = 3 * 1024 * 1024;
            return Task.FromResult(response);
        }
    }
}
