using System.Text.Json;
using Vesper.Core;

namespace Vesper.App;

internal static class AudioEngineCoreChecks
{
    internal static void Run(Action<bool, string> check)
    {
        float[] stereo = [0.25f, -0.75f, 0.4f, -0.2f];
        float[] leftOnly = [.. stereo];
        StereoChannelProcessor.ProcessInPlace(leftOnly, StereoChannelMode.LeftOnly);
        check(leftOnly[0] == 0.25f && leftOnly[1] == 0.25f && leftOnly[2] == 0.4f && leftOnly[3] == 0.4f,
            "左声道模式将左声道镜像至双耳输出");

        float[] rightOnly = [.. stereo];
        StereoChannelProcessor.ProcessInPlace(rightOnly, StereoChannelMode.RightOnly);
        check(rightOnly[0] == -0.75f && rightOnly[1] == -0.75f && rightOnly[2] == -0.2f && rightOnly[3] == -0.2f,
            "右声道模式将右声道镜像至双耳输出");

        var ring = new LockFreeStereoRingBuffer(300);
        var input = new float[200 * 2];
        for (int i = 0; i < 200; i++) { input[i * 2] = i; input[i * 2 + 1] = -i; }
        int w1 = ring.Write(input);
        var out1 = new float[120 * 2];
        int r1 = ring.Read(out1);
        int w2 = ring.Write(input); // Wraps around boundary
        var out2 = new float[280 * 2];
        int r2 = ring.Read(out2);
        check(w1 == 200 && r1 == 120 && w2 == 200 && r2 == 280
            && out1[0] == 0f && out1[1] == 0f && out2[80 * 2] == 0f && out2[279 * 2] == 199f,
            "无锁立体声环形缓冲支持跨边界读写且采样无损");

        float transparent = MasterSoftLimiter.LimitSample(0.65f);
        float limitedHigh = MasterSoftLimiter.LimitSample(3.2f);
        float limitedNeg = MasterSoftLimiter.LimitSample(-4.5f);
        float nanSafe = MasterSoftLimiter.LimitSample(float.NaN);
        check(transparent == 0.65f && limitedHigh > 0.85f && limitedHigh <= MasterSoftLimiter.Ceiling
            && limitedNeg < -0.85f && limitedNeg >= -MasterSoftLimiter.Ceiling && nanSafe == 0f,
            "总输出软限幅器在阈值内直通、超载时平滑封顶并拦截 NaN");

        var tap = new LockFreeDryAudioTap(1024);
        tap.WriteDrySample(0.125f, 4096);
        tap.WriteDrySample(-0.25f, 4097);
        var tapOut = new float[4];
        int tapRead = tap.Read(tapOut);
        check(tap.AnchorMasterSampleIndex == 4096 && tapRead == 2 && tapOut[0] == 0.125f && tapOut[1] == -0.25f,
            "推子前干声分流口准确锚定主时钟采样序号并保留干声样本");

        using var pitch = new PitchShiftProcessor(48000);
        check(pitch.IsBypassed && pitch.Semitones == 0 && pitch.ActiveLatencyFrames == 0 && pitch.TotalLatencyFrames > 0,
            "Signalsmith Stretch 升降调 0 半音默认零延迟直通且已报告原生延迟");

        var bypassIn = new float[512 * 2];
        var bypassOut = new float[512 * 2];
        for (int i = 0; i < 512; i++)
        {
            float s = MathF.Sin(2f * MathF.PI * 440f * i / 48000f) * 0.4f;
            bypassIn[i * 2] = s;
            bypassIn[i * 2 + 1] = -s;
        }
        int bypassFrames = pitch.ProcessStereoFrames(bypassIn, bypassOut, 512);
        check(bypassFrames == 512 && bypassIn.AsSpan().SequenceEqual(bypassOut),
            "升降调 0 半音直通输出与输入逐采样完全一致");

        pitch.SetSemitones(10);
        check(pitch.Semitones == 6 && !pitch.IsBypassed && pitch.ActiveLatencyFrames == pitch.TotalLatencyFrames,
            "升降调安全限幅在 +6 半音以内并激活原生延迟报告");

        // Frequency verification: +6 semitones on 440 Hz sine should land near 622.25 Hz.
        pitch.Reset();
        const int freqTestFrames = 24000;
        var sineIn = new float[freqTestFrames * 2];
        var sineOut = new float[freqTestFrames * 2];
        for (int i = 0; i < freqTestFrames; i++)
        {
            float s = MathF.Sin(2f * MathF.PI * 440f * i / 48000f) * 0.4f;
            sineIn[i * 2] = s;
            sineIn[i * 2 + 1] = s;
        }
        int shiftedFrames = pitch.ProcessStereoFrames(sineIn, sineOut, freqTestFrames);
        int startFrame = Math.Min(freqTestFrames - 4096, pitch.TotalLatencyFrames + 6000);
        int measureFrames = freqTestFrames - startFrame;
        double sumSq = 0;
        int crossings = 0;
        bool allFinite = shiftedFrames == freqTestFrames;
        for (int i = startFrame; i < freqTestFrames; i++)
        {
            float l = sineOut[i * 2];
            float r = sineOut[i * 2 + 1];
            if (!float.IsFinite(l) || !float.IsFinite(r) || MathF.Abs(l) > 2.0f || MathF.Abs(r) > 2.0f)
                allFinite = false;
            sumSq += l * l;
            if (i > startFrame && sineOut[(i - 1) * 2] <= 0f && l > 0f)
                crossings++;
        }
        double rms = Math.Sqrt(sumSq / Math.Max(1, measureFrames));
        double estHz = crossings * 48000.0 / Math.Max(1, measureFrames);
        double expectedHz = 440.0 * Math.Pow(2.0, 6.0 / 12.0);
        check(allFinite && rms > 0.12 && Math.Abs(estHz - expectedHz) / expectedHz < 0.04,
            $"Signalsmith Stretch +6 半音频率与幅度准确（实测 {estHz:F1} Hz，目标 {expectedHz:F1} Hz，RMS={rms:F3}）");

        // Latency alignment check: an impulse burst fed after reset should emerge near TotalLatencyFrames.
        pitch.Reset();
        pitch.SetPitchAndFormant(-1, PitchShiftProcessor.InstrumentalFormantStrength);
        int latencyCheckFrames = Math.Max(16384, pitch.TotalLatencyFrames * 3);
        var burstIn = new float[latencyCheckFrames * 2];
        var burstOut = new float[latencyCheckFrames * 2];
        for (int i = 0; i < 480; i++)
        {
            float s = MathF.Sin(2f * MathF.PI * 1000f * i / 48000f) * 0.6f;
            burstIn[i * 2] = s;
            burstIn[i * 2 + 1] = s;
        }
        pitch.ProcessStereoFrames(burstIn, burstOut, latencyCheckFrames);
        int peakIdx = 0;
        float peakAmp = 0f;
        for (int i = 0; i < latencyCheckFrames; i++)
        {
            float a = MathF.Abs(burstOut[i * 2]);
            if (a > peakAmp) { peakAmp = a; peakIdx = i; }
        }
        check(peakAmp > 0.1f && Math.Abs(peakIdx - (pitch.TotalLatencyFrames + 240)) < 2400,
            $"Signalsmith Stretch 延迟对齐合理（峰值位置={peakIdx}，预期≈{pitch.TotalLatencyFrames + 240}）");

        // Live hot-shift continuity without Reset().
        pitch.Reset();
        int[] sequence = [1, 3, -2, -5];
        var blockIn = new float[2048 * 2];
        var blockOut = new float[2048 * 2];
        int sampleCursor = 0;
        bool hotAllValid = true;
        bool hotNoDropout = true;
        for (int b = 0; b < 16; b++)
        {
            if (b % 4 == 0)
                pitch.SetSemitones(sequence[b / 4]);
            for (int i = 0; i < 2048; i++)
            {
                float s = MathF.Sin(2f * MathF.PI * 440f * sampleCursor++ / 48000f) * 0.4f;
                blockIn[i * 2] = s;
                blockIn[i * 2 + 1] = s;
            }
            int got = pitch.ProcessStereoFrames(blockIn, blockOut, 2048);
            if (got != 2048) hotAllValid = false;
            double blockSq = 0;
            for (int i = 0; i < 2048; i++)
            {
                float l = blockOut[i * 2];
                float r = blockOut[i * 2 + 1];
                if (!float.IsFinite(l) || !float.IsFinite(r) || MathF.Abs(l) > 2.0f || MathF.Abs(r) > 2.0f)
                    hotAllValid = false;
                blockSq += l * l;
            }
            if (b >= 3 && Math.Sqrt(blockSq / 2048.0) < 0.05)
                hotNoDropout = false;
        }
        check(hotAllValid && hotNoDropout,
            "Signalsmith Stretch 原地热切 +1→+3→-2→-5（无 Reset）持续有声且无溢出/非有限数值");

        // Formant compensation strengths (0.0 / 0.35 / 0.50).
        bool formantOk = true;
        foreach (float strength in new[] { PitchShiftProcessor.InstrumentalFormantStrength, PitchShiftProcessor.GuideVocalFormantStrength, PitchShiftProcessor.OriginalFormantStrength })
        {
            pitch.SetPitchAndFormant(4, strength);
            var fIn = new float[4096 * 2];
            var fOut = new float[4096 * 2];
            for (int i = 0; i < 4096; i++)
            {
                float s = (MathF.Sin(2f * MathF.PI * 220f * i / 48000f)
                    + 0.5f * MathF.Sin(2f * MathF.PI * 660f * i / 48000f)
                    + 0.25f * MathF.Sin(2f * MathF.PI * 1100f * i / 48000f)) * 0.25f;
                fIn[i * 2] = s;
                fIn[i * 2 + 1] = s;
            }
            int fGot = pitch.ProcessStereoFrames(fIn, fOut, 4096);
            if (fGot != 4096) formantOk = false;
            for (int i = 0; i < 4096 * 2; i++)
            {
                if (!float.IsFinite(fOut[i]) || MathF.Abs(fOut[i]) > 2.0f) formantOk = false;
            }
        }
        check(formantOk, "Signalsmith Stretch 共振峰补偿三档强度（0% / 35% / 50%）处理稳定无异常");

        var prefs = new SongAudioPreferences(
            ManualInstrumentalPath: "D:\\Music\\test_inst.flac",
            AutoInstrumentalDismissed: false,
            PreferredSource: AccompanimentSourceKind.ManualLocal,
            PreferredOriginalTrackIndex: 1,
            PreferredAccompanimentTrackIndex: 2,
            PreferredChannelMode: StereoChannelMode.LeftOnly,
            RememberedAccompanimentOn: true,
            RememberKeyShift: true,
            SavedSemitones: -2);
        var details = new SongDetails { Audio = prefs };
        string json = JsonSerializer.Serialize(details);
        var roundTrip = JsonSerializer.Deserialize<SongDetails>(json);
        check(roundTrip?.Audio == prefs, "SongDetails.Audio 伴奏与升降调偏好可完整持久化往返");
        var merged = new SongDetails().Merge(details);
        check(merged.Audio == prefs, "SongDetails.Merge 正确保留伴奏与升降调偏好");
    }
}
