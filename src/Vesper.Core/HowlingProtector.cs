namespace Vesper.Core;

/// <summary>
/// Tunable parameters for the three-layer zero-GC real-time anti-howling protector.
/// </summary>
public readonly record struct HowlingProtectorOptions()
{
    public float FrequencyShiftHz { get; init; } = 3.5f;
    public int NotchSlotCount { get; init; } = 8;
    public float NotchQ { get; init; } = 22.0f;
    public float InitialNotchDepthDb { get; init; } = -9.0f;
    public float NotchStepDb { get; init; } = -4.5f;
    public float MaxNotchDepthDb { get; init; } = -24.0f;
    public float BaseHoldSeconds { get; init; } = 6.0f;
    public float PersistentHoldSeconds { get; init; } = 14.0f;
    public float BaseReleaseDbPerSecond { get; init; } = 3.0f;
    public float PersistentReleaseDbPerSecond { get; init; } = 1.5f;
    public float PnprThresholdDb { get; init; } = 16.0f;
    public float PaprThresholdDb { get; init; } = 14.5f;
    public float MinPeakDbfs { get; init; } = -36.0f;
    public float RunawayBypassDbfs { get; init; } = -6.0f;
    public float LimiterSoftKneeStart { get; init; } = 0.50f;
    public float LimiterThreshold { get; init; } = 0.78f;
    public float LimiterCeiling { get; init; } = 0.95f;
    public float EnableCrossfadeSeconds { get; init; } = 0.015f;
}

/// <summary>
/// Zero-GC, zero-buffering-latency real-time anti-howling protection for KTV vocal monitoring:
/// 1) 4+4 allpass Hilbert SSB micro-frequency shifter (+3.5 Hz default),
/// 2) 8-slot adaptive narrowband notch bank fed by a zero-GC sidechain FFT detector with vocal harmonic guard,
/// 3) Soft-knee dual-release fast safety limiter.
/// </summary>
public sealed class HowlingProtector
{
    // Olli Niemitalo 4+4 cascaded 2nd-order allpass Hilbert phase-splitter (transition coefficients a; biquad uses a^2).
    private static readonly double[] BranchQCoeffs =
    [
        0.6923878 * 0.6923878,
        0.9360654322959 * 0.9360654322959,
        0.9882295226860 * 0.9882295226860,
        0.9987488452737 * 0.9987488452737
    ];

    private static readonly double[] BranchICoeffs =
    [
        0.4021921162426 * 0.4021921162426,
        0.8561710882420 * 0.8561710882420,
        0.9722909545651 * 0.9722909545651,
        0.9952884791278 * 0.9952884791278
    ];

    private const int MaxCandidatesPerHop = 4;
    private const int CandidateTrackerCapacity = 8;

    private struct AllpassSection
    {
        public double Coeff;
        public double X1, X2, Y1, Y2;

        public double Process(double input)
        {
            double output = Coeff * (input + Y2) - X2;
            if (Math.Abs(output) < 1e-18) output = 0.0;
            X2 = X1;
            X1 = input;
            Y2 = Y1;
            Y1 = output;
            return output;
        }

        public void Clear()
        {
            X1 = 0.0;
            X2 = 0.0;
            Y1 = 0.0;
            Y2 = 0.0;
        }
    }

    private struct AdaptiveNotchSlot
    {
        public bool Active;
        public float FrequencyHz;
        public float TargetDepthDb;
        public float CurrentDepthDb;
        public float AppliedDepthDb;
        public float AppliedFreqHz;
        public int HoldSamplesRemaining;
        public int HitCount;
        public int RetriggerCooldownHops;

        // Normalized RBJ Peaking EQ biquad coefficients + Direct Form II Transposed state.
        public float B0, B1, B2, A1, A2;
        public float Z1, Z2;

        public void Reset()
        {
            Active = false;
            FrequencyHz = 0f;
            TargetDepthDb = 0f;
            CurrentDepthDb = 0f;
            AppliedDepthDb = 0f;
            AppliedFreqHz = 0f;
            HoldSamplesRemaining = 0;
            HitCount = 0;
            RetriggerCooldownHops = 0;
            B0 = 1f;
            B1 = 0f;
            B2 = 0f;
            A1 = 0f;
            A2 = 0f;
            Z1 = 0f;
            Z2 = 0f;
        }

