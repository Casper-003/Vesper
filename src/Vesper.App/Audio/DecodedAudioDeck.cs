using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Vesper.Core;

namespace Vesper.App.Audio;

internal sealed class DecodedAudioDeck : IDisposable
{
    private const int DecodeChunkFrames = 512;
    private const int CrossfadeMs = 80;
    private const int RingBufferMs = 600;
    private const int StartupPrefillMs = 80;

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
            if (HasPendingControl() || (!decodeEof && drb.AvailableFrames < target))
                awaitingPrefill = true;
        }
        else
        {
            var rb = ringBuffer;
            int target = GetPrefillTargetFrames(rb.CapacityFrames);
            if (HasPendingControl() || (!decodeEof && rb.AvailableFrames < target))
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

    public void SetKeyShift(int semitones)
    {
        if (disposed || !enablePitchShift) return;
        int clamped = Math.Clamp(semitones, PitchShiftProcessor.MinSemitones, PitchShiftProcessor.MaxSemitones);
        lock (controlLock)
        {
            if (keyShiftSemitones == clamped && !pendingKeyShiftChange) return;
            pendingSemitones = clamped;
            pendingKeyShiftChange = true;
            awaitingPrefill = true;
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
            if (HasPendingControl() || (!decodeEof && rb.AvailableFrames < prefillTarget))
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
            if (HasPendingControl() || (!decodeEof && drb.AvailableFrames < prefillTarget))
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
        float[] chunk = new float[DecodeChunkFrames * 2];
        float[] instChunk = new float[DecodeChunkFrames * 2];
        float[] quadIn = new float[DecodeChunkFrames * 4];
        float[] quadOut = new float[DecodeChunkFrames * 8];
        float[] pitchOut = new float[DecodeChunkFrames * 4];
        float[] fadeOld = new float[9600 * 2];
        float[] fadeNew = new float[9600 * 2];

        try
        {
            while (!stopEvent.IsSet)
            {
                ProcessControlRequests(fadeOld, fadeNew);

                int freeFrames = dualRingBuffer is { } activeDual
                    ? activeDual.FreeFrames
                    : ringBuffer.FreeFrames;

                if (decodeEof || freeFrames < DecodeChunkFrames)
                {
                    Interlocked.Exchange(ref workerWaiting, 1);
                    try
                    {
                        freeFrames = dualRingBuffer is { } recheckDual
                            ? recheckDual.FreeFrames
                            : ringBuffer.FreeFrames;
                        if (decodeEof || freeFrames < DecodeChunkFrames)
                            WaitHandle.WaitAny([stopEvent.WaitHandle, workerWake], 25);
                    }
                    finally
                    {
                        Volatile.Write(ref workerWaiting, 0);
                    }
                    continue;
                }

                if (useAiBlendActive && aiBlendDecoder is not null)
                {
                    int origRead = primaryDecoder.ReadStereoFrames(chunk.AsSpan(0, DecodeChunkFrames * 2));
                    int instRead = aiBlendDecoder.ReadStereoFrames(instChunk.AsSpan(0, DecodeChunkFrames * 2));
                    int maxRead = Math.Max(origRead, instRead);

                    if (maxRead > 0)
                    {
                        if (origRead < maxRead)
                            chunk.AsSpan(origRead * 2, (maxRead - origRead) * 2).Clear();
                        if (instRead < maxRead)
                            instChunk.AsSpan(instRead * 2, (maxRead - instRead) * 2).Clear();

                        for (int i = 0; i < maxRead; i++)
                        {
                            int s = i * 2;
                            int q = i * 4;
                            quadIn[q] = chunk[s];
                            quadIn[q + 1] = chunk[s + 1];
                            quadIn[q + 2] = instChunk[s];
                            quadIn[q + 3] = instChunk[s + 1];
                        }

                        ReadOnlySpan<float> readyQuad;
                        int readyFrames;
                        if (outputSampleRate == MdxStftProcessor.TargetSampleRate || blendResampler is null)
                        {
                            readyQuad = quadIn.AsSpan(0, maxRead * 4);
                            readyFrames = maxRead;
                        }
                        else
                        {
                            int neededOut = (int)Math.Ceiling(maxRead * (double)outputSampleRate / MdxStftProcessor.TargetSampleRate) + 64;
                            if (quadOut.Length < neededOut * 4)
                                quadOut = new float[neededOut * 4];
                            readyFrames = blendResampler.Convert(quadIn.AsSpan(0, maxRead * 4), maxRead, quadOut);
                            readyQuad = quadOut.AsSpan(0, readyFrames * 4);
                        }

                        if (readyFrames > 0)
                            EmitDualBlendFrames(readyQuad, readyFrames, chunk, pitchOut);
                    }
                    else
                    {
                        if (blendResampler is not null && !HasPendingControl())
                        {
                            int flushed = blendResampler.Flush(quadOut);
                            if (flushed > 0)
                                EmitDualBlendFrames(quadOut.AsSpan(0, flushed * 4), flushed, chunk, pitchOut);
                        }
                        if (!pitchShift.IsBypassed && !HasPendingControl())
                        {
                            pitchShift.Flush();
                            DrainPitchShift(pitchOut);
                        }
                        if (!HasPendingControl()) decodeEof = true;
                    }
                    continue;
                }

                int read = ReadFromActiveSource(chunk.AsSpan(0, DecodeChunkFrames * 2));
                if (read > 0)
                {
                    if (!useExternalActive && channelMode != StereoChannelMode.Stereo)
                        StereoChannelProcessor.ProcessInPlace(chunk.AsSpan(0, read * 2), channelMode);

                    if (pitchShift.IsBypassed)
                    {
                        WriteToRingBufferWait(chunk.AsSpan(0, read * 2));
                    }
                    else
                    {
                        pitchShift.PutStereoFrames(chunk, read);
                        DrainPitchShift(pitchOut);
                    }
                }
                else
                {
                    if (!pitchShift.IsBypassed && !HasPendingControl())
                    {
                        pitchShift.Flush();
                        DrainPitchShift(pitchOut);
                    }
                    if (!HasPendingControl()) decodeEof = true;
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

    private void EmitDualBlendFrames(ReadOnlySpan<float> quad, int frames, float[] stereoScratch, float[] pitchOut)
    {
        if (pitchShift.IsBypassed && dualRingBuffer is { } drb)
        {
            WriteToDualRingBufferWait(drb, quad[..(frames * 4)]);
            return;
        }

        // Key-shifted AI blend mixes before SoundTouch so Original & Instrumental never drift apart in WSOLA.
        if (stereoScratch.Length < frames * 2)
            stereoScratch = new float[frames * 2];

        float targetMix = Volatile.Read(ref targetVocalMixGain);
        float mixStep = 1f / Math.Max(64, Volatile.Read(ref vocalMixRampFrames));
        float mix = workerVocalMixGain;
        for (int i = 0; i < frames; i++)
        {
            if (MathF.Abs(targetMix - mix) <= mixStep) mix = targetMix;
            else mix += targetMix > mix ? mixStep : -mixStep;

            int q = i * 4;
            float invMix = 1f - mix;
            stereoScratch[i * 2] = quad[q] * mix + quad[q + 2] * invMix;
            stereoScratch[i * 2 + 1] = quad[q + 1] * mix + quad[q + 3] * invMix;
        }
        workerVocalMixGain = mix;

        pitchShift.PutStereoFrames(stereoScratch, frames);
        DrainPitchShift(pitchOut);
    }

    private void ProcessControlRequests(float[] fadeOld, float[] fadeNew)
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
                dualRingBuffer = pitchShift.IsBypassed ? CreateDualRingBuffer(newRate) : null;
            }
            else
            {
                primaryDecoder.UpdateOutputSampleRate(newRate);
                externalDecoder?.UpdateOutputSampleRate(newRate);
                dualRingBuffer = null;
            }
            pitchShift.Configure(newRate, keyShiftSemitones);
            UpdatePitchLatency();
            ringBuffer = CreateRingBuffer(newRate);
            SeekDecodersInternal(anchorPos);
            playing = wasPlaying;
        }

        if (doSeek)
        {
            bool wasPlaying = playing;
            playing = false;
            awaitingPrefill = true;
            ringBuffer = CreateRingBuffer(outputSampleRate);
            dualRingBuffer = useAiBlendActive && pitchShift.IsBypassed ? CreateDualRingBuffer(outputSampleRate) : null;
            pitchShift.Reset();
            UpdatePitchLatency();
            SeekDecodersInternal(seekTarget);
            playing = wasPlaying;
        }

        if (doRebindAi && !string.IsNullOrWhiteSpace(nextRebindPath) && useAiBlendActive)
        {
            double anchorPos = Position.TotalSeconds;
            bool wasPlaying = playing;
            playing = false;
            awaitingPrefill = true;
            ringBuffer = CreateRingBuffer(outputSampleRate);
            dualRingBuffer = pitchShift.IsBypassed ? CreateDualRingBuffer(outputSampleRate) : null;
            aiBlendDecoder?.Dispose();
            aiBlendDecoder = null;
            aiBlendPath = nextRebindPath;
            try
            {
                aiBlendDecoder = OpenAiDecoder(nextRebindPath);
                SeekDecodersInternal(anchorPos);
                pitchShift.Reset();
                UpdatePitchLatency();
            }
            catch (Exception ex)
            {
                aiBlendDecoder?.Dispose();
                aiBlendDecoder = null;
                useAiBlendActive = false;
                dualRingBuffer = null;
                primaryDecoder.UpdateOutputSampleRate(outputSampleRate);
                SeekDecodersInternal(anchorPos);
                string err = ex.Message;
                dispatcher.TryEnqueue(() => { if (!disposed) Failed?.Invoke($"无法重绑定 AI 伴奏：{err}"); });
            }
            playing = wasPlaying;
        }

        if (doSwitch)
        {
            ApplySourceSwitch(nextTrack, nextChannel, nextAccomp, nextExternal, nextAiSynced, nextSlowFade, fadeOld, fadeNew);
        }

        if (doKeyShift)
        {
            double anchorPos = Position.TotalSeconds;
            bool wasPlaying = playing;
            playing = false;
            awaitingPrefill = true;
            ringBuffer = CreateRingBuffer(outputSampleRate);
            keyShiftSemitones = nextSemitones;
            pitchShift.Configure(outputSampleRate, keyShiftSemitones);
            UpdatePitchLatency();
            if (useAiBlendActive)
            {
                float syncMix = Volatile.Read(ref targetVocalMixGain);
                currentVocalMixGain = syncMix;
                workerVocalMixGain = syncMix;
                dualRingBuffer = pitchShift.IsBypassed ? CreateDualRingBuffer(outputSampleRate) : null;
            }
            else
            {
                dualRingBuffer = null;
            }
            SeekDecodersInternal(anchorPos);
            playing = wasPlaying;
        }
    }

    private int GetPrefillTargetFrames(int bufferCapacityFrames) =>
        Math.Min(Math.Max(512, Volatile.Read(ref outputSampleRate) * StartupPrefillMs / 1000), Math.Max(512, bufferCapacityFrames / 2));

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
        float[] fadeOld,
        float[] fadeNew)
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
        int fadeFrames = Math.Min(fadeOld.Length / 2, Math.Max(128, outputSampleRate * CrossfadeMs / 1000));
        double currentPos = Position.TotalSeconds;
        int capturedOld = 0;

        playing = false;
        awaitingPrefill = true;

        if (wasPlaying && (trackChanged || aiChanged || externalChanged) && !decodeEof)
        {
            if (useAiBlendActive && aiBlendDecoder is not null)
            {
                capturedOld = ReadBlendedTailForCrossfade(fadeOld, fadeFrames);
            }
            else
            {
                int bufferedOld = ringBuffer.AvailableFrames >= 64
                    ? ringBuffer.Read(fadeOld.AsSpan(0, fadeFrames * 2))
                    : 0;
                int shortfall = fadeFrames - bufferedOld;
                int decodedTail = shortfall > 0
                    ? ReadFromActiveSource(fadeOld.AsSpan(bufferedOld * 2, shortfall * 2))
                    : 0;
                if (decodedTail > 0 && !useExternalActive && channelMode != StereoChannelMode.Stereo)
                    StereoChannelProcessor.ProcessInPlace(fadeOld.AsSpan(bufferedOld * 2, decodedTail * 2), channelMode);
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
            pitchShift.Reset();
            UpdatePitchLatency();
            dualRingBuffer = useAiBlendActive && pitchShift.IsBypassed ? CreateDualRingBuffer(outputSampleRate) : null;

            if (capturedOld > 0 && !useAiBlendActive)
            {
                int capturedNew = ReadFromActiveSource(fadeNew.AsSpan(0, capturedOld * 2));
                if (capturedNew > 0 && !useExternalActive && channelMode != StereoChannelMode.Stereo)
                    StereoChannelProcessor.ProcessInPlace(fadeNew.AsSpan(0, capturedNew * 2), channelMode);

                int blendCount = Math.Min(capturedOld, capturedNew);
                for (int i = 0; i < blendCount; i++)
                {
                    float alpha = (float)(i + 1) / blendCount;
                    float inv = 1f - alpha;
                    fadeNew[i * 2] = fadeOld[i * 2] * inv + fadeNew[i * 2] * alpha;
                    fadeNew[i * 2 + 1] = fadeOld[i * 2 + 1] * inv + fadeNew[i * 2 + 1] * alpha;
                }
                if (blendCount > 0)
                {
                    if (pitchShift.IsBypassed)
                        WriteToRingBufferWait(fadeNew.AsSpan(0, blendCount * 2));
                    else
                        pitchShift.PutStereoFrames(fadeNew, blendCount);
                }
            }
        }
        else if (channelChanged)
        {
            SeekDecodersInternal(currentPos);
            pitchShift.Reset();
            UpdatePitchLatency();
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
    }

    private void ResetClockAnchor(double seconds)
    {
        Volatile.Write(ref anchorBits, BitConverter.DoubleToInt64Bits(seconds));
        Interlocked.Exchange(ref playedOutputFrames, 0);
    }

    private void UpdatePitchLatency()
    {
        int rate = Volatile.Read(ref outputSampleRate);
        double latency = pitchShift.IsBypassed || rate <= 0 ? 0.0 : pitchShift.InitialLatencyFrames / (double)rate;
        Volatile.Write(ref pitchLatencySeconds, latency);
    }

    private int ReadFromActiveSource(Span<float> dst)
    {
        if (useExternalActive && externalDecoder is not null)
            return externalDecoder.ReadStereoFrames(dst);
        return primaryDecoder.ReadStereoFrames(dst);
    }

    private bool HasPendingControl() =>
        pendingSeek || pendingSampleRateUpdate || pendingSwitchSource || pendingKeyShiftChange || pendingRebindAi;

    private void DrainPitchShift(float[] pitchOut)
    {
        int maxFrames = pitchOut.Length / 2;
        while (!stopEvent.IsSet && !HasPendingControl())
        {
            int received = pitchShift.ReceiveStereoFrames(pitchOut, maxFrames);
            if (received <= 0) break;
            WriteToRingBufferWait(pitchOut.AsSpan(0, received * 2));
        }
    }

    private void WriteToRingBufferWait(ReadOnlySpan<float> interleaved)
    {
        int offsetFrames = 0;
        int totalFrames = interleaved.Length / 2;
        while (offsetFrames < totalFrames && !stopEvent.IsSet && !HasPendingControl())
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
        while (offsetFrames < totalFrames && !stopEvent.IsSet && !HasPendingControl())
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
        primaryDecoder.Dispose();
        externalDecoder?.Dispose();
        aiBlendDecoder?.Dispose();
        blendResampler?.Dispose();
        workerWake.Dispose();
        stopEvent.Dispose();
    }
}
