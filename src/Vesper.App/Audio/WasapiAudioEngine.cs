using System.Runtime.InteropServices;
using Vesper.Core;
using static Vesper.App.WasapiInterop;

namespace Vesper.App.Audio;

internal sealed class WasapiAudioEngine : IDisposable
{
    private readonly ManualResetEvent stop = new(false);
    private readonly TaskCompletionSource<MonitoringInfo> started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string? inputId;
    private readonly string outputId;
    private readonly MonitoringMode mode;
    private readonly bool captureEnabled;
    private readonly Action<Exception> failed;

    private int disposed, launched;
    private int inRenderCallback;

    private DecodedAudioDeck? singingDeck;
    private DecodedAudioDeck? previewDeck;
    private IDryAudioTap? dryAudioTap;

    private float bgmGain = 0.6f;
    private float previewGain = 0.6f;
    private int previewMutedBySinging;
    private float vocalGain = 0.2f;
    private int reverbPreset;
    private float reverbIntensity;
    private int howlingProtectionEnabled;
    private int howlingSuppressing;
    private float inputPeak;
    private long masterSampleIndex;

    public Task<MonitoringInfo> Started => started.Task;
    public Task Finished => finished.Task;
    public bool CaptureEnabled => captureEnabled;
    public long Underruns { get; private set; }
    public long DroppedSamples { get; private set; }
    public long CaptureDiscontinuities { get; private set; }
    public long OutputShortages { get; private set; }
    public float InputLevel => Volatile.Read(ref inputPeak);
    public bool IsHowlingSuppressing => Volatile.Read(ref howlingSuppressing) != 0;
    public long MasterSampleIndex => Volatile.Read(ref masterSampleIndex);

    public float BgmGain { set => Volatile.Write(ref bgmGain, float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f); }
    public float PreviewGain { set => Volatile.Write(ref previewGain, float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f); }
    public bool PreviewMutedBySinging { set => Volatile.Write(ref previewMutedBySinging, value ? 1 : 0); }
    public float VocalGain { set => Volatile.Write(ref vocalGain, float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f); }
    public bool HowlingProtectionEnabled { set => Volatile.Write(ref howlingProtectionEnabled, value ? 1 : 0); }
    public IDryAudioTap? DryAudioTap { set => Volatile.Write(ref dryAudioTap, value); }

    public WasapiAudioEngine(string? inputId, string outputId, MonitoringMode mode, bool captureEnabled, Action<Exception> failed)
    {
        this.inputId = inputId;
        this.outputId = outputId;
        this.mode = mode;
        this.captureEnabled = captureEnabled && !string.IsNullOrWhiteSpace(inputId);
        this.failed = failed;
    }

    public void SetReverb(VocalReverbPreset preset, double intensity)
    {
        Volatile.Write(ref reverbPreset, (int)preset);
        float value = float.IsFinite((float)intensity) ? Math.Clamp((float)intensity, 0f, 100f) : 0f;
        Volatile.Write(ref reverbIntensity, value);
    }

    public void SetSingingDeck(DecodedAudioDeck? deck)
    {
        Volatile.Write(ref singingDeck, deck);
        if (deck is null) WaitForRenderCallbackExit();
    }

    public void SetPreviewDeck(DecodedAudioDeck? deck)
    {
        Volatile.Write(ref previewDeck, deck);
        if (deck is null) WaitForRenderCallbackExit();
    }

