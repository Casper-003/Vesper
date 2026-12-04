using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Vesper.Core;

namespace Vesper.App.Audio;

internal sealed class DecodedAudioDeck : IDisposable
{
    private const int DecodeChunkFrames = 512;
    private const int CrossfadeMs = 80;

    private readonly DispatcherQueue dispatcher;
    private readonly string primaryPath;
    private readonly bool enablePitchShift;
    private readonly Lock controlLock = new();
    private readonly AutoResetEvent workerWake = new(false);
    private readonly ManualResetEventSlim stopEvent = new(false);

    private FfmpegAudioDecoder primaryDecoder;
    private FfmpegAudioDecoder? externalDecoder;
    private string? externalInstrumentalPath;
    private readonly PitchShiftProcessor pitchShift;

    private volatile LockFreeStereoRingBuffer ringBuffer;
    private int outputSampleRate;
    private int activeTrackIndex;
    private StereoChannelMode channelMode = StereoChannelMode.Stereo;
    private AccompanimentMode accompanimentMode = AccompanimentMode.Original;
    private int keyShiftSemitones;

    private volatile bool playing;
    private volatile bool decodeEof;
    private volatile bool endedRaised;
    private volatile bool disposed;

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
    private int pendingSemitones;
    private volatile bool pendingKeyShiftChange;
    private bool useExternalActive;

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
        }
        workerWake.Set();
    }

    public void SetAudioConfiguration(
        int? trackIndex = null,
        StereoChannelMode? newChannelMode = null,
        AccompanimentMode? newAccompanimentMode = null,
        string? newExternalPath = null,
        bool updateExternalPath = false)
    {
        if (disposed) return;
        lock (controlLock)
        {
            if (trackIndex.HasValue && Tracks.Any(t => t.StreamIndex == trackIndex.Value))
                pendingTrackIndex = trackIndex.Value;
            if (newChannelMode.HasValue)
                pendingChannelMode = newChannelMode.Value;
            if (newAccompanimentMode.HasValue)
                pendingAccompanimentMode = newAccompanimentMode.Value;
            if (updateExternalPath)
                pendingExternalPath = string.IsNullOrWhiteSpace(newExternalPath) ? null : Path.GetFullPath(newExternalPath);
            else
                pendingExternalPath = externalInstrumentalPath;

            pendingSwitchSource = true;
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
        }
        workerWake.Set();
    }

    // Called exclusively on the real-time WASAPI audio thread (zero locks, zero allocations).
    public int ReadMixedFrames(Span<float> stereoDestination, float targetGain)
    {
        int requestedFrames = stereoDestination.Length / 2;
        if (requestedFrames <= 0) return 0;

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

        if (rb.FreeFrames >= DecodeChunkFrames)
            workerWake.Set();

        return requestedFrames;
    }

    private void WorkerLoop()
    {
        float[] chunk = new float[DecodeChunkFrames * 2];
        float[] pitchOut = new float[DecodeChunkFrames * 4];
        float[] fadeOld = new float[9600 * 2];
        float[] fadeNew = new float[9600 * 2];

        try
        {
            while (!stopEvent.IsSet)
            {
                ProcessControlRequests(fadeOld, fadeNew);

                if (decodeEof || ringBuffer.FreeFrames < DecodeChunkFrames)
                {
                    WaitHandle.WaitAny([stopEvent.WaitHandle, workerWake], 25);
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
        string? nextExternal = externalInstrumentalPath;
        bool doKeyShift = false;
        int nextSemitones = keyShiftSemitones;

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
                pendingSwitchSource = false;
            }
            if (pendingKeyShiftChange) { doKeyShift = true; nextSemitones = pendingSemitones; pendingKeyShiftChange = false; }
        }

        if (doRate && newRate > 0 && newRate != outputSampleRate)
        {
            double anchorPos = Position.TotalSeconds;
            bool wasPlaying = playing;
            playing = false;
            Volatile.Write(ref outputSampleRate, newRate);
            primaryDecoder.UpdateOutputSampleRate(newRate);
            externalDecoder?.UpdateOutputSampleRate(newRate);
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
            ringBuffer = CreateRingBuffer(outputSampleRate);
            pitchShift.Reset();
            UpdatePitchLatency();
            SeekDecodersInternal(seekTarget);
            playing = wasPlaying;
        }

        if (doSwitch)
        {
            ApplySourceSwitch(nextTrack, nextChannel, nextAccomp, nextExternal, fadeOld, fadeNew);
        }

        if (doKeyShift)
        {
            double anchorPos = Position.TotalSeconds;
            bool wasPlaying = playing;
            playing = false;
            ringBuffer = CreateRingBuffer(outputSampleRate);
            keyShiftSemitones = nextSemitones;
            pitchShift.Configure(outputSampleRate, keyShiftSemitones);
            UpdatePitchLatency();
            SeekDecodersInternal(anchorPos);
            playing = wasPlaying;
        }
    }

    private static LockFreeStereoRingBuffer CreateRingBuffer(int sampleRate) =>
        new(Math.Max(4096, sampleRate / 10));

    private void ApplySourceSwitch(
        int nextTrack,
        StereoChannelMode nextChannel,
        AccompanimentMode nextAccomp,
        string? nextExternal,
        float[] fadeOld,
        float[] fadeNew)
    {
        bool externalPathChanged = !string.Equals(externalInstrumentalPath, nextExternal, StringComparison.OrdinalIgnoreCase);
        bool nextUseExternal = nextAccomp != AccompanimentMode.Original
            && !string.IsNullOrWhiteSpace(nextExternal)
            && File.Exists(nextExternal);
        bool trackChanged = nextTrack != activeTrackIndex;
        bool externalChanged = nextUseExternal != useExternalActive || (nextUseExternal && externalPathChanged);
        bool channelChanged = nextChannel != channelMode;

        if (!trackChanged && !externalChanged && !channelChanged && nextAccomp == accompanimentMode)
            return;

        // Capture a short crossfade tail from the outgoing configuration if switching track or external source.
        int fadeFrames = Math.Min(fadeOld.Length / 2, Math.Max(128, outputSampleRate * CrossfadeMs / 1000));
        double currentPos = Position.TotalSeconds;
        int capturedOld = 0;

        if ((trackChanged || externalChanged) && !decodeEof)
        {
            capturedOld = ReadFromActiveSource(fadeOld.AsSpan(0, fadeFrames * 2));
            if (capturedOld > 0 && !useExternalActive && channelMode != StereoChannelMode.Stereo)
                StereoChannelProcessor.ProcessInPlace(fadeOld.AsSpan(0, capturedOld * 2), channelMode);
        }

        bool wasPlaying = playing;
        playing = false;
        ringBuffer = CreateRingBuffer(outputSampleRate);

        if (externalPathChanged)
        {
            externalDecoder?.Dispose();
            externalDecoder = null;
            externalInstrumentalPath = nextExternal;
        }

        if (trackChanged)
        {
            activeTrackIndex = nextTrack;
            primaryDecoder.OpenTrack(activeTrackIndex, outputSampleRate);
            if (!nextUseExternal) primaryDecoder.Seek(TimeSpan.FromSeconds(currentPos));
        }

        if (nextUseExternal && externalDecoder is null && !string.IsNullOrWhiteSpace(externalInstrumentalPath))
        {
            try
            {
                externalDecoder = new FfmpegAudioDecoder(externalInstrumentalPath);
                if (externalDecoder.Tracks.Count == 0)
                {
                    externalDecoder.Dispose();
                    externalDecoder = null;
                    nextUseExternal = false;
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
                nextUseExternal = false;
                string err = ex.Message;
                dispatcher.TryEnqueue(() => { if (!disposed) Failed?.Invoke($"无法读取本地伴奏：{err}"); });
            }
        }

        useExternalActive = nextUseExternal;
        channelMode = nextChannel;
        accompanimentMode = nextAccomp;

        if (trackChanged || externalChanged)
        {
            if (useExternalActive && externalDecoder is not null)
                externalDecoder.Seek(TimeSpan.FromSeconds(currentPos));
            else
                primaryDecoder.Seek(TimeSpan.FromSeconds(currentPos));

            pitchShift.Reset();
            UpdatePitchLatency();
            ResetClockAnchor(currentPos);
            decodeEof = false;
            endedRaised = false;

            if (capturedOld > 0)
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
            ResetClockAnchor(currentPos);
            if (useExternalActive && externalDecoder is not null)
                externalDecoder.Seek(TimeSpan.FromSeconds(currentPos));
            else
                primaryDecoder.Seek(TimeSpan.FromSeconds(currentPos));
            pitchShift.Reset();
            UpdatePitchLatency();
        }

        playing = wasPlaying;
    }

    private void SeekDecodersInternal(double seconds)
    {
        if (useExternalActive && externalDecoder is not null)
            externalDecoder.Seek(TimeSpan.FromSeconds(seconds));
        else
            primaryDecoder.Seek(TimeSpan.FromSeconds(seconds));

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
        pendingSeek || pendingSampleRateUpdate || pendingSwitchSource || pendingKeyShiftChange;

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
        workerWake.Dispose();
        stopEvent.Dispose();
    }
}
