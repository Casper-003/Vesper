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

        var pitch = new PitchShiftProcessor(48000);
        check(pitch.IsBypassed && pitch.Semitones == 0, "升降调 0 半音默认零延迟直通");
        pitch.SetSemitones(10);
        check(pitch.Semitones == 6 && !pitch.IsBypassed, "升降调安全限幅在 +6 半音以内");
        pitch.SetSemitones(-4);
        var pitchInput = new float[2048 * 2];
        for (int i = 0; i < 2048; i++)
        {
            float s = MathF.Sin(2f * MathF.PI * 440f * i / 48000f) * 0.4f;
            pitchInput[i * 2] = s;
            pitchInput[i * 2 + 1] = s;
        }
        pitch.PutStereoFrames(pitchInput, 2048);
        pitch.Flush();
        var pitchOutput = new float[4096 * 2];
        int shiftedFrames = pitch.ReceiveStereoFrames(pitchOutput, 4096);
        bool allFinite = shiftedFrames > 0 && pitchOutput.AsSpan(0, shiftedFrames * 2).ToArray().All(float.IsFinite);
        check(allFinite, "SoundTouch 升降调处理器可正常处理立体声样本且无非有限数值");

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
