using System.Runtime.InteropServices;
using Vesper.Core;
using static Vesper.App.WasapiInterop;

namespace Vesper.App;

internal enum MonitoringMode { LowLatency, Exclusive }
internal sealed record MonitoringDevice(string Id, string Name) { public override string ToString() => Name; }
internal sealed record MonitoringInfo(int InputRate, int OutputRate, uint InputPeriod, uint OutputPeriod, bool Raw, bool Exclusive = false)
{
    public override string ToString()
    {
        if (InputPeriod == 0)
        {
            return $"音频输出中 · 输出周期 {OutputPeriod * 1000d / Math.Max(1, OutputRate):F1} ms"
                + (Exclusive ? " · 独占混音中" : Raw ? " · 低延迟" : "");
        }
        return $"返听中 · 输入周期 {InputPeriod * 1000d / Math.Max(1, InputRate):F1} ms / 输出周期 {OutputPeriod * 1000d / Math.Max(1, OutputRate):F1} ms（非总延迟）"
            + (Exclusive ? " · 独占混音中" : Raw ? " · 即到即送，输出最多排队一个周期" : "");
    }
}

// COM clients, events, buffers and MMCSS are owned by one dedicated MTA thread.
// No allocations, locks, file IO, decoding or UI calls on the steady-state path.
internal sealed class WasapiMonitoring : IDisposable
{
    private readonly ManualResetEvent stop = new(false);
    private readonly TaskCompletionSource<MonitoringInfo> started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string inputId, outputId;
    private readonly MonitoringMode mode;
    private readonly Action<Exception> failed;
    private int disposed, launched;
    private float gain = .2f;
    private int reverbPreset;
    private float reverbIntensity;
    private int howlingProtectionEnabled;
    private int howlingSuppressing;
    private float inputPeak;
    public Task<MonitoringInfo> Started => started.Task;
    public Task Finished => finished.Task;
    public long Underruns { get; private set; }
    public long DroppedSamples { get; private set; }
    public long CaptureDiscontinuities { get; private set; }
    public long OutputShortages { get; private set; }
    public float InputLevel => Volatile.Read(ref inputPeak);
    public float Gain { set => Volatile.Write(ref gain, float.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0); }
    public bool HowlingProtectionEnabled { set => Volatile.Write(ref howlingProtectionEnabled, value ? 1 : 0); }
    public bool IsHowlingSuppressing => Volatile.Read(ref howlingSuppressing) != 0;

    public void SetReverb(VocalReverbPreset preset, double intensity)
    {
        Volatile.Write(ref reverbPreset, (int)preset);
        float value = float.IsFinite((float)intensity) ? Math.Clamp((float)intensity, 0f, 100f) : 0f;
        Volatile.Write(ref reverbIntensity, value);
    }

    internal static void UpdatePeak(ref float peak, float packetPeak)
    {
        float previous = Volatile.Read(ref peak);
        float next = packetPeak >= previous ? packetPeak : MathF.Max(packetPeak, previous * 0.86f);
        Volatile.Write(ref peak, next < 1e-5f ? 0f : next);
    }

    internal static double NormalizeMeterLevel(float rawPeak)
    {
        if (!float.IsFinite(rawPeak) || rawPeak <= 1e-6f) return 0;
        double db = 20.0 * Math.Log10(Math.Clamp(rawPeak, 1e-6f, 1.0f));
        return Math.Clamp((db + 52.0) / 52.0, 0.0, 1.0);
    }

