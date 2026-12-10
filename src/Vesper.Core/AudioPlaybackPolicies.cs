namespace Vesper.Core;

/// <summary>
/// Pure deterministic policies for WASAPI buffer sizing, PCM quantization,
/// and GPU-yield pacing during active audio playback.
/// </summary>
public static class AudioPlaybackPolicies
{
    public const long DefaultPurePlaybackBufferMs = 40;
    public const long MaxPurePlaybackBufferHns = 1_000_000; // 100 ms
    public const long SeparationGpuPromotionCooldownMs = 3_000;

    /// <summary>
    /// Computes an integer multiple of <paramref name="defaultPeriodHns"/> that is at least
    /// <paramref name="targetMs"/> milliseconds (capped at 100 ms) for glitch-free shared playback.
    /// </summary>
    public static long ComputeAlignedSharedBufferHns(long defaultPeriodHns, long targetMs = DefaultPurePlaybackBufferMs)
    {
        long safePeriod = Math.Max(10_000L, defaultPeriodHns); // >= 1 ms
        long targetHns = Math.Max(safePeriod, Math.Max(1L, targetMs) * 10_000L);
        long periods = Math.Max(4L, (targetHns + safePeriod - 1L) / safePeriod);
        long duration = periods * safePeriod;
        if (duration > MaxPurePlaybackBufferHns)
        {
            long maxPeriods = Math.Max(1L, MaxPurePlaybackBufferHns / safePeriod);
            duration = maxPeriods * safePeriod;
        }
        return Math.Max(safePeriod, duration);
    }

    /// <summary>
    /// Builds an ordered descending list of Exclusive-mode buffer durations (in 100ns units).
    /// When <paramref name="lowLatencyPeriod"/> is true (ear monitoring on), prefers hardware minimum.
    /// When false (pure playback), prefers ~40/30/20 ms aligned multiples of defaultPeriod before falling back.
    /// </summary>
    public static IReadOnlyList<long> BuildExclusiveBufferCandidatesHns(
        long defaultPeriodHns,
        long minimumPeriodHns,
        bool lowLatencyPeriod,
        long minLimitHns = 0,
        long maxLimitHns = 0)
    {
        long safeMin = Math.Max(1L, minimumPeriodHns);
        long safeDefault = Math.Max(safeMin, defaultPeriodHns);

        if (lowLatencyPeriod)
            return [safeMin];

        var candidates = new List<long>(6);

        void AddIfValid(long hns)
        {
            long clamped = Math.Max(safeMin, hns);
            if (minLimitHns > 0 && clamped < minLimitHns) clamped = minLimitHns;
            if (maxLimitHns > 0 && clamped > maxLimitHns) clamped = maxLimitHns;
            if (clamped < safeMin) return;
            if (!candidates.Contains(clamped))
                candidates.Add(clamped);
        }

        // Prefer 40 ms -> 30 ms -> 20 ms aligned to defaultPeriod, then defaultPeriod, then minimum.
        foreach (long targetMs in new[] { 40L, 30L, 20L })
        {
            long targetHns = targetMs * 10_000L;
            long count = Math.Max(1L, (targetHns + safeDefault - 1L) / safeDefault);
            AddIfValid(Math.Min(count * safeDefault, MaxPurePlaybackBufferHns));
        }

        AddIfValid(safeDefault);
        AddIfValid(safeMin);
        return candidates;
    }

    /// <summary>
    /// Computes the maximum queued output frames for Shared LowLatency mode when capture is active.
    /// Keeping two periods queued while a media deck is playing prevents 0-ms jitter starvation
    /// while staying within the shared endpoint's buffer capacity.
    /// </summary>
    public static uint ComputeSharedCaptureMaxQueuedFrames(uint periodFrames, uint capacityFrames, bool hasActiveDeck)
    {
        if (capacityFrames == 0 || periodFrames == 0) return 0;
        if (!hasActiveDeck) return Math.Min(periodFrames, capacityFrames);
        return (uint)Math.Min((ulong)periodFrames * 2UL, capacityFrames);
    }

    public static short QuantizePcm16(float sample)
    {
        if (!float.IsFinite(sample)) return 0;
        double clamped = Math.Clamp((double)sample, -1.0, 1.0);
        return (short)Math.Clamp(Math.Round(clamped * 32767.0), short.MinValue, short.MaxValue);
    }

    public static int QuantizePcm24(float sample)
    {
        if (!float.IsFinite(sample)) return 0;
        double clamped = Math.Clamp((double)sample, -1.0, 1.0);
        return (int)Math.Clamp(Math.Round(clamped * 8388607.0), -8388608.0, 8388607.0);
    }

    public static int QuantizePcm32(float sample)
    {
        if (!float.IsFinite(sample)) return 0;
        double clamped = Math.Clamp((double)sample, -1.0, 1.0);
        return (int)Math.Clamp(Math.Round(clamped * 2147483647.0), int.MinValue, int.MaxValue);
    }

    /// <summary>
    /// Encodes a 24-bit sample MSB-aligned into a 32-bit container (24-in-32 PCM).
    /// </summary>
    public static int QuantizePcm24In32(float sample) => QuantizePcm24(sample) << 8;

