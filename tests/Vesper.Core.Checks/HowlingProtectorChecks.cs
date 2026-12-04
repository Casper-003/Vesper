using System.Text.Json;
using Vesper.App;
using Vesper.Core;

internal static class HowlingProtectorChecks
{
    internal static void Run(Action<bool, string> check)
    {
        // 1. Disabled bypass: bit-exact passthrough, zero suppression
        var bypass = new HowlingProtector(48000);
        bool exactBypass = true;
        for (int i = 0; i < 2048; i++)
        {
            float sample = MathF.Sin(i * 0.09f) * 0.6f;
            float outSample = bypass.Process(sample, enabled: false);
            if (MathF.Abs(outSample - sample) > 1e-6f)
            {
                exactBypass = false;
                break;
            }
        }
        check(exactBypass && !bypass.IsSuppressing && bypass.ActiveNotchCount == 0,
            "关闭防啸叫保护时严格直通零染色且无活跃陷波");

        // 2. SSB +3.5 Hz upward frequency shift accuracy & image rejection across sample rates
        foreach (int rate in new[] { 44100, 48000, 96000 })
        {
            var ssb = new HowlingProtector(rate, new HowlingProtectorOptions { PnprThresholdDb = 40f }); // isolate SSB test
            double fIn = 1000.0;
            double fShift = 3.5;
            int warmup = rate / 2;
            for (int n = 0; n < warmup; n++)
                ssb.Process(MathF.Sin((float)(2.0 * Math.PI * fIn * n / rate)) * 0.3f, enabled: true, allowDetection: false);

            int len = rate * 2; // 2.0 s -> 1003.5 Hz, 1000 Hz, 996.5 Hz are exact integer bin multiples
            double reUp = 0, imUp = 0;
            double reDn = 0, imDn = 0;
            double reDc = 0, imDc = 0;
            for (int n = 0; n < len; n++)
            {
                int idx = warmup + n;
                float input = MathF.Sin((float)(2.0 * Math.PI * fIn * idx / rate)) * 0.3f;
                float y = ssb.Process(input, enabled: true, allowDetection: false);

                double aUp = 2.0 * Math.PI * (fIn + fShift) * idx / rate;
                double aDn = 2.0 * Math.PI * (fIn - fShift) * idx / rate;
                double aOrig = 2.0 * Math.PI * fIn * idx / rate;
                reUp += y * Math.Cos(aUp);
                imUp -= y * Math.Sin(aUp);
                reDn += y * Math.Cos(aDn);
                imDn -= y * Math.Sin(aDn);
                reDc += y * Math.Cos(aOrig);
                imDc -= y * Math.Sin(aOrig);
            }

            double magUp = Math.Sqrt(reUp * reUp + imUp * imUp) / (0.5 * len * 0.3);
            double magDn = Math.Sqrt(reDn * reDn + imDn * imDn) / (0.5 * len * 0.3);
            double magOrig = Math.Sqrt(reDc * reDc + imDc * imDc) / (0.5 * len * 0.3);
            double imageRejectionDb = 20.0 * Math.Log10(Math.Max(magUp, 1e-9) / Math.Max(magDn, 1e-9));
            double carrierRejectionDb = 20.0 * Math.Log10(Math.Max(magUp, 1e-9) / Math.Max(magOrig, 1e-9));
            check(magUp is >= 0.90 and <= 1.10 && imageRejectionDb >= 30.0 && carrierRejectionDb >= 30.0,
                $"{rate} Hz 下 SSB 精确上移 +3.5 Hz（通带增益 {magUp:F2}，镜像抑制 {imageRejectionDb:F1} dB）");
        }

        // 3. Single-tone howling detection, attenuation, vocal preservation & hold/release recovery
        {
            const int sr = 48000;
            var protector = new HowlingProtector(sr, new HowlingProtectorOptions
            {
                FrequencyShiftHz = 0f, // measure exact notch attenuation without pitch offset
                BaseHoldSeconds = 0.25f,
                PersistentHoldSeconds = 0.45f,
                BaseReleaseDbPerSecond = 24.0f,
                PersistentReleaseDbPerSecond = 24.0f
            });

            // 300ms settling with 1800 Hz howling tone + non-howling 350/700/1050/1400 Hz vocal chord
            double howlEnergyBefore = 0;
            double howlEnergyAfter = 0;
            double vocalEnergyAfter = 0;
            double vocalRefEnergy = 0;

            int totalHowlSamples = sr / 2; // 500 ms
            for (int n = 0; n < totalHowlSamples; n++)
            {
                float howl = 0.38f * MathF.Sin((float)(2.0 * Math.PI * 1800.0 * n / sr));
                float vocal = 0.05f * (
                    MathF.Sin((float)(2.0 * Math.PI * 350.0 * n / sr))
                    + 0.7f * MathF.Sin((float)(2.0 * Math.PI * 700.0 * n / sr))
                    + 0.5f * MathF.Sin((float)(2.0 * Math.PI * 1050.0 * n / sr))
                    + 0.35f * MathF.Sin((float)(2.0 * Math.PI * 1400.0 * n / sr)));
                float y = protector.Process(howl + vocal, enabled: true, allowDetection: true);

                if (n >= sr * 350 / 1000) // last 150 ms
                {
                    howlEnergyBefore += howl * howl;
                    vocalRefEnergy += vocal * vocal;

                    double reH = howl; // correlate against 1800 Hz & vocal directly by projection below
                    _ = reH;
                    // Measure residual by projecting onto 1800 Hz quadrature & vocal tones
                    howlEnergyAfter += y * MathF.Sin((float)(2.0 * Math.PI * 1800.0 * n / sr));
                    vocalEnergyAfter += y * vocal;
                }
            }

            // Use narrow DFT magnitude over the last 150 ms for exact 1800 Hz vs 350 Hz attenuation
            double re1800 = 0, im1800 = 0, re350 = 0, im350 = 0;
            int measureStart = sr * 350 / 1000;
            int measureLen = totalHowlSamples - measureStart;
            for (int n = measureStart; n < totalHowlSamples; n++)
            {
                float howl = 0.38f * MathF.Sin((float)(2.0 * Math.PI * 1800.0 * n / sr));
                float vocal = 0.05f * (
                    MathF.Sin((float)(2.0 * Math.PI * 350.0 * n / sr))
                    + 0.7f * MathF.Sin((float)(2.0 * Math.PI * 700.0 * n / sr))
                    + 0.5f * MathF.Sin((float)(2.0 * Math.PI * 1050.0 * n / sr))
                    + 0.35f * MathF.Sin((float)(2.0 * Math.PI * 1400.0 * n / sr)));
                // Continue steady state
                float y = protector.Process(howl + vocal, enabled: true, allowDetection: true);

                double a1800 = 2.0 * Math.PI * 1800.0 * n / sr;
                double a350 = 2.0 * Math.PI * 350.0 * n / sr;
                re1800 += y * Math.Cos(a1800);
                im1800 -= y * Math.Sin(a1800);
                re350 += y * Math.Cos(a350);
                im350 -= y * Math.Sin(a350);
            }
            double mag1800 = Math.Sqrt(re1800 * re1800 + im1800 * im1800) / (0.5 * measureLen);
            double mag350 = Math.Sqrt(re350 * re350 + im350 * im350) / (0.5 * measureLen);
            double howlAttenDb = 20.0 * Math.Log10(0.38 / Math.Max(mag1800, 1e-6));
            double vocalRetentionDb = 20.0 * Math.Log10(Math.Max(mag350, 1e-6) / 0.05);

            bool engaged = protector.IsSuppressing && protector.ActiveNotchCount >= 1;
            check(engaged && howlAttenDb >= 12.0 && vocalRetentionDb > -3.0,
                $"单频啸叫迅速陷波抑制（衰减 {howlAttenDb:F1} dB，槽位 {protector.ActiveNotchCount}），且人声基频保留（变化 {vocalRetentionDb:F1} dB）");

            // Release after howling stops
            for (int n = 0; n < sr * 2; n++)
                protector.Process(0f, enabled: true, allowDetection: true);

            check(protector.ActiveNotchCount == 0 && !protector.IsSuppressing,
                "啸叫消失并经过保持与释放期后自动解除陷波与防护状态");
        }

        // 4. Harmonic singing voice with vibrato must NOT trigger false notches
        {
            const int sr = 48000;
            var vocalGuard = new HowlingProtector(sr);
            double phase = 0;
            for (int n = 0; n < sr * 2; n++)
            {
                double vibratoCents = 25.0 * Math.Sin(2.0 * Math.PI * 5.5 * n / sr);
                double f0 = 330.0 * Math.Pow(2.0, vibratoCents / 1200.0);
                phase += 2.0 * Math.PI * f0 / sr;
                float voice = 0.09f * (float)(
                    Math.Sin(phase)
                    + 0.75 * Math.Sin(2.0 * phase)
                    + 0.55 * Math.Sin(3.0 * phase)
                    + 0.35 * Math.Sin(4.0 * phase)
                    + 0.22 * Math.Sin(5.0 * phase));
                vocalGuard.Process(voice, enabled: true, allowDetection: true);
            }
            check(vocalGuard.ActiveNotchCount == 0,
                "正常带颤音人声谐波清唱 2 秒不误触发窄带陷波");
        }

        // 5. Multi-resonance capacity (>= 5 simultaneous/sequential modes using 8-slot bank)
        {
            const int sr = 48000;
            var multi = new HowlingProtector(sr);
            float[] howlFreqs = [620f, 1150f, 1780f, 2540f, 3420f, 4680f];
            // Feed sequentially in bursts so each dominant mode locks cleanly while previous remain held
            for (int m = 0; m < howlFreqs.Length; m++)
            {
                float f = howlFreqs[m];
                for (int n = 0; n < sr / 5; n++) // 200 ms per mode (total 1.2s < 6s hold)
                {
                    float s = 0.25f * MathF.Sin((float)(2.0 * Math.PI * f * n / sr));
                    multi.Process(s, enabled: true, allowDetection: true);
                }
            }
            check(multi.ActiveNotchCount >= 5,
                $"8 槽自适应陷波支持多模态连续起振锁定（已锁定 {multi.ActiveNotchCount} 处共振）");
        }

        // 6. Closed-loop virtual room acoustic feedback stability
        {
            const int sr = 48000;
            static double SimulateRoomLoop(bool protectionEnabled)
            {
                var protector = new HowlingProtector(sr);
                int delayLen = sr * 20 / 1000; // 20 ms speaker-to-mic delay
                float[] roomDelay = new float[delayLen];
                int delayIdx = 0;

                // Narrowband room resonance at 1600 Hz (Q = 18, +8 dB gain -> loop gain > 1.2)
                double w0 = 2.0 * Math.PI * 1600.0 / sr;
                double alpha = Math.Sin(w0) / (2.0 * 18.0);
                double a = Math.Pow(10.0, 8.0 / 40.0);
                double b0 = 1.0 + alpha * a, b1 = -2.0 * Math.Cos(w0), b2 = 1.0 - alpha * a;
                double a0 = 1.0 + alpha / a, a1 = -2.0 * Math.Cos(w0), a2 = 1.0 - alpha / a;
                double rb0 = b0 / a0, rb1 = b1 / a0, rb2 = b2 / a0, ra1 = a1 / a0, ra2 = a2 / a0;
                double z1 = 0, z2 = 0;

                double latePeak = 0;
                for (int n = 0; n < sr * 2; n++)
                {
                    float excitation = n < 240 ? 0.04f * MathF.Sin(n * 0.43f) : 0f;
                    float delayed = roomDelay[delayIdx];
                    double resOut = rb0 * delayed + z1;
                    z1 = rb1 * delayed - ra1 * resOut + z2;
                    z2 = rb2 * delayed - ra2 * resOut;

                    float mic = excitation + 0.56f * (float)resOut;
                    float speaker = protector.Process(mic, protectionEnabled, allowDetection: true);
                    roomDelay[delayIdx] = speaker;
                    if (++delayIdx >= delayLen) delayIdx = 0;

                    if (n >= sr)
                    {
                        double abs = Math.Abs(speaker);
                        if (abs > latePeak) latePeak = abs;
                    }
                }
                return latePeak;
            }

            double unprotectedPeak = SimulateRoomLoop(false);
            double protectedPeak = SimulateRoomLoop(true);
            check(unprotectedPeak > 0.99 && protectedPeak < 0.70,
                $"闭环房间共振回授仿真：关闭时发散削波（{unprotectedPeak:F2}），开启后稳定抑制收敛（{protectedPeak:F2}）");
        }

        // 7. Fast safety limiter, NaN/Infinity sanitization & live enable/disable toggle stability
        foreach (int rate in new[] { 44100, 48000, 96000 })
        {
            var limiter = new HowlingProtector(rate);
            bool stable = true;
            bool sawLimiterSuppress = false;
            for (int f = 0; f < rate; f++)
            {
                bool on = f < rate * 3 / 4;
                float sample = f == 100 ? float.NaN
                    : f == 101 ? float.PositiveInfinity
                    : f == 102 ? float.NegativeInfinity
                    : (f >= 200 && f < rate / 3) ? 2.5f * MathF.Sin(f * 0.12f)
                    : 0.25f * MathF.Sin(f * 0.07f);

                float outSample = limiter.Process(sample, enabled: on, allowDetection: true);
                if (!float.IsFinite(outSample) || MathF.Abs(outSample) > 1f)
                {
                    stable = false;
                    break;
                }
                if (f is >= 250 and <= 400 && limiter.IsSuppressing && limiter.LimiterGainReductionDb > 3f)
                    sawLimiterSuppress = true;
            }
            check(stable && sawLimiterSuppress,
                $"{rate} Hz 下突发过载快限幅、异常浮点归零及运行期开关切换稳定有界");
        }

        // 8. Strict zero-GC steady-state audio thread assertion
        {
            var zeroGc = new HowlingProtector(48000);
            for (int i = 0; i < 4096; i++)
                zeroGc.Process(0.3f * MathF.Sin(i * 0.15f), enabled: true, allowDetection: true);

            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 48000; i++)
            {
                float s = (i < 24000 ? 0.35f : 1.8f) * MathF.Sin(i * 0.18f);
                zeroGc.Process(s, enabled: true, allowDetection: true);
            }
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();
            check(allocAfter - allocBefore == 0,
                $"稳态 48000 样本处理全程零堆分配（实际分配 {allocAfter - allocBefore} 字节）");
        }

        // 9. ShellPreferences backward compatibility & round-trip serialization
        var legacy = JsonSerializer.Deserialize<ShellPreferences>("{\"PaneOpen\":true}")!;
        check(!legacy.HowlingProtectionEnabled,
            "旧版偏好配置缺少防啸叫字段时默认关闭（兼容）");

        string serialized = JsonSerializer.Serialize(new ShellPreferences(HowlingProtectionEnabled: true));
        var roundTrip = JsonSerializer.Deserialize<ShellPreferences>(serialized)!;
        check(roundTrip.HowlingProtectionEnabled,
            "防啸叫开关偏好可完整往返序列化");
    }
}
