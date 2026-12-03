using System.Text.Json;
using Vesper.App;
using Vesper.Core;

internal static class VocalReverbChecks
{
    internal static void Run(Action<bool, string> check)
    {
        check(VocalReverbPresets.All.Length == 4
            && VocalReverbPresets.GetDisplayName(VocalReverbPreset.Off) == "关闭"
            && VocalReverbPresets.GetDisplayName(VocalReverbPreset.Soft) == "轻柔"
            && VocalReverbPresets.GetDisplayName(VocalReverbPreset.Ktv) == "KTV"
            && VocalReverbPresets.GetDisplayName(VocalReverbPreset.Hall) == "剧场",
            "混响预设元数据与中文显示名称完整");

        check(VocalReverbPresets.GetRecommendedIntensity(VocalReverbPreset.Off) == 0
            && VocalReverbPresets.GetRecommendedIntensity(VocalReverbPreset.Soft) == 30
            && VocalReverbPresets.GetRecommendedIntensity(VocalReverbPreset.Ktv) == 55
            && VocalReverbPresets.GetRecommendedIntensity(VocalReverbPreset.Hall) == 75
            && VocalReverbPresets.Parse("ktv") == VocalReverbPreset.Ktv
            && VocalReverbPresets.Parse("unknown") == VocalReverbPreset.Off,
            "混响预设推荐强度与持久化字符串解析正确");

        var bypass = new VocalReverb(48000);
        bypass.SetParameters(VocalReverbPreset.Off, 80);
        bool exactBypass = true;
        for (int i = 0; i < 1024; i++)
        {
            float sample = MathF.Sin(i * 0.08f) * 0.5f;
            bypass.ProcessStereo(sample, out float l, out float r);
            if (MathF.Abs(l - sample) > 1e-6f || MathF.Abs(r - sample) > 1e-6f)
            {
                exactBypass = false;
                break;
            }
        }
        check(exactBypass, "关闭混响预设时保持原样直通且零染色");

        bypass.SetParameters(VocalReverbPreset.Ktv, 0);
        bypass.Reset();
        bool zeroIntensityBypass = true;
        for (int i = 0; i < 512; i++)
        {
            float sample = i == 0 ? 0.5f : 0f;
            bypass.ProcessStereo(sample, out float l, out float r);
            if (i > 0 && (MathF.Abs(l) > 1e-6f || MathF.Abs(r) > 1e-6f))
            {
                zeroIntensityBypass = false;
                break;
            }
        }
        check(zeroIntensityBypass, "混响强度为 0% 时无湿声尾音输出");

        double MeasureTailEnergy(VocalReverbPreset preset, double intensity)
        {
            var reverb = new VocalReverb(48000);
            reverb.SetParameters(preset, intensity);
            double tailEnergy = 0;
            bool stereoDiff = false;
            bool bounded = true;
            for (int f = 0; f < 48000 * 2; f++)
            {
                float input = f < 480 ? MathF.Sin(f * 0.1f) * 0.6f : 0f;
                reverb.ProcessStereo(input, out float l, out float r);
                if (!float.IsFinite(l) || !float.IsFinite(r) || MathF.Abs(l) > 1f || MathF.Abs(r) > 1f)
                    bounded = false;
                if (f >= 2400)
                {
                    tailEnergy += l * l + r * r;
                    if (MathF.Abs(l - r) > 1e-5f) stereoDiff = true;
                }
            }
            check(bounded && stereoDiff, $"{VocalReverbPresets.GetDisplayName(preset)} 预设生成立体声差异且输出有界");
            return tailEnergy;
        }

        double softTail = MeasureTailEnergy(VocalReverbPreset.Soft, 30);
        double ktvTail = MeasureTailEnergy(VocalReverbPreset.Ktv, 55);
        double hallTail = MeasureTailEnergy(VocalReverbPreset.Hall, 75);
        check(softTail > 0.01 && ktvTail > softTail && hallTail > ktvTail,
            "轻柔 < KTV < 剧场混响尾音能量递进且不发散");

        foreach (int rate in new[] { 44100, 48000, 96000 })
        {
            var reverb = new VocalReverb(rate);
            bool stable = true;
            for (int f = 0; f < rate * 3; f++)
            {
                if (f == 0) reverb.SetParameters(VocalReverbPreset.Soft, 40);
                else if (f == rate) reverb.SetParameters(VocalReverbPreset.Hall, 90);
                else if (f == rate * 2) reverb.SetParameters(VocalReverbPreset.Off, 0);

                float sample = f == 123 ? float.NaN : f == 124 ? float.PositiveInfinity : MathF.Sin(f * 0.05f) * 0.8f;
                reverb.ProcessStereo(sample, out float l, out float r);
                if (!float.IsFinite(l) || !float.IsFinite(r) || MathF.Abs(l) > 1f || MathF.Abs(r) > 1f)
                {
                    stable = false;
                    break;
                }
            }
            check(stable, $"{rate} Hz 采样率下实时切换混响及异常浮点输入稳定不溢出");
        }

        var legacy = JsonSerializer.Deserialize<ShellPreferences>("{\"PaneOpen\":true}")!;
        check(legacy.ReverbPreset == "Off" && legacy.ReverbIntensity == 0
            && legacy.ShowSingingLyricsShortcut && legacy.ShowSingingMixerShortcut && !legacy.ShowSingingReverbShortcut,
            "旧版偏好配置默认混响关闭且底栏快捷按钮显隐兼容");

        string serialized = JsonSerializer.Serialize(new ShellPreferences(
            ReverbPreset: "Ktv", ReverbIntensity: 68,
            ShowSingingLyricsShortcut: false, ShowSingingMixerShortcut: true, ShowSingingReverbShortcut: true));
        var roundTrip = JsonSerializer.Deserialize<ShellPreferences>(serialized)!;
        check(roundTrip.ReverbPreset == "Ktv" && Math.Abs(roundTrip.ReverbIntensity - 68) < 0.01
            && !roundTrip.ShowSingingLyricsShortcut && roundTrip.ShowSingingMixerShortcut && roundTrip.ShowSingingReverbShortcut,
            "混响预设强度与全屏底栏快捷按钮偏好可完整往返序列化");
    }
}
