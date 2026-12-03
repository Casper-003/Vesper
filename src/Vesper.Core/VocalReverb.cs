namespace Vesper.Core;

public enum VocalReverbPreset
{
    Off = 0,
    Soft = 1,
    Ktv = 2,
    Hall = 3
}

public static class VocalReverbPresets
{
    public static readonly VocalReverbPreset[] All =
    [
        VocalReverbPreset.Off,
        VocalReverbPreset.Soft,
        VocalReverbPreset.Ktv,
        VocalReverbPreset.Hall
    ];

    public static string GetDisplayName(VocalReverbPreset preset) => preset switch
    {
        VocalReverbPreset.Soft => "轻柔",
        VocalReverbPreset.Ktv => "KTV",
        VocalReverbPreset.Hall => "剧场",
        _ => "关闭"
    };

    public static double GetRecommendedIntensity(VocalReverbPreset preset) => preset switch
    {
        VocalReverbPreset.Soft => 30,
        VocalReverbPreset.Ktv => 55,
        VocalReverbPreset.Hall => 75,
        _ => 0
    };

    public static string ToStorageName(VocalReverbPreset preset) => preset switch
    {
        VocalReverbPreset.Soft => "Soft",
        VocalReverbPreset.Ktv => "Ktv",
        VocalReverbPreset.Hall => "Hall",
        _ => "Off"
    };

    public static VocalReverbPreset Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "soft" => VocalReverbPreset.Soft,
        "ktv" => VocalReverbPreset.Ktv,
        "hall" => VocalReverbPreset.Hall,
        _ => VocalReverbPreset.Off
    };
}

/// <summary>
/// Zero-GC stereo vocal reverb (pre-delay + 120 Hz HPF + 8L/8R damped comb + 4L/4R allpass).
/// All delay lines are pre-allocated in the constructor for real-time audio threads.
/// </summary>
public sealed class VocalReverb
{
    private const float InputScale = 0.015f;
    private const float AllpassFeedback = 0.5f;
    private const int StereoSpread = 23;
    private static readonly int[] CombTunings = [1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617];
    private static readonly int[] AllpassTunings = [556, 441, 341, 225];

    private struct CombFilter
    {
        public float[] Buffer;
        public int Index;
        public float FilterStore;

        public float Process(float input, float feedback, float damp1, float damp2)
        {
            float output = Buffer[Index];
            if (MathF.Abs(output) < 1e-18f) output = 0f;

            FilterStore = output * damp2 + FilterStore * damp1;
            if (MathF.Abs(FilterStore) < 1e-18f) FilterStore = 0f;

            Buffer[Index] = input + FilterStore * feedback;
            if (++Index >= Buffer.Length) Index = 0;
            return output;
        }

        public void Clear()
        {
            Array.Clear(Buffer);
            Index = 0;
            FilterStore = 0f;
        }
    }

    private struct AllpassFilter
    {
        public float[] Buffer;
        public int Index;

        public float Process(float input)
        {
            float buffered = Buffer[Index];
            if (MathF.Abs(buffered) < 1e-18f) buffered = 0f;

            float output = -input + buffered;
            Buffer[Index] = input + buffered * AllpassFeedback;
            if (++Index >= Buffer.Length) Index = 0;
            return output;
        }

        public void Clear()
        {
            Array.Clear(Buffer);
            Index = 0;
        }
    }

    private readonly CombFilter[] combsL;
    private readonly CombFilter[] combsR;
    private readonly AllpassFilter[] allpassesL;
    private readonly AllpassFilter[] allpassesR;
    private readonly float[] preDelayBuffer;
    private readonly float hpfAlpha;
    private readonly float paramStep;

    private int preDelayIndex;
    private float hpfPrevInput, hpfPrevOutput;
    private float wetGain, sendGain, feedback, damping;
    private float targetWet, targetSend, targetFeedback = 0.76f, targetDamping = 0.5f;
    private float tailEnergy;

