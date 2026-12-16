using System.Net;
using System.Text;
using Vesper.Core;

internal static class AdditionalSourceChecks
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        using var handler = new Handler();
        using var http = new HttpClient(handler);
        var sources = new AdditionalSongSources(http, new(http), new(http));
        var metadataTask = sources.SearchMetadata("测试曲目", default);
        var lyricsTask = sources.SearchLyrics("测试曲目", default);
        await Task.WhenAll(metadataTask, lyricsTask);
        var match = (await metadataTask).Single();
        var metadata = await sources.GetMetadata(match, default);
        check(handler.Searches == 1 && metadata.Artist == "测试艺人" && metadata.CoverUrl.StartsWith("https://")
            && metadata.SourceUrl.Contains("music.163.com")
            && handler.OverseasMetadataRequests == 0 && handler.OverseasLyricsRequests == 0 && handler.KugouRequests == 0,
            "国内快源网易云命中即止：资料与歌词共享一次搜索，不触发 MusicBrainz/Deezer/Kugou/LRCLIB 请求");
        var lyrics = LrcLibClient.ToLyrics((await lyricsTask).Single(), 200, "测试曲目.mp3");
        check(lyrics.PlainText == "合成测试文本" && lyrics.SourceUrl.Contains("music.163.com"),
            "主歌词源命中网易云时直接返回并保留实际来源");

        using var thirdHandler = new Handler { Third = true };
        using var thirdHttp = new HttpClient(thirdHandler);
        var third = new AdditionalSongSources(thirdHttp, new(thirdHttp), new(thirdHttp));
        var thirdMetadata = await third.SearchMetadata("测试曲目", default);
        var thirdDetails = await third.GetMetadata(thirdMetadata.Single(), default);
        check(thirdDetails.SourceUrl.Contains("deezer.com")
            && thirdDetails.ArtistCredits.Single().ExternalIds!.Single() == new MusicExternalId("deezer", "artist", "42")
            && thirdHandler.MusicBrainzRequests == 0,
            "网易云故障时顺延海外兜底 Deezer 命中即止，保留精确艺人身份且不再白等 MusicBrainz");
        var thirdLyrics = await third.SearchLyrics("测试曲目", default);
        check(LrcLibClient.ToLyrics(thirdLyrics.Single(), 200, "测试曲目.mp3").PlainText == "合成测试文本"
            && thirdLyrics.Single().SourceUrl.Contains("kugou.com")
            && thirdHandler.OverseasLyricsRequests == 0,
            "网易云歌词不可用时国内第二快源酷狗命中即止，不触发海外 LRCLIB 请求");

        // Foreign / niche song: domestic returns empty -> strictly falls back to overseas sources on demand
        using var foreignHandler = new Handler { DomesticEmpty = true };
        using var foreignHttp = new HttpClient(foreignHandler);
        var foreign = new AdditionalSongSources(foreignHttp, new(foreignHttp), new(foreignHttp));
        var foreignMeta = await foreign.SearchMetadataWithArtist("Foreign Song", "Foreign Band", default);
        var foreignLyrics = await foreign.SearchLyricsWithArtist("Foreign Song", "Foreign Band", default);
        check(foreignMeta.Single().RecordingId == "deezer:99"
            && foreignHandler.OverseasMetadataRequests == 1
            && foreignLyrics.Single().Id == 777
            && foreignHandler.OverseasLyricsRequests == 1,
            "国内快源未收录的外语/小众曲目按需回退海外源 Deezer 与 LRCLIB 补齐");

        // Artist-hint mismatch on Netease must NOT false-stop before overseas fallback
        using var mismatchHandler = new Handler { WrongArtistOnNetease = true };
        using var mismatchHttp = new HttpClient(mismatchHandler);
        var mismatch = new AdditionalSongSources(mismatchHttp, new(mismatchHttp), new(mismatchHttp));
        var queenMatches = await mismatch.SearchMetadataWithArtist("Radio", "Queen", default);
        check(queenMatches.Any(m => m.Artist == "Queen" && m.RecordingId == "deezer:99")
            && mismatchHandler.OverseasMetadataRequests == 1,
            "网易云同名曲目艺人不匹配时不误止步，按需继续海外源查找正确艺人");
    }

    private sealed class Handler : HttpMessageHandler
    {
        public int Searches;
        public int KugouRequests;
        public int MusicBrainzRequests;
        public int OverseasMetadataRequests;
        public int OverseasLyricsRequests;
        public bool Third;
        public bool DomesticEmpty;
        public bool WrongArtistOnNetease;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string host = request.RequestUri!.Host;
            if (host == "musicbrainz.org")
            {
                Interlocked.Increment(ref MusicBrainzRequests);
                Interlocked.Increment(ref OverseasMetadataRequests);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
            if (host == "api.deezer.com")
            {
                Interlocked.Increment(ref OverseasMetadataRequests);
                if (DomesticEmpty)
                    return Json("""{"data":[{"id":99,"title":"Foreign Song","artist":{"id":88,"name":"Foreign Band"},"album":{"id":1,"title":"Foreign Album","cover_xl":"https://cdn-images.dzcdn.net/foreign.jpg"}}]}""");
                if (WrongArtistOnNetease)
                    return Json("""{"data":[{"id":99,"title":"Radio","artist":{"id":88,"name":"Queen"},"album":{"id":1,"title":"The Works","cover_xl":"https://cdn-images.dzcdn.net/queen.jpg"}}]}""");
                if (Third)
                    return Json("""{"data":[{"id":1,"title":"测试曲目","artist":{"id":42,"name":"测试艺人"},"album":{"id":1,"title":"测试专辑","cover_xl":"https://cdn-images.dzcdn.net/test.jpg"}}]}""");
                return Json("""{"data":[]}""");
            }
            if (host == "lrclib.net")
            {
                Interlocked.Increment(ref OverseasLyricsRequests);
                if (DomesticEmpty)
                    return Json("""[{"id":777,"trackName":"Foreign Song","artistName":"Foreign Band","albumName":"Foreign Album","duration":210,"plainLyrics":"Hello overseas","syncedLyrics":"[00:01.00]Hello overseas"}]""");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
            if (host == "lyrics.kugou.com")
            {
                Interlocked.Increment(ref KugouRequests);
                if (DomesticEmpty) return Json("""{"candidates":[]}""");
                if (Third)
                {
                    string body = request.RequestUri.AbsolutePath.Contains("download")
                        ? "{\"content\":\"" + Convert.ToBase64String(Encoding.UTF8.GetBytes("[00:01.00]合成测试文本")) + "\"}"
                        : """{"candidates":[{"id":"9","song":"测试曲目","singer":"测试艺人","duration":200000,"accesskey":"synthetic"}]}""";
                    return Json(body);
                }
                return Json("""{"candidates":[]}""");
            }

            if (request.RequestUri.AbsolutePath.Contains("cloudsearch"))
            {
                Interlocked.Increment(ref Searches);
                if (Third) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                if (DomesticEmpty) return Json("""{"result":{"songs":[]},"code":200}""");
                if (WrongArtistOnNetease)
                    return Json("""{"result":{"songs":[{"id":55,"name":"Radio","ar":[{"name":"完全无关歌手"}],"al":{"id":7,"name":"无关专辑","picUrl":"http://p2.music.126.net/other.jpg"},"dt":200000,"publishTime":1577836800000}]},"code":200}""");
                return Json("""{"result":{"songs":[{"id":42,"name":"测试曲目","ar":[{"name":"测试艺人"}],"al":{"id":7,"name":"测试专辑","picUrl":"http://p2.music.126.net/test.jpg"},"dt":200000,"publishTime":1577836800000}]},"code":200}""");
            }

            return Json("""{"lrc":{"lyric":"[00:01.00]合成测试文本"},"code":200}""");
        }

        private static Task<HttpResponseMessage> Json(string body) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}