        public void UpdateCoefficients(int sampleRate, float q)
        {
            AppliedDepthDb = CurrentDepthDb;
            AppliedFreqHz = FrequencyHz;
            if (FrequencyHz <= 0f || CurrentDepthDb >= -0.05f)
            {
                B0 = 1f;
                B1 = 0f;
                B2 = 0f;
                A1 = 0f;
                A2 = 0f;
                return;
            }

            float clampedFreq = Math.Clamp(FrequencyHz, 40f, sampleRate * 0.45f);
            double w0 = 2.0 * Math.PI * clampedFreq / sampleRate;
            double cosW0 = Math.Cos(w0);
            double sinW0 = Math.Sin(w0);
            double alpha = sinW0 / (2.0 * Math.Max(1.0f, q));
            double a = Math.Pow(10.0, CurrentDepthDb / 40.0);

            double b0 = 1.0 + alpha * a;
            double b1 = -2.0 * cosW0;
            double b2 = 1.0 - alpha * a;
            double a0 = 1.0 + alpha / a;
            double a1 = -2.0 * cosW0;
            double a2 = 1.0 - alpha / a;
            double invA0 = 1.0 / a0;

            B0 = (float)(b0 * invA0);
            B1 = (float)(b1 * invA0);
            B2 = (float)(b2 * invA0);
            A1 = (float)(a1 * invA0);
            A2 = (float)(a2 * invA0);
        }

        public float Process(float input)
        {
            float output = B0 * input + Z1;
            if (MathF.Abs(output) < 1e-18f) output = 0f;
            float nextZ1 = B1 * input - A1 * output + Z2;
            float nextZ2 = B2 * input - A2 * output;
            Z1 = MathF.Abs(nextZ1) < 1e-18f ? 0f : nextZ1;
            Z2 = MathF.Abs(nextZ2) < 1e-18f ? 0f : nextZ2;
            return output;
        }
    }

    private struct CandidateTracker
    {
        public bool Active;
        public float FrequencyHz;
        public int Streak;
        public int MissedHops;
    }

    private readonly int sampleRate;
    private readonly HowlingProtectorOptions options;

    // Layer 1: Hilbert SSB state
    private readonly AllpassSection[] branchI;
    private readonly AllpassSection[] branchQ;
    private float branchQDelay;
    private double oscPhase;
    private readonly double oscPhaseIncrement;

    // Layer 2: Notch bank + zero-GC sidechain FFT detector
    private readonly AdaptiveNotchSlot[] notches;
    private readonly float notchAttackStepDb;
    private readonly float baseReleaseStepDb;
    private readonly float persistentReleaseStepDb;
    private readonly int baseHoldSamples;
    private readonly int persistentHoldSamples;

    private readonly int fftSize;
    private readonly int hopSize;
    private readonly int minDetectBin;
    private readonly int maxDetectBin;
    private readonly float binHz;
    private readonly float[] sidechainRing;
    private readonly float[] hannWindow;
    private readonly float[] fftReal;
    private readonly float[] fftImag;
    private readonly float[] powerSpectrum;
    private readonly float[] twiddleCos;
    private readonly float[] twiddleSin;
    private readonly int[] bitReverse;
    private readonly CandidateTracker[] candidateTrackers;
    private readonly float[] peakFreqs;
    private readonly float[] peakDbfs;
    private readonly float[] peakPnprs;
    private readonly float[] peakPaprs;
    private int ringWriteIndex;
    private int samplesSinceLastHop;

    // Layer 3: Soft-knee dual-release fast limiter
    private readonly float limiterAttackCoeff;
    private readonly float limiterFastReleaseCoeff;
    private readonly float limiterSlowReleaseCoeff;
    private readonly int overloadSustainThresholdSamples;
    private readonly float minPeakPowerLinear;
    private readonly int suppressVisualHoldSamples;
    private float limiterEnvelope;
    private int overloadSustainSamples;
    private float limiterGainReductionDb;
    private int suppressHoldRemaining;

    // Bypass / crossfade state
    private readonly float enableStep;
    private float enableMix;
    private bool wasEnabled;

    public HowlingProtector(int sampleRate)
        : this(sampleRate, new HowlingProtectorOptions())
    {
    }