    public VocalReverb(int sampleRate)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));

        double scale = sampleRate / 44100.0;
        combsL = new CombFilter[CombTunings.Length];
        combsR = new CombFilter[CombTunings.Length];
        for (int i = 0; i < CombTunings.Length; i++)
        {
            int lenL = Math.Max(8, (int)Math.Round(CombTunings[i] * scale));
            int lenR = Math.Max(8, (int)Math.Round((CombTunings[i] + StereoSpread) * scale));
            if (lenR == lenL) lenR = lenL + 1;
            combsL[i] = new CombFilter { Buffer = new float[lenL] };
            combsR[i] = new CombFilter { Buffer = new float[lenR] };
        }

        allpassesL = new AllpassFilter[AllpassTunings.Length];
        allpassesR = new AllpassFilter[AllpassTunings.Length];
        for (int i = 0; i < AllpassTunings.Length; i++)
        {
            int lenL = Math.Max(4, (int)Math.Round(AllpassTunings[i] * scale));
            int lenR = Math.Max(4, (int)Math.Round((AllpassTunings[i] + StereoSpread) * scale));
            if (lenR == lenL) lenR = lenL + 1;
            allpassesL[i] = new AllpassFilter { Buffer = new float[lenL] };
            allpassesR[i] = new AllpassFilter { Buffer = new float[lenR] };
        }

        preDelayBuffer = new float[Math.Max(1, (int)Math.Round(sampleRate * 0.016))];

        // 120 Hz one-pole high-pass filter for wet send clarity.
        double dt = 1.0 / sampleRate;
        double rc = 1.0 / (2.0 * Math.PI * 120.0);
        hpfAlpha = (float)(rc / (rc + dt));

        paramStep = (float)(1.0 - Math.Exp(-1.0 / (0.015 * sampleRate)));
        feedback = targetFeedback;
        damping = targetDamping;
    }

    public void SetParameters(VocalReverbPreset preset, double intensityPercent)
    {
        double clamped = double.IsFinite(intensityPercent) ? Math.Clamp(intensityPercent, 0.0, 100.0) : 0.0;
        if (preset == VocalReverbPreset.Off || clamped <= 0.001)
        {
            targetWet = 0f;
            targetSend = 0f;
            return;
        }

        float norm = (float)(clamped / 100.0);
        (float baseFeedback, float baseDamping, float maxWet) = preset switch
        {
            VocalReverbPreset.Soft => (0.76f, 0.58f, 0.42f),
            VocalReverbPreset.Ktv => (0.85f, 0.40f, 0.62f),
            VocalReverbPreset.Hall => (0.91f, 0.28f, 0.78f),
            _ => (0.0f, 0.50f, 0.0f)
        };

        targetFeedback = Math.Clamp(baseFeedback * (0.85f + 0.15f * norm), 0f, 0.955f);
        targetDamping = Math.Clamp(baseDamping, 0.05f, 0.90f);
        targetSend = 1f;
        targetWet = maxWet * norm;
    }

    public void ProcessStereo(float input, out float left, out float right)
    {
        float clean = float.IsFinite(input) ? Math.Clamp(input, -1f, 1f) : 0f;

        wetGain += (targetWet - wetGain) * paramStep;
        sendGain += (targetSend - sendGain) * paramStep;
        feedback += (targetFeedback - feedback) * paramStep;
        damping += (targetDamping - damping) * paramStep;

        if (targetWet == 0f && wetGain < 1e-5f && tailEnergy < 1e-6f)
        {
            wetGain = 0f;
            left = clean;
            right = clean;
            return;
        }

        float send = clean * sendGain;
        float hpf = hpfAlpha * (hpfPrevOutput + send - hpfPrevInput);
        hpfPrevInput = send;
        hpfPrevOutput = MathF.Abs(hpf) < 1e-18f ? 0f : hpf;

        float preDelayed = preDelayBuffer[preDelayIndex];
        preDelayBuffer[preDelayIndex] = hpf;
        if (++preDelayIndex >= preDelayBuffer.Length) preDelayIndex = 0;

        float combInput = preDelayed * InputScale;
        float damp1 = damping;
        float damp2 = 1f - damp1;

        float wetL = 0f;
        float wetR = 0f;
        for (int i = 0; i < combsL.Length; i++)
        {
            wetL += combsL[i].Process(combInput, feedback, damp1, damp2);
            wetR += combsR[i].Process(combInput, feedback, damp1, damp2);
        }

        for (int i = 0; i < allpassesL.Length; i++)
        {
            wetL = allpassesL[i].Process(wetL);
            wetR = allpassesR[i].Process(wetR);
        }

        float peak = MathF.Max(MathF.Abs(wetL), MathF.Abs(wetR));
        tailEnergy = peak >= tailEnergy ? peak : tailEnergy * 0.999f;
        if (tailEnergy < 1e-7f) tailEnergy = 0f;

        float dryGain = 1f - wetGain * 0.22f;
        left = SoftClamp(clean * dryGain + wetL * wetGain);
        right = SoftClamp(clean * dryGain + wetR * wetGain);
    }

    public void Reset()
    {
        for (int i = 0; i < combsL.Length; i++)
        {
            combsL[i].Clear();
            combsR[i].Clear();
        }
        for (int i = 0; i < allpassesL.Length; i++)
        {
            allpassesL[i].Clear();
            allpassesR[i].Clear();
        }
        Array.Clear(preDelayBuffer);
        preDelayIndex = 0;
        hpfPrevInput = 0f;
        hpfPrevOutput = 0f;
        tailEnergy = 0f;
        wetGain = targetWet;
        sendGain = targetSend;
        feedback = targetFeedback;
        damping = targetDamping;
    }

    private static float SoftClamp(float value)
    {
        if (!float.IsFinite(value)) return 0f;
        float abs = MathF.Abs(value);
        if (abs <= 0.95f) return value;
        float limited = 0.95f + 0.05f * MathF.Tanh((abs - 0.95f) / 0.05f);
        return Math.Clamp(value >= 0f ? limited : -limited, -1f, 1f);
    }
}
