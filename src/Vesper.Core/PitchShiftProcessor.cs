using System.Runtime.InteropServices;

namespace Vesper.Core;

// Tempo-preserving stereo float32 pitch shifter (-6..+6 semitones) backed by native
// Signalsmith Stretch (MIT). When semitones == 0, operates as a zero-latency pass-through.
public sealed class PitchShiftProcessor : IDisposable
{
    public const int MinSemitones = -6;
    public const int MaxSemitones = 6;
    public const float DefaultTonalityLimitHz = 8000f;
    public const float DefaultFormantBaseHz = 220f;
    public const float OriginalFormantStrength = 0.50f;
    public const float GuideVocalFormantStrength = 0.35f;
    public const float InstrumentalFormantStrength = 0.0f;

    private const string NativeLibName = "vesper_pitch";

    private nint handle;
    private int sampleRate;
    private int semitones;
    private float formantCompensationStrength;
    private bool active;
    private bool disposed;
    private int inputLatencyFrames;
    private int outputLatencyFrames;

    public PitchShiftProcessor(int sampleRate = 48000)
    {
        Configure(sampleRate, 0, InstrumentalFormantStrength);
    }

    ~PitchShiftProcessor()
    {
        ReleaseNativeHandle();
    }

    public int SampleRate => sampleRate;
    public int Semitones => semitones;
    public float FormantCompensationStrength => formantCompensationStrength;
    public bool IsBypassed => !active;
    public int InputLatencyFrames => inputLatencyFrames;
    public int OutputLatencyFrames => outputLatencyFrames;
    public int TotalLatencyFrames => inputLatencyFrames + outputLatencyFrames;
    public int ActiveLatencyFrames => active ? TotalLatencyFrames : 0;

    public void Configure(int newSampleRate, int newSemitones, float formantStrength = InstrumentalFormantStrength)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        int clampedRate = Math.Max(8000, newSampleRate);
        int clampedSemitones = Math.Clamp(newSemitones, MinSemitones, MaxSemitones);
        float clampedFormant = float.IsFinite(formantStrength) ? Math.Clamp(formantStrength, 0f, 1f) : 0f;

        bool rateChanged = sampleRate != clampedRate || handle == 0;
        bool paramsChanged = semitones != clampedSemitones
            || MathF.Abs(formantCompensationStrength - clampedFormant) > 1e-4f;

        sampleRate = clampedRate;
        semitones = clampedSemitones;
        formantCompensationStrength = clampedFormant;
        active = semitones != 0;

        if (rateChanged)
        {
            ReleaseNativeHandle();
            handle = vesper_pitch_create(2, sampleRate);
            if (handle == 0)
                throw new InvalidOperationException("无法初始化 Signalsmith Stretch 升降调引擎。");

            inputLatencyFrames = Math.Max(0, vesper_pitch_get_input_latency(handle));
            outputLatencyFrames = Math.Max(0, vesper_pitch_get_output_latency(handle));
            ApplyNativeParams();
        }
        else if (paramsChanged)
        {
            ApplyNativeParams();
        }
    }

    public void SetSemitones(int newSemitones) =>
        Configure(sampleRate, newSemitones, formantCompensationStrength);

    public void SetPitchAndFormant(int newSemitones, float formantStrength) =>
        Configure(sampleRate, newSemitones, formantStrength);

    public void Reset()
    {
        if (disposed || handle == 0) return;
        vesper_pitch_reset(handle);
    }

    public int ProcessStereoFrames(ReadOnlySpan<float> interleavedIn, Span<float> interleavedOut, int frames)
    {
        if (disposed || frames <= 0) return 0;
        int sampleCount = frames * 2;
        if (interleavedIn.Length < sampleCount || interleavedOut.Length < sampleCount)
            throw new ArgumentException("Stereo buffer is smaller than requested frame count.");

        if (!active)
        {
            interleavedIn[..sampleCount].CopyTo(interleavedOut[..sampleCount]);
            return frames;
        }

        if (handle == 0) return 0;
        return vesper_pitch_process_interleaved(
            handle,
            ref MemoryMarshal.GetReference(interleavedIn),
            ref MemoryMarshal.GetReference(interleavedOut),
            frames);
    }

    public int FlushStereoFrames(Span<float> interleavedOut, int frames)
    {
        if (disposed || frames <= 0) return 0;
        int sampleCount = frames * 2;
        if (interleavedOut.Length < sampleCount)
            throw new ArgumentException("Stereo buffer is smaller than requested frame count.");

        if (!active || handle == 0)
        {
            interleavedOut[..sampleCount].Clear();
            return 0;
        }

        return vesper_pitch_flush_interleaved(
            handle,
            ref MemoryMarshal.GetReference(interleavedOut),
            frames);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ReleaseNativeHandle();
        GC.SuppressFinalize(this);
    }

    private void ApplyNativeParams()
    {
        if (handle == 0) return;
        vesper_pitch_set_params(
            handle,
            semitones,
            DefaultTonalityLimitHz,
            formantCompensationStrength,
            DefaultFormantBaseHz);
    }

    private void ReleaseNativeHandle()
    {
        nint h = handle;
        handle = 0;
        inputLatencyFrames = 0;
        outputLatencyFrames = 0;
        if (h != 0)
            vesper_pitch_destroy(h);
    }

    [DllImport(NativeLibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint vesper_pitch_create(int channels, int sampleRate);

    [DllImport(NativeLibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void vesper_pitch_destroy(nint handle);

    [DllImport(NativeLibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void vesper_pitch_reset(nint handle);

    [DllImport(NativeLibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int vesper_pitch_get_input_latency(nint handle);

    [DllImport(NativeLibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int vesper_pitch_get_output_latency(nint handle);

    [DllImport(NativeLibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void vesper_pitch_set_params(
        nint handle,
        float semitones,
        float tonalityLimitHz,
        float formantCompensationStrength,
        float formantBaseHz);

    [DllImport(NativeLibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int vesper_pitch_process_interleaved(
        nint handle,
        ref float interleavedIn,
        ref float interleavedOut,
        int frames);

    [DllImport(NativeLibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int vesper_pitch_flush_interleaved(
        nint handle,
        ref float interleavedOut,
        int frames);
}
