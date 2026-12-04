using System.Text.Json;
using Vesper.App;
using Vesper.Core;

namespace Vesper.Core.Checks;

internal static class SeparationCoreChecks
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        // 1. Model catalog & cache limit specs
        check(SeparationModelCatalog.Default.Id == "kara_2"
            && SeparationModelCatalog.Kara2.FileName == "UVR_MDXNET_KARA_2.onnx"
            && SeparationModelCatalog.Kara2.ExpectedSha256 == "BF32E15105A09C0F7DDDD2B67346146334D6F3ECB399ED7638EBA2AB07CBF5F4"
            && SeparationModelCatalog.InstHq4.FileName == "UVR-MDX-NET-Inst_HQ_4.onnx"
            && SeparationModelCatalog.InstHq4.ExpectedSha256 == "3C4B5B9B05090FDF238F38BA5046813982D50E2A652E9CB3324EA79720C3C9C8"
            && SeparationModelCatalog.GetById("unknown").Id == "kara_2"
            && SeparationModelCatalog.GetById("inst_hq_4").Id == "inst_hq_4",
            "AI 分离模型规格表默认采用 KARA_2 且包含准确参数与 SHA-256 校验值");

        check(SeparationCacheLimits.DefaultCacheLimitGb == 2
            && SeparationCacheLimits.NormalizeCacheLimitGb(99) == 2
            && SeparationCacheLimits.NormalizeCacheLimitGb(0) == 0
            && SeparationCacheLimits.DefaultArtworkLimitMb == 512
            && SeparationCacheLimits.NormalizeArtworkLimitMb(999) == 512,
            "伴奏缓存默认 2 GB、封面缓存默认 512 MB 且非法档位安全归一化");

        // 2. MixedRadixFft accuracy vs naive O(N^2) DFT & 5120/6144/7680 round-trip
        foreach (int n in new[] { 16, 48, 80, 120 })
        {
            var fft = new MixedRadixFft(n);
            float[] re = new float[n];
            float[] im = new float[n];
            for (int i = 0; i < n; i++)
            {
                re[i] = MathF.Sin(2f * MathF.PI * 3 * i / n) + 0.35f * MathF.Cos(2f * MathF.PI * 7 * i / n);
                im[i] = 0.25f * MathF.Sin(2f * MathF.PI * 5 * i / n);
            }

            float[] refRe = new float[n];
            float[] refIm = new float[n];
            for (int k = 0; k < n; k++)
            {
                double sumRe = 0, sumIm = 0;
                for (int i = 0; i < n; i++)
                {
                    double angle = -2.0 * Math.PI * k * i / n;
                    double c = Math.Cos(angle), s = Math.Sin(angle);
                    sumRe += re[i] * c - im[i] * s;
                    sumIm += re[i] * s + im[i] * c;
                }
                refRe[k] = (float)sumRe;
                refIm[k] = (float)sumIm;
            }

            float[] fftRe = [.. re];
            float[] fftIm = [.. im];
            fft.Forward(fftRe, fftIm);

            float maxDftErr = 0f;
            for (int k = 0; k < n; k++)
            {
                maxDftErr = MathF.Max(maxDftErr, MathF.Abs(fftRe[k] - refRe[k]));
                maxDftErr = MathF.Max(maxDftErr, MathF.Abs(fftIm[k] - refIm[k]));
            }
            check(maxDftErr < 1e-4f, $"MixedRadixFft(N={n}) 正变换与直接 DFT 误差 {maxDftErr:E2} < 1e-4");
        }

        foreach (int n in new[] { 5120, 6144, 7680 })
        {
            var fft = new MixedRadixFft(n);
            float[] origRe = new float[n];
            float[] origIm = new float[n];
            int targetBin = 17;
            for (int i = 0; i < n; i++)
                origRe[i] = MathF.Cos(2f * MathF.PI * targetBin * i / n);

            float[] bufRe = [.. origRe];
            float[] bufIm = [.. origIm];
            fft.Forward(bufRe, bufIm);
            bool binPeak = bufRe[targetBin] > n * 0.49f && MathF.Abs(bufRe[targetBin + 1]) < 1e-2f;
            fft.Inverse(bufRe, bufIm);

            float maxRtErr = 0f;
            for (int i = 0; i < n; i++)
            {
                maxRtErr = MathF.Max(maxRtErr, MathF.Abs(bufRe[i] - origRe[i]));
                maxRtErr = MathF.Max(maxRtErr, MathF.Abs(bufIm[i]));
            }
            check(binPeak && maxRtErr < 1e-5f, $"MixedRadixFft(N={n}) 频谱峰值定位与逆变换往返误差 {maxRtErr:E2} < 1e-5");
        }

        // 3. MdxStftProcessor identity reconstruction, residual mode, and cancellation
        int testFrames = 44100 * 3; // 3 seconds
        float[] testL = new float[testFrames];
        float[] testR = new float[testFrames];
        for (int i = 0; i < testFrames; i++)
        {
            double t = i / 44100.0;
            testL[i] = (float)(0.45 * Math.Sin(2 * Math.PI * 440.0 * t) + 0.25 * Math.Sin(2 * Math.PI * 1200.0 * t));
            testR[i] = (float)(0.40 * Math.Cos(2 * Math.PI * 330.0 * t) + 0.20 * Math.Sin(2 * Math.PI * 980.0 * t));
        }

        foreach (var spec in new[] { SeparationModelCatalog.Kara2, SeparationModelCatalog.InstHq4 })
        {
            // Keep all Nyquist/full-band components for pure STFT/iSTFT identity test by normalizing Compensate=1.0
            var identitySpec = spec with { Compensate = 1.0f };
            var stft = new MdxStftProcessor(identitySpec);
            var (recL, recR) = stft.Process(testL, testR, (inTensor, outTensor) => inTensor.AsSpan().CopyTo(outTensor));

            double sigPow = 0, errPow = 0;
            // Bandlimit check: KARA_2 dimF=2048 covers up to 17.6 kHz, Inst_HQ_4 dimF=2560 covers full 22.05 kHz.
            for (int i = 0; i < testFrames; i++)
            {
                double eL = recL[i] - testL[i];
                double eR = recR[i] - testR[i];
                sigPow += testL[i] * testL[i] + testR[i] * testR[i];
                errPow += eL * eL + eR * eR;
            }
            double snrDb = 10.0 * Math.Log10(sigPow / Math.Max(1e-18, errPow));
            check(recL.Length == testFrames && recR.Length == testFrames && snrDb > 50.0,
                $"MdxStftProcessor({spec.Id}) 恒等重建采样数严格一致且 SNR = {snrDb:F1} dB > 50 dB");
        }

        var vocalPrimarySpec = SeparationModelCatalog.Kara2 with { PrimaryIsInstrumental = false, Compensate = 1.0f };
        var vocalStft = new MdxStftProcessor(vocalPrimarySpec);
        var (resInstL, resInstR) = vocalStft.Process(testL, testR, (_, outTensor) => Array.Clear(outTensor));
        float maxResErr = 0f;
        for (int i = 0; i < testFrames; i++)
        {
            maxResErr = MathF.Max(maxResErr, MathF.Abs(resInstL[i] - testL[i]));
            maxResErr = MathF.Max(maxResErr, MathF.Abs(resInstR[i] - testR[i]));
        }
        check(maxResErr < 1e-6f, "MdxStftProcessor 在人声主预测模式下残差相减精确一致");

        using var cancelCts = new CancellationTokenSource();
        bool canceledAsExpected = false;
        int inferCalls = 0;
        try
        {
            float[] longL = new float[44100 * 8];
            float[] longR = new float[44100 * 8];
            new MdxStftProcessor(SeparationModelCatalog.Kara2).Process(
                longL, longR,
                (_, _) => { inferCalls++; cancelCts.Cancel(); },
                ct: cancelCts.Token);
        }
        catch (OperationCanceledException)
        {
            canceledAsExpected = true;
        }
        check(canceledAsExpected && inferCalls == 1, "MdxStftProcessor 在分块推理间隙立即响应 CancellationToken 取消");

        // 4. LockFreeDualStereoRingBuffer wrap-around & paired frame integrity
        var dualRing = new LockFreeDualStereoRingBuffer(128);
        float[] qIn = new float[80 * 4];
        for (int i = 0; i < 80; i++)
        {
            qIn[i * 4] = i + 0.1f;
            qIn[i * 4 + 1] = i + 0.2f;
            qIn[i * 4 + 2] = -(i + 0.3f);
            qIn[i * 4 + 3] = -(i + 0.4f);
        }
        int qw1 = dualRing.Write(qIn);
        float[] qOut1 = new float[50 * 4];
        int qr1 = dualRing.Read(qOut1);
        int qw2 = dualRing.Write(qIn); // wraps past 128 capacity
        float[] qOut2 = new float[110 * 4];
        int qr2 = dualRing.Read(qOut2);
        check(qw1 == 80 && qr1 == 50 && qw2 == 80 && qr2 == 110
            && MathF.Abs(qOut1[0] - 0.1f) < 1e-6f
            && MathF.Abs(qOut2[30 * 4 + 2] - (-0.3f)) < 1e-6f
            && MathF.Abs(qOut2[109 * 4 + 3] - (-79.4f)) < 1e-6f,
            "LockFreeDualStereoRingBuffer 跨边界读写保持四通道成对样本严格零偏移");

        // 5. SeparatedCacheStore: lookup, cross-model fallback, LRU, ClearAll, migration
        string sepRoot = Path.Combine(root, "sep-cache-tests");
        string dirA = Path.Combine(sepRoot, "cache-a");
        string dirB = Path.Combine(sepRoot, "cache-b");
        string mediaDir = Path.Combine(sepRoot, "media");
        Directory.CreateDirectory(mediaDir);

        string fakeMedia1 = Path.Combine(mediaDir, "song1.mp3");
        string fakeMedia2 = Path.Combine(mediaDir, "song2.mp3");
        string fakeMedia3 = Path.Combine(mediaDir, "song3.mp3");
        await File.WriteAllBytesAsync(fakeMedia1, new byte[4096]);
        await File.WriteAllBytesAsync(fakeMedia2, new byte[4097]);
        await File.WriteAllBytesAsync(fakeMedia3, new byte[4098]);

        string hash1 = await SeparatedCacheStore.ComputeFileSha256Async(fakeMedia1);
        string hash2 = await SeparatedCacheStore.ComputeFileSha256Async(fakeMedia2);
        string hash3 = await SeparatedCacheStore.ComputeFileSha256Async(fakeMedia3);

        var t0 = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        var fakeClock = new MutableFakeTimeProvider(t0);
        var store = new SeparatedCacheStore(dirA, fakeClock);

        string flac1 = store.GetTargetFlacPath(hash1, "kara_2");
        Directory.CreateDirectory(dirA);
        await File.WriteAllBytesAsync(flac1, new byte[1024]);
        store.RegisterFile(fakeMedia1, hash1, "kara_2", flac1);

        bool hitSame = store.TryLookupByFilePath(fakeMedia1, "kara_2", out var hitKara)
            && hitKara is { MatchesPreferredModel: true, ModelId: "kara_2" };
        bool hitFallback = store.TryLookupByFilePath(fakeMedia1, "inst_hq_4", out var hitOther)
            && hitOther is { MatchesPreferredModel: false, ModelId: "kara_2" };
        check(hitSame && hitFallback, "SeparatedCacheStore 命中指纹与跨模型兼容回退（标记非当前模型以供重生成）");

        fakeClock.UtcNow = t0.AddMinutes(1);
        string flac2 = store.GetTargetFlacPath(hash2, "kara_2");
        await File.WriteAllBytesAsync(flac2, new byte[1024]);
        store.RegisterFile(fakeMedia2, hash2, "kara_2", flac2);

        fakeClock.UtcNow = t0.AddMinutes(2);
        string flac3 = store.GetTargetFlacPath(hash3, "kara_2");
        await File.WriteAllBytesAsync(flac3, new byte[1024]);
        store.RegisterFile(fakeMedia3, hash3, "kara_2", flac3);

        // Touch song1 so song2 becomes oldest LRU victim, while protecting flac2 explicitly first
        fakeClock.UtcNow = t0.AddMinutes(3);
        store.Touch(hash1, "kara_2");
        var (freedLru, deletedLru) = store.EnforceLruLimit(2048, protectedFilePath: flac2);
        check(deletedLru == 1 && freedLru == 1024 && File.Exists(flac2) && !File.Exists(flac3),
            "SeparatedCacheStore LRU 淘汰跳过受保护正在播放文件并按最久未用淘汰");

        // Overlap rejection
        var overlapRes = await store.MigrateDirectoryAsync(Path.Combine(dirA, "nested"));
        check(!overlapRes.Succeeded, "伴奏缓存迁移拒绝父子重叠目录");

        // Full directory migration with SHA-256 verification
        var migrateRes = await store.MigrateDirectoryAsync(dirB);
        check(migrateRes.Succeeded && migrateRes.MigratedFiles == 2
            && !File.Exists(flac1) && !File.Exists(flac2)
            && File.Exists(Path.Combine(dirB, Path.GetFileName(flac1)))
            && File.Exists(Path.Combine(dirB, Path.GetFileName(flac2)))
            && store.CacheDirectory == SeparatedCacheStore.NormalizeDirectoryPath(dirB),
            "伴奏缓存目录后台全量迁盘完成 SHA-256 校验并清理旧目录");

        var (clearedBytes, clearedCount, skippedCount) = store.ClearAll(protectedFilePath: Path.Combine(dirB, Path.GetFileName(flac1)));
        check(clearedCount == 1 && skippedCount == 1 && clearedBytes == 1024,
            "伴奏缓存一键清空跳过正在播放文件并安全清理其余缓存");

        // 6. ArtworkDiskCache stats, LRU, ClearAll
        string artDir = Path.Combine(root, "artwork-lru-tests");
        Directory.CreateDirectory(Path.Combine(artDir, "thumbs"));
        string artOld = Path.Combine(artDir, "old.image");
        string artNew = Path.Combine(artDir, "thumbs", "new.thumb128.jpg");
        await File.WriteAllBytesAsync(artOld, new byte[2048]);
        await File.WriteAllBytesAsync(artNew, new byte[2048]);
        File.SetLastWriteTimeUtc(artOld, DateTime.UtcNow.AddDays(-2));
        File.SetLastWriteTimeUtc(artNew, DateTime.UtcNow);
        var artCache = new ArtworkDiskCache(new HttpClient(), artDir);
        var artStats = artCache.GetUsageStats();
        var (artFreed, artDeleted) = artCache.EnforceLruLimit(2048);
        bool artCleared = artCache.ClearAll().DeletedFiles == 1 && artCache.GetUsageStats().FileCount == 0;
        check(artStats.TotalBytes == 4096 && artStats.FileCount == 2 && artDeleted == 1 && artFreed == 2048 && !File.Exists(artOld) && artCleared,
            "ArtworkDiskCache 支持占用统计、按时间 LRU 淘汰及一键清空");

        // 7. JSON round-trip backwards compatibility for SongAudioPreferences & ShellPreferences
        var oldSongJson = """{"ManualInstrumentalPath":null,"RememberKeyShift":true,"SavedSemitones":-1}""";
        var parsedSongAudio = JsonSerializer.Deserialize<SongAudioPreferences>(oldSongJson)!;
        var newSongAudio = parsedSongAudio with { PreferredAccompanimentTier = AccompanimentMode.GuideVocal25, PreferredSource = AccompanimentSourceKind.AiCache };
        var rtSongAudio = JsonSerializer.Deserialize<SongAudioPreferences>(JsonSerializer.Serialize(newSongAudio))!;
        check(parsedSongAudio.PreferredAccompanimentTier is null
            && rtSongAudio.PreferredAccompanimentTier == AccompanimentMode.GuideVocal25
            && rtSongAudio.PreferredSource == AccompanimentSourceKind.AiCache,
            "SongAudioPreferences 向后兼容旧 JSON 并完整序列化 4C 三档导唱偏好");

        var oldShell = JsonSerializer.Deserialize<ShellPreferences>("""{"PaneOpen":true}""")!;
        var newShell = oldShell with
        {
            SeparationModelId = "inst_hq_4",
            AutoPreSeparateNextSong = true,
            SeparatedCacheLimitGb = 4,
            SeparatedCacheDirectory = @"D:\VesperCache",
            ArtworkCacheLimitMb = 1024
        };
        var rtShell = JsonSerializer.Deserialize<ShellPreferences>(JsonSerializer.Serialize(newShell))!;
        check(oldShell.SeparationModelId == "kara_2"
            && !oldShell.AutoPreSeparateNextSong
            && oldShell.SeparatedCacheLimitGb == 2
            && oldShell.ArtworkCacheLimitMb == 512
            && rtShell == newShell,
            "ShellPreferences 向后兼容旧配置并完整往返 4C 模型与缓存设置");
    }

    private sealed class MutableFakeTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
