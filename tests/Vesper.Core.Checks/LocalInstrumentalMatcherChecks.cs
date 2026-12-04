using Vesper.Core;

namespace Vesper.App;

internal static class LocalInstrumentalMatcherChecks
{
    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        check(LocalInstrumentalMatcher.TryExtractBaseStem("夜曲_inst", out string s1) && s1 == "夜曲",
            "识别 _inst 伴奏后缀并还原主曲名");
        check(LocalInstrumentalMatcher.TryExtractBaseStem("夜曲 (伴奏)", out string s2) && s2 == "夜曲",
            "识别 (伴奏) 后缀并还原主曲名");
        check(LocalInstrumentalMatcher.TryExtractBaseStem("夜曲[伴奏]", out string s3) && s3 == "夜曲",
            "识别 [伴奏] 后缀并还原主曲名");
        check(LocalInstrumentalMatcher.TryExtractBaseStem("Song - Instrumental", out string s4) && s4 == "Song",
            "识别 - Instrumental 后缀并还原主曲名");
        check(LocalInstrumentalMatcher.TryExtractBaseStem("Track（纯伴奏）", out string s5) && s5 == "Track",
            "识别全角（纯伴奏）后缀");
        check(!LocalInstrumentalMatcher.TryExtractBaseStem("普通歌曲", out _)
            && !LocalInstrumentalMatcher.TryExtractBaseStem("_inst", out _),
            "无后缀歌曲与纯后缀空歌名不被误判为伴奏附件");

        string dir = Path.Combine(root, "inst-scan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        string mainMp3 = Path.Combine(dir, "星辰大海.mp3");
        string instFlac = Path.Combine(dir, "星辰大海_inst.flac");
        string instParen = Path.Combine(dir, "星辰大海 (伴奏).wav");
        string orphanInst = Path.Combine(dir, "孤立纯伴奏_karaoke.ogg");
        string opusSong = Path.Combine(dir, "新格式测试.opus");

        await File.WriteAllTextAsync(mainMp3, "main audio bytes");
        await File.WriteAllTextAsync(instFlac, "inst flac bytes");
        await File.WriteAllTextAsync(instParen, "inst wav bytes");
        await File.WriteAllTextAsync(orphanInst, "orphan inst bytes");
        await File.WriteAllTextAsync(opusSong, "opus song bytes");

        // Pre-existing legacy library where instFlac was previously scanned as a separate song.
        Song legacyInstSong = new("legacy-inst-id", "星辰大海_inst", [instFlac]);
        ScanResult scan = await LibraryScanner.ScanAsync([dir], [legacyInstSong]);

        Song? mainSong = scan.Songs.SingleOrDefault(s => s.Title == "星辰大海");
        check(mainSong is not null && mainSong.AutoInstrumentalPaths.Count == 2
            && mainSong.AutoInstrumentalPaths.Contains(instFlac, StringComparer.OrdinalIgnoreCase)
            && mainSong.AutoInstrumentalPaths.Contains(instParen, StringComparer.OrdinalIgnoreCase),
            "同目录伴奏后缀自动归并为主歌附件，不作为重复歌曲入库");
        check(scan.Songs.Any(s => s.Sources.Contains(orphanInst, StringComparer.OrdinalIgnoreCase)),
            "无对应主歌的孤立伴奏文件仍保留为普通歌曲入库");
        check(scan.Songs.Any(s => s.Sources.Contains(opusSong, StringComparer.OrdinalIgnoreCase)),
            "扩展支持 .ogg / .opus 等新增音频格式扫描");
        check(mainSong is not null && scan.Aliases.TryGetValue("legacy-inst-id", out string? mapped) && mapped == mainSong.Id,
            "旧库中独立收录的伴奏记录在重扫归并后生成别名映射");
    }
}