    /// <summary>
    /// Encodes a PCM sample with <paramref name="validBits"/> valid bits MSB-aligned in a 32-bit container,
    /// keeping all unused lower padding bits strictly zero.
    /// </summary>
    public static int QuantizePcmIn32(float sample, int validBits)
    {
        if (validBits >= 32) return QuantizePcm32(sample);
        if (validBits == 24) return QuantizePcm24In32(sample);
        if (validBits <= 1 || !float.IsFinite(sample)) return 0;

        int shift = 32 - validBits;
        long maxPos = (1L << (validBits - 1)) - 1L;
        long minNeg = -(1L << (validBits - 1));
        double clamped = Math.Clamp((double)sample, -1.0, 1.0);
        int quantized = (int)Math.Clamp(Math.Round(clamped * maxPos), minNeg, maxPos);
        return quantized << shift;
    }
}

public enum SeparationPlaybackPolicy
{
    AlwaysGpu = 0,
    YieldGpu = 1,
    PauseDuringPlayback = 2
}

public static class SeparationPlaybackPolicies
{
    public const SeparationPlaybackPolicy Default = SeparationPlaybackPolicy.AlwaysGpu;

    public static SeparationPlaybackPolicy Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Default;
        if (string.Equals(value, nameof(SeparationPlaybackPolicy.AlwaysGpu), StringComparison.OrdinalIgnoreCase))
            return SeparationPlaybackPolicy.AlwaysGpu;
        if (string.Equals(value, nameof(SeparationPlaybackPolicy.YieldGpu), StringComparison.OrdinalIgnoreCase))
            return SeparationPlaybackPolicy.YieldGpu;
        if (string.Equals(value, nameof(SeparationPlaybackPolicy.PauseDuringPlayback), StringComparison.OrdinalIgnoreCase))
            return SeparationPlaybackPolicy.PauseDuringPlayback;
        return Default;
    }

    public static string ToStorageName(SeparationPlaybackPolicy policy) => policy switch
    {
        SeparationPlaybackPolicy.AlwaysGpu => nameof(SeparationPlaybackPolicy.AlwaysGpu),
        SeparationPlaybackPolicy.YieldGpu => nameof(SeparationPlaybackPolicy.YieldGpu),
        SeparationPlaybackPolicy.PauseDuringPlayback => nameof(SeparationPlaybackPolicy.PauseDuringPlayback),
        _ => nameof(SeparationPlaybackPolicy.AlwaysGpu)
    };
}

/// <summary>
/// Decides how AI accompaniment separation behaves during active foreground audio playback / ear monitoring:
/// <list type="bullet">
/// <item><see cref="SeparationPlaybackPolicy.AlwaysGpu"/>: keep DirectML GPU active (with light pacing) for maximum speed.</item>
/// <item><see cref="SeparationPlaybackPolicy.YieldGpu"/>: immediately demote GPU to quiet CPU while playing, promoting back after a 3 s quiet cooldown.</item>
/// <item><see cref="SeparationPlaybackPolicy.PauseDuringPlayback"/>: pause chunk execution (0% CPU/GPU) while playing, resuming after a 3 s quiet cooldown.</item>
/// </list>
/// </summary>
public sealed class SeparationGpuYieldPolicy
{
    private readonly long gpuPromotionCooldownMs;
    private int playbackActive;
    private int policyValue = (int)SeparationPlaybackPolicies.Default;
    private long lastPlaybackActiveTickMs = long.MinValue;

    public SeparationGpuYieldPolicy(
        long gpuPromotionCooldownMs = AudioPlaybackPolicies.SeparationGpuPromotionCooldownMs,
        SeparationPlaybackPolicy initialPolicy = SeparationPlaybackPolicies.Default)
    {
        this.gpuPromotionCooldownMs = Math.Max(0, gpuPromotionCooldownMs);
        policyValue = (int)initialPolicy;
    }

    public bool IsPlaybackActive => Volatile.Read(ref playbackActive) != 0;

    public SeparationPlaybackPolicy Policy
    {
        get => (SeparationPlaybackPolicy)Volatile.Read(ref policyValue);
        set => Volatile.Write(ref policyValue, (int)value);
    }

    public void SetPlaybackActive(bool active, long nowTickMs)
    {
        if (active)
        {
            Volatile.Write(ref lastPlaybackActiveTickMs, nowTickMs);
            Volatile.Write(ref playbackActive, 1);
        }
        else
        {
            if (Volatile.Read(ref playbackActive) != 0)
                Volatile.Write(ref lastPlaybackActiveTickMs, nowTickMs);
            Volatile.Write(ref playbackActive, 0);
        }
    }

    public bool IsInPlaybackProtectionWindow(long nowTickMs)
    {
        if (Volatile.Read(ref playbackActive) != 0)
            return true;

        long lastActive = Volatile.Read(ref lastPlaybackActiveTickMs);
        if (lastActive == long.MinValue)
            return false;

        long elapsed = nowTickMs - lastActive;
        return elapsed >= 0 && elapsed < gpuPromotionCooldownMs;
    }

    public bool ShouldYieldGpuToCpu(long nowTickMs) =>
        Policy == SeparationPlaybackPolicy.YieldGpu && IsInPlaybackProtectionWindow(nowTickMs);

    public bool ShouldPauseWork(long nowTickMs) =>
        Policy == SeparationPlaybackPolicy.PauseDuringPlayback && IsInPlaybackProtectionWindow(nowTickMs);
}
