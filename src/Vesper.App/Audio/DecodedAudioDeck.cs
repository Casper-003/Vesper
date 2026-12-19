using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Vesper.Core;

namespace Vesper.App.Audio;

internal sealed class DecodedAudioDeck : IDisposable
{
    private const int DecodeChunkFrames = 512;
    private const int CrossfadeMs = 80;
    private const int PitchCrossfadeMs = 20;
    private const int RingBufferMs = 600;
    private const int StartupPrefillMs = 80;
    private const int PitchActiveRingFillMs = 140;

    private readonly DispatcherQueue dispatcher;
    private readonly string primaryPath;
    private readonly bool enablePitchShift;
    private readonly Lock controlLock = new();
    private readonly AutoResetEvent workerWake = new(false);
    private readonly ManualResetEventSlim stopEvent = new(false);

    private FfmpegAudioDecoder primaryDecoder;
    private FfmpegAudioDecoder? externalDecoder;
    private FfmpegAudioDecoder? aiBlendDecoder;
    private DualStemResampler? blendResampler;
    private string? externalInstrumentalPath;
    private string? aiBlendPath;
    private readonly PitchShiftProcessor pitchShift;

    private volatile LockFreeStereoRingBuffer ringBuffer;
    private volatile LockFreeDualStereoRingBuffer? dualRingBuffer;
    private int outputSampleRate;
    private int activeTrackIndex;
    private StereoChannelMode channelMode = StereoChannelMode.Stereo;
    private volatile AccompanimentMode accompanimentMode = AccompanimentMode.Original;
    private int keyShiftSemitones;

    private float targetVocalMixGain = 1.0f;
    private float currentVocalMixGain = 1.0f;
    private float workerVocalMixGain = 1.0f;
    private int vocalMixRampFrames = 660;

    private volatile bool playing;
    private volatile bool awaitingPrefill = true;
    private volatile bool decodeEof;
    private volatile bool endedRaised;
    private volatile bool disposed;
    private int workerWaiting;

    // Master clock state.
    private long anchorBits = BitConverter.DoubleToInt64Bits(0.0);
    private long playedOutputFrames;
    private float currentAudioGain;
    private double pitchLatencySeconds;

    // Worker-thread-only pitch streaming state (delay-aligned zero-dropout transitions).
    private readonly FloatFrameQueue rawHistory = new(stride: 2);
    private readonly FloatFrameQueue rawPendingStereo = new(stride: 2);
    private readonly FloatFrameQueue rawPendingQuad = new(stride: 4);
    private bool pitchPipelineActive;
    private bool pitchNeedsPrime;
    private bool pitchExiting;
    private bool sourceEofReached;
    private int pitchEnterCrossfadeTotal;
    private int pitchEnterCrossfadeDone;
    private int pitchExitCrossfadeTotal;
    private int pitchExitCrossfadeDone;

    // Pending control requests processed by the deck worker thread.
    private volatile bool pendingSeek;
    private double pendingSeekSeconds;
    private volatile bool pendingSampleRateUpdate;
    private int pendingNewSampleRate;
    private volatile bool pendingSwitchSource;
    private int pendingTrackIndex;
    private string? pendingExternalPath;
    private AccompanimentMode pendingAccompanimentMode;
    private StereoChannelMode pendingChannelMode;
    private bool pendingIsAiSyncedBlend;
    private bool pendingSlowAutoFadeIn;
    private int pendingSemitones;
    private volatile bool pendingKeyShiftChange;
    private volatile bool pendingRebindAi;
    private string? pendingRebindAiPath;
    private bool useExternalActive;
    private bool useAiBlendActive;

    private Thread? workerThread;

    public event Action? Ended;
    public event Action<string>? Failed;

    public IReadOnlyList<FfmpegAudioTrackInfo> Tracks { get; }
    public bool HasVideo { get; }
    public uint VideoWidth { get; }
    public uint VideoHeight { get; }
    public TimeSpan Duration { get; }
    public bool IsPlaying => playing;
    public int ActiveTrackIndex => activeTrackIndex;
    public StereoChannelMode ChannelMode => channelMode;
    public AccompanimentMode AccompanimentMode => accompanimentMode;
    public int KeyShiftSemitones => keyShiftSemitones;
    public string? ExternalInstrumentalPath => externalInstrumentalPath;
    public bool IsAiBlendActive => useAiBlendActive;
    public string? AiBlendInstrumentalPath => aiBlendPath;

    public TimeSpan Position
    {
        get
        {
            double anchor = BitConverter.Int64BitsToDouble(Volatile.Read(ref anchorBits));
            long played = Volatile.Read(ref playedOutputFrames);
            int rate = Volatile.Read(ref outputSampleRate);
            double latency = Volatile.Read(ref pitchLatencySeconds);
            double sec = anchor + (rate > 0 ? played / (double)rate : 0.0) - latency;
            if (Duration > TimeSpan.Zero) sec = Math.Clamp(sec, 0.0, Duration.TotalSeconds);
            else sec = Math.Max(0.0, sec);
            return TimeSpan.FromSeconds(sec);
        }
    }

    public DecodedAudioDeck(DispatcherQueue dispatcher, string primaryPath, int outputSampleRate, bool enablePitchShift)
        : this(dispatcher, primaryPath, new FfmpegAudioDecoder(Path.GetFullPath(primaryPath)), outputSampleRate, enablePitchShift)
    {
    }

