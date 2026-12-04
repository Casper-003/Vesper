using SoundTouch;

namespace Vesper.Core;

// Tempo-preserving stereo float32 pitch shifter (-6..+6 semitones).
// When semitones == 0, operates as a zero-latency pass-through.
public sealed class PitchShiftProcessor
{
    public const int MinSemitones = -6;
    public const int MaxSemitones = 6;

    private readonly SoundTouchProcessor processor = new();
    private int sampleRate;
    private int semitones;
    private bool active;

    public PitchShiftProcessor(int sampleRate = 48000)
    {
        Configure(sampleRate, 0);
    }

    public int SampleRate => sampleRate;
    public int Semitones => semitones;
    public bool IsBypassed => !active;

    // Buffered latency in frames waiting inside SoundTouch when active.
    public int LatencyFrames => active ? processor.AvailableSamples : 0;

    public int InitialLatencyFrames => active ? Math.Max(0, processor.GetSetting(SettingId.InitialLatency)) : 0;

    public void Configure(int newSampleRate, int newSemitones)
    {
        int clampedRate = Math.Max(8000, newSampleRate);
        int clampedSemitones = Math.Clamp(newSemitones, MinSemitones, MaxSemitones);
        bool rateChanged = sampleRate != clampedRate;
        bool toneChanged = semitones != clampedSemitones;

        sampleRate = clampedRate;
        semitones = clampedSemitones;
        active = semitones != 0;

        if (rateChanged)
        {
            processor.Channels = 2;
            processor.SampleRate = sampleRate;
            processor.SetSetting(SettingId.UseAntiAliasFilter, 1);
            processor.SetSetting(SettingId.UseQuickSeek, 0);
            processor.SetSetting(SettingId.SequenceDurationMs, 40);
            processor.SetSetting(SettingId.SeekWindowDurationMs, 15);
            processor.SetSetting(SettingId.OverlapDurationMs, 8);
            processor.Clear();
        }
        else if (toneChanged)
        {
            processor.Clear();
        }

        processor.PitchSemiTones = semitones;
    }

    public void SetSemitones(int newSemitones) => Configure(sampleRate, newSemitones);

    public void Reset() => processor.Clear();

    public void PutStereoFrames(ReadOnlySpan<float> interleavedStereo, int frames)
    {
        if (frames <= 0 || !active) return;
        processor.PutSamples(interleavedStereo[..(frames * 2)], frames);
    }

    public int ReceiveStereoFrames(Span<float> interleavedOut, int maxFrames)
    {
        if (maxFrames <= 0 || !active) return 0;
        return processor.ReceiveSamples(interleavedOut[..(maxFrames * 2)], maxFrames);
    }

    public void Flush()
    {
        if (active) processor.Flush();
    }
}
