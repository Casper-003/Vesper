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

        int pacingQueries = 0;
        var pacingStft = new MdxStftProcessor(SeparationModelCatalog.Kara2);
        pacingStft.Process(
            new float[44100 * 6],
            new float[44100 * 6],
            (inT, outT) => inT.AsSpan().CopyTo(outT),
            getInterChunkDelayMs: () => { pacingQueries++; return 5; });
        using var pacingCancelCts = new CancellationTokenSource();
        var swCancel = System.Diagnostics.Stopwatch.StartNew();
        bool pacingCanceledPromptly = false;
        _ = Task.Run(async () => { await Task.Delay(30); pacingCancelCts.Cancel(); });
        try
        {
            pacingStft.Process(
                new float[44100 * 6],
                new float[44100 * 6],
                (inT, outT) => inT.AsSpan().CopyTo(outT),
                ct: pacingCancelCts.Token,
                getInterChunkDelayMs: () => 1500);
        }
        catch (OperationCanceledException)
        {
            pacingCanceledPromptly = swCancel.ElapsedMilliseconds < 600;
        }
        check(pacingQueries >= 1 && pacingCanceledPromptly,
            "MdxStftProcessor 支持分块间自适应节流并在节流等待期即时响应取消");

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

        // 5b. SeparatedCacheStore ownership guards, traversal rejection, corrupt index backup, and library overlap checks
        string guardRoot = Path.Combine(sepRoot, "cache-safety");
        string orphanDir = Path.Combine(guardRoot, "orphan-check");
        Directory.CreateDirectory(orphanDir);
        string ownedHex = hash1[..32].ToLowerInvariant();
        string ownedValidFlacName = $"{ownedHex}_kara_2.flac";
        string ownedOrphanFlacName = $"{hash2[..32].ToLowerInvariant()}_kara_2.flac";

        check(SeparatedCacheStore.IsSafeSingleSegmentFileName(ownedValidFlacName)
            && !SeparatedCacheStore.IsSafeSingleSegmentFileName("../escape.flac")
            && !SeparatedCacheStore.IsSafeSingleSegmentFileName(@"sub\escape.flac")
            && !SeparatedCacheStore.IsSafeSingleSegmentFileName("sub/escape.flac")
            && !SeparatedCacheStore.IsSafeSingleSegmentFileName("..")
            && !SeparatedCacheStore.IsSafeSingleSegmentFileName("."),
            "IsSafeSingleSegmentFileName 拒绝路径穿越与多段文件名");

        check(SeparatedCacheStore.IsOwnedCacheFlacFileName(ownedValidFlacName)
            && SeparatedCacheStore.IsOwnedCacheFlacFileName($"{hash1.ToLowerInvariant()}_inst_hq_4.flac")
            && !SeparatedCacheStore.IsOwnedCacheFlacFileName("song.flac")
            && !SeparatedCacheStore.IsOwnedCacheFlacFileName("fake_kara_2.flac")
            && !SeparatedCacheStore.IsOwnedCacheFlacFileName($"{ownedHex}_unknown_model.flac"),
            "IsOwnedCacheFlacFileName 严格匹配 Vesper 十六进制哈希与目录内模型名");

        check(SeparatedCacheStore.IsOwnedTempFileName("cache-index.json.0123456789abcdef0123456789abcdef.tmp")
            && SeparatedCacheStore.IsOwnedTempFileName($"{ownedValidFlacName}.migrating")
            && SeparatedCacheStore.IsOwnedTempFileName($"{ownedHex}_inst_hq_4.flac.deadbeef.tmp")
            && SeparatedCacheStore.IsOwnedTempFileName($"{ownedValidFlacName}.abcd1234.tmp.flac")
            && !SeparatedCacheStore.IsOwnedTempFileName("user.tmp")
            && !SeparatedCacheStore.IsOwnedTempFileName("song.flac.migrating"),
            "IsOwnedTempFileName 仅匹配 Vesper 自身索引及伴奏临时文件");

        var guardStore = new SeparatedCacheStore(orphanDir, fakeClock);
        string guardedOwned = Path.Combine(orphanDir, ownedValidFlacName);
        string ownedOrphanPath = Path.Combine(orphanDir, ownedOrphanFlacName);
        string unrelatedSongPath = Path.Combine(orphanDir, "song.flac");
        string unrelatedFakePrefixPath = Path.Combine(orphanDir, "fake_kara_2.flac");
        string unrelatedTmpPath = Path.Combine(orphanDir, "notes.tmp");
        string ownedMigratingPath = Path.Combine(orphanDir, $"{ownedValidFlacName}.migrating");
        await File.WriteAllBytesAsync(guardedOwned, new byte[1024]);
        await File.WriteAllBytesAsync(ownedOrphanPath, new byte[1024]);
        await File.WriteAllBytesAsync(unrelatedSongPath, new byte[512]);
        await File.WriteAllBytesAsync(unrelatedFakePrefixPath, new byte[512]);
        await File.WriteAllBytesAsync(unrelatedTmpPath, new byte[64]);
        await File.WriteAllBytesAsync(ownedMigratingPath, new byte[64]);
        guardStore.RegisterFile(fakeMedia1, hash1, "kara_2", guardedOwned);

        guardStore.EnforceLruLimit(1024 * 1024);
        check(!File.Exists(ownedOrphanPath)
            && File.Exists(guardedOwned)
            && File.Exists(unrelatedSongPath)
            && File.Exists(unrelatedFakePrefixPath),
            "EnforceLruLimit 在索引健康时仅清理 Vesper 孤儿缓存并保留 song.flac 与 fake_kara_2.flac");

        guardStore.ClearAll();
        check(!File.Exists(guardedOwned)
            && !File.Exists(ownedMigratingPath)
            && File.Exists(unrelatedSongPath)
            && File.Exists(unrelatedFakePrefixPath)
            && File.Exists(unrelatedTmpPath),
            "ClearAll 仅清理 Vesper 自身缓存与临时文件，永不误删无关 FLAC 或 TMP");

        // Traversal & non-owned injection in cache-index.json + RegisterFile rejection
        string travDir = Path.Combine(guardRoot, "traversal-cache");
        string travTargetDir = Path.Combine(guardRoot, "traversal-target");
        string travSubDir = Path.Combine(travDir, "sub");
        Directory.CreateDirectory(travSubDir);
        string outsideEscape = Path.Combine(guardRoot, "escape.flac");
        string nestedEscape = Path.Combine(travSubDir, "escape.flac");
        string nonOwnedInCache = Path.Combine(travDir, "user-song.flac");
        string travValidOwned = Path.Combine(travDir, ownedValidFlacName);
        await File.WriteAllBytesAsync(outsideEscape, new byte[256]);
        await File.WriteAllBytesAsync(nestedEscape, new byte[256]);
        await File.WriteAllBytesAsync(nonOwnedInCache, new byte[256]);
        await File.WriteAllBytesAsync(travValidOwned, new byte[512]);

        string injectedIndexJson = JsonSerializer.Serialize(new
        {
            Entries = new[]
            {
                new { ContentHash = hash2, ModelId = "kara_2", FileName = "../escape.flac", SizeBytes = 256L, CreatedUtc = t0, LastAccessUtc = t0 },
                new { ContentHash = hash3, ModelId = "kara_2", FileName = "sub/escape.flac", SizeBytes = 256L, CreatedUtc = t0, LastAccessUtc = t0 },
                new { ContentHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", ModelId = "kara_2", FileName = "user-song.flac", SizeBytes = 256L, CreatedUtc = t0, LastAccessUtc = t0 },
                new { ContentHash = hash1, ModelId = "kara_2", FileName = ownedValidFlacName, SizeBytes = 512L, CreatedUtc = t0, LastAccessUtc = t0 }
            }
        });
        await File.WriteAllTextAsync(Path.Combine(travDir, "cache-index.json"), injectedIndexJson);

        var travStore = new SeparatedCacheStore(travDir, fakeClock);
        var travStats = travStore.GetUsageStats();
        bool travLookupRejected = !travStore.TryLookupByContentHash(hash2, "kara_2", null, out _)
            && !travStore.TryLookupByContentHash(hash3, "kara_2", null, out _);
        travStore.EnforceLruLimit(1); // forces LRU eviction on valid entry if small, must never touch outside/non-owned
        bool registerRejectedOutside = false;
        try { travStore.RegisterFile(null, hash2, "kara_2", outsideEscape); }
        catch (ArgumentException) { registerRejectedOutside = true; }
        bool registerRejectedNonOwned = false;
        try { travStore.RegisterFile(null, hash2, "kara_2", nonOwnedInCache); }
        catch (ArgumentException) { registerRejectedNonOwned = true; }

        check(travStats.FileCount == 1
            && travLookupRejected
            && registerRejectedOutside
            && registerRejectedNonOwned
            && File.Exists(outsideEscape)
            && File.Exists(nestedEscape)
            && File.Exists(nonOwnedInCache),
            "cache-index.json 注入的路径穿越与非 Vesper 文件名被剥离且 RegisterFile 拒绝越界注册");

        // Re-create valid entry and migrate to ensure traversal files never migrate
        await File.WriteAllBytesAsync(travValidOwned, new byte[512]);
        travStore.RegisterFile(fakeMedia1, hash1, "kara_2", travValidOwned);
        var travMigrateRes = await travStore.MigrateDirectoryAsync(travTargetDir);
        check(travMigrateRes.Succeeded
            && travMigrateRes.MigratedFiles == 1
            && File.Exists(outsideEscape)
            && File.Exists(nestedEscape)
            && File.Exists(nonOwnedInCache)
            && !File.Exists(Path.Combine(travTargetDir, "user-song.flac")),
            "MigrateDirectoryAsync 仅迁移合法自有缓存且不越界读写");

        // Corrupt cache-index.json backup + orphan preservation
        string corruptDir = Path.Combine(guardRoot, "corrupt-cache");
        Directory.CreateDirectory(corruptDir);
        string corruptOwnedFlac = Path.Combine(corruptDir, ownedValidFlacName);
        string corruptUserFlac = Path.Combine(corruptDir, "song.flac");
        await File.WriteAllBytesAsync(corruptOwnedFlac, new byte[1024]);
        await File.WriteAllBytesAsync(corruptUserFlac, new byte[1024]);
        await File.WriteAllTextAsync(Path.Combine(corruptDir, "cache-index.json"), "{ invalid json !!!");

        var corruptStore = new SeparatedCacheStore(corruptDir, fakeClock);
        corruptStore.EnforceLruLimit(128);
        string[] backups = Directory.GetFiles(corruptDir, "cache-index.json.corrupt.*.bak");
        bool corruptPreserved = corruptStore.IndexCorruptedOnLoad
            && !string.IsNullOrWhiteSpace(corruptStore.IndexWarningMessage)
            && backups.Length == 1
            && corruptStore.CorruptIndexBackupPath == backups[0]
            && File.Exists(corruptOwnedFlac)
            && File.Exists(corruptUserFlac);
        corruptStore.ClearAll();
        bool corruptResetOnClear = !corruptStore.IndexCorruptedOnLoad
            && corruptStore.IndexWarningMessage is null
            && !File.Exists(corruptOwnedFlac)
            && File.Exists(corruptUserFlac);

        string nullIndexDir = Path.Combine(guardRoot, "corrupt-null-cache");
        Directory.CreateDirectory(nullIndexDir);
        await File.WriteAllTextAsync(Path.Combine(nullIndexDir, "cache-index.json"), "null");
        var nullIndexStore = new SeparatedCacheStore(nullIndexDir, fakeClock);
        check(corruptPreserved && corruptResetOnClear && nullIndexStore.IndexCorruptedOnLoad,
            "损坏或 null 的 cache-index.json 自动备份为 .bak、暂停孤儿清理并在 ClearAll 后恢复");

        // Library overlap & unrelated FLAC count helpers
        string libMusic = Path.Combine(guardRoot, "LibraryMusic");
        string libSub = Path.Combine(libMusic, "SubCache");
        string siblingCache = Path.Combine(guardRoot, "LibraryMusicCache");
        Directory.CreateDirectory(siblingCache);
        await File.WriteAllBytesAsync(Path.Combine(siblingCache, ownedValidFlacName), new byte[64]);
        await File.WriteAllBytesAsync(Path.Combine(siblingCache, "song.flac"), new byte[64]);
        await File.WriteAllBytesAsync(Path.Combine(siblingCache, "fake_kara_2.flac"), new byte[64]);

        string? exactOverlap = SeparatedCacheStore.FindOverlappingLibraryDirectory(libMusic, [libMusic]);
        string? childOverlap = SeparatedCacheStore.FindOverlappingLibraryDirectory(libSub, [libMusic]);
        string? parentOverlap = SeparatedCacheStore.FindOverlappingLibraryDirectory(guardRoot, [libMusic]);
        string? siblingOverlap = SeparatedCacheStore.FindOverlappingLibraryDirectory(siblingCache, [libMusic]);
        int unrelatedCount = SeparatedCacheStore.CountUnrelatedFlacFiles(siblingCache);
        check(exactOverlap == libMusic
            && childOverlap == libMusic
            && parentOverlap == libMusic
            && siblingOverlap is null
            && unrelatedCount == 2,
            "FindOverlappingLibraryDirectory 精准拦截重合/父子曲库目录且 CountUnrelatedFlacFiles 仅计数非 Vesper FLAC");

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

        // 8. AudioPlaybackPolicies: shared alignment, exclusive candidates, capture headroom, PCM quantization
        long shared48k = AudioPlaybackPolicies.ComputeAlignedSharedBufferHns(100_000);
        long shared44k = AudioPlaybackPolicies.ComputeAlignedSharedBufferHns(101_587);
        long shared3ms = AudioPlaybackPolicies.ComputeAlignedSharedBufferHns(30_000);
        long sharedHuge = AudioPlaybackPolicies.ComputeAlignedSharedBufferHns(300_000);
        long sharedZero = AudioPlaybackPolicies.ComputeAlignedSharedBufferHns(0);
        check(shared48k == 400_000
            && shared44k == 406_348
            && shared3ms == 420_000
            && shared3ms % 30_000 == 0
            && sharedHuge == 900_000 && sharedHuge <= AudioPlaybackPolicies.MaxPurePlaybackBufferHns
            && sharedZero >= 400_000,
            "ComputeAlignedSharedBufferHns 将共享纯播放缓冲按默认周期整数倍对齐至约 40ms 并限制上限");

        var exclLowLat = AudioPlaybackPolicies.BuildExclusiveBufferCandidatesHns(100_000, 30_000, lowLatencyPeriod: true);
        var exclPure = AudioPlaybackPolicies.BuildExclusiveBufferCandidatesHns(100_000, 30_000, lowLatencyPeriod: false);
        var exclBounded = AudioPlaybackPolicies.BuildExclusiveBufferCandidatesHns(100_000, 30_000, lowLatencyPeriod: false, minLimitHns: 100_000, maxLimitHns: 250_000);
        var exclEqual = AudioPlaybackPolicies.BuildExclusiveBufferCandidatesHns(100_000, 100_000, lowLatencyPeriod: false);
        check(exclLowLat.SequenceEqual([30_000L])
            && exclPure.SequenceEqual([400_000L, 300_000L, 200_000L, 100_000L, 30_000L])
            && exclBounded.SequenceEqual([250_000L, 200_000L, 100_000L])
            && exclEqual.SequenceEqual([400_000L, 300_000L, 200_000L, 100_000L]),
            "BuildExclusiveBufferCandidatesHns 在耳返模式保留最小周期，纯播放模式按 40/30/20/默认/最小降级并遵守硬件边界");

        uint capMonOnly = AudioPlaybackPolicies.ComputeSharedCaptureMaxQueuedFrames(480, 1056, hasActiveDeck: false);
        uint capWithDeck = AudioPlaybackPolicies.ComputeSharedCaptureMaxQueuedFrames(480, 1056, hasActiveDeck: true);
        uint capClamped = AudioPlaybackPolicies.ComputeSharedCaptureMaxQueuedFrames(600, 1056, hasActiveDeck: true);
        uint capOverflow = AudioPlaybackPolicies.ComputeSharedCaptureMaxQueuedFrames(uint.MaxValue, 1056, hasActiveDeck: true);
        uint capZero = AudioPlaybackPolicies.ComputeSharedCaptureMaxQueuedFrames(0, 1056, hasActiveDeck: true);
        check(capMonOnly == 480 && capWithDeck == 960 && capClamped == 1056 && capOverflow == 1056 && capZero == 0,
            "ComputeSharedCaptureMaxQueuedFrames 纯耳返维持单周期，带伴奏放宽至双周期余量且防溢出");

        short q16Zero = AudioPlaybackPolicies.QuantizePcm16(0f);
        short q16Round = AudioPlaybackPolicies.QuantizePcm16(0.6f / 32767f);
        short q16Nan = AudioPlaybackPolicies.QuantizePcm16(float.NaN);
        short q16PosClip = AudioPlaybackPolicies.QuantizePcm16(2.5f);
        short q16NegClip = AudioPlaybackPolicies.QuantizePcm16(-2.5f);
        int q24Full = AudioPlaybackPolicies.QuantizePcm24(1.0f);
        int q24In32Pos = AudioPlaybackPolicies.QuantizePcm24In32(0.5f);
        int q24In32Neg = AudioPlaybackPolicies.QuantizePcm24In32(-0.5f);
        int q32Full = AudioPlaybackPolicies.QuantizePcm32(1.0f);
        int q32Inf = AudioPlaybackPolicies.QuantizePcm32(float.PositiveInfinity);
        int q20In32 = AudioPlaybackPolicies.QuantizePcmIn32(0.5f, 20);
        int q16In32 = AudioPlaybackPolicies.QuantizePcmIn32(-0.5f, 16);
        int q32In32 = AudioPlaybackPolicies.QuantizePcmIn32(1.0f, 32);
        int q24ViaIn32 = AudioPlaybackPolicies.QuantizePcmIn32(0.5f, 24);
        int qBadBits = AudioPlaybackPolicies.QuantizePcmIn32(0.5f, 0);
        check(q16Zero == 0 && q16Round == 1 && q16Nan == 0 && q16PosClip == 32767 && q16NegClip == -32767
            && q24Full == 8388607
            && (q24In32Pos & 0xFF) == 0 && (q24In32Pos >> 8) == AudioPlaybackPolicies.QuantizePcm24(0.5f)
            && (q24In32Neg & 0xFF) == 0 && (q24In32Neg >> 8) == AudioPlaybackPolicies.QuantizePcm24(-0.5f)
            && q24ViaIn32 == q24In32Pos
            && (q20In32 & 0xFFF) == 0 && (q20In32 >> 12) == (int)Math.Round(0.5 * ((1L << 19) - 1))
            && (q16In32 & 0xFFFF) == 0 && (q16In32 >> 16) == AudioPlaybackPolicies.QuantizePcm16(-0.5f)
            && q32In32 == int.MaxValue && qBadBits == 0
            && q32Full == int.MaxValue && q32Inf == 0,
            "PCM 量化支持四舍五入、非有限值归零及 16/20/24/32-in-32 高位对齐编码");

        // 9. SeparationGpuYieldPolicy: AlwaysGpu, YieldGpu (3s cooldown), and PauseDuringPlayback
        check(SeparationPlaybackPolicies.Parse(null) == SeparationPlaybackPolicy.AlwaysGpu
            && SeparationPlaybackPolicies.Parse("unknown") == SeparationPlaybackPolicy.AlwaysGpu
            && SeparationPlaybackPolicies.Parse("YieldGpu") == SeparationPlaybackPolicy.YieldGpu
            && SeparationPlaybackPolicies.Parse("PauseDuringPlayback") == SeparationPlaybackPolicy.PauseDuringPlayback,
            "SeparationPlaybackPolicies 正确解析三档策略并安全回退默认值");

        var yieldPolicy = new SeparationGpuYieldPolicy(gpuPromotionCooldownMs: 3000, initialPolicy: SeparationPlaybackPolicy.YieldGpu);
        bool initIdle = !yieldPolicy.ShouldYieldGpuToCpu(0) && !yieldPolicy.ShouldPauseWork(0);
        yieldPolicy.SetPlaybackActive(true, 1000);
        bool immediateDemote = yieldPolicy.IsPlaybackActive && yieldPolicy.ShouldYieldGpuToCpu(1000) && !yieldPolicy.ShouldPauseWork(1000);
        yieldPolicy.SetPlaybackActive(false, 5000);
        // Repeated inactive notifications during cooldown must not extend the 3s timer.
        yieldPolicy.SetPlaybackActive(false, 6500);
        bool holdDuringCooldown = !yieldPolicy.IsPlaybackActive
            && yieldPolicy.ShouldYieldGpuToCpu(5000)
            && yieldPolicy.ShouldYieldGpuToCpu(7999);
        bool promoteAfterCooldown = !yieldPolicy.ShouldYieldGpuToCpu(8000);
        yieldPolicy.SetPlaybackActive(true, 8100);
        yieldPolicy.SetPlaybackActive(false, 8200);
        yieldPolicy.SetPlaybackActive(true, 9000);
        bool stayYieldOnTrackSwitch = yieldPolicy.ShouldYieldGpuToCpu(9000);
        yieldPolicy.Policy = SeparationPlaybackPolicy.AlwaysGpu;
        bool alwaysGpuNeverYields = !yieldPolicy.ShouldYieldGpuToCpu(9000) && !yieldPolicy.ShouldPauseWork(9000);
        yieldPolicy.Policy = SeparationPlaybackPolicy.PauseDuringPlayback;
        bool pauseModePauses = !yieldPolicy.ShouldYieldGpuToCpu(9000) && yieldPolicy.ShouldPauseWork(9000);
        yieldPolicy.SetPlaybackActive(false, 9100);
        bool pauseModeCooldown = yieldPolicy.ShouldPauseWork(12099) && !yieldPolicy.ShouldPauseWork(12100);
        check(initIdle && immediateDemote && holdDuringCooldown && promoteAfterCooldown && stayYieldOnTrackSwitch
            && alwaysGpuNeverYields && pauseModePauses && pauseModeCooldown,
            "SeparationGpuYieldPolicy 支持 AlwaysGpu/YieldGpu/PauseDuringPlayback 实时热切与 3s 冷却防抖");

        // 10. Model deletion fallback & download state progress semantics
        string keepSelected = SeparationModelCatalog.ResolveFallbackModelAfterDelete("inst_hq_4", "kara_2", ["kara_2"]);
        string switchToOther = SeparationModelCatalog.ResolveFallbackModelAfterDelete("kara_2", "kara_2", ["inst_hq_4"]);
        string fallbackToDefault = SeparationModelCatalog.ResolveFallbackModelAfterDelete("inst_hq_4", "inst_hq_4", []);
        string fallbackDefaultDeleted = SeparationModelCatalog.ResolveFallbackModelAfterDelete("kara_2", "kara_2", []);
        check(keepSelected == "kara_2"
            && switchToOther == "inst_hq_4"
            && fallbackToDefault == SeparationModelCatalog.Default.Id
            && fallbackDefaultDeleted == SeparationModelCatalog.Default.Id,
            "ResolveFallbackModelAfterDelete 在删除非默认/默认模型时正确保留、切换至其余已下载模型或回退默认推荐");

        var dlHalf = new ModelDownloadState("kara_2", ModelDownloadStage.Downloading, 250, 1000, "hf-mirror.com", "下载中");
        var dlVerify = new ModelDownloadState("kara_2", ModelDownloadStage.Verifying, 1000, 1000, "hf-mirror.com", "校验中");
        var dlDone = new ModelDownloadState("kara_2", ModelDownloadStage.Completed, 1000, 1000, "", "已就绪");
        var dlCancel = new ModelDownloadState("kara_2", ModelDownloadStage.Canceled, 400, 1000, "", "已取消");
        check(dlHalf.IsActive && Math.Abs(dlHalf.Progress01 - 0.25) < 1e-6
            && dlVerify.IsActive && Math.Abs(dlVerify.Progress01 - 1.0) < 1e-6
            && !dlDone.IsActive && Math.Abs(dlDone.Progress01 - 1.0) < 1e-6
            && !dlCancel.IsActive && dlCancel.Progress01 == 0.0,
            "ModelDownloadState 活跃状态与进度比例计算准确");

        // 11. SeparatedCacheStore per-model usage stats & ClearByModel isolation + protected file skip
        string modelCacheTemp = Path.Combine(Path.GetTempPath(), $"VesperModelCacheCheck-{Guid.NewGuid():N}");
        Directory.CreateDirectory(modelCacheTemp);
        try
        {
            var modelStore = new SeparatedCacheStore(modelCacheTemp);
            string h1 = new string('a', 32);
            string h2 = new string('b', 32);
            string k1 = modelStore.GetTargetFlacPath(h1, "kara_2");
            string k2 = modelStore.GetTargetFlacPath(h2, "kara_2");
            string i1 = modelStore.GetTargetFlacPath(h1, "inst_hq_4");
            string unrelated = Path.Combine(modelCacheTemp, "my-music.flac");
            File.WriteAllBytes(k1, new byte[1200]);
            File.WriteAllBytes(k2, new byte[1800]);
            File.WriteAllBytes(i1, new byte[2400]);
            File.WriteAllBytes(unrelated, new byte[500]);
            modelStore.RegisterFile(null, h1, "kara_2", k1);
            modelStore.RegisterFile(null, h2, "kara_2", k2);
            modelStore.RegisterFile(null, h1, "inst_hq_4", i1);

            var karaStatsBefore = modelStore.GetUsageStatsForModel("kara_2");
            var instStatsBefore = modelStore.GetUsageStatsForModel("inst_hq_4");
            var (freedModel, delModel, skipModel) = modelStore.ClearByModel("kara_2", protectedFilePath: k1);
            var karaStatsAfter = modelStore.GetUsageStatsForModel("kara_2");
            var instStatsAfter = modelStore.GetUsageStatsForModel("inst_hq_4");

            check(karaStatsBefore.FileCount == 2 && karaStatsBefore.TotalBytes == 3000
                && instStatsBefore.FileCount == 1 && instStatsBefore.TotalBytes == 2400
                && delModel == 1 && skipModel == 1 && freedModel == 1800
                && File.Exists(k1) && !File.Exists(k2)
                && File.Exists(i1) && File.Exists(unrelated)
                && karaStatsAfter.FileCount == 1 && karaStatsAfter.TotalBytes == 1200
                && instStatsAfter.FileCount == 1 && instStatsAfter.TotalBytes == 2400,
                "SeparatedCacheStore.GetUsageStatsForModel 与 ClearByModel 精准隔离按模型清理并跳过正在播放的伴奏与非缓存 FLAC");
        }
        finally
        {
            try { Directory.Delete(modelCacheTemp, recursive: true); } catch { }
        }

        // 12. Drive root path normalization & overlap detection
        string rootNorm = SeparatedCacheStore.NormalizeDirectoryPath(@"D:\");
        string subNorm = SeparatedCacheStore.NormalizeDirectoryPath(@"D:\VesperCache\");
        bool rootOwnedOk = SeparatedCacheStore.TryResolveOwnedCachePath(@"D:\", $"{new string('c', 32)}_kara_2.flac", out string rootOwnedPath);
        check(rootNorm == @"D:\"
            && subNorm == @"D:\VesperCache"
            && SeparatedCacheStore.PathsOverlap(@"D:\", @"D:\Music")
            && !SeparatedCacheStore.PathsOverlap(@"D:\VesperCache", @"D:\Music")
            && rootOwnedOk && rootOwnedPath.Equals($@"D:\{new string('c', 32)}_kara_2.flac", StringComparison.OrdinalIgnoreCase),
            "SeparatedCacheStore.NormalizeDirectoryPath 正确保留盘符根目录斜杠且盘符重合与路径解析无相对路径偏差");
    }

    private sealed class MutableFakeTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
