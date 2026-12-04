namespace Vesper.Core;

// Zero-GC transparent soft-knee limiter for mixed float32 master output.
public static class MasterSoftLimiter
{
    public const float KneeThreshold = 0.85f;
    public const float Ceiling = 0.98f;
    private const float Headroom = Ceiling - KneeThreshold; // 0.13f

    public static float LimitSample(float sample)
    {
        if (!float.IsFinite(sample)) return 0f;
        float abs = MathF.Abs(sample);
        if (abs <= KneeThreshold) return sample;
        float excess = abs - KneeThreshold;
        float shaped = KneeThreshold + Headroom * MathF.Tanh(excess / Headroom);
        return sample < 0f ? -shaped : shaped;
    }

    public static void ProcessStereo(ref float left, ref float right)
    {
        left = LimitSample(left);
        right = LimitSample(right);
    }
}