    internal DecodedAudioDeck(DispatcherQueue dispatcher, string primaryPath, FfmpegAudioDecoder openedDecoder, int outputSampleRate, bool enablePitchShift)
    {
        this.dispatcher = dispatcher;
        this.primaryPath = Path.GetFullPath(primaryPath);
        this.outputSampleRate = Math.Max(8000, outputSampleRate);
        this.enablePitchShift = enablePitchShift;
        vocalMixRampFrames = Math.Max(64, this.outputSampleRate * 15 / 1000);

        primaryDecoder = openedDecoder;
        Tracks = primaryDecoder.Tracks;
        HasVideo = primaryDecoder.HasVideo;
        VideoWidth = primaryDecoder.VideoWidth;
        VideoHeight = primaryDecoder.VideoHeight;
        Duration = primaryDecoder.Duration;

        if (Tracks.Count == 0)
        {
            primaryDecoder.Dispose();
            throw new InvalidOperationException("媒体文件中没有可解码的音频流。");
        }

        int defaultTrack = (Tracks.FirstOrDefault(t => t.IsDefault) ?? Tracks[0]).StreamIndex;
        activeTrackIndex = defaultTrack;
        pendingTrackIndex = defaultTrack;
        primaryDecoder.OpenTrack(defaultTrack, this.outputSampleRate);

        pitchShift = new PitchShiftProcessor(this.outputSampleRate);
        ringBuffer = CreateRingBuffer(this.outputSampleRate);
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (workerThread is not null) return;
        workerThread = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "Vesper FFmpeg Audio Deck"
        };
        workerThread.Start();
    }

    public void Play()
    {
        if (disposed) return;
        if (endedRaised) Seek(TimeSpan.Zero);
        if (dualRingBuffer is { } drb)
        {
            int target = GetPrefillTargetFrames(drb.CapacityFrames);
            if (HasPendingHardControl() || (!decodeEof && drb.AvailableFrames < target))
                awaitingPrefill = true;
        }
        else
        {
            var rb = ringBuffer;
            int target = GetPrefillTargetFrames(rb.CapacityFrames);
            if (HasPendingHardControl() || (!decodeEof && rb.AvailableFrames < target))
                awaitingPrefill = true;
        }
        playing = true;
        workerWake.Set();
    }

    public void Pause()
    {
        if (disposed) return;
        playing = false;
    }

    public void Seek(TimeSpan position)
    {
        if (disposed) return;
        double target = Duration > TimeSpan.Zero
            ? Math.Clamp(position.TotalSeconds, 0, Duration.TotalSeconds)
            : Math.Max(0, position.TotalSeconds);
        lock (controlLock)
        {
            pendingSeekSeconds = target;
            pendingSeek = true;
            awaitingPrefill = true;
            endedRaised = false;
            decodeEof = false;
        }
        workerWake.Set();
    }

    public void ReconfigureSampleRate(int newSampleRate)
    {
        if (disposed) return;
        int clamped = Math.Max(8000, newSampleRate);
        lock (controlLock)
        {
            pendingNewSampleRate = clamped;
            pendingSampleRateUpdate = true;
            awaitingPrefill = true;
        }
        workerWake.Set();
    }

    public void SetAudioConfiguration(
        int? trackIndex = null,
        StereoChannelMode? newChannelMode = null,
        AccompanimentMode? newAccompanimentMode = null,
        string? newExternalPath = null,
        bool updateExternalPath = false,
        bool isAiSyncedBlend = false,
        bool slowAutoFadeIn = false)
    {
        if (disposed) return;
        lock (controlLock)
        {
            string? resolvedExt = updateExternalPath
                ? (string.IsNullOrWhiteSpace(newExternalPath) ? null : Path.GetFullPath(newExternalPath))
                : (useAiBlendActive ? aiBlendPath : externalInstrumentalPath);

            // 0 ms hot-switch path when already running in dual-stem AI blend with the same track & FLAC file.
            if (useAiBlendActive && isAiSyncedBlend && !pendingSwitchSource
                && (!trackIndex.HasValue || trackIndex.Value == activeTrackIndex)
                && (!newChannelMode.HasValue || newChannelMode.Value == StereoChannelMode.Stereo)
                && string.Equals(aiBlendPath, resolvedExt, StringComparison.OrdinalIgnoreCase))
            {
                if (newAccompanimentMode.HasValue)
                {
                    accompanimentMode = newAccompanimentMode.Value;
                    int ramp = slowAutoFadeIn
                        ? Math.Max(64, outputSampleRate / 4)
                        : Math.Max(64, outputSampleRate * 15 / 1000);
                    Volatile.Write(ref vocalMixRampFrames, ramp);
                    Volatile.Write(ref targetVocalMixGain, ModeToMixGain(newAccompanimentMode.Value));
                    workerWake.Set();
                }
                return;
            }

            if (trackIndex.HasValue && Tracks.Any(t => t.StreamIndex == trackIndex.Value))
                pendingTrackIndex = trackIndex.Value;
            if (newChannelMode.HasValue)
                pendingChannelMode = newChannelMode.Value;
            if (newAccompanimentMode.HasValue)
                pendingAccompanimentMode = newAccompanimentMode.Value;
            pendingExternalPath = resolvedExt;
            pendingIsAiSyncedBlend = isAiSyncedBlend;
            pendingSlowAutoFadeIn = slowAutoFadeIn;
            pendingSwitchSource = true;
            awaitingPrefill = true;
        }
        workerWake.Set();
    }

    public void RebindAiBlendPath(string newPath)
    {
        if (disposed || string.IsNullOrWhiteSpace(newPath)) return;
        lock (controlLock)
        {
            if (!useAiBlendActive && !(pendingSwitchSource && pendingIsAiSyncedBlend))
                return;
            string full = Path.GetFullPath(newPath);
            if (pendingSwitchSource && pendingIsAiSyncedBlend)
            {
                pendingExternalPath = full;
            }
            else
            {
                pendingRebindAiPath = full;
                pendingRebindAi = true;
                awaitingPrefill = true;
            }
        }
        workerWake.Set();
    }

    // Hot-updates pitch shift without pausing, clearing buffers, or seeking decoders.
    public void SetKeyShift(int semitones)
    {
        if (disposed || !enablePitchShift) return;
        int clamped = Math.Clamp(semitones, PitchShiftProcessor.MinSemitones, PitchShiftProcessor.MaxSemitones);
        lock (controlLock)
        {
            if (keyShiftSemitones == clamped && !pendingKeyShiftChange) return;
            pendingSemitones = clamped;
            pendingKeyShiftChange = true;
        }
        workerWake.Set();
    }

    // Called exclusively on the real-time WASAPI audio thread (zero locks, zero allocations).
    public int ReadMixedFrames(Span<float> stereoDestination, float targetGain)
    {
        int requestedFrames = stereoDestination.Length / 2;
        if (requestedFrames <= 0) return 0;

        var drb = dualRingBuffer;
        if (drb is not null)
        {
            return ReadDualMixedFrames(drb, stereoDestination, requestedFrames, targetGain);
        }

        var rb = ringBuffer;

        if (disposed || !playing)
        {
            if (currentAudioGain > 1e-4f)
            {
                int avail = Math.Min(requestedFrames, rb.AvailableFrames);
                int read = avail > 0 ? rb.Read(stereoDestination[..(avail * 2)]) : 0;
                float g = currentAudioGain;
                float step = read > 0 ? g / read : g;
                for (int i = 0; i < read; i++)
                {
                    g = Math.Max(0f, g - step);
                    stereoDestination[i * 2] *= g;
                    stereoDestination[i * 2 + 1] *= g;
                }
                currentAudioGain = 0f;
                if (read > 0) Interlocked.Add(ref playedOutputFrames, read);
                if (read < requestedFrames) stereoDestination[(read * 2)..].Clear();
                return requestedFrames;
            }

            stereoDestination.Clear();
            return requestedFrames;
        }

        if (awaitingPrefill)
        {
            int prefillTarget = GetPrefillTargetFrames(rb.CapacityFrames);
            if (HasPendingHardControl() || (!decodeEof && rb.AvailableFrames < prefillTarget))
            {
                stereoDestination.Clear();
                workerWake.Set();
                return requestedFrames;
            }
            awaitingPrefill = false;
        }

        int framesRead = rb.Read(stereoDestination);
        if (framesRead > 0)
        {
            Interlocked.Add(ref playedOutputFrames, framesRead);
            float g = currentAudioGain;
            float step = 1f / Math.Max(1, Math.Min(framesRead, Math.Max(1, outputSampleRate / 100)));
            for (int i = 0; i < framesRead; i++)
            {
                if (MathF.Abs(targetGain - g) <= step) g = targetGain;
                else g += targetGain > g ? step : -step;
                stereoDestination[i * 2] *= g;
                stereoDestination[i * 2 + 1] *= g;
            }
            currentAudioGain = g;
        }

        if (framesRead < requestedFrames)
        {
            stereoDestination[(framesRead * 2)..].Clear();
        }

        if (framesRead == 0 && decodeEof && rb.AvailableFrames == 0 && !endedRaised)
        {
            endedRaised = true;
            playing = false;
            dispatcher.TryEnqueue(() =>
            {
                if (!disposed) Ended?.Invoke();
            });
        }

        if (rb.FreeFrames >= DecodeChunkFrames && Volatile.Read(ref workerWaiting) != 0)
            workerWake.Set();

        return requestedFrames;
    }

    private int ReadDualMixedFrames(
        LockFreeDualStereoRingBuffer drb,
        Span<float> stereoDestination,
        int requestedFrames,
        float targetGain)
    {
        Span<float> quad = stackalloc float[256 * 4];

        if (disposed || !playing)
        {
            if (currentAudioGain > 1e-4f)
            {
                int avail = Math.Min(requestedFrames, drb.AvailableFrames);
                float g = currentAudioGain;
                float step = avail > 0 ? g / avail : g;
                float mix = currentVocalMixGain;
                int done = 0;
                while (done < avail)
                {
                    int batch = Math.Min(256, avail - done);
                    int read = drb.Read(quad[..(batch * 4)]);
                    if (read <= 0) break;
                    for (int i = 0; i < read; i++)
                    {
                        g = Math.Max(0f, g - step);
                        int q = i * 4;
                        float invMix = 1f - mix;
                        float l = (quad[q] * mix + quad[q + 2] * invMix) * g;
                        float r = (quad[q + 1] * mix + quad[q + 3] * invMix) * g;
                        int dst = (done + i) * 2;
                        stereoDestination[dst] = l;
                        stereoDestination[dst + 1] = r;
                    }
                    done += read;
                }
                currentAudioGain = 0f;
                if (done > 0) Interlocked.Add(ref playedOutputFrames, done);
                if (done < requestedFrames) stereoDestination[(done * 2)..].Clear();
                return requestedFrames;
            }

            stereoDestination.Clear();
            return requestedFrames;
        }

        if (awaitingPrefill)
        {
            int prefillTarget = GetPrefillTargetFrames(drb.CapacityFrames);
            if (HasPendingHardControl() || (!decodeEof && drb.AvailableFrames < prefillTarget))
            {
                stereoDestination.Clear();
                workerWake.Set();
                return requestedFrames;
            }
            awaitingPrefill = false;
        }

        int totalToRead = Math.Min(requestedFrames, drb.AvailableFrames);
        int framesRead = 0;
        if (totalToRead > 0)
        {
            float g = currentAudioGain;
            float gainStep = 1f / Math.Max(1, Math.Min(totalToRead, Math.Max(1, outputSampleRate / 100)));
            float mix = currentVocalMixGain;
            float targetMix = Volatile.Read(ref targetVocalMixGain);
            float mixStep = 1f / Math.Max(64, Volatile.Read(ref vocalMixRampFrames));

            while (framesRead < totalToRead)
            {
                int batch = Math.Min(256, totalToRead - framesRead);
                int read = drb.Read(quad[..(batch * 4)]);
                if (read <= 0) break;

                for (int i = 0; i < read; i++)
                {
                    if (MathF.Abs(targetGain - g) <= gainStep) g = targetGain;
                    else g += targetGain > g ? gainStep : -gainStep;

                    if (MathF.Abs(targetMix - mix) <= mixStep) mix = targetMix;
                    else mix += targetMix > mix ? mixStep : -mixStep;

                    int q = i * 4;
                    float invMix = 1f - mix;
                    int dst = (framesRead + i) * 2;
                    stereoDestination[dst] = (quad[q] * mix + quad[q + 2] * invMix) * g;
                    stereoDestination[dst + 1] = (quad[q + 1] * mix + quad[q + 3] * invMix) * g;
                }
                framesRead += read;
            }

            currentAudioGain = g;
            currentVocalMixGain = mix;
            if (framesRead > 0) Interlocked.Add(ref playedOutputFrames, framesRead);
        }

        if (framesRead < requestedFrames)
        {
            stereoDestination[(framesRead * 2)..].Clear();
        }

        if (framesRead == 0 && decodeEof && drb.AvailableFrames == 0 && !endedRaised)
        {
            endedRaised = true;
            playing = false;
            dispatcher.TryEnqueue(() =>
            {
                if (!disposed) Ended?.Invoke();
            });
        }

        if (drb.FreeFrames >= DecodeChunkFrames && Volatile.Read(ref workerWaiting) != 0)
            workerWake.Set();

        return requestedFrames;
    }

    private void WorkerLoop()
    {
        var scratch = new WorkerScratch(DecodeChunkFrames);

        try
        {
            while (!stopEvent.IsSet)
            {
                ProcessControlRequests(scratch);

                int availableFrames = dualRingBuffer is { } activeDual
                    ? activeDual.AvailableFrames
                    : ringBuffer.AvailableFrames;
                int freeFrames = dualRingBuffer is { } activeDualFree
                    ? activeDualFree.FreeFrames
                    : ringBuffer.FreeFrames;
                int capacityFrames = dualRingBuffer is { } activeDualCap
                    ? activeDualCap.CapacityFrames
                    : ringBuffer.CapacityFrames;
                int fillTargetFrames = GetWorkerFillTargetFrames(capacityFrames);

                bool throttled = enablePitchShift && !awaitingPrefill && availableFrames >= fillTargetFrames;
                if (decodeEof || freeFrames < DecodeChunkFrames || throttled)
                {
                    Interlocked.Exchange(ref workerWaiting, 1);
                    try
                    {
                        if (!HasPendingControl())
                        {
                            int waitMs = decodeEof ? 25 : throttled ? 10 : 25;
                            WaitHandle.WaitAny([stopEvent.WaitHandle, workerWake], waitMs);
                        }
                    }
                    finally
                    {
                        Volatile.Write(ref workerWaiting, 0);
                    }
                    continue;
                }

                // Hot-update formant compensation strength when switching Original / GuideVocal25 / Instrumental while pitch-shifted.
                if (pitchPipelineActive && !pitchExiting && keyShiftSemitones != 0)
                {
                    float desiredFormant = ComputeFormantStrength(accompanimentMode);
                    if (MathF.Abs(pitchShift.FormantCompensationStrength - desiredFormant) > 1e-4f)
                        pitchShift.SetPitchAndFormant(keyShiftSemitones, desiredFormant);
                }

                if (pitchPipelineActive && pitchNeedsPrime)
                {
                    PrimePitchLookahead(scratch);
                    pitchNeedsPrime = false;
                    continue;
                }

                if (useAiBlendActive && aiBlendDecoder is not null)
                {
                    ProcessAiBlendStep(scratch);
                }
                else
                {
                    ProcessSingleSourceStep(scratch);
                }
            }
        }
        catch (Exception ex)
        {
            if (!disposed && !stopEvent.IsSet)
            {
                dispatcher.TryEnqueue(() =>
                {
                    if (!disposed) Failed?.Invoke($"音频解码异常：{ex.Message}");
                });
            }
        }
    }

    private void ProcessAiBlendStep(WorkerScratch scratch)
    {
        if (pitchPipelineActive)
        {
            int readyFrames;
            if (sourceEofReached)
            {
                if (rawPendingStereo.Count == 0)
                {
                    if (!HasPendingHardControl()) decodeEof = true;
                    return;
                }
                readyFrames = Math.Min(DecodeChunkFrames, rawPendingStereo.Count);
                scratch.EnsureStereo(readyFrames);
                scratch.EnsureQuad(readyFrames);
                scratch.Chunk.AsSpan(0, readyFrames * 2).Clear();
                scratch.QuadOut.AsSpan(0, readyFrames * 4).Clear();
                EmitPitchPipelineChunk(scratch, readyFrames, isAiBlend: true, isZeroPad: true);
                return;
            }

            readyFrames = DecodeAiBlendQuad(scratch, DecodeChunkFrames, out bool hitEof);
            if (hitEof) sourceEofReached = true;
            if (readyFrames > 0)
            {
                scratch.EnsureStereo(readyFrames);
                MixQuadToStereo(scratch.QuadOut.AsSpan(0, readyFrames * 4), scratch.Chunk.AsSpan(0, readyFrames * 2), readyFrames);
                EmitPitchPipelineChunk(scratch, readyFrames, isAiBlend: true, isZeroPad: false);
            }
            else if (rawPendingStereo.Count > 0)
            {
                int drainFrames = Math.Min(DecodeChunkFrames, rawPendingStereo.Count);
                scratch.EnsureStereo(drainFrames);
                scratch.EnsureQuad(drainFrames);
                scratch.Chunk.AsSpan(0, drainFrames * 2).Clear();
                scratch.QuadOut.AsSpan(0, drainFrames * 4).Clear();
                EmitPitchPipelineChunk(scratch, drainFrames, isAiBlend: true, isZeroPad: true);
            }
            else if (!HasPendingHardControl())
            {
                decodeEof = true;
            }
            return;
        }

        int bypassFrames = DecodeAiBlendQuad(scratch, DecodeChunkFrames, out bool eof);
        if (bypassFrames > 0)
        {
            if (enablePitchShift)
            {
                scratch.EnsureStereo(bypassFrames);
                MixQuadToStereo(scratch.QuadOut.AsSpan(0, bypassFrames * 4), scratch.Chunk.AsSpan(0, bypassFrames * 2), bypassFrames);
                RecordRawHistory(scratch.Chunk.AsSpan(0, bypassFrames * 2), bypassFrames);
            }
            if (dualRingBuffer is { } drb)
                WriteToDualRingBufferWait(drb, scratch.QuadOut.AsSpan(0, bypassFrames * 4));
            else
            {
                scratch.EnsureStereo(bypassFrames);
                MixQuadToStereo(scratch.QuadOut.AsSpan(0, bypassFrames * 4), scratch.Chunk.AsSpan(0, bypassFrames * 2), bypassFrames);
                WriteToRingBufferWait(scratch.Chunk.AsSpan(0, bypassFrames * 2));
            }
        }
        else if (eof && !HasPendingHardControl())
        {
            decodeEof = true;
        }
    }

    private void ProcessSingleSourceStep(WorkerScratch scratch)
    {
        if (pitchPipelineActive)
        {
            if (sourceEofReached)
            {
                if (rawPendingStereo.Count == 0)
                {
                    if (!HasPendingHardControl()) decodeEof = true;
                    return;
                }
                int drainFrames = Math.Min(DecodeChunkFrames, rawPendingStereo.Count);
                scratch.EnsureStereo(drainFrames);
                scratch.Chunk.AsSpan(0, drainFrames * 2).Clear();
                EmitPitchPipelineChunk(scratch, drainFrames, isAiBlend: false, isZeroPad: true);
                return;
            }

            int read = ReadFromActiveSource(scratch.Chunk.AsSpan(0, DecodeChunkFrames * 2));
            if (read > 0)
            {
                if (!useExternalActive && channelMode != StereoChannelMode.Stereo)
                    StereoChannelProcessor.ProcessInPlace(scratch.Chunk.AsSpan(0, read * 2), channelMode);
                EmitPitchPipelineChunk(scratch, read, isAiBlend: false, isZeroPad: false);
            }
            else
            {
                sourceEofReached = true;
                if (rawPendingStereo.Count == 0 && !HasPendingHardControl())
                    decodeEof = true;
            }
            return;
        }

        int rawRead = ReadFromActiveSource(scratch.Chunk.AsSpan(0, DecodeChunkFrames * 2));
        if (rawRead > 0)
        {
            if (!useExternalActive && channelMode != StereoChannelMode.Stereo)
                StereoChannelProcessor.ProcessInPlace(scratch.Chunk.AsSpan(0, rawRead * 2), channelMode);
            if (enablePitchShift)
                RecordRawHistory(scratch.Chunk.AsSpan(0, rawRead * 2), rawRead);
            WriteToRingBufferWait(scratch.Chunk.AsSpan(0, rawRead * 2));
        }
        else if (!HasPendingHardControl())
        {
            decodeEof = true;
        }
    }

    private void EmitPitchPipelineChunk(WorkerScratch scratch, int frames, bool isAiBlend, bool isZeroPad)
    {
        scratch.EnsureStereo(frames);
        scratch.EnsurePitchOut(frames);
        scratch.EnsureRawPop(frames);

        if (!isZeroPad)
        {
            rawPendingStereo.Enqueue(scratch.Chunk.AsSpan(0, frames * 2), frames);
            if (isAiBlend)
                rawPendingQuad.Enqueue(scratch.QuadOut.AsSpan(0, frames * 4), frames);
        }

        int processed = pitchShift.ProcessStereoFrames(
            scratch.Chunk.AsSpan(0, frames * 2),
            scratch.PitchOut.AsSpan(0, frames * 2),
            frames);
        if (processed <= 0) return;

        int rawCount = rawPendingStereo.Dequeue(scratch.RawPop.AsSpan(0, processed * 2), processed);
        int rawQuadCount = 0;
        if (isAiBlend)
        {
            scratch.EnsureRawQuadPop(processed);
            rawQuadCount = rawPendingQuad.Dequeue(scratch.RawQuadPop.AsSpan(0, processed * 4), processed);
        }

        if (rawCount < processed)
            scratch.RawPop.AsSpan(rawCount * 2, (processed - rawCount) * 2).Clear();

        if (pitchEnterCrossfadeDone < pitchEnterCrossfadeTotal)
        {
            for (int i = 0; i < processed; i++)
            {
                if (pitchEnterCrossfadeDone < pitchEnterCrossfadeTotal)
                {
                    pitchEnterCrossfadeDone++;
                    float alpha = (float)pitchEnterCrossfadeDone / pitchEnterCrossfadeTotal;
                    float inv = 1f - alpha;
                    int idx = i * 2;
                    scratch.PitchOut[idx] = scratch.RawPop[idx] * inv + scratch.PitchOut[idx] * alpha;
                    scratch.PitchOut[idx + 1] = scratch.RawPop[idx + 1] * inv + scratch.PitchOut[idx + 1] * alpha;
                }
            }
        }
        else if (pitchExiting)
        {
            int emitFrames = 0;
            bool completedExit = false;
            for (int i = 0; i < processed; i++)
            {
                if (pitchExitCrossfadeDone < pitchExitCrossfadeTotal)
                {
                    pitchExitCrossfadeDone++;
                    float alpha = (float)pitchExitCrossfadeDone / pitchExitCrossfadeTotal;
                    float inv = 1f - alpha;
                    int idx = i * 2;
                    scratch.PitchOut[idx] = scratch.PitchOut[idx] * inv + scratch.RawPop[idx] * alpha;
                    scratch.PitchOut[idx + 1] = scratch.PitchOut[idx + 1] * inv + scratch.RawPop[idx + 1] * alpha;
                    emitFrames++;
                    if (pitchExitCrossfadeDone >= pitchExitCrossfadeTotal)
                    {
                        completedExit = true;
                        break;
                    }
                }
            }

            if (emitFrames > 0)
            {
                WriteStereoToLiveRing(scratch.PitchOut.AsSpan(0, emitFrames * 2), emitFrames, scratch, isAiBlend);
            }

            if (completedExit)
            {
                // Flush the remaining time-aligned raw tail from this chunk and from pending FIFO.
                int remainder = processed - emitFrames;
                if (remainder > 0)
                {
                    if (isAiBlend && dualRingBuffer is { } drb && rawQuadCount >= processed)
                    {
                        WriteToDualRingBufferWait(drb, scratch.RawQuadPop.AsSpan(emitFrames * 4, remainder * 4));
                        RecordRawHistory(scratch.RawPop.AsSpan(emitFrames * 2, remainder * 2), remainder);
                    }
                    else
                    {
                        var tailSpan = scratch.RawPop.AsSpan(emitFrames * 2, remainder * 2);
                        RecordRawHistory(tailSpan, remainder);
                        WriteStereoToLiveRing(tailSpan, remainder, scratch, isAiBlend);
                    }
                }

                FlushPendingRawBackToBypass(scratch, isAiBlend);
                pitchPipelineActive = false;
                pitchExiting = false;
                pitchNeedsPrime = false;
                pitchExitCrossfadeTotal = 0;
                pitchExitCrossfadeDone = 0;
                pitchEnterCrossfadeTotal = 0;
                pitchEnterCrossfadeDone = 0;
                pitchShift.SetPitchAndFormant(0, PitchShiftProcessor.InstrumentalFormantStrength);
                if (isAiBlend)
                    Volatile.Write(ref currentVocalMixGain, workerVocalMixGain);
                if (sourceEofReached && !HasPendingHardControl())
                    decodeEof = true;
            }
            return;
        }

        WriteStereoToLiveRing(scratch.PitchOut.AsSpan(0, processed * 2), processed, scratch, isAiBlend);
    }

    private void FlushPendingRawBackToBypass(WorkerScratch scratch, bool isAiBlend)
    {
        if (rawPendingStereo.Count == 0)
        {
            rawPendingQuad.Clear();
            return;
        }

        while (rawPendingStereo.Count > 0 && !stopEvent.IsSet && !HasPendingHardControl())
        {
            int batch = Math.Min(DecodeChunkFrames, rawPendingStereo.Count);
            scratch.EnsureRawPop(batch);
            int popped = rawPendingStereo.Dequeue(scratch.RawPop.AsSpan(0, batch * 2), batch);
            if (popped <= 0) break;

            RecordRawHistory(scratch.RawPop.AsSpan(0, popped * 2), popped);

            if (isAiBlend && dualRingBuffer is { } drb && rawPendingQuad.Count >= popped)
            {
                scratch.EnsureRawQuadPop(popped);
                int qPopped = rawPendingQuad.Dequeue(scratch.RawQuadPop.AsSpan(0, popped * 4), popped);
                if (qPopped > 0)
                    WriteToDualRingBufferWait(drb, scratch.RawQuadPop.AsSpan(0, qPopped * 4));
            }
            else
            {
                WriteStereoToLiveRing(scratch.RawPop.AsSpan(0, popped * 2), popped, scratch, isAiBlend);
            }
        }

        rawPendingStereo.Clear();
        rawPendingQuad.Clear();
    }

    private void WriteStereoToLiveRing(ReadOnlySpan<float> interleavedStereo, int frames, WorkerScratch scratch, bool isAiBlend)
    {
        if (isAiBlend && dualRingBuffer is { } drb)
        {
            scratch.EnsureQuadOut(frames);
            for (int i = 0; i < frames; i++)
            {
                int s = i * 2;
                int q = i * 4;
                float l = interleavedStereo[s];
                float r = interleavedStereo[s + 1];
                scratch.QuadOut[q] = l;
                scratch.QuadOut[q + 1] = r;
                scratch.QuadOut[q + 2] = l;
                scratch.QuadOut[q + 3] = r;
            }
            WriteToDualRingBufferWait(drb, scratch.QuadOut.AsSpan(0, frames * 4));
            return;
        }

        WriteToRingBufferWait(interleavedStereo[..(frames * 2)]);
    }

    private void WarmUpPitchFromHistory(WorkerScratch scratch)
    {
        int histFrames = rawHistory.Count;
        if (histFrames <= 0) return;

        scratch.EnsureRawPop(histFrames);
        scratch.EnsurePitchOut(histFrames);
        int read = rawHistory.Dequeue(scratch.RawPop.AsSpan(0, histFrames * 2), histFrames);
        if (read > 0)
            pitchShift.ProcessStereoFrames(scratch.RawPop.AsSpan(0, read * 2), scratch.PitchOut.AsSpan(0, read * 2), read);
        rawHistory.Clear();
    }

    private void PrimePitchLookahead(WorkerScratch scratch)
    {
        int latency = pitchShift.TotalLatencyFrames;
        rawPendingStereo.Clear();
        rawPendingQuad.Clear();
        if (latency <= 0) return;

        int remaining = latency;
        while (remaining > 0 && !stopEvent.IsSet && !HasPendingHardControl())
        {
            int batch = Math.Min(DecodeChunkFrames, remaining);
            scratch.EnsureStereo(batch);
            scratch.EnsurePitchOut(batch);

            if (useAiBlendActive && aiBlendDecoder is not null)
            {
                scratch.EnsureQuadOut(batch);
                bool hitEof = false;
                int read = sourceEofReached ? 0 : DecodeAiBlendQuad(scratch, batch, out hitEof);
                if (hitEof) sourceEofReached = true;
                if (read > 0)
                {
                    MixQuadToStereo(scratch.QuadOut.AsSpan(0, read * 4), scratch.Chunk.AsSpan(0, read * 2), read);
                }
                if (read < batch)
                {
                    sourceEofReached = true;
                    scratch.Chunk.AsSpan(read * 2, (batch - read) * 2).Clear();
                    scratch.QuadOut.AsSpan(read * 4, (batch - read) * 4).Clear();
                }

                rawPendingStereo.Enqueue(scratch.Chunk.AsSpan(0, batch * 2), batch);
                rawPendingQuad.Enqueue(scratch.QuadOut.AsSpan(0, batch * 4), batch);
                pitchShift.ProcessStereoFrames(scratch.Chunk.AsSpan(0, batch * 2), scratch.PitchOut.AsSpan(0, batch * 2), batch);
            }
            else
            {
                int read = sourceEofReached ? 0 : ReadFromActiveSource(scratch.Chunk.AsSpan(0, batch * 2));
                if (read > 0 && !useExternalActive && channelMode != StereoChannelMode.Stereo)
                    StereoChannelProcessor.ProcessInPlace(scratch.Chunk.AsSpan(0, read * 2), channelMode);
                if (read < batch)
                {
                    sourceEofReached = true;
                    scratch.Chunk.AsSpan(read * 2, (batch - read) * 2).Clear();
                }

                rawPendingStereo.Enqueue(scratch.Chunk.AsSpan(0, batch * 2), batch);
                pitchShift.ProcessStereoFrames(scratch.Chunk.AsSpan(0, batch * 2), scratch.PitchOut.AsSpan(0, batch * 2), batch);
            }

            remaining -= batch;
        }
    }

    private int DecodeAiBlendQuad(WorkerScratch scratch, int maxFrames, out bool hitEof)
    {
        hitEof = false;
        if (aiBlendDecoder is null)
        {
            hitEof = true;
            return 0;
        }

        scratch.EnsureStereo(maxFrames);
        scratch.EnsureInst(maxFrames);
        scratch.EnsureQuadIn(maxFrames);

        int origRead = primaryDecoder.ReadStereoFrames(scratch.Chunk.AsSpan(0, maxFrames * 2));
        int instRead = aiBlendDecoder.ReadStereoFrames(scratch.InstChunk.AsSpan(0, maxFrames * 2));
        int maxRead = Math.Max(origRead, instRead);

        if (maxRead <= 0)
        {
            if (blendResampler is not null && !HasPendingHardControl())
            {
                int neededFlush = 4096;
                scratch.EnsureQuadOut(neededFlush);
                int flushed = blendResampler.Flush(scratch.QuadOut.AsSpan(0, neededFlush * 4));
                if (flushed > 0)
                {
                    hitEof = true;
                    return flushed;
                }
            }
            hitEof = true;
            return 0;
        }

        if (origRead < maxRead)
            scratch.Chunk.AsSpan(origRead * 2, (maxRead - origRead) * 2).Clear();
        if (instRead < maxRead)
            scratch.InstChunk.AsSpan(instRead * 2, (maxRead - instRead) * 2).Clear();

        for (int i = 0; i < maxRead; i++)
        {
            int s = i * 2;
            int q = i * 4;
            scratch.QuadIn[q] = scratch.Chunk[s];
            scratch.QuadIn[q + 1] = scratch.Chunk[s + 1];
            scratch.QuadIn[q + 2] = scratch.InstChunk[s];
            scratch.QuadIn[q + 3] = scratch.InstChunk[s + 1];
        }

        if (outputSampleRate == MdxStftProcessor.TargetSampleRate || blendResampler is null)
        {
            scratch.EnsureQuadOut(maxRead);
            scratch.QuadIn.AsSpan(0, maxRead * 4).CopyTo(scratch.QuadOut.AsSpan(0, maxRead * 4));
            return maxRead;
        }

        int neededOut = (int)Math.Ceiling(maxRead * (double)outputSampleRate / MdxStftProcessor.TargetSampleRate) + 64;
        scratch.EnsureQuadOut(neededOut);
        return blendResampler.Convert(scratch.QuadIn.AsSpan(0, maxRead * 4), maxRead, scratch.QuadOut);
    }

    private void MixQuadToStereo(ReadOnlySpan<float> quad, Span<float> dstStereo, int frames)
    {
        float targetMix = Volatile.Read(ref targetVocalMixGain);
        float mixStep = 1f / Math.Max(64, Volatile.Read(ref vocalMixRampFrames));
        float mix = workerVocalMixGain;
        for (int i = 0; i < frames; i++)
        {
            if (MathF.Abs(targetMix - mix) <= mixStep) mix = targetMix;
            else mix += targetMix > mix ? mixStep : -mixStep;

            int q = i * 4;
            float invMix = 1f - mix;
            dstStereo[i * 2] = quad[q] * mix + quad[q + 2] * invMix;
            dstStereo[i * 2 + 1] = quad[q + 1] * mix + quad[q + 3] * invMix;
        }
        workerVocalMixGain = mix;
    }

    private void RecordRawHistory(ReadOnlySpan<float> interleavedStereo, int frames)
    {
        int maxFrames = pitchShift.TotalLatencyFrames;
        if (maxFrames <= 0 || frames <= 0) return;
        rawHistory.EnqueueCapped(interleavedStereo[..(frames * 2)], frames, maxFrames);
    }

    private void ResetPitchStateForHardTransition()
    {
        rawHistory.Clear();
        rawPendingStereo.Clear();
        rawPendingQuad.Clear();
        sourceEofReached = false;
        pitchExiting = false;
        pitchEnterCrossfadeTotal = 0;
        pitchEnterCrossfadeDone = 0;
        pitchExitCrossfadeTotal = 0;
        pitchExitCrossfadeDone = 0;

        pitchShift.Reset();
        if (enablePitchShift && keyShiftSemitones != 0)
        {
            pitchShift.SetPitchAndFormant(keyShiftSemitones, ComputeFormantStrength(accompanimentMode));
            pitchPipelineActive = true;
            pitchNeedsPrime = true;
        }
        else
        {
            pitchShift.SetPitchAndFormant(0, PitchShiftProcessor.InstrumentalFormantStrength);
            pitchPipelineActive = false;
            pitchNeedsPrime = false;
        }
        UpdatePitchLatency();
    }

    private void ProcessControlRequests(WorkerScratch scratch)
    {
        bool doSeek = false;
        double seekTarget = 0;
        bool doRate = false;
        int newRate = 0;
        bool doSwitch = false;
        int nextTrack = activeTrackIndex;
        StereoChannelMode nextChannel = channelMode;
        AccompanimentMode nextAccomp = accompanimentMode;
        string? nextExternal = useAiBlendActive ? aiBlendPath : externalInstrumentalPath;
        bool nextAiSynced = useAiBlendActive;
        bool nextSlowFade = false;
        bool doKeyShift = false;
        int nextSemitones = keyShiftSemitones;
        bool doRebindAi = false;
        string? nextRebindPath = null;

        lock (controlLock)
        {
            if (pendingSeek) { doSeek = true; seekTarget = pendingSeekSeconds; pendingSeek = false; }
            if (pendingSampleRateUpdate) { doRate = true; newRate = pendingNewSampleRate; pendingSampleRateUpdate = false; }
            if (pendingSwitchSource)
            {
                doSwitch = true;
                nextTrack = pendingTrackIndex;
                nextChannel = pendingChannelMode;
                nextAccomp = pendingAccompanimentMode;
                nextExternal = pendingExternalPath;
                nextAiSynced = pendingIsAiSyncedBlend;
                nextSlowFade = pendingSlowAutoFadeIn;
                pendingSwitchSource = false;
            }
            if (pendingKeyShiftChange) { doKeyShift = true; nextSemitones = pendingSemitones; pendingKeyShiftChange = false; }
            if (pendingRebindAi) { doRebindAi = true; nextRebindPath = pendingRebindAiPath; pendingRebindAi = false; }
        }

        if (doRate && newRate > 0 && newRate != outputSampleRate)
        {
            double anchorPos = Position.TotalSeconds;
            bool wasPlaying = playing;
            playing = false;
            awaitingPrefill = true;
            Volatile.Write(ref outputSampleRate, newRate);
            if (useAiBlendActive)
            {
                if (newRate != MdxStftProcessor.TargetSampleRate)
                {
                    blendResampler ??= new DualStemResampler(MdxStftProcessor.TargetSampleRate, newRate);
                    blendResampler.UpdateOutputRate(newRate);
                }
                else
                {
                    blendResampler?.Dispose();
                    blendResampler = null;
                }
                dualRingBuffer = CreateDualRingBuffer(newRate);
            }
            else
            {
                primaryDecoder.UpdateOutputSampleRate(newRate);
                externalDecoder?.UpdateOutputSampleRate(newRate);
                dualRingBuffer = null;
            }
            pitchShift.Configure(newRate, keyShiftSemitones, ComputeFormantStrength(accompanimentMode));
            ringBuffer = CreateRingBuffer(newRate);
            SeekDecodersInternal(anchorPos);
            ResetPitchStateForHardTransition();
            playing = wasPlaying;
        }

        if (doSeek)
        {
            bool wasPlaying = playing;
            playing = false;
            awaitingPrefill = true;
            ringBuffer = CreateRingBuffer(outputSampleRate);
            dualRingBuffer = useAiBlendActive ? CreateDualRingBuffer(outputSampleRate) : null;
            SeekDecodersInternal(seekTarget);
            ResetPitchStateForHardTransition();
            playing = wasPlaying;
        }

        if (doRebindAi && !string.IsNullOrWhiteSpace(nextRebindPath) && useAiBlendActive)
        {
            double anchorPos = Position.TotalSeconds;
            bool wasPlaying = playing;
            playing = false;
            awaitingPrefill = true;
            ringBuffer = CreateRingBuffer(outputSampleRate);
            dualRingBuffer = CreateDualRingBuffer(outputSampleRate);
            aiBlendDecoder?.Dispose();
            aiBlendDecoder = null;
            aiBlendPath = nextRebindPath;
            try
            {
                aiBlendDecoder = OpenAiDecoder(nextRebindPath);
                SeekDecodersInternal(anchorPos);
                ResetPitchStateForHardTransition();
            }
            catch (Exception ex)
            {
                aiBlendDecoder?.Dispose();
                aiBlendDecoder = null;
                useAiBlendActive = false;
                dualRingBuffer = null;
                primaryDecoder.UpdateOutputSampleRate(outputSampleRate);
                SeekDecodersInternal(anchorPos);
                ResetPitchStateForHardTransition();
                string err = ex.Message;
                dispatcher.TryEnqueue(() => { if (!disposed) Failed?.Invoke($"无法重绑定 AI 伴奏：{err}"); });
            }
            playing = wasPlaying;
        }

        if (doSwitch)
        {
            ApplySourceSwitch(nextTrack, nextChannel, nextAccomp, nextExternal, nextAiSynced, nextSlowFade, scratch);
        }

        if (doKeyShift && enablePitchShift)
        {
            ApplyHotKeyShift(nextSemitones, scratch);
        }
    }

    private void ApplyHotKeyShift(int nextSemitones, WorkerScratch scratch)
    {
        if (nextSemitones == keyShiftSemitones && !pitchExiting)
            return;

        if (!pitchPipelineActive)
        {
            keyShiftSemitones = nextSemitones;
            if (nextSemitones == 0 || decodeEof || pitchShift.TotalLatencyFrames <= 0)
            {
                UpdatePitchLatency();
                return;
            }

            pitchShift.Reset();
            pitchShift.SetPitchAndFormant(nextSemitones, ComputeFormantStrength(accompanimentMode));
            workerVocalMixGain = Volatile.Read(ref targetVocalMixGain);
            WarmUpPitchFromHistory(scratch);
            PrimePitchLookahead(scratch);
            pitchPipelineActive = true;
            pitchNeedsPrime = false;
            pitchExiting = false;
            pitchEnterCrossfadeTotal = Math.Max(64, outputSampleRate * PitchCrossfadeMs / 1000);
            pitchEnterCrossfadeDone = 0;
            pitchExitCrossfadeTotal = 0;
            pitchExitCrossfadeDone = 0;
            UpdatePitchLatency();
            return;
        }

        // Currently pitchPipelineActive == true.
        if (nextSemitones != 0)
        {
            keyShiftSemitones = nextSemitones;
            pitchShift.SetPitchAndFormant(nextSemitones, ComputeFormantStrength(accompanimentMode));
            if (pitchExiting)
            {
                pitchExiting = false;
                pitchExitCrossfadeTotal = 0;
                pitchExitCrossfadeDone = 0;
                pitchEnterCrossfadeTotal = Math.Max(64, outputSampleRate * PitchCrossfadeMs / 1000);
                pitchEnterCrossfadeDone = 0;
            }
            UpdatePitchLatency();
            return;
        }

        // Transitioning non-0 -> 0.
        keyShiftSemitones = 0;
        if (pitchNeedsPrime)
        {
            pitchPipelineActive = false;
            pitchNeedsPrime = false;
            pitchExiting = false;
            rawPendingStereo.Clear();
            rawPendingQuad.Clear();
            pitchShift.SetPitchAndFormant(0, PitchShiftProcessor.InstrumentalFormantStrength);
            UpdatePitchLatency();
            return;
        }

        if (!pitchExiting)
        {
            int fadeFrames = Math.Max(64, outputSampleRate * PitchCrossfadeMs / 1000);
            pitchExiting = true;
            pitchEnterCrossfadeTotal = 0;
            pitchEnterCrossfadeDone = 0;
            pitchExitCrossfadeTotal = Math.Max(1, Math.Min(fadeFrames, Math.Max(1, rawPendingStereo.Count)));
            pitchExitCrossfadeDone = 0;
        }
        UpdatePitchLatency();
    }

    private int GetPrefillTargetFrames(int bufferCapacityFrames) =>
        Math.Min(Math.Max(512, Volatile.Read(ref outputSampleRate) * StartupPrefillMs / 1000), Math.Max(512, bufferCapacityFrames / 2));

    private int GetWorkerFillTargetFrames(int bufferCapacityFrames)
    {
        if (!enablePitchShift) return bufferCapacityFrames - DecodeChunkFrames;
        int rate = Volatile.Read(ref outputSampleRate);
        int target = Math.Max(StartupPrefillMs + 40, PitchActiveRingFillMs);
        return Math.Min(Math.Max(1024, rate * target / 1000), Math.Max(1024, bufferCapacityFrames - DecodeChunkFrames));
    }

    private static LockFreeStereoRingBuffer CreateRingBuffer(int sampleRate) =>
        new(Math.Max(8192, sampleRate * RingBufferMs / 1000));

    private static LockFreeDualStereoRingBuffer CreateDualRingBuffer(int sampleRate) =>
        new(Math.Max(8192, sampleRate * RingBufferMs / 1000));

    private static float ModeToMixGain(AccompanimentMode mode) => mode switch
    {
        AccompanimentMode.Original => 1.0f,
        AccompanimentMode.GuideVocal25 => 0.25f,
        _ => 0.0f
    };

    private static float ComputeFormantStrength(AccompanimentMode mode) => mode switch
    {
        AccompanimentMode.Original => PitchShiftProcessor.OriginalFormantStrength,
        AccompanimentMode.GuideVocal25 => PitchShiftProcessor.GuideVocalFormantStrength,
        _ => PitchShiftProcessor.InstrumentalFormantStrength
    };

    private FfmpegAudioDecoder OpenAiDecoder(string path)
    {
        var dec = new FfmpegAudioDecoder(path);
        if (dec.Tracks.Count == 0)
        {
            dec.Dispose();
            throw new InvalidOperationException("AI 伴奏文件不含音频轨。");
        }
        int tr = (dec.Tracks.FirstOrDefault(t => t.IsDefault) ?? dec.Tracks[0]).StreamIndex;
        dec.OpenTrack(tr, MdxStftProcessor.TargetSampleRate);
        return dec;
    }

    private void ApplySourceSwitch(
        int nextTrack,
        StereoChannelMode nextChannel,
        AccompanimentMode nextAccomp,
        string? nextExternal,
        bool nextAiSynced,
        bool nextSlowFade,
        WorkerScratch scratch)
    {
        bool wantsAiBlend = nextAiSynced
            && !string.IsNullOrWhiteSpace(nextExternal)
            && File.Exists(nextExternal);
        bool wantsExternal = !wantsAiBlend
            && nextAccomp != AccompanimentMode.Original
            && !string.IsNullOrWhiteSpace(nextExternal)
            && File.Exists(nextExternal);

        bool trackChanged = nextTrack != activeTrackIndex;
        bool aiChanged = wantsAiBlend != useAiBlendActive
            || (wantsAiBlend && !string.Equals(aiBlendPath, nextExternal, StringComparison.OrdinalIgnoreCase));
        bool externalChanged = wantsExternal != useExternalActive
            || (wantsExternal && !string.Equals(externalInstrumentalPath, nextExternal, StringComparison.OrdinalIgnoreCase));
        bool channelChanged = nextChannel != channelMode;

        if (!trackChanged && !aiChanged && !externalChanged && !channelChanged && nextAccomp == accompanimentMode)
            return;

        // Fast 0 ms path if already in AI blend with identical path/track/stereo.
        if (wantsAiBlend && useAiBlendActive && !aiChanged && !trackChanged && nextChannel == StereoChannelMode.Stereo)
        {
            accompanimentMode = nextAccomp;
            int ramp = nextSlowFade
                ? Math.Max(64, outputSampleRate / 4)
                : Math.Max(64, outputSampleRate * 15 / 1000);
            Volatile.Write(ref vocalMixRampFrames, ramp);
            Volatile.Write(ref targetVocalMixGain, ModeToMixGain(nextAccomp));
            return;
        }

        // Capture a short crossfade tail only when already playing (not on pre-start source configuration).
        bool wasPlaying = playing;
        int fadeFrames = Math.Min(scratch.FadeOld.Length / 2, Math.Max(128, outputSampleRate * CrossfadeMs / 1000));
        double currentPos = Position.TotalSeconds;
        int capturedOld = 0;

        playing = false;
        awaitingPrefill = true;

        if (wasPlaying && (trackChanged || aiChanged || externalChanged) && !decodeEof)
        {
            if (useAiBlendActive && aiBlendDecoder is not null)
            {
                capturedOld = ReadBlendedTailForCrossfade(scratch.FadeOld, fadeFrames);
            }
            else
            {
                int bufferedOld = ringBuffer.AvailableFrames >= 64
                    ? ringBuffer.Read(scratch.FadeOld.AsSpan(0, fadeFrames * 2))
                    : 0;
                int shortfall = fadeFrames - bufferedOld;
                int decodedTail = shortfall > 0
                    ? ReadFromActiveSource(scratch.FadeOld.AsSpan(bufferedOld * 2, shortfall * 2))
                    : 0;
                if (decodedTail > 0 && !useExternalActive && channelMode != StereoChannelMode.Stereo)
                    StereoChannelProcessor.ProcessInPlace(scratch.FadeOld.AsSpan(bufferedOld * 2, decodedTail * 2), channelMode);
                capturedOld = bufferedOld + decodedTail;
            }
        }

        dualRingBuffer = null;
        ringBuffer = CreateRingBuffer(outputSampleRate);

        if (!wantsAiBlend && useAiBlendActive)
        {
            aiBlendDecoder?.Dispose();
            aiBlendDecoder = null;
            aiBlendPath = null;
            blendResampler?.Dispose();
            blendResampler = null;
            useAiBlendActive = false;
            primaryDecoder.UpdateOutputSampleRate(outputSampleRate);
        }

        if (!wantsExternal && useExternalActive)
        {
            externalDecoder?.Dispose();
            externalDecoder = null;
            externalInstrumentalPath = null;
            useExternalActive = false;
        }
        else if (wantsExternal && !string.Equals(externalInstrumentalPath, nextExternal, StringComparison.OrdinalIgnoreCase))
        {
            externalDecoder?.Dispose();
            externalDecoder = null;
            externalInstrumentalPath = nextExternal;
        }

        if (trackChanged)
        {
            activeTrackIndex = nextTrack;
            int openRate = wantsAiBlend ? MdxStftProcessor.TargetSampleRate : outputSampleRate;
            primaryDecoder.OpenTrack(activeTrackIndex, openRate);
        }

        if (wantsAiBlend && (!useAiBlendActive || !string.Equals(aiBlendPath, nextExternal, StringComparison.OrdinalIgnoreCase)))
        {
            aiBlendDecoder?.Dispose();
            aiBlendDecoder = null;
            try
            {
                aiBlendDecoder = OpenAiDecoder(nextExternal!);
                aiBlendPath = nextExternal;
                if (!trackChanged)
                    primaryDecoder.UpdateOutputSampleRate(MdxStftProcessor.TargetSampleRate);
                if (outputSampleRate != MdxStftProcessor.TargetSampleRate)
                {
                    blendResampler ??= new DualStemResampler(MdxStftProcessor.TargetSampleRate, outputSampleRate);
                    blendResampler.UpdateOutputRate(outputSampleRate);
                }
                else
                {
                    blendResampler?.Dispose();
                    blendResampler = null;
                }
                useAiBlendActive = true;
                useExternalActive = false;
            }
            catch (Exception ex)
            {
                aiBlendDecoder?.Dispose();
                aiBlendDecoder = null;
                aiBlendPath = null;
                useAiBlendActive = false;
                primaryDecoder.UpdateOutputSampleRate(outputSampleRate);
                string err = ex.Message;
                dispatcher.TryEnqueue(() => { if (!disposed) Failed?.Invoke($"无法读取 AI 伴奏缓存：{err}"); });
                wantsAiBlend = false;
            }
        }

        if (wantsExternal && externalDecoder is null && !string.IsNullOrWhiteSpace(externalInstrumentalPath))
        {
            try
            {
                externalDecoder = new FfmpegAudioDecoder(externalInstrumentalPath);
                if (externalDecoder.Tracks.Count == 0)
                {
                    externalDecoder.Dispose();
                    externalDecoder = null;
                    wantsExternal = false;
                    dispatcher.TryEnqueue(() => { if (!disposed) Failed?.Invoke("所选本地伴奏文件不含音频轨。"); });
                }
                else
                {
                    int extTrack = (externalDecoder.Tracks.FirstOrDefault(t => t.IsDefault) ?? externalDecoder.Tracks[0]).StreamIndex;
                    externalDecoder.OpenTrack(extTrack, outputSampleRate);
                }
            }
            catch (Exception ex)
            {
                externalDecoder?.Dispose();
                externalDecoder = null;
                wantsExternal = false;
                string err = ex.Message;
                dispatcher.TryEnqueue(() => { if (!disposed) Failed?.Invoke($"无法读取本地伴奏：{err}"); });
            }
        }

        useExternalActive = wantsExternal;
        channelMode = nextChannel;
        accompanimentMode = nextAccomp;

        if (useAiBlendActive)
        {
            float targetMix = ModeToMixGain(nextAccomp);
            float initialMix = nextSlowFade ? 1.0f : targetMix;
            currentVocalMixGain = initialMix;
            workerVocalMixGain = initialMix;
            int ramp = nextSlowFade
                ? Math.Max(64, outputSampleRate / 4)
                : Math.Max(64, outputSampleRate * 15 / 1000);
            Volatile.Write(ref vocalMixRampFrames, ramp);
            Volatile.Write(ref targetVocalMixGain, targetMix);
        }

        if (trackChanged || aiChanged || externalChanged || useAiBlendActive)
        {
            SeekDecodersInternal(currentPos);
            ResetPitchStateForHardTransition();
            dualRingBuffer = useAiBlendActive ? CreateDualRingBuffer(outputSampleRate) : null;

            if (capturedOld > 0 && !useAiBlendActive && !pitchPipelineActive)
            {
                int capturedNew = ReadFromActiveSource(scratch.FadeNew.AsSpan(0, capturedOld * 2));
                if (capturedNew > 0 && !useExternalActive && channelMode != StereoChannelMode.Stereo)
                    StereoChannelProcessor.ProcessInPlace(scratch.FadeNew.AsSpan(0, capturedNew * 2), channelMode);

                int blendCount = Math.Min(capturedOld, capturedNew);
                for (int i = 0; i < blendCount; i++)
                {
                    float alpha = (float)(i + 1) / blendCount;
                    float inv = 1f - alpha;
                    scratch.FadeNew[i * 2] = scratch.FadeOld[i * 2] * inv + scratch.FadeNew[i * 2] * alpha;
                    scratch.FadeNew[i * 2 + 1] = scratch.FadeOld[i * 2 + 1] * inv + scratch.FadeNew[i * 2 + 1] * alpha;
                }
                if (blendCount > 0)
                {
                    if (enablePitchShift)
                        RecordRawHistory(scratch.FadeNew.AsSpan(0, blendCount * 2), blendCount);
                    WriteToRingBufferWait(scratch.FadeNew.AsSpan(0, blendCount * 2));
                }
            }
        }
        else if (channelChanged)
        {
            SeekDecodersInternal(currentPos);
            ResetPitchStateForHardTransition();
        }

        playing = wasPlaying;
    }

    private int ReadBlendedTailForCrossfade(float[] dst, int maxFrames)
    {
        if (aiBlendDecoder is null) return 0;
        float[] tmpOrig = new float[maxFrames * 2];
        float[] tmpInst = new float[maxFrames * 2];
        int oRead = primaryDecoder.ReadStereoFrames(tmpOrig);
        int iRead = aiBlendDecoder.ReadStereoFrames(tmpInst);
        int count = Math.Min(maxFrames, Math.Max(oRead, iRead));
        float mix = ModeToMixGain(accompanimentMode);
        float invMix = 1f - mix;
        for (int i = 0; i < count; i++)
        {
            float oL = i < oRead ? tmpOrig[i * 2] : 0f;
            float oR = i < oRead ? tmpOrig[i * 2 + 1] : 0f;
            float iL = i < iRead ? tmpInst[i * 2] : 0f;
            float iR = i < iRead ? tmpInst[i * 2 + 1] : 0f;
            dst[i * 2] = oL * mix + iL * invMix;
            dst[i * 2 + 1] = oR * mix + iR * invMix;
        }
        return count;
    }

    private void SeekDecodersInternal(double seconds)
    {
        if (useAiBlendActive)
        {
            primaryDecoder.SeekExact(seconds);
            aiBlendDecoder?.SeekExact(seconds);
            blendResampler?.Reset();
        }
        else if (useExternalActive && externalDecoder is not null)
        {
            externalDecoder.SeekExact(seconds);
        }
        else
        {
            primaryDecoder.SeekExact(seconds);
        }

        ResetClockAnchor(seconds);
        decodeEof = false;
        endedRaised = false;
        sourceEofReached = false;
    }

    private void ResetClockAnchor(double seconds)
    {
        Volatile.Write(ref anchorBits, BitConverter.DoubleToInt64Bits(seconds));
        Interlocked.Exchange(ref playedOutputFrames, 0);
    }

    // Lookahead priming keeps ring-buffer timestamps 1:1 with the source clock in all pitch modes.
    private void UpdatePitchLatency() => Volatile.Write(ref pitchLatencySeconds, 0.0);

    private int ReadFromActiveSource(Span<float> dst)
    {
        if (useExternalActive && externalDecoder is not null)
            return externalDecoder.ReadStereoFrames(dst);
        return primaryDecoder.ReadStereoFrames(dst);
    }

    private bool HasPendingHardControl() =>
        pendingSeek || pendingSampleRateUpdate || pendingSwitchSource || pendingRebindAi;

    private bool HasPendingControl() =>
        HasPendingHardControl() || pendingKeyShiftChange;

    private void WriteToRingBufferWait(ReadOnlySpan<float> interleaved)
    {
        int offsetFrames = 0;
        int totalFrames = interleaved.Length / 2;
        while (offsetFrames < totalFrames && !stopEvent.IsSet && !HasPendingHardControl())
        {
            int wrote = ringBuffer.Write(interleaved.Slice(offsetFrames * 2));
            if (wrote > 0)
            {
                offsetFrames += wrote;
                continue;
            }
            WaitHandle.WaitAny([stopEvent.WaitHandle, workerWake], 8);
        }
    }

    private void WriteToDualRingBufferWait(LockFreeDualStereoRingBuffer drb, ReadOnlySpan<float> interleavedQuad)
    {
        int offsetFrames = 0;
        int totalFrames = interleavedQuad.Length / 4;
        while (offsetFrames < totalFrames && !stopEvent.IsSet && !HasPendingHardControl())
        {
            int wrote = drb.Write(interleavedQuad.Slice(offsetFrames * 4));
            if (wrote > 0)
            {
                offsetFrames += wrote;
                continue;
            }
            WaitHandle.WaitAny([stopEvent.WaitHandle, workerWake], 8);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        playing = false;
        stopEvent.Set();
        workerWake.Set();
        workerThread?.Join(TimeSpan.FromSeconds(2));
        pitchShift.Dispose();
        primaryDecoder.Dispose();
        externalDecoder?.Dispose();
        aiBlendDecoder?.Dispose();
        blendResampler?.Dispose();
        workerWake.Dispose();
        stopEvent.Dispose();
    }

    private sealed class WorkerScratch(int baseFrames)
    {
        public float[] Chunk = new float[baseFrames * 2];
        public float[] InstChunk = new float[baseFrames * 2];
        public float[] QuadIn = new float[baseFrames * 4];
        public float[] QuadOut = new float[baseFrames * 8];
        public float[] PitchOut = new float[baseFrames * 4];
        public float[] RawPop = new float[baseFrames * 4];
        public float[] RawQuadPop = new float[baseFrames * 8];
        public readonly float[] FadeOld = new float[9600 * 2];
        public readonly float[] FadeNew = new float[9600 * 2];

        public void EnsureStereo(int frames)
        {
            if (Chunk.Length < frames * 2) Chunk = new float[frames * 2];
        }

        public void EnsureInst(int frames)
        {
            if (InstChunk.Length < frames * 2) InstChunk = new float[frames * 2];
        }

        public void EnsureQuadIn(int frames)
        {
            if (QuadIn.Length < frames * 4) QuadIn = new float[frames * 4];
        }

        public void EnsureQuadOut(int frames)
        {
            if (QuadOut.Length < frames * 4) QuadOut = new float[frames * 4];
        }

        public void EnsureQuad(int frames)
        {
            EnsureQuadOut(frames);
        }

        public void EnsurePitchOut(int frames)
        {
            if (PitchOut.Length < frames * 2) PitchOut = new float[frames * 2];
        }

        public void EnsureRawPop(int frames)
        {
            if (RawPop.Length < frames * 2) RawPop = new float[frames * 2];
        }

        public void EnsureRawQuadPop(int frames)
        {
            if (RawQuadPop.Length < frames * 4) RawQuadPop = new float[frames * 4];
        }
    }

    private sealed class FloatFrameQueue(int stride)
    {
        private float[] buffer = new float[Math.Max(1024, 4096) * stride];
        private int head;
        private int count;

        public int Count => count;

        private int CapacityFrames => buffer.Length / stride;

        public void Clear()
        {
            head = 0;
            count = 0;
        }

        public void Enqueue(ReadOnlySpan<float> interleaved, int frames)
        {
            if (frames <= 0) return;
            EnsureCapacity(count + frames);
            int cap = CapacityFrames;
            int tail = (head + count) % cap;
            int first = Math.Min(frames, cap - tail);
            interleaved[..(first * stride)].CopyTo(buffer.AsSpan(tail * stride, first * stride));
            int second = frames - first;
            if (second > 0)
                interleaved.Slice(first * stride, second * stride).CopyTo(buffer.AsSpan(0, second * stride));
            count += frames;
        }

        public void EnqueueCapped(ReadOnlySpan<float> interleaved, int frames, int maxFrames)
        {
            if (frames <= 0 || maxFrames <= 0) return;
            if (frames >= maxFrames)
            {
                Clear();
                int skip = frames - maxFrames;
                Enqueue(interleaved.Slice(skip * stride, maxFrames * stride), maxFrames);
                return;
            }
            int overflow = count + frames - maxFrames;
            if (overflow > 0) DropOldest(overflow);
            Enqueue(interleaved, frames);
        }

        public int Dequeue(Span<float> destination, int maxFrames)
        {
            int toRead = Math.Min(count, maxFrames);
            if (toRead <= 0) return 0;
            int cap = CapacityFrames;
            int first = Math.Min(toRead, cap - head);
            buffer.AsSpan(head * stride, first * stride).CopyTo(destination[..(first * stride)]);
            int second = toRead - first;
            if (second > 0)
                buffer.AsSpan(0, second * stride).CopyTo(destination.Slice(first * stride, second * stride));
            head = (head + toRead) % cap;
            count -= toRead;
            if (count == 0) head = 0;
            return toRead;
        }

        private void DropOldest(int frames)
        {
            int drop = Math.Min(count, frames);
            head = (head + drop) % CapacityFrames;
            count -= drop;
            if (count == 0) head = 0;
        }

        private void EnsureCapacity(int requiredFrames)
        {
            int cap = CapacityFrames;
            if (requiredFrames <= cap) return;
            int newCap = Math.Max(cap * 2, requiredFrames);
            var next = new float[newCap * stride];
            if (count > 0)
            {
                int first = Math.Min(count, cap - head);
                buffer.AsSpan(head * stride, first * stride).CopyTo(next.AsSpan(0, first * stride));
                int second = count - first;
                if (second > 0)
                    buffer.AsSpan(0, second * stride).CopyTo(next.AsSpan(first * stride, second * stride));
            }
            buffer = next;
            head = 0;
        }
    }
}