    private void WaitForRenderCallbackExit()
    {
        if (finished.Task.IsCompleted) return;
        var spin = new SpinWait();
        while (Volatile.Read(ref inRenderCallback) != 0 && !finished.Task.IsCompleted)
        {
            spin.SpinOnce();
        }
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (Interlocked.Exchange(ref launched, 1) != 0) throw new InvalidOperationException("音频引擎线程已经启动。");
        var thread = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "Vesper WASAPI unified audio" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            lock (stop) { if (!finished.Task.IsCompleted) stop.Set(); }
        }
    }

    private void Run()
    {
        WasapiInterop.IDevices? devices = null;
        WasapiMonitoring.Endpoint? input = null, output = null;
        WasapiInterop.ICapture? capture = null;
        WasapiInterop.IRender? render = null;
        nint mmcss = 0;
        bool com = false;

        try
        {
            Check(CoInitializeEx(0, 0));
            com = true;
            if (stop.WaitOne(0)) throw new OperationCanceledException();

            devices = (WasapiInterop.IDevices)new WasapiInterop.Enumerator();
            output = new(devices, outputId, mode, lowLatencyPeriod: captureEnabled);
            Guid iid = RenderId;
            Check(output.Client.GetService(ref iid, out object service));
            render = (WasapiInterop.IRender)service;

            MonitoringBuffer? buffer = null;
            int target = 0;
            bool exclusive = mode == MonitoringMode.Exclusive;

            if (captureEnabled && !string.IsNullOrWhiteSpace(inputId))
            {
                input = new(devices, inputId, mode);
                iid = CaptureId;
                Check(input.Client.GetService(ref iid, out service));
                capture = (WasapiInterop.ICapture)service;

                int renderInputFrames = checked((int)Math.Ceiling(output.Period * (double)input.Rate / output.Rate));
                target = Math.Max(2, exclusive ? (int)input.Period + renderInputFrames : Math.Max((int)input.Period, renderInputFrames));
                int maximumQueued = exclusive ? target + Math.Max((int)input.Period, renderInputFrames) + input.Rate / 500 : 0;
                buffer = new MonitoringBuffer(input.Rate, output.Rate, target, immediate: true, maximumQueuedFrames: maximumQueued);
            }

            WaitHandle[] events = captureEnabled && input is not null
                ? [stop, input.Event, output.Event]
                : [stop, output.Event];

            bool outputStarted = false;
            if (stop.WaitOne(0)) throw new OperationCanceledException();
            mmcss = AvSetMmThreadCharacteristics("Pro Audio", out _);
            if (mmcss != 0) AvSetMmThreadPriority(mmcss, 2); // AVRT_PRIORITY_CRITICAL

            if (input is not null) Check(input.Client.Start());
            if (!captureEnabled)
            {
                // Prime initial render buffer with silence before starting event-driven Exclusive/Shared render.
                uint primeFrames = exclusive
                    ? output.Capacity
                    : (uint)Math.Min((ulong)output.Period * 2UL, output.Capacity);
                if (primeFrames > 0)
                {
                    Check(render.GetBuffer(primeFrames, out _));
                    Check(render.ReleaseBuffer(primeFrames, 2)); // AUDCLNT_BUFFERFLAGS_SILENT
                }
                Check(output.Client.Start());
                outputStarted = true;
                started.TrySetResult(new(output.Rate, output.Rate, 0, output.Period, output.Raw, exclusive));
            }

            var smoother = new MonitoringSignalSmoother(output.Rate);
            var howling = new HowlingProtector(output.Rate);
            var reverb = new VocalReverb(output.Rate);

            int scratchCapFrames = Math.Max((int)output.Capacity, 4096);
            float[] singingScratch = new float[scratchCapFrames * 2];
            float[] previewScratch = new float[scratchCapFrames * 2];

            bool outputGap = false;
            int signal;
            while ((signal = WaitHandle.WaitAny(events, 2000)) != 0)
            {
                if (stop.WaitOne(0)) break;
                if (signal == WaitHandle.WaitTimeout)
                {
                    if (!captureEnabled && Volatile.Read(ref singingDeck) is null && Volatile.Read(ref previewDeck) is null)
                        continue;
                    throw new TimeoutException("音频设备没有响应。");
                }

                if (captureEnabled && input is not null && capture is not null && buffer is not null)
                {
                    Check(capture.GetNextPacketSize(out uint packet));
                    int packets = 0;
                    float packetPeak = 0f;
                    bool readAny = false;
                    while (packet > 0 && packets++ < 64)
                    {
                        Check(capture.GetBuffer(out nint data, out uint frames, out uint flags, out _, out _));
                        try
                        {
                            readAny = true;
                            if ((flags & 1) != 0)
                            {
                                if (outputStarted) CaptureDiscontinuities++;
                                buffer.DiscardQueued();
                                smoother.Discontinuity();
                            }
                            for (int f = 0; f < frames; f++)
                            {
                                float sample = (flags & 2) != 0 ? 0 : input.Read(data, f);
                                buffer.Push(sample);
                                float abs = MathF.Abs(sample);
                                if (abs > packetPeak) packetPeak = abs;
                            }
                        }
                        finally { Check(capture.ReleaseBuffer(frames)); }
                        Check(capture.GetNextPacketSize(out packet));
                        if (stop.WaitOne(0)) break;
                    }
                    if (readAny) WasapiMonitoring.UpdatePeak(ref inputPeak, packetPeak);

                    if (exclusive && outputStarted && signal != 2) continue;
                }

                bool hasActiveDeck = Volatile.Read(ref singingDeck) is not null || Volatile.Read(ref previewDeck) is not null;
                uint padding = 0;
                if (!exclusive) Check(output.Client.GetCurrentPadding(out padding));

                long droppedBefore = buffer?.DroppedSamples ?? 0;

                if (captureEnabled && buffer is not null && !hasActiveDeck)
                {
                    // Pure monitoring mode keeps exact single-period latency pacing.
                    if (!exclusive && (buffer.Count == 0 || padding >= Math.Min(output.Period, output.Capacity)))
                    {
                        if (padding == 0 && outputStarted)
                        {
                            if (!outputGap && signal == 2) OutputShortages++;
                            outputGap = true;
                        }
                        continue;
                    }
                    if (exclusive && !outputStarted && buffer.Count < target) continue;
                    buffer.BeginRender();
                    if (exclusive && !outputStarted && buffer.AvailableOutputFrames < output.Capacity) continue;
                }
                else if (captureEnabled && buffer is not null)
                {
                    if (exclusive && !outputStarted && buffer.Count < target) continue;
                    buffer.BeginRender();
                }

                if (buffer is not null && ((outputGap && buffer.AvailableOutputFrames > 0) || buffer.DroppedSamples != droppedBefore))
                {
                    smoother.Discontinuity();
                    outputGap = false;
                }

                uint available;
                if (exclusive)
                {
                    available = output.Capacity;
                }
                else if (captureEnabled && buffer is not null && !hasActiveDeck)
                {
                    available = MonitoringRenderQueue.FramesToWrite(output.Capacity, padding, output.Period, buffer.AvailableOutputFrames);
                }
                else if (!captureEnabled)
                {
                    // Pure playback (no mic monitoring): keep the shared ~40 ms endpoint buffer topped up
                    // so scheduling jitter never starves output playback.
                    if (padding >= output.Capacity) continue;
                    available = output.Capacity - padding;
                }
                else
                {
                    uint maxQueued = AudioPlaybackPolicies.ComputeSharedCaptureMaxQueuedFrames(output.Period, output.Capacity, hasActiveDeck);
                    if (padding >= maxQueued) continue;
                    available = Math.Min(maxQueued - padding, output.Capacity - padding);
                }

                if (available == 0) continue;
                if ((int)available > scratchCapFrames)
                {
                    // Grow only if a device period unexpectedly exceeds initial capacity.
                    scratchCapFrames = (int)available;
                    singingScratch = new float[scratchCapFrames * 2];
                    previewScratch = new float[scratchCapFrames * 2];
                }

                Check(render.GetBuffer(available, out nint destination));
                Volatile.Write(ref inRenderCallback, 1);
                try
                {
                    DecodedAudioDeck? sDeck = Volatile.Read(ref singingDeck);
                    DecodedAudioDeck? pDeck = Volatile.Read(ref previewDeck);
                    float sGain = Volatile.Read(ref bgmGain);
                    float pGain = Volatile.Read(ref previewMutedBySinging) != 0 ? 0f : Volatile.Read(ref previewGain);

                    Span<float> sSpan = singingScratch.AsSpan(0, (int)available * 2);
                    Span<float> pSpan = previewScratch.AsSpan(0, (int)available * 2);
                    if (sDeck is not null) sDeck.ReadMixedFrames(sSpan, sGain); else sSpan.Clear();
                    if (pDeck is not null) pDeck.ReadMixedFrames(pSpan, pGain); else pSpan.Clear();

                    float level = Volatile.Read(ref vocalGain);
                    bool howlingOn = captureEnabled && Volatile.Read(ref howlingProtectionEnabled) != 0;
                    bool allowHowlingDetect = howlingOn && level > 1e-5f;
                    reverb.SetParameters((VocalReverbPreset)Volatile.Read(ref reverbPreset), Volatile.Read(ref reverbIntensity));
                    IDryAudioTap? tap = Volatile.Read(ref dryAudioTap);
                    int sourceFrames = buffer?.AvailableOutputFrames ?? 0;
                    bool shortage = false;
                    long sampleIdx = masterSampleIndex;

                    for (int f = 0; f < available; f++)
                    {
                        float micL = 0f, micR = 0f;
                        if (captureEnabled && buffer is not null)
                        {
                            bool missing = f >= sourceFrames;
                            shortage |= missing;
                            if (missing && !outputGap) { smoother.Discontinuity(); outputGap = true; }
                            float raw = missing ? 0f : buffer.Read();
                            tap?.WriteDrySample(raw, sampleIdx);
                            float guarded = howling.Process(raw, howlingOn, allowHowlingDetect && !missing);
                            float dry = smoother.Process(guarded, level);
                            reverb.ProcessStereo(dry, out micL, out micR);
                        }

                        float outL = sSpan[f * 2] + pSpan[f * 2] + micL;
                        float outR = sSpan[f * 2 + 1] + pSpan[f * 2 + 1] + micR;
                        MasterSoftLimiter.ProcessStereo(ref outL, ref outR);
                        output.WriteStereo(destination, f, outL, outR);
                        sampleIdx++;
                    }
                    Volatile.Write(ref masterSampleIndex, sampleIdx);

                    Volatile.Write(ref howlingSuppressing, (howlingOn && level > 1e-5f && howling.IsSuppressing) ? 1 : 0);
                    if (captureEnabled && !hasActiveDeck && shortage) OutputShortages++;
                }
                finally
                {
                    Volatile.Write(ref inRenderCallback, 0);
                    Check(render.ReleaseBuffer(available, 0));
                }

                if (!outputStarted)
                {
                    Check(output.Client.Start());
                    outputStarted = true;
                    started.TrySetResult(new(
                        input?.Rate ?? output.Rate,
                        output.Rate,
                        input?.Period ?? 0,
                        output.Period,
                        output.Raw,
                        exclusive));
                }

                if (buffer is not null)
                {
                    Underruns = buffer.Underruns;
                    DroppedSamples = buffer.DroppedSamples;
                }
            }

            if (outputStarted && Volatile.Read(ref disposed) != 0)
            {
                input?.Client.Stop();
                smoother.Discontinuity();
                reverb.SetParameters(VocalReverbPreset.Off, 0);
                int tails = Math.Clamp((int)Math.Ceiling(output.Rate * .012 / Math.Max(1, output.Period)), 1, 4);
                int totalFadeFrames = Math.Max(1, tails * (int)output.Period);
                int tailWaitMs = Math.Max(60, (int)Math.Ceiling(output.Period * 1000d / Math.Max(1, output.Rate)) * 2 + 20);
                int fadedFrames = 0;
                for (int block = 0; block < tails && output.Event.WaitOne(tailWaitMs); block++)
                {
                    uint queued = 0;
                    if (!exclusive) Check(output.Client.GetCurrentPadding(out queued));
                    uint frames = exclusive ? output.Capacity
                        : Math.Min(output.Period, output.Capacity - Math.Min(queued, output.Capacity));
                    if (frames == 0) continue;
                    Check(render.GetBuffer(frames, out nint tail));
                    try
                    {
                        for (int f = 0; f < frames; f++)
                        {
                            float fade = Math.Clamp(1f - (float)fadedFrames++ / totalFadeFrames, 0f, 1f);
                            reverb.ProcessStereo(smoother.Process(0, 0), out float left, out float right);
                            output.WriteStereo(tail, f, left * fade, right * fade);
                        }
                    }
                    finally { Check(render.ReleaseBuffer(frames, 0)); }
                }
                output.Event.WaitOne(tailWaitMs);
            }
        }
        catch (Exception error)
        {
            if (!started.TrySetException(error) && Volatile.Read(ref disposed) == 0)
            {
                try { failed(error); } catch { /* Do not terminate the worker thread. */ }
            }
        }
        finally
        {
            try
            {
                input?.Client.Stop();
                output?.Client.Stop();
                Release(capture);
                Release(render);
                input?.Dispose();
                output?.Dispose();
                Release(devices);
            }
            finally
            {
                Volatile.Write(ref inputPeak, 0f);
                Volatile.Write(ref howlingSuppressing, 0);
                if (mmcss != 0) AvRevertMmThreadCharacteristics(mmcss);
                if (com) CoUninitialize();
                started.TrySetCanceled();
                lock (stop) { finished.TrySetResult(); stop.Dispose(); }
            }
        }
    }
}