    internal WasapiMonitoring(string inputId, string outputId, MonitoringMode mode, Action<Exception> failed)
    { this.inputId = inputId; this.outputId = outputId; this.mode = mode; this.failed = failed; }
    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (Interlocked.Exchange(ref launched, 1) != 0) throw new InvalidOperationException("返听线程已经启动。");
        var thread = new Thread(Run) { IsBackground = true, Name = "Vesper WASAPI monitoring" };
        thread.SetApartmentState(ApartmentState.MTA); thread.Start();
    }
    public void Dispose()
    {
        // The worker disposes its own stop handle after it no longer waits on it.
        if (Interlocked.Exchange(ref disposed, 1) == 0) { lock (stop) { if (!finished.Task.IsCompleted) stop.Set(); } }
    }
    internal static IReadOnlyList<MonitoringDevice> Devices(bool capture)
    {
        Check(CoInitializeEx(0, 0));
        IDevices? devices = null; ICollection? collection = null;
        try
        {
            devices = (IDevices)new Enumerator();
            Check(devices.EnumAudioEndpoints(capture ? 1 : 0, 1, out nint pointer));
            try { collection = (ICollection)Marshal.GetObjectForIUnknown(pointer); }
            finally { Marshal.Release(pointer); }
            Check(collection.GetCount(out uint count));
            var result = new List<MonitoringDevice>();
            for (uint i = 0; i < count; i++)
            {
                Check(collection.Item(i, out var device));
                IPropertyStore? properties = null;
                try
                {
                    Check(device.GetId(out string id)); Check(device.OpenPropertyStore(0, out pointer));
                    try { properties = (IPropertyStore)Marshal.GetObjectForIUnknown(pointer); }
                    finally { Marshal.Release(pointer); }
                    var key = new PropertyKey { Id = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), Index = 14 };
                    Check(properties.GetValue(ref key, out var value));
                    try { result.Add(new(id, value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) ?? "音频设备" : "音频设备")); }
                    finally { PropVariantClear(ref value); }
                }
                finally { Release(properties); Release(device); }
            }
            return result;
        }
        finally { Release(collection); Release(devices); CoUninitialize(); }
    }

    internal static string? DefaultDeviceId(bool capture)
    {
        IDevices? devices = null; IDevice? device = null; bool com = false;
        try
        {
            Check(CoInitializeEx(0, 0)); com = true;
            devices = (IDevices)new Enumerator();
            if (devices.GetDefaultAudioEndpoint(capture ? 1 : 0, 0, out device) != 0 || device is null) return null;
            return device.GetId(out string id) == 0 ? id : null;
        }
        catch { return null; }
        finally { Release(device); Release(devices); if (com) CoUninitialize(); }
    }

    // Metadata only: does not initialize/start a capture stream or read samples.
    internal static object Probe(MonitoringDevice selected)
    {
        Check(CoInitializeEx(0, 0)); IDevices? devices = null; IDevice? device = null; IClient? client = null; nint format = 0;
        try
        {
            devices = (IDevices)new Enumerator(); Check(devices.GetDevice(selected.Id, out device));
            Guid iid = ClientId; Check(device.Activate(ref iid, 23, 0, out object instance)); client = (IClient)instance;
            var properties = new ClientProperties { Size = (uint)Marshal.SizeOf<ClientProperties>(), Category = 11, Options = 1 };
            int rawStatus = client.SetClientProperties(ref properties);
            if (rawStatus < 0) { properties.Options = 0; Check(client.SetClientProperties(ref properties)); }
            Check(client.GetMixFormat(out format));
            int rate = Marshal.ReadInt32(format, 4);
            int periodStatus = client.GetSharedModeEnginePeriod(format, out uint standard, out uint fundamental, out uint min, out uint max);
            Check(client.GetDevicePeriod(out long deviceDefault, out long deviceMinimum));
            return new { selected.Name, SampleRate = rate, RawSupported = rawStatus >= 0, RawStatus = rawStatus.ToString("X8"),
                PeriodSupported = periodStatus >= 0, PeriodStatus = periodStatus.ToString("X8"), DefaultFrames = standard,
                FundamentalFrames = fundamental, MinimumFrames = min, MaximumFrames = max,
                DeviceDefaultMilliseconds = deviceDefault / 10000d, DeviceMinimumMilliseconds = deviceMinimum / 10000d };
        }
        finally { if (format != 0) Marshal.FreeCoTaskMem(format); Release(client); Release(device); Release(devices); CoUninitialize(); }
    }

    internal sealed class Endpoint : IDisposable
    {
        internal readonly IClient Client;
        internal readonly AutoResetEvent Event = new(false);
        internal readonly int Rate, Channels, Bits, ValidBits, Bytes;
        internal readonly bool Float, Raw;
        internal readonly uint Period, Capacity;
        internal Endpoint(IDevices devices, string id, MonitoringMode mode, bool lowLatencyPeriod = true)
        {
            Check(devices.GetDevice(id, out var device));
            IClient? activated = null; nint format = 0;
            try
            {
                Guid iid = ClientId; Check(device.Activate(ref iid, 23, 0, out object value));
                activated = (IClient)value; Client = activated;
                var properties = new ClientProperties { Size = (uint)Marshal.SizeOf<ClientProperties>(), Category = 11,
                    Options = mode == MonitoringMode.LowLatency ? 1u : 0u }; // Media, RAW via IAudioClient2.
                int propHr = Client.SetClientProperties(ref properties);
                if (propHr < 0 && properties.Options != 0)
                {
                    properties.Options = 0u;
                    Check(Client.SetClientProperties(ref properties));
                    Raw = false;
                }
                else
                {
                    Check(propHr);
                    Raw = properties.Options != 0;
                }
                Check(Client.GetMixFormat(out format));
                if (mode == MonitoringMode.Exclusive)
                {
                    nint selected = SelectExclusiveFormat(Client, format);
                    Marshal.FreeCoTaskMem(format); format = selected;
                }
                int tag = (ushort)Marshal.ReadInt16(format); Channels = (ushort)Marshal.ReadInt16(format, 2);
                Rate = Marshal.ReadInt32(format, 4); Bytes = (ushort)Marshal.ReadInt16(format, 12);
                Bits = (ushort)Marshal.ReadInt16(format, 14);
                int validBits = Bits;
                if (tag == 0xfffe)
                {
                    validBits = (ushort)Marshal.ReadInt16(format, 18);
                    if (validBits == 0) validBits = Bits;
                    Guid sub = Marshal.PtrToStructure<Guid>(format + 24);
                    tag = sub == SubtypeFloat ? 3
                        : sub == SubtypePcm ? 1 : 0;
                }
                ValidBits = validBits;
                Float = tag == 3;
                if (Rate <= 0 || Channels is < 1 or > 32 || Bytes != Channels * Bits / 8
                    || ValidBits <= 0 || ValidBits > Bits
                    || !(Float && Bits == 32 || tag == 1 && Bits is 16 or 24 or 32))
                    throw new NotSupportedException("设备音频格式暂不支持，请更换设备或系统默认格式。");
                if (mode == MonitoringMode.LowLatency && lowLatencyPeriod)
                {
                    Check(Client.GetSharedModeEnginePeriod(format, out _, out uint fundamental, out uint min, out uint max));
                    if (fundamental == 0) throw new NotSupportedException("设备没有提供合法的低延迟周期。");
                    Period = checked((min + fundamental - 1) / fundamental * fundamental);
                    if (Period > max) throw new NotSupportedException("设备没有提供合法的低延迟周期。");
                    Check(Client.InitializeSharedAudioStream(EventCallback, Period, format, 0));
                }
                else if (mode == MonitoringMode.LowLatency)
                {
                    // Pure playback (ear monitoring off): align shared event-driven buffer to an integer
                    // multiple of defaultPeriod (~40 ms) so scheduling bursts never starve output playback.
                    Check(Client.GetDevicePeriod(out long defaultPeriod, out _));
                    long safePeriod = Math.Max(1L, defaultPeriod);
                    Period = (uint)Math.Max(1, Math.Round(safePeriod * Rate / 10_000_000d));
                    long bufferDuration = AudioPlaybackPolicies.ComputeAlignedSharedBufferHns(safePeriod);
                    Check(Client.Initialize(0, EventCallback, bufferDuration, 0, format, 0));
                }
                else
                {
                    Check(Client.GetDevicePeriod(out long defaultPeriod, out long minimum));
                    long minLimit = 0, maxLimit = 0;
                    if (Client.GetBufferSizeLimits(format, true, out long limMin, out long limMax) == 0 && limMax > 0)
                    {
                        minLimit = limMin;
                        maxLimit = limMax;
                    }
                    IReadOnlyList<long> candidates = AudioPlaybackPolicies.BuildExclusiveBufferCandidatesHns(
                        defaultPeriod, minimum, lowLatencyPeriod, minLimit, maxLimit);
                    int result = unchecked((int)0x80004005);
                    for (int i = 0; i < candidates.Count; i++)
                    {
                        long duration = candidates[i];
                        result = Client.Initialize(1, EventCallback, duration, duration, format, 0);
                        if (result == unchecked((int)0x88890019)) // AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED
                        {
                            Check(Client.GetBufferSize(out uint alignedFrames));
                            duration = (long)Math.Round(10000000d * alignedFrames / Rate, MidpointRounding.AwayFromZero);
                            Release(activated); activated = null;
                            Check(device.Activate(ref iid, 23, 0, out value)); Client = activated = (IClient)value;
                            Check(Client.SetClientProperties(ref properties));
                            result = Client.Initialize(1, EventCallback, duration, duration, format, 0);
                        }
                        if (result == 0) break;
                        // Do not retry non-period fatal errors (device busy, access denied, invalidated).
                        if (result == unchecked((int)0x8889000A)
                            || result == unchecked((int)0x88890004)
                            || result == unchecked((int)0x80070005))
                            break;
                        if (i + 1 < candidates.Count)
                        {
                            Release(activated); activated = null;
                            Check(device.Activate(ref iid, 23, 0, out value)); Client = activated = (IClient)value;
                            Check(Client.SetClientProperties(ref properties));
                        }
                    }
                    Check(result);
                }
                Check(Client.GetBufferSize(out Capacity));
                if (mode == MonitoringMode.Exclusive) Period = Capacity;
                Check(Client.SetEventHandle(Event.SafeWaitHandle.DangerousGetHandle()));
            }
            catch { Release(activated); Event.Dispose(); throw; }
            finally { if (format != 0) Marshal.FreeCoTaskMem(format); Release(device); }
        }
        internal float Read(nint data, int frame)
        {
            double sample = 0;
            for (int c = 0; c < Channels; c++)
            {
                nint p = data + frame * Bytes + c * Bits / 8;
                sample += Float ? BitConverter.Int32BitsToSingle(Marshal.ReadInt32(p))
                    : Bits == 16 ? Marshal.ReadInt16(p) / 32768d
                    : Bits == 32 ? Marshal.ReadInt32(p) / 2147483648d
                    : ((Marshal.ReadByte(p) | Marshal.ReadByte(p, 1) << 8 | Marshal.ReadByte(p, 2) << 16) << 8) / 2147483648d;
            }
            return (float)(sample / Channels);
        }
        internal void Write(nint data, int frame, float sample) => WriteStereo(data, frame, sample, sample);

        internal void WriteStereo(nint data, int frame, float left, float right)
        {
            for (int c = 0; c < Channels; c++)
            {
                float value = Channels == 1
                    ? Math.Clamp((left + right) * 0.5f, -1f, 1f)
                    : c == 0 ? Math.Clamp(left, -1f, 1f)
                    : c == 1 ? Math.Clamp(right, -1f, 1f)
                    : 0f;
                nint p = data + frame * Bytes + c * Bits / 8;
                if (Float) Marshal.WriteInt32(p, BitConverter.SingleToInt32Bits(value));
                else if (Bits == 16) Marshal.WriteInt16(p, AudioPlaybackPolicies.QuantizePcm16(value));
                else if (Bits == 32)
                {
                    Marshal.WriteInt32(p, AudioPlaybackPolicies.QuantizePcmIn32(value, ValidBits));
                }
                else
                {
                    int pcm = AudioPlaybackPolicies.QuantizePcm24(value);
                    Marshal.WriteByte(p, (byte)pcm);
                    Marshal.WriteByte(p, 1, (byte)(pcm >> 8));
                    Marshal.WriteByte(p, 2, (byte)(pcm >> 16));
                }
            }
        }
        public void Dispose() { Client.Stop(); Release(Client); Event.Dispose(); }
    }

    internal static object ProbeInitialization(MonitoringDevice? source, MonitoringDevice destination, MonitoringMode selectedMode)
    {
        Check(CoInitializeEx(0, 0)); IDevices? devices = null;
        try
        {
            devices = (IDevices)new Enumerator();
            using var input = source is null ? null : new Endpoint(devices, source.Id, selectedMode);
            using var output = new Endpoint(devices, destination.Id, selectedMode);
            return new { Mode = selectedMode.ToString(), Available = input is not null, InputInitialized = input is not null, OutputInitialized = true,
                InputDevice = source?.Name, OutputDevice = destination.Name,
                InputRate = input?.Rate, OutputRate = output.Rate, InputFrames = input?.Period, OutputFrames = output.Period,
                InputMilliseconds = input is null ? (double?)null : input.Period * 1000d / input.Rate, OutputMilliseconds = output.Period * 1000d / output.Rate,
                OutputBufferCapacity = output.Capacity };
        }
        catch (Exception error) { return new { Mode = selectedMode.ToString(), Available = false, Error = error.Message, HResult = error.HResult.ToString("X8") }; }
        finally { Release(devices); CoUninitialize(); }
    }

    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly Guid SubtypeFloat = new("00000003-0000-0010-8000-00AA00389B71");

    private static nint SelectExclusiveFormat(IClient client, nint mixFormat)
    {
        // Prefer highest fidelity supported by the endpoint: direct mix format (if supported),
        // then 32-bit PCM, 24-in-32 PCM (WAVEFORMATEXTENSIBLE), 24-bit packed PCM, and finally 16-bit PCM.
        if (IsSupportedEndpointFormat(mixFormat) && IsExclusiveFormatAccepted(client, mixFormat))
        {
            int cbSize = (ushort)Marshal.ReadInt16(mixFormat, 16);
            int totalBytes = 18 + cbSize;
            nint copy = Marshal.AllocCoTaskMem(totalBytes);
            for (int b = 0; b < totalBytes; b++) Marshal.WriteByte(copy, b, Marshal.ReadByte(mixFormat, b));
            return copy;
        }

        int originalRate = Marshal.ReadInt32(mixFormat, 4);
        int channels = (ushort)Marshal.ReadInt16(mixFormat, 2);
        var bitPreferences = new (int ContainerBits, int ValidBits, bool Extensible)[]
        {
            (32, 32, true),
            (32, 32, false),
            (32, 24, true),
            (24, 24, true),
            (24, 24, false),
            (16, 16, false),
            (16, 16, true)
        };

        foreach (int rate in new[] { originalRate, 48000, 44100 }.Distinct())
        foreach (int channelCount in new[] { channels, Math.Min(2, channels) }.Distinct())
        foreach (var (containerBits, validBits, extensible) in bitPreferences)
        {
            nint candidate = extensible
                ? AllocateWaveFormatExtensiblePcm(rate, channelCount, containerBits, validBits)
                : AllocateWaveFormatExPcm(rate, channelCount, containerBits);
            if (IsExclusiveFormatAccepted(client, candidate))
                return candidate;
            Marshal.FreeCoTaskMem(candidate);
        }
        throw new NotSupportedException("设备未提供受支持的独占 PCM 格式，请改用共享低延迟。");
    }

    private static bool IsExclusiveFormatAccepted(IClient client, nint candidate)
    {
        int result = client.IsFormatSupported(1, candidate, out nint closest);
        if (closest != 0) Marshal.FreeCoTaskMem(closest);
        return result == 0;
    }

    private static bool IsSupportedEndpointFormat(nint format)
    {
        int tag = (ushort)Marshal.ReadInt16(format);
        int channels = (ushort)Marshal.ReadInt16(format, 2);
        int rate = Marshal.ReadInt32(format, 4);
        int bytes = (ushort)Marshal.ReadInt16(format, 12);
        int bits = (ushort)Marshal.ReadInt16(format, 14);
        int validBits = bits;
        if (tag == 0xfffe)
        {
            validBits = (ushort)Marshal.ReadInt16(format, 18);
            if (validBits == 0) validBits = bits;
            Guid sub = Marshal.PtrToStructure<Guid>(format + 24);
            tag = sub == SubtypeFloat ? 3 : sub == SubtypePcm ? 1 : 0;
        }
        return rate > 0
            && channels is >= 1 and <= 32
            && bytes == channels * bits / 8
            && validBits > 0 && validBits <= bits
            && (tag == 3 && bits == 32 || tag == 1 && bits is 16 or 24 or 32);
    }

    private static nint AllocateWaveFormatExPcm(int rate, int channelCount, int bits)
    {
        nint candidate = Marshal.AllocCoTaskMem(18);
        for (int b = 0; b < 18; b++) Marshal.WriteByte(candidate, b, 0);
        int bytes = channelCount * bits / 8;
        Marshal.WriteInt16(candidate, 0, 1);
        Marshal.WriteInt16(candidate, 2, (short)channelCount);
        Marshal.WriteInt32(candidate, 4, rate);
        Marshal.WriteInt32(candidate, 8, rate * bytes);
        Marshal.WriteInt16(candidate, 12, (short)bytes);
        Marshal.WriteInt16(candidate, 14, (short)bits);
        return candidate;
    }

    private static nint AllocateWaveFormatExtensiblePcm(int rate, int channelCount, int containerBits, int validBits)
    {
        nint candidate = Marshal.AllocCoTaskMem(40);
        for (int b = 0; b < 40; b++) Marshal.WriteByte(candidate, b, 0);
        int bytes = channelCount * containerBits / 8;
        int channelMask = channelCount == 1 ? 0x4 : channelCount == 2 ? 0x3 : 0;
        Marshal.WriteInt16(candidate, 0, unchecked((short)0xFFFE));
        Marshal.WriteInt16(candidate, 2, (short)channelCount);
        Marshal.WriteInt32(candidate, 4, rate);
        Marshal.WriteInt32(candidate, 8, rate * bytes);
        Marshal.WriteInt16(candidate, 12, (short)bytes);
        Marshal.WriteInt16(candidate, 14, (short)containerBits);
        Marshal.WriteInt16(candidate, 16, 22);
        Marshal.WriteInt16(candidate, 18, (short)validBits);
        Marshal.WriteInt32(candidate, 20, channelMask);
        Marshal.StructureToPtr(SubtypePcm, candidate + 24, false);
        return candidate;
    }

    private void Run()
    {
        IDevices? devices = null; Endpoint? input = null, output = null;
        ICapture? capture = null; IRender? render = null; nint mmcss = 0; bool com = false;
        try
        {
            Check(CoInitializeEx(0, 0)); com = true;
            if (stop.WaitOne(0)) throw new OperationCanceledException();
            devices = (IDevices)new Enumerator();
            input = new(devices, inputId, mode); output = new(devices, outputId, mode);
            Guid iid = CaptureId; Check(input.Client.GetService(ref iid, out object service)); capture = (ICapture)service;
            iid = RenderId; Check(output.Client.GetService(ref iid, out service)); render = (IRender)service;
            bool exclusive = mode == MonitoringMode.Exclusive;
            int renderInputFrames = checked((int)Math.Ceiling(output.Period * (double)input.Rate / output.Rate));
            int target = Math.Max(2, exclusive ? (int)input.Period + renderInputFrames : Math.Max((int)input.Period, renderInputFrames));
            int maximumQueued = exclusive ? target + Math.Max((int)input.Period, renderInputFrames) + input.Rate / 500 : 0;
            var buffer = new MonitoringBuffer(input.Rate, output.Rate, target, immediate: true, maximumQueuedFrames: maximumQueued);
            WaitHandle[] events = [stop, input.Event, output.Event];
            bool outputStarted = false;
            if (stop.WaitOne(0)) throw new OperationCanceledException();
            mmcss = AvSetMmThreadCharacteristics("Pro Audio", out _);
            Check(input.Client.Start());
            var smoother = new MonitoringSignalSmoother(output.Rate);
            var howling = new HowlingProtector(output.Rate);
            var reverb = new VocalReverb(output.Rate);
            bool outputGap = false;
            int signal;
            while ((signal = WaitHandle.WaitAny(events, 2000)) != 0)
            {
                if (stop.WaitOne(0)) break;
                if (signal == WaitHandle.WaitTimeout) throw new TimeoutException("音频设备没有响应。");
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
                        { if (outputStarted) CaptureDiscontinuities++; buffer.DiscardQueued(); smoother.Discontinuity(); }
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
                if (readAny) UpdatePeak(ref inputPeak, packetPeak);
                // Exclusive event-driven streams must acquire a complete hardware
                // buffer only on the render event, not on capture wakeups.
                if (exclusive && outputStarted && signal != 2) continue;
                uint padding = 0;
                if (!exclusive) Check(output.Client.GetCurrentPadding(out padding));
                if (!exclusive && (buffer.Count == 0 || padding >= Math.Min(output.Period, output.Capacity)))
                {
                    if (padding == 0 && outputStarted)
                    { if (!outputGap && signal == 2) OutputShortages++; outputGap = true; }
                    continue;
                }
                long droppedBefore = buffer.DroppedSamples;
                // Exclusive hardware cannot accept a partial output packet. Keep
                // one capture-packet reserve so unequal device periods don't cause
                // periodic gaps; these are the probed small hardware periods.
                if (exclusive && !outputStarted && buffer.Count < target) continue;
                buffer.BeginRender();
                if (outputGap || buffer.DroppedSamples != droppedBefore) { smoother.Discontinuity(); outputGap = false; }
                if (exclusive && !outputStarted && buffer.AvailableOutputFrames < output.Capacity) continue;
                uint available = exclusive ? output.Capacity
                    : MonitoringRenderQueue.FramesToWrite(output.Capacity, padding, output.Period, buffer.AvailableOutputFrames);
                if (available == 0) continue;
                Check(render.GetBuffer(available, out nint destination));
                try
                {
                    float level = Volatile.Read(ref gain);
                    bool howlingOn = Volatile.Read(ref howlingProtectionEnabled) != 0;
                    bool allowHowlingDetect = howlingOn && level > 1e-5f;
                    reverb.SetParameters((VocalReverbPreset)Volatile.Read(ref reverbPreset), Volatile.Read(ref reverbIntensity));
                    int sourceFrames = buffer.AvailableOutputFrames;
                    bool shortage = false;
                    for (int f = 0; f < available; f++)
                    {
                        bool missing = f >= sourceFrames;
                        shortage |= missing;
                        if (missing && !outputGap) { smoother.Discontinuity(); outputGap = true; }
                        float raw = missing ? 0f : buffer.Read();
                        // Dry Audio Tap anchor (pre-fader, pre-howling, pre-reverb).
                        float guarded = howling.Process(raw, howlingOn, allowHowlingDetect && !missing);
                        float dry = smoother.Process(guarded, level);
                        reverb.ProcessStereo(dry, out float left, out float right);
                        output.WriteStereo(destination, f, left, right);
                    }
                    Volatile.Write(ref howlingSuppressing, (howlingOn && level > 1e-5f && howling.IsSuppressing) ? 1 : 0);
                    if (shortage) OutputShortages++;
                }
                finally { Check(render.ReleaseBuffer(available, 0)); }
                if (!outputStarted)
                {
                    // Start on actual microphone data rather than a full device
                    // buffer of silence that all later speech would sit behind.
                    Check(output.Client.Start()); outputStarted = true;
                    started.TrySetResult(new(input.Rate, output.Rate, input.Period, output.Period, !exclusive, exclusive));
                }
                Underruns = buffer.Underruns; DroppedSamples = buffer.DroppedSamples;
            }
            if (outputStarted && Volatile.Read(ref disposed) != 0)
            {
                // Bounded shutdown on the audio thread. Fade the last live sample
                // and any active reverb tail cleanly to zero before releasing the device.
                input.Client.Stop(); smoother.Discontinuity();
                reverb.SetParameters(VocalReverbPreset.Off, 0);
                int tails = Math.Clamp((int)Math.Ceiling(output.Rate * .002 / output.Period), 1, 4);
                int totalFadeFrames = Math.Max(1, tails * (int)output.Period);
                int fadedFrames = 0;
                for (int block = 0; block < tails && output.Event.WaitOne(50); block++)
                {
                    uint queued = 0; if (!exclusive) Check(output.Client.GetCurrentPadding(out queued));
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
                output.Event.WaitOne(50);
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
                input?.Client.Stop(); output?.Client.Stop();
                Release(capture); Release(render); input?.Dispose(); output?.Dispose(); Release(devices);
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

// Silent microphone meter probe used when staying on the Home console with monitoring off.
internal sealed class WasapiMicMeter : IDisposable
{
    private readonly ManualResetEvent stop = new(false);
    private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string inputId;
    private readonly Action<Exception>? failed;
    private int disposed, launched;
    private float inputPeak;

    public Task Finished => finished.Task;
    public float InputLevel => Volatile.Read(ref inputPeak);

    internal WasapiMicMeter(string inputId, Action<Exception>? failed = null)
    {
        this.inputId = inputId;
        this.failed = failed;
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (Interlocked.Exchange(ref launched, 1) != 0) throw new InvalidOperationException("试麦采集线程已经启动。");
        var thread = new Thread(Run) { IsBackground = true, Name = "Vesper WASAPI mic meter" };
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
        IDevices? devices = null;
        WasapiMonitoring.Endpoint? input = null;
        ICapture? capture = null;
        nint mmcss = 0;
        bool com = false;
        try
        {
            Check(CoInitializeEx(0, 0));
            com = true;
            if (stop.WaitOne(0)) return;
            devices = (IDevices)new Enumerator();
            input = new WasapiMonitoring.Endpoint(devices, inputId, MonitoringMode.LowLatency);
            Guid iid = CaptureId;
            Check(input.Client.GetService(ref iid, out object service));
            capture = (ICapture)service;
            WaitHandle[] events = [stop, input.Event];
            if (stop.WaitOne(0)) return;
            mmcss = AvSetMmThreadCharacteristics("Pro Audio", out _);
            Check(input.Client.Start());
            int signal;
            while ((signal = WaitHandle.WaitAny(events, 2000)) != 0)
            {
                if (stop.WaitOne(0)) break;
                if (signal == WaitHandle.WaitTimeout) throw new TimeoutException("麦克风没有响应。");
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
                        if ((flags & 2) == 0)
                        {
                            for (int f = 0; f < frames; f++)
                            {
                                float abs = MathF.Abs(input.Read(data, f));
                                if (abs > packetPeak) packetPeak = abs;
                            }
                        }
                    }
                    finally { Check(capture.ReleaseBuffer(frames)); }
                    Check(capture.GetNextPacketSize(out packet));
                    if (stop.WaitOne(0)) break;
                }
                if (readAny) WasapiMonitoring.UpdatePeak(ref inputPeak, packetPeak);
            }
        }
        catch (Exception error)
        {
            if (Volatile.Read(ref disposed) == 0)
            {
                try { failed?.Invoke(error); } catch { /* Do not terminate the worker thread. */ }
            }
        }
        finally
        {
            try
            {
                input?.Client.Stop();
                Release(capture);
                input?.Dispose();
                Release(devices);
            }
            finally
            {
                Volatile.Write(ref inputPeak, 0f);
                if (mmcss != 0) AvRevertMmThreadCharacteristics(mmcss);
                if (com) CoUninitialize();
                lock (stop) { finished.TrySetResult(); stop.Dispose(); }
            }
        }
    }
}
