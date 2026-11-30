using Vesper.Core;

internal static class ArtistNameSplitterChecks
{
    public static void Run(Action<bool, string> check)
    {
        // Protected slash band names & single artists must NOT be split
        foreach (string single in new[]
        {
            "AC/DC", "ac/dc", "K/DA", "22/7", "S/mileage", "M/A/R/R/S",
            "Fate/stay night", "Simon & Garfunkel", "Tyler, The Creator", "HOYO-MiX"
        })
        {
            var result = ArtistNameSplitter.Split(single);
            check(result.Count == 1 && string.Equals(result[0], single, StringComparison.OrdinalIgnoreCase),
                $"受保护艺人名 {single} 不被误拆");
        }

        // High-confidence & tight multi-artist collaborations SHOULD be split
        check(ArtistNameSplitter.Split("塞壬唱片-MSR / Forts").SequenceEqual(["塞壬唱片-MSR", "Forts"]),
            "带空格斜杠合作署名拆分为两位独立艺人");
        check(ArtistNameSplitter.Split("AC/DC / Metallica").SequenceEqual(["AC/DC", "Metallica"]),
            "含受保护乐队名的空格斜杠合作仍各自完整拆分");
        check(ArtistNameSplitter.Split("塞壬唱片-MSR/Forts").SequenceEqual(["塞壬唱片-MSR", "Forts"]),
            "含中文的紧邻斜杠合作拆分为两位独立艺人");
        check(ArtistNameSplitter.Split("HOYO-MiX/陈致逸").SequenceEqual(["HOYO-MiX", "陈致逸"]),
            "中西混合紧邻斜杠合作拆分为两位独立艺人");
        check(ArtistNameSplitter.Split("周杰伦、费玉清").SequenceEqual(["周杰伦", "费玉清"]),
            "顿号分隔合作拆分为两位独立艺人");
        check(ArtistNameSplitter.Split("RADWIMPS feat. 十明").SequenceEqual(["RADWIMPS", "十明"]),
            "feat. 合作署名拆分为两位独立艺人");
        check(ArtistNameSplitter.Split("Linkin Park/Jay-Z").SequenceEqual(["Linkin Park", "Jay-Z"]),
            "多词英文紧邻斜杠合作拆分为两位独立艺人");

        // SongDetails.Effective splits pure-text multi-artist credits and keeps AlbumArtist from creating a merged artist
        var collabDetails = new SongDetails(Local: new("合作歌", "塞壬唱片-MSR / Forts", "明日方舟原声")
        {
            AlbumArtist = "塞壬唱片-MSR / Forts"
        }).Effective("合作歌");
        check(collabDetails.ArtistCredits.Select(c => c.Name).SequenceEqual(["塞壬唱片-MSR", "Forts"]),
            "SongDetails.Effective 对纯文本合作艺人自动生成多位独立 performer 署名");

        var catalog = new LibraryCatalog();
        var lib = new LibraryState
        {
            Songs = [new("s1", "合作歌", ["a.mp3"])],
            Details =
            {
                ["s1"] = new(Local: new("合作歌", "塞壬唱片-MSR / Forts", "明日方舟原声")
                {
                    AlbumArtist = "塞壬唱片-MSR / Forts"
                })
            }
        };
        catalog.Reconcile(lib);
        check(catalog.Artists.Select(a => a.Name).OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(["Forts", "塞壬唱片-MSR"])
            && catalog.Albums.Single().ArtistId == catalog.Artists.Single(a => a.Name == "塞壬唱片-MSR").Id,
            "LibraryCatalog 对合作曲不把 AlbumArtist 误建为拼接假艺人，主艺人关联到首位拆分艺人");
    }
}