    public HowlingProtector(int sampleRate, HowlingProtectorOptions options)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));

        this.sampleRate = sampleRate;
        this.options = SanitizeOptions(options);

        // Layer 1 initialization
        branchI = new AllpassSection[BranchICoeffs.Length];
        branchQ = new AllpassSection[BranchQCoeffs.Length];
        for (int i = 0; i < BranchICoeffs.Length; i++)
        {
            branchI[i] = new AllpassSection { Coeff = BranchICoeffs[i] };
            branchQ[i] = new AllpassSection { Coeff = BranchQCoeffs[i] };
        }
        oscPhaseIncrement = 2.0 * Math.PI * this.options.FrequencyShiftHz / sampleRate;

        // Layer 2 notch bank initialization
        int slotCount = this.options.NotchSlotCount;
        notches = new AdaptiveNotchSlot[slotCount];
        for (int i = 0; i < slotCount; i++)
            notches[i].Reset();

        // Depth transitions ~20 ms on attack (over full MaxNotchDepthDb range)
        float attackSamples = Math.Max(1f, 0.020f * sampleRate);
        notchAttackStepDb = Math.Abs(this.options.MaxNotchDepthDb) / attackSamples;
        baseReleaseStepDb = this.options.BaseReleaseDbPerSecond / sampleRate;
        persistentReleaseStepDb = this.options.PersistentReleaseDbPerSecond / sampleRate;
        baseHoldSamples = Math.Max(1, (int)Math.Round(this.options.BaseHoldSeconds * sampleRate));
        persistentHoldSamples = Math.Max(baseHoldSamples, (int)Math.Round(this.options.PersistentHoldSeconds * sampleRate));

        // Layer 2 zero-GC sidechain FFT initialization
        fftSize = sampleRate >= 72000 ? 2048 : 1024;
        hopSize = fftSize / 2;
        binHz = (float)sampleRate / fftSize;
        minDetectBin = Math.Max(3, (int)Math.Ceiling(180f / binHz));
        float upperDetectHz = Math.Min(10000f, sampleRate * 0.42f);
        maxDetectBin = Math.Min(fftSize / 2 - 3, Math.Max(minDetectBin + 4, (int)Math.Floor(upperDetectHz / binHz)));

        sidechainRing = new float[fftSize];
        hannWindow = new float[fftSize];
        fftReal = new float[fftSize];
        fftImag = new float[fftSize];
        powerSpectrum = new float[fftSize / 2 + 1];
        twiddleCos = new float[fftSize / 2];
        twiddleSin = new float[fftSize / 2];
        bitReverse = new int[fftSize];
        candidateTrackers = new CandidateTracker[CandidateTrackerCapacity];
        peakFreqs = new float[MaxCandidatesPerHop];
        peakDbfs = new float[MaxCandidatesPerHop];
        peakPnprs = new float[MaxCandidatesPerHop];
        peakPaprs = new float[MaxCandidatesPerHop];

        int logN = 0;
        for (int temp = fftSize; temp > 1; temp >>= 1) logN++;
        for (int i = 0; i < fftSize; i++)
        {
            hannWindow[i] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / fftSize));
            int rev = 0;
            int val = i;
            for (int b = 0; b < logN; b++)
            {
                rev = (rev << 1) | (val & 1);
                val >>= 1;
            }
            bitReverse[i] = rev;
        }
        for (int k = 0; k < fftSize / 2; k++)
        {
            double angle = -2.0 * Math.PI * k / fftSize;
            twiddleCos[k] = (float)Math.Cos(angle);
            twiddleSin[k] = (float)Math.Sin(angle);
        }

        minPeakPowerLinear = MathF.Pow(10f, this.options.MinPeakDbfs / 10f);

        // Layer 3 fast safety limiter initialization
        limiterAttackCoeff = (float)(1.0 - Math.Exp(-1.0 / (0.0003 * sampleRate)));
        limiterFastReleaseCoeff = (float)(1.0 - Math.Exp(-1.0 / (0.035 * sampleRate)));
        limiterSlowReleaseCoeff = (float)(1.0 - Math.Exp(-1.0 / (0.140 * sampleRate)));
        overloadSustainThresholdSamples = Math.Max(1, (int)Math.Round(0.015 * sampleRate));
        suppressVisualHoldSamples = Math.Max(1, (int)Math.Round(0.400 * sampleRate));

        enableStep = (float)(1.0 - Math.Exp(-1.0 / (Math.Max(0.001f, this.options.EnableCrossfadeSeconds) * sampleRate)));
    }

    public bool IsSuppressing => suppressHoldRemaining > 0;

    public int ActiveNotchCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < notches.Length; i++)
            {
                if (notches[i].Active && notches[i].CurrentDepthDb <= -3.0f)
                    count++;
            }
            return count;
        }
    }

    public float MaxNotchDepthDb
    {
        get
        {
            float deepest = 0f;
            for (int i = 0; i < notches.Length; i++)
            {
                if (notches[i].Active && notches[i].CurrentDepthDb < deepest)
                    deepest = notches[i].CurrentDepthDb;
            }
            return deepest;
        }
    }

    public float LimiterGainReductionDb => limiterGainReductionDb;

    public float Process(float input, bool enabled, bool allowDetection = true)
    {
        float raw = float.IsFinite(input) ? Math.Clamp(input, -8f, 8f) : 0f;
        float clean = Math.Clamp(raw, -1f, 1f);

        if (enabled && !wasEnabled && enableMix < 1e-5f)
        {
            ResetInternalState();
        }
        wasEnabled = enabled;

        float targetMix = enabled ? 1f : 0f;
        enableMix += (targetMix - enableMix) * enableStep;

        if (!enabled && enableMix < 1e-5f)
        {
            enableMix = 0f;
            if (suppressHoldRemaining > 0 || limiterGainReductionDb > 0f)
                ResetInternalState();
            return clean;
        }

        // Layer 1: Zero-latency SSB Hilbert frequency shifter (+3.5 Hz default)
        float shifted = ProcessFrequencyShift(raw);

        // Layer 2: Adaptive narrowband notch bank (active slots only)
        float notched = shifted;
        bool anyNotchDeep = false;
        for (int i = 0; i < notches.Length; i++)
        {
            ref AdaptiveNotchSlot slot = ref notches[i];
            if (!slot.Active) continue;

            if (slot.CurrentDepthDb > slot.TargetDepthDb)
            {
                slot.CurrentDepthDb = Math.Max(slot.TargetDepthDb, slot.CurrentDepthDb - notchAttackStepDb);
            }
            else if (slot.HoldSamplesRemaining > 0)
            {
                slot.HoldSamplesRemaining--;
            }
            else
            {
                float releaseStep = slot.HitCount >= 2 || slot.TargetDepthDb <= -12f
                    ? persistentReleaseStepDb
                    : baseReleaseStepDb;
                slot.TargetDepthDb = Math.Min(0f, slot.TargetDepthDb + releaseStep);
                slot.CurrentDepthDb = Math.Min(0f, slot.CurrentDepthDb + releaseStep);
                if (slot.CurrentDepthDb >= -0.05f && slot.TargetDepthDb >= -0.05f)
                {
                    slot.Reset();
                    continue;
                }
            }

            if (MathF.Abs(slot.CurrentDepthDb - slot.AppliedDepthDb) > 0.15f
                || MathF.Abs(slot.FrequencyHz - slot.AppliedFreqHz) > 0.5f)
            {
                slot.UpdateCoefficients(sampleRate, options.NotchQ);
            }

            notched = slot.Process(notched);
            if (slot.CurrentDepthDb <= -3.0f) anyNotchDeep = true;
        }

        // Sidechain spectral detection taps post-notch signal (closed-loop self-regulating)
        if (enabled && allowDetection)
        {
            sidechainRing[ringWriteIndex] = notched;
            if (++ringWriteIndex >= fftSize) ringWriteIndex = 0;

            if (++samplesSinceLastHop >= hopSize)
            {
                samplesSinceLastHop = 0;
                AnalyzeSidechainSpectrum();
            }
        }
        else if (!allowDetection)
        {
            // Keep ring buffer flushed cleanly when muted/underrunning so stale peaks never trigger on unmute.
            sidechainRing[ringWriteIndex] = 0f;
            if (++ringWriteIndex >= fftSize) ringWriteIndex = 0;
            samplesSinceLastHop = 0;
            ClearCandidateTrackers();
        }

        // Layer 3: Soft-knee dual-release fast safety limiter
        float limited = ProcessSafetyLimiter(notched);

        bool activeSuppression = enabled && allowDetection && (anyNotchDeep || limiterGainReductionDb >= 3.0f);
        if (activeSuppression)
            suppressHoldRemaining = suppressVisualHoldSamples;
        else if (!enabled || !allowDetection)
            suppressHoldRemaining = 0;
        else if (suppressHoldRemaining > 0)
            suppressHoldRemaining--;

        float blended = clean + (limited - clean) * enableMix;
        return SoftClamp(blended, options.LimiterCeiling);
    }

    public void Reset()
    {
        enableMix = 0f;
        wasEnabled = false;
        ResetInternalState();
    }

    private void ResetInternalState()
    {
        for (int i = 0; i < branchI.Length; i++)
        {
            branchI[i].Clear();
            branchQ[i].Clear();
        }
        branchQDelay = 0f;
        oscPhase = 0.0;

        for (int i = 0; i < notches.Length; i++)
            notches[i].Reset();

        Array.Clear(sidechainRing);
        Array.Clear(fftReal);
        Array.Clear(fftImag);
        Array.Clear(powerSpectrum);
        ClearCandidateTrackers();
        ringWriteIndex = 0;
        samplesSinceLastHop = 0;

        limiterEnvelope = 0f;
        overloadSustainSamples = 0;
        limiterGainReductionDb = 0f;
        suppressHoldRemaining = 0;
    }

    private float ProcessFrequencyShift(float input)
    {
        if (MathF.Abs(options.FrequencyShiftHz) < 0.01f)
            return input;

        double qStage = branchQDelay;
        branchQDelay = input;
        for (int i = 0; i < branchQ.Length; i++)
            qStage = branchQ[i].Process(qStage);

        double iStage = input;
        for (int i = 0; i < branchI.Length; i++)
            iStage = branchI[i].Process(iStage);

        double cos = Math.Cos(oscPhase);
        double sin = Math.Sin(oscPhase);

        oscPhase += oscPhaseIncrement;
        if (oscPhase >= 2.0 * Math.PI)
            oscPhase -= 2.0 * Math.PI;
        else if (oscPhase < 0.0)
            oscPhase += 2.0 * Math.PI;

        // Upper-sideband shift (+FrequencyShiftHz): Q lags I by 90 deg -> I*cos - Q*sin
        return (float)(iStage * cos - qStage * sin);
    }

    private float ProcessSafetyLimiter(float input)
    {
        float abs = MathF.Abs(input);
        if (abs > limiterEnvelope)
        {
            limiterEnvelope += (abs - limiterEnvelope) * limiterAttackCoeff;
        }
        else
        {
            float releaseCoeff = overloadSustainSamples >= overloadSustainThresholdSamples
                ? limiterSlowReleaseCoeff
                : limiterFastReleaseCoeff;
            limiterEnvelope += (abs - limiterEnvelope) * releaseCoeff;
        }

        if (limiterEnvelope < 1e-12f) limiterEnvelope = 0f;

        if (limiterEnvelope > options.LimiterThreshold)
            overloadSustainSamples = Math.Min(overloadSustainThresholdSamples + sampleRate, overloadSustainSamples + 1);
        else if (overloadSustainSamples > 0)
            overloadSustainSamples = Math.Max(0, overloadSustainSamples - 2);

        float gain = 1f;
        float kneeStart = options.LimiterSoftKneeStart;
        float threshold = options.LimiterThreshold;
        if (limiterEnvelope > kneeStart)
        {
            if (limiterEnvelope >= threshold)
            {
                // Softly compress excess above threshold toward ceiling while keeping peak bounded.
                float compressed = threshold + (limiterEnvelope - threshold) * 0.12f;
                float targetPeak = Math.Min(options.LimiterCeiling, compressed);
                gain = targetPeak / limiterEnvelope;
            }
            else
            {
                // Quadratic soft-knee transition between kneeStart and threshold.
                float kneeWidth = Math.Max(0.05f, threshold - kneeStart);
                float t = (limiterEnvelope - kneeStart) / kneeWidth;
                float compressed = kneeStart + kneeWidth * (t - 0.12f * t * t);
                gain = compressed / limiterEnvelope;
            }
        }

        float grDb = gain < 0.999f ? -20f * MathF.Log10(Math.Max(gain, 1e-4f)) : 0f;
        limiterGainReductionDb = grDb;
        return input * gain;
    }

    private void AnalyzeSidechainSpectrum()
    {
        for (int i = 0; i < notches.Length; i++)
        {
            if (notches[i].Active && notches[i].RetriggerCooldownHops > 0)
                notches[i].RetriggerCooldownHops--;
        }

        // Copy chronological samples from sidechainRing with Hann window
        int readIdx = ringWriteIndex;
        for (int i = 0; i < fftSize; i++)
        {
            fftReal[i] = sidechainRing[readIdx] * hannWindow[i];
            fftImag[i] = 0f;
            if (++readIdx >= fftSize) readIdx = 0;
        }

        RunInPlaceRadix2Fft();

        // Normalize so 0 dBFS full-scale sine yields power ~ 1.0
        float normScale = 1f / (0.25f * fftSize * fftSize);
        double broadbandSum = 0.0;
        int broadbandCount = maxDetectBin - minDetectBin + 1;
        for (int k = 0; k <= fftSize / 2; k++)
        {
            float re = fftReal[k];
            float im = fftImag[k];
            float p = (re * re + im * im) * normScale;
            powerSpectrum[k] = p;
            if (k >= minDetectBin && k <= maxDetectBin)
                broadbandSum += p;
        }

        float broadbandMean = Math.Max((float)(broadbandSum / Math.Max(1, broadbandCount)), 1e-12f);
        if (broadbandMean < 1e-9f)
        {
            AgeCandidateTrackers(matchedMask: 0);
            return;
        }

        // Collect up to MaxCandidatesPerHop strongest spectral peaks
        int foundCount = 0;
        for (int k = minDetectBin; k <= maxDetectBin; k++)
        {
            float c = powerSpectrum[k];
            if (c < minPeakPowerLinear) continue;
            if (c < powerSpectrum[k - 1] || c <= powerSpectrum[k + 1]) continue;

            // Parabolic interpolation on log power for sub-bin (<3 Hz) accuracy
            float logL = MathF.Log(Math.Max(powerSpectrum[k - 1], 1e-15f));
            float logC = MathF.Log(Math.Max(c, 1e-15f));
            float logR = MathF.Log(Math.Max(powerSpectrum[k + 1], 1e-15f));
            float denom = logL - 2f * logC + logR;
            float delta = MathF.Abs(denom) > 1e-6f ? Math.Clamp(0.5f * (logL - logR) / denom, -0.5f, 0.5f) : 0f;
            float freqHz = (k + delta) * binHz;

            // Trimmed local sideband power: bins k±3 .. k±10 excluding top 2 neighbors
            float sideSum = 0f;
            float maxSide1 = 0f;
            float maxSide2 = 0f;
            int sideCount = 0;
            int start = Math.Max(2, k - 10);
            int end = Math.Min(fftSize / 2 - 2, k + 10);
            for (int b = start; b <= end; b++)
            {
                if (Math.Abs(b - k) <= 2) continue;
                float val = powerSpectrum[b];
                sideSum += val;
                sideCount++;
                if (val > maxSide1)
                {
                    maxSide2 = maxSide1;
                    maxSide1 = val;
                }
                else if (val > maxSide2)
                {
                    maxSide2 = val;
                }
            }
            if (sideCount <= 3) continue;
            float localNoise = Math.Max((sideSum - maxSide1 - maxSide2) / (sideCount - 2), 1e-12f);

            float peakDb = 10f * MathF.Log10(c);
            float pnprDb = 10f * MathF.Log10(c / localNoise);
            float paprDb = 10f * MathF.Log10(c / broadbandMean);

            if (pnprDb < options.PnprThresholdDb || paprDb < options.PaprThresholdDb)
                continue;

            InsertCandidatePeak(ref foundCount, freqHz, peakDb, pnprDb, paprDb);
        }

        if (foundCount == 0)
        {
            AgeCandidateTrackers(matchedMask: 0);
            return;
        }

        int matchedMask = 0;
        bool heavyLimiterOverload = limiterGainReductionDb >= 6.0f && overloadSustainSamples >= overloadSustainThresholdSamples;

        for (int p = 0; p < foundCount; p++)
        {
            float freq = peakFreqs[p];
            float peakDb = peakDbfs[p];
            float pnpr = peakPnprs[p];
            float papr = peakPaprs[p];

            bool harmonicVocalLike = peakDb < options.RunawayBypassDbfs && HasVocalHarmonicCompanions(freq, peakDb);
            if (harmonicVocalLike)
            {
                if (pnpr < options.PnprThresholdDb + 6.0f || papr < options.PaprThresholdDb + 5.5f)
                    continue;
            }

            int requiredStreak = harmonicVocalLike ? 6 : (heavyLimiterOverload ? 2 : 3);
            int trackerIdx = MatchOrAllocateTracker(freq, ref matchedMask);
            if (trackerIdx < 0) continue;

            if (candidateTrackers[trackerIdx].Streak >= requiredStreak)
            {
                EngageOrDeepenNotch(candidateTrackers[trackerIdx].FrequencyHz);
                candidateTrackers[trackerIdx].Streak = 0;
            }
        }

        AgeCandidateTrackers(matchedMask);
    }

    private void InsertCandidatePeak(ref int foundCount, float freqHz, float peakDb, float pnprDb, float paprDb)
    {
        // Keep sorted descending by peakDb up to MaxCandidatesPerHop
        int insertAt = foundCount;
        for (int i = 0; i < foundCount; i++)
        {
            if (peakDb > peakDbfs[i])
            {
                insertAt = i;
                break;
            }
        }
        if (insertAt >= MaxCandidatesPerHop) return;

        int limit = Math.Min(foundCount, MaxCandidatesPerHop - 1);
        for (int i = limit; i > insertAt; i--)
        {
            peakFreqs[i] = peakFreqs[i - 1];
            peakDbfs[i] = peakDbfs[i - 1];
            peakPnprs[i] = peakPnprs[i - 1];
            peakPaprs[i] = peakPaprs[i - 1];
        }
        peakFreqs[insertAt] = freqHz;
        peakDbfs[insertAt] = peakDb;
        peakPnprs[insertAt] = pnprDb;
        peakPaprs[insertAt] = paprDb;
        if (foundCount < MaxCandidatesPerHop) foundCount++;
    }

    private bool HasVocalHarmonicCompanions(float freqHz, float peakDb)
    {
        int harmonicMatches = 0;
        float minNeighborDb = peakDb - 14.0f;

        // Check f/3, f/2, 2f, 3f for sustained singing harmonic structure
        for (int m = 0; m < 4; m++)
        {
            float targetHz = m switch
            {
                0 => freqHz / 3f,
                1 => freqHz * 0.5f,
                2 => freqHz * 2f,
                _ => freqHz * 3f
            };
            if (targetHz < 120f || targetHz > sampleRate * 0.42f) continue;

            int centerBin = (int)MathF.Round(targetHz / binHz);
            int tolBins = Math.Max(1, (int)MathF.Ceiling(targetHz * 0.03f / binHz));
            int lo = Math.Max(minDetectBin - 1, centerBin - tolBins);
            int hi = Math.Min(maxDetectBin + 1, centerBin + tolBins);

            float maxPower = 0f;
            for (int b = lo; b <= hi; b++)
            {
                if (powerSpectrum[b] > maxPower) maxPower = powerSpectrum[b];
            }
            if (maxPower > 1e-12f && 10f * MathF.Log10(maxPower) >= minNeighborDb)
                harmonicMatches++;
        }

        return harmonicMatches >= 2;
    }

    private int MatchOrAllocateTracker(float freqHz, ref int matchedMask)
    {
        float toleranceHz = Math.Max(12f, freqHz * 0.015f);
        int bestIdx = -1;
        float bestDiff = float.MaxValue;

        for (int i = 0; i < candidateTrackers.Length; i++)
        {
            if (!candidateTrackers[i].Active) continue;
            float diff = MathF.Abs(candidateTrackers[i].FrequencyHz - freqHz);
            if (diff <= toleranceHz && diff < bestDiff)
            {
                bestDiff = diff;
                bestIdx = i;
            }
        }

        if (bestIdx >= 0)
        {
            candidateTrackers[bestIdx].FrequencyHz = candidateTrackers[bestIdx].FrequencyHz * 0.6f + freqHz * 0.4f;
            candidateTrackers[bestIdx].Streak++;
            candidateTrackers[bestIdx].MissedHops = 0;
            matchedMask |= 1 << bestIdx;
            return bestIdx;
        }

        for (int i = 0; i < candidateTrackers.Length; i++)
        {
            if (!candidateTrackers[i].Active)
            {
                candidateTrackers[i] = new CandidateTracker
                {
                    Active = true,
                    FrequencyHz = freqHz,
                    Streak = 1,
                    MissedHops = 0
                };
                matchedMask |= 1 << i;
                return i;
            }
        }

        // Replace lowest-streak slot
        int victim = 0;
        for (int i = 1; i < candidateTrackers.Length; i++)
        {
            if (candidateTrackers[i].Streak < candidateTrackers[victim].Streak)
                victim = i;
        }
        candidateTrackers[victim] = new CandidateTracker
        {
            Active = true,
            FrequencyHz = freqHz,
            Streak = 1,
            MissedHops = 0
        };
        matchedMask |= 1 << victim;
        return victim;
    }

    private void AgeCandidateTrackers(int matchedMask)
    {
        for (int i = 0; i < candidateTrackers.Length; i++)
        {
            if (!candidateTrackers[i].Active) continue;
            if ((matchedMask & (1 << i)) != 0) continue;

            if (++candidateTrackers[i].MissedHops > 1)
                candidateTrackers[i] = default;
        }
    }

    private void ClearCandidateTrackers()
    {
        for (int i = 0; i < candidateTrackers.Length; i++)
            candidateTrackers[i] = default;
    }

    private void EngageOrDeepenNotch(float freqHz)
    {
        float matchTolHz = Math.Max(35f, freqHz * 0.035f);
        int matchIdx = -1;
        float bestDiff = float.MaxValue;

        for (int i = 0; i < notches.Length; i++)
        {
            if (!notches[i].Active) continue;
            float diff = MathF.Abs(notches[i].FrequencyHz - freqHz);
            if (diff <= matchTolHz && diff < bestDiff)
            {
                bestDiff = diff;
                matchIdx = i;
            }
        }

        if (matchIdx >= 0)
        {
            ref AdaptiveNotchSlot existing = ref notches[matchIdx];
            if (existing.RetriggerCooldownHops > 0)
            {
                // Still settling; refresh hold without stacking cuts blindly.
                existing.HoldSamplesRemaining = Math.Max(existing.HoldSamplesRemaining, baseHoldSamples);
                return;
            }

            existing.FrequencyHz = existing.FrequencyHz * 0.7f + freqHz * 0.3f;
            existing.HitCount++;
            existing.TargetDepthDb = Math.Max(options.MaxNotchDepthDb, existing.TargetDepthDb + options.NotchStepDb);
            existing.HoldSamplesRemaining = (existing.HitCount >= 2 || existing.TargetDepthDb <= -12f)
                ? persistentHoldSamples
                : baseHoldSamples;
            existing.RetriggerCooldownHops = 4;
            return;
        }

        int targetIdx = -1;
        for (int i = 0; i < notches.Length; i++)
        {
            if (!notches[i].Active)
            {
                targetIdx = i;
                break;
            }
        }

        if (targetIdx < 0)
        {
            // All slots busy: recycle the shallowest / shortest-hold slot
            targetIdx = 0;
            for (int i = 1; i < notches.Length; i++)
            {
                if (notches[i].CurrentDepthDb > notches[targetIdx].CurrentDepthDb + 1.5f
                    || (MathF.Abs(notches[i].CurrentDepthDb - notches[targetIdx].CurrentDepthDb) <= 1.5f
                        && notches[i].HoldSamplesRemaining < notches[targetIdx].HoldSamplesRemaining))
                {
                    targetIdx = i;
                }
            }
            notches[targetIdx].Reset();
        }

        ref AdaptiveNotchSlot slot = ref notches[targetIdx];
        slot.Active = true;
        slot.FrequencyHz = freqHz;
        slot.TargetDepthDb = Math.Max(options.MaxNotchDepthDb, options.InitialNotchDepthDb);
        slot.CurrentDepthDb = 0f;
        slot.HoldSamplesRemaining = baseHoldSamples;
        slot.HitCount = 1;
        slot.RetriggerCooldownHops = 4;
        slot.UpdateCoefficients(sampleRate, options.NotchQ);
    }

    private void RunInPlaceRadix2Fft()
    {
        for (int i = 0; i < fftSize; i++)
        {
            int j = bitReverse[i];
            if (i < j)
            {
                (fftReal[i], fftReal[j]) = (fftReal[j], fftReal[i]);
                (fftImag[i], fftImag[j]) = (fftImag[j], fftImag[i]);
            }
        }

        for (int len = 2; len <= fftSize; len <<= 1)
        {
            int half = len >> 1;
            int step = fftSize / len;
            for (int i = 0; i < fftSize; i += len)
            {
                int twIdx = 0;
                for (int j = 0; j < half; j++)
                {
                    float wr = twiddleCos[twIdx];
                    float wi = twiddleSin[twIdx];
                    int even = i + j;
                    int odd = even + half;

                    float tr = fftReal[odd] * wr - fftImag[odd] * wi;
                    float ti = fftReal[odd] * wi + fftImag[odd] * wr;

                    fftReal[odd] = fftReal[even] - tr;
                    fftImag[odd] = fftImag[even] - ti;
                    fftReal[even] += tr;
                    fftImag[even] += ti;

                    twIdx += step;
                }
            }
        }
    }

    private static float SoftClamp(float value, float ceiling)
    {
        if (!float.IsFinite(value)) return 0f;
        float abs = MathF.Abs(value);
        if (abs <= ceiling) return value;
        float headroom = Math.Max(0.01f, 1f - ceiling);
        float limited = ceiling + headroom * MathF.Tanh((abs - ceiling) / headroom);
        return Math.Clamp(value >= 0f ? limited : -limited, -1f, 1f);
    }

    private static HowlingProtectorOptions SanitizeOptions(HowlingProtectorOptions raw)
    {
        float initialDepth = Math.Clamp(raw.InitialNotchDepthDb, -24f, -1f);
        float maxDepth = Math.Clamp(raw.MaxNotchDepthDb, -36f, initialDepth);
        float kneeStart = Math.Clamp(raw.LimiterSoftKneeStart, 0.2f, 0.9f);
        float threshold = Math.Clamp(raw.LimiterThreshold, kneeStart + 0.05f, 0.96f);
        float ceiling = Math.Clamp(raw.LimiterCeiling, threshold, 0.99f);

        return raw with
        {
            FrequencyShiftHz = Math.Clamp(raw.FrequencyShiftHz, -10f, 10f),
            NotchSlotCount = Math.Clamp(raw.NotchSlotCount, 1, 16),
            NotchQ = Math.Clamp(raw.NotchQ, 4f, 60f),
            InitialNotchDepthDb = initialDepth,
            NotchStepDb = Math.Clamp(raw.NotchStepDb, -12f, -1f),
            MaxNotchDepthDb = maxDepth,
            BaseHoldSeconds = Math.Clamp(raw.BaseHoldSeconds, 0.05f, 60f),
            PersistentHoldSeconds = Math.Clamp(raw.PersistentHoldSeconds, 0.05f, 120f),
            BaseReleaseDbPerSecond = Math.Clamp(raw.BaseReleaseDbPerSecond, 0.2f, 60f),
            PersistentReleaseDbPerSecond = Math.Clamp(raw.PersistentReleaseDbPerSecond, 0.2f, 60f),
            PnprThresholdDb = Math.Clamp(raw.PnprThresholdDb, 6f, 40f),
            PaprThresholdDb = Math.Clamp(raw.PaprThresholdDb, 6f, 40f),
            MinPeakDbfs = Math.Clamp(raw.MinPeakDbfs, -60f, -6f),
            RunawayBypassDbfs = Math.Clamp(raw.RunawayBypassDbfs, -24f, 0f),
            LimiterSoftKneeStart = kneeStart,
            LimiterThreshold = threshold,
            LimiterCeiling = ceiling,
            EnableCrossfadeSeconds = Math.Clamp(raw.EnableCrossfadeSeconds, 0.002f, 0.1f)
        };
    }
}
