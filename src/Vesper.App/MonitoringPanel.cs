using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Vesper.App.Audio;
using Vesper.Core;

namespace Vesper.App;

internal sealed class MonitoringPanel : UserControl, IDisposable
{
    private readonly Func<bool> mediaActive;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue? uiDispatcher;
    private readonly DispatcherTimer diagnostics = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private IReadOnlyList<MonitoringDevice> inputDevices = [];
    private IReadOnlyList<MonitoringDevice> outputDevices = [];
    private MonitoringDevice? selectedInput;
    private MonitoringDevice? selectedOutput;
    private MonitoringMode selectedMode;
    private string preferredInputId;
    private string preferredOutputId;
    private double vocalVolume;
    private double bgmVolume;
    private float singingPlaybackGain;
    private float previewPlaybackGain;
    private bool previewMutedBySinging;
    private VocalReverbPreset reverbPreset;
    private double reverbIntensity;
    private bool howlingProtectionEnabled;
    private string statusText = "返听已关闭";
    private string usageText = "";
    private MonitoringInfo? runningInfo;
    private WasapiAudioEngine? engine;
    private WasapiMicMeter? probe;
    private DecodedAudioDeck? singingDeck;
    private DecodedAudioDeck? previewDeck;
    private IDryAudioTap? dryAudioTap;
    private Task stopping = Task.CompletedTask;
    private Task probeStopping = Task.CompletedTask;
    private Task? deviceLoadTask;
    private Task<int>? engineStartTask;
    private long revision, probeRevision;
    private bool disposed, enumerating, loaded, starting, monitoringWanted, homePageActive, suppressNotifications;

    internal event Action? StateChanged;

    internal MonitoringPanel(ShellPreferences preferences, Func<bool> mediaActive)
    {
        this.mediaActive = mediaActive;
        uiDispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread() ?? DispatcherQueue;
        preferredInputId = preferences.SelectedInputDeviceId ?? "";
        preferredOutputId = preferences.SelectedOutputDeviceId ?? "";
        selectedMode = string.Equals(preferences.AudioMode, "Exclusive", StringComparison.OrdinalIgnoreCase)
            ? MonitoringMode.Exclusive
            : MonitoringMode.LowLatency;
        vocalVolume = Math.Clamp(double.IsFinite(preferences.VocalVolume) ? preferences.VocalVolume : 20, 0, 100);
        bgmVolume = Math.Clamp(double.IsFinite(preferences.BgmVolume) ? preferences.BgmVolume : 60, 0, 100);
        singingPlaybackGain = (float)(bgmVolume / 100.0);
        previewPlaybackGain = (float)(bgmVolume / 100.0);
        reverbPreset = VocalReverbPresets.Parse(preferences.ReverbPreset);
        reverbIntensity = reverbPreset == VocalReverbPreset.Off
            ? 0
            : Math.Clamp(double.IsFinite(preferences.ReverbIntensity)
                ? preferences.ReverbIntensity
                : VocalReverbPresets.GetRecommendedIntensity(reverbPreset), 0, 100);
        howlingProtectionEnabled = preferences.HowlingProtectionEnabled;
        UpdateUsage();
        diagnostics.Tick += (_, _) =>
        {
            if (engine is not { } current || runningInfo is null) return;
            statusText = current.CaptureEnabled
                ? runningInfo + $" · 采集中断 {current.CaptureDiscontinuities}／输出缺帧 {current.OutputShortages}"
                : runningInfo.ToString();
            NotifyStateChanged();
        };
    }

    internal IReadOnlyList<MonitoringDevice> InputDevices => inputDevices;
    internal IReadOnlyList<MonitoringDevice> OutputDevices => outputDevices;

    internal MonitoringDevice? SelectedInput
    {
        get => selectedInput;
        set
        {
            if (value is null || selectedInput?.Id == value.Id) return;
            var match = inputDevices.FirstOrDefault(d => d.Id == value.Id);
            if (match is null) return;
            selectedInput = match;
            preferredInputId = match.Id;
            if (!suppressNotifications) InputConfigurationChanged();
        }
    }

    internal MonitoringDevice? SelectedOutput
    {
        get => selectedOutput;
        set
        {
            if (value is null || selectedOutput?.Id == value.Id) return;
            var match = outputDevices.FirstOrDefault(d => d.Id == value.Id);
            if (match is null) return;
            selectedOutput = match;
            preferredOutputId = match.Id;
            if (!suppressNotifications) OutputConfigurationChanged();
        }
    }

    internal MonitoringMode SelectedMode
    {
        get => selectedMode;
        set
        {
            if (selectedMode == value) return;
            selectedMode = value;
            if (!suppressNotifications) OutputConfigurationChanged();
        }
    }

    internal string PreferredInputId => selectedInput?.Id ?? preferredInputId;
    internal string PreferredOutputId => selectedOutput?.Id ?? preferredOutputId;

    internal double VocalVolume
    {
        get => vocalVolume;
        set
        {
            double clamped = Math.Clamp(double.IsFinite(value) ? value : 20, 0, 100);
            if (Math.Abs(vocalVolume - clamped) <= 0.05) return;
            vocalVolume = clamped;
            if (engine is { } current) current.VocalGain = (float)(vocalVolume / 100);
            if (!suppressNotifications) NotifyStateChanged();
        }
    }

    internal double BgmVolume
    {
        get => bgmVolume;
        set
        {
            double clamped = Math.Clamp(double.IsFinite(value) ? value : 60, 0, 100);
            if (Math.Abs(bgmVolume - clamped) <= 0.05) return;
            bgmVolume = clamped;
            singingPlaybackGain = (float)(bgmVolume / 100);
            if (engine is { } current) current.BgmGain = singingPlaybackGain;
            if (!suppressNotifications) NotifyStateChanged();
        }
    }

    internal VocalReverbPreset ReverbPreset => reverbPreset;
    internal double ReverbIntensity => reverbIntensity;

    internal bool HowlingProtectionEnabled
    {
        get => howlingProtectionEnabled;
        set
        {
            if (howlingProtectionEnabled == value) return;
            howlingProtectionEnabled = value;
            if (engine is { } current) current.HowlingProtectionEnabled = value;
            if (!suppressNotifications) NotifyStateChanged();
        }
    }

    internal bool IsHowlingSuppressing => IsMonitoringActive && engine is { IsHowlingSuppressing: true } && howlingProtectionEnabled && vocalVolume > 0.5;

    internal void SelectReverbPreset(VocalReverbPreset preset)
    {
        double recommended = VocalReverbPresets.GetRecommendedIntensity(preset);
        if (reverbPreset == preset && Math.Abs(reverbIntensity - recommended) <= 0.05) return;
        reverbPreset = preset;
        reverbIntensity = recommended;
        if (engine is { } current) current.SetReverb(reverbPreset, reverbIntensity);
        if (!suppressNotifications) NotifyStateChanged();
    }

    internal void SetReverbIntensity(double value)
    {
        double clamped = Math.Clamp(double.IsFinite(value) ? value : 0, 0, 100);
        if (reverbPreset == VocalReverbPreset.Off || Math.Abs(reverbIntensity - clamped) <= 0.05) return;
        reverbIntensity = clamped;
        if (engine is { } current) current.SetReverb(reverbPreset, reverbIntensity);
        if (!suppressNotifications) NotifyStateChanged();
    }

    internal void CycleReverbPreset()
    {
        VocalReverbPreset next = reverbPreset switch
        {
            VocalReverbPreset.Off => VocalReverbPreset.Soft,
            VocalReverbPreset.Soft => VocalReverbPreset.Ktv,
            VocalReverbPreset.Ktv => VocalReverbPreset.Hall,
            _ => VocalReverbPreset.Off
        };
        SelectReverbPreset(next);
    }

    internal bool IsMonitoringActive => monitoringWanted && engine is { CaptureEnabled: true };
    internal bool IsEngineActive => engine is not null;
    internal bool IsEnumerating => enumerating;
    internal bool IsStarting => starting;
    internal bool CanToggleMonitoring => !enumerating && !starting && selectedInput is not null && selectedOutput is not null;
    internal bool CanRefreshDevices => !enumerating && !starting && !monitoringWanted && singingDeck is null && previewDeck is null;
    internal string StatusText => statusText;
    internal string UsageText => usageText;
    internal MonitoringInfo? RunningInfo => runningInfo;
    internal int CurrentOutputSampleRate => runningInfo?.OutputRate ?? 48000;
    internal long CaptureDiscontinuities => engine?.CaptureDiscontinuities ?? 0;
    internal long OutputShortages => engine?.OutputShortages ?? 0;
    internal bool IsMeterCapturing => IsMonitoringActive || probe is not null;
    private bool NeedsEngine => monitoringWanted || singingDeck is not null || previewDeck is not null;

    internal double ReadNormalizedLevel()
    {
        if (IsMonitoringActive && engine is { } activeEngine) return WasapiMonitoring.NormalizeMeterLevel(activeEngine.InputLevel);
        if (probe is { } activeProbe) return WasapiMonitoring.NormalizeMeterLevel(activeProbe.InputLevel);
        return 0;
    }

    internal void SetDryAudioTap(IDryAudioTap? tap)
    {
        dryAudioTap = tap;
        if (engine is { } current) current.DryAudioTap = tap;
    }

    internal void SetSingingPlaybackGain(float gain)
    {
        singingPlaybackGain = float.IsFinite(gain) ? Math.Clamp(gain, 0f, 1f) : 0f;
        if (engine is { } current) current.BgmGain = singingPlaybackGain;
    }

    internal void SetPreviewPlaybackGain(float gain)
    {
        previewPlaybackGain = float.IsFinite(gain) ? Math.Clamp(gain, 0f, 1f) : 0f;
        if (engine is { } current) current.PreviewGain = previewPlaybackGain;
    }

    internal void SetPreviewMutedBySinging(bool muted)
    {
        previewMutedBySinging = muted;
        if (engine is { } current) current.PreviewMutedBySinging = muted;
    }

    internal void AttachSingingDeck(DecodedAudioDeck? deck)
    {
        if (ReferenceEquals(singingDeck, deck)) return;
        singingDeck = deck;
        engine?.SetSingingDeck(deck);
        if (deck is null && !NeedsEngine && engine is not null)
        {
            StopEngine(keepStatusIdle: true);
            NotifyStateChanged();
        }
    }

    internal void AttachPreviewDeck(DecodedAudioDeck? deck)
    {
        if (ReferenceEquals(previewDeck, deck)) return;
        previewDeck = deck;
        engine?.SetPreviewDeck(deck);
        if (deck is null && !NeedsEngine && engine is not null)
        {
            StopEngine(keepStatusIdle: true);
            NotifyStateChanged();
        }
    }

    internal async Task<int> EnsureOutputReadyAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await EnsureDevicesLoadedAsync();
        if (disposed) throw new OperationCanceledException();
        if (selectedOutput is null)
            throw new NotSupportedException("没有可用的音频输出设备，请连接设备后重试。");

        if (engine is { } current && runningInfo is { } activeInfo && current.CaptureEnabled == monitoringWanted)
            return activeInfo.OutputRate;

        return await StartOrRestartEngineAsync(cancellationToken);
    }

    internal Task EnsureDevicesLoadedAsync()
    {
        if (disposed) return Task.CompletedTask;
        if (deviceLoadTask is { IsCompleted: false } pending) return pending;
        if (loaded && (inputDevices.Count > 0 || outputDevices.Count > 0)) return Task.CompletedTask;
        loaded = true;
        deviceLoadTask = RefreshDevicesAsync();
        return deviceLoadTask;
    }

    internal void SetHomePageActive(bool active)
    {
        if (disposed) return;
        homePageActive = active;
        SyncProbe();
    }

    internal Task ToggleMonitoringAsync() => monitoringWanted ? SetMonitoringEnabledAsync(false) : SetMonitoringEnabledAsync(true);

    internal async Task SetMonitoringEnabledAsync(bool enable)
    {
        if (disposed) return;
        if (enable)
        {
            if (starting || selectedInput is null || selectedOutput is null) return;
            monitoringWanted = true;
            try
            {
                await StartOrRestartEngineAsync();
            }
            catch
            {
                if (!disposed && engine is null) monitoringWanted = false;
                NotifyStateChanged();
            }
        }
        else
        {
            if (!monitoringWanted && engine is not { CaptureEnabled: true }) return;
            monitoringWanted = false;
            if (singingDeck is not null || previewDeck is not null)
            {
                await RestartEngineSafeAsync();
            }
            else
            {
                StopEngine(keepStatusIdle: true);
                NotifyStateChanged();
            }
        }
    }

    private void InputConfigurationChanged()
    {
        UpdateUsage();
        if (monitoringWanted)
        {
            _ = RestartEngineSafeAsync();
        }
        else
        {
            SyncProbe();
            NotifyStateChanged();
        }
    }

    private void OutputConfigurationChanged()
    {
        UpdateUsage();
        if (NeedsEngine)
        {
            _ = RestartEngineSafeAsync();
        }
        else
        {
            SyncProbe();
            NotifyStateChanged();
        }
    }

    internal async Task RefreshDevicesAsync()
    {
        if (disposed || enumerating || !CanRefreshDevices) return;
        enumerating = true;
        StopProbe();
        NotifyStateChanged();
        try
        {
            await probeStopping;
            if (disposed) return;
            string? selectedInputId = selectedInput?.Id ?? (string.IsNullOrWhiteSpace(preferredInputId) ? null : preferredInputId);
            string? selectedOutputId = selectedOutput?.Id ?? (string.IsNullOrWhiteSpace(preferredOutputId) ? null : preferredOutputId);
            var devices = await Task.Run(() => (
                Inputs: WasapiMonitoring.Devices(true),
                Outputs: WasapiMonitoring.Devices(false),
                DefaultInput: WasapiMonitoring.DefaultDeviceId(true),
                DefaultOutput: WasapiMonitoring.DefaultDeviceId(false)));
            if (disposed) return;
            suppressNotifications = true;
            try
            {
                inputDevices = devices.Inputs;
                outputDevices = devices.Outputs;
                selectedInput = inputDevices.FirstOrDefault(d => d.Id == selectedInputId)
                    ?? inputDevices.FirstOrDefault(d => d.Id == devices.DefaultInput)
                    ?? inputDevices.FirstOrDefault();
                selectedOutput = outputDevices.FirstOrDefault(d => d.Id == selectedOutputId)
                    ?? outputDevices.FirstOrDefault(d => d.Id == devices.DefaultOutput)
                    ?? outputDevices.FirstOrDefault();
            }
            finally { suppressNotifications = false; }
            statusText = inputDevices.Count == 0 ? "没有可用的麦克风，请连接后刷新。"
                : outputDevices.Count == 0 ? "没有可用的输出设备，请连接后刷新。" : "返听已关闭，请确认麦克风和人声输出设备后开启。";
        }
        catch (Exception)
        {
            if (!disposed) statusText = "无法读取音频设备，请检查 Windows 音频服务后重试。";
        }
        finally
        {
            enumerating = false;
            if (!disposed)
            {
                loaded = true;
                UpdateUsage();
                SyncProbe();
                NotifyStateChanged();
            }
        }
    }

    private async Task RestartEngineSafeAsync()
    {
        try
        {
            await StartOrRestartEngineAsync();
        }
        catch
        {
            // Errors are surfaced via statusText and NotifyStateChanged.
        }
    }

    private async Task<int> StartOrRestartEngineAsync(CancellationToken cancellationToken = default)
    {
        if (disposed) throw new OperationCanceledException();
        if (engineStartTask is { IsCompleted: false } inflight)
        {
            try { await inflight; }
            catch { /* Proceed to evaluate latest demand/device configuration. */ }
        }

        var task = StartOrRestartCoreAsync(cancellationToken);
        engineStartTask = task;
        try { return await task; }
        finally { if (ReferenceEquals(engineStartTask, task)) engineStartTask = null; }
    }

    private async Task<int> StartOrRestartCoreAsync(CancellationToken cancellationToken)
    {
        if (disposed || selectedOutput is not { } destination)
            throw new NotSupportedException("没有可用的音频输出设备。");
        if (monitoringWanted && selectedInput is null)
        {
            monitoringWanted = false;
            throw new NotSupportedException("没有可用的麦克风，无法开启耳返。");
        }

        long request = ++revision;
        MonitoringMode modeToStart = selectedMode;
        bool captureToStart = monitoringWanted && selectedInput is not null;
        string? captureId = captureToStart ? selectedInput!.Id : null;

        if (engine is not null)
        {
            StopEngineCore();
        }

        starting = true;
        if (captureToStart) statusText = "正在准备实时返听…";
        StopProbe();
        NotifyStateChanged();

        try
        {
            await Task.WhenAll(stopping, probeStopping).WaitAsync(cancellationToken);
            if (request != revision || disposed) throw new OperationCanceledException();

            WasapiAudioEngine? current = null;
            current = new WasapiAudioEngine(captureId, destination.Id, modeToStart, captureToStart,
                error => uiDispatcher?.TryEnqueue(() =>
                {
                    if (disposed || !ReferenceEquals(engine, current)) return;
                    if (captureToStart) monitoringWanted = false;
                    StopEngineCore();
                    statusText = Describe(error);
                    NotifyStateChanged();
                }));

            current.BgmGain = singingPlaybackGain;
            current.PreviewGain = previewPlaybackGain;
            current.PreviewMutedBySinging = previewMutedBySinging;
            current.VocalGain = (float)(vocalVolume / 100);
            current.SetReverb(reverbPreset, reverbIntensity);
            current.HowlingProtectionEnabled = howlingProtectionEnabled;
            current.DryAudioTap = dryAudioTap;

            engine = current;
            NotifyStateChanged();
            current.Start();
            MonitoringInfo info = await current.Started.WaitAsync(cancellationToken);

            if (request != revision || disposed)
            {
                current.Dispose();
                throw new OperationCanceledException();
            }

            runningInfo = info;
            statusText = info.ToString();
            diagnostics.Start();

            singingDeck?.ReconfigureSampleRate(info.OutputRate);
            previewDeck?.ReconfigureSampleRate(info.OutputRate);
            current.SetSingingDeck(singingDeck);
            current.SetPreviewDeck(previewDeck);

            NotifyStateChanged();
            return info.OutputRate;
        }
        catch (Exception error)
        {
            if (request == revision && !disposed)
            {
                if (captureToStart && singingDeck is null && previewDeck is null) monitoringWanted = false;
                else if (captureToStart && error is not OperationCanceledException) monitoringWanted = false;
                StopEngineCore();
                statusText = error is OperationCanceledException ? "返听已取消" : Describe(error);
                NotifyStateChanged();
            }
            throw;
        }
        finally
        {
            starting = false;
            if (request == revision && !disposed)
            {
                if (engine is null) SyncProbe();
                NotifyStateChanged();
            }
        }
    }

    private static string Describe(Exception error) => error is NotSupportedException ? error.Message
        : error.HResult == unchecked((int)0x80070005) ? "无法访问麦克风。请在 Windows 隐私设置中允许桌面应用使用麦克风。"
        : error.HResult == unchecked((int)0x8889000A) ? "设备正被其他程序占用。请关闭相关播放／录音程序，或改用共享低延迟。"
        : $"音频引擎已停止（{error.HResult:X8}）。请检查设备连接与独占权限，或更换模式后重试。";

    private void UpdateUsage() => usageText = selectedMode == MonitoringMode.Exclusive
        ? "独占混音模式：Vesper 统一混音输出（伴奏、预览与耳返同路独占直出），其他程序将无法使用该设备。设备不支持或被占用时会提示，不会自动切模式。"
        : "共享低延迟可同时输出伴奏、试听预览与实时人声耳返；人声到达即送出，不等待多包缓冲。";

    internal Task ReleaseForPlaybackAsync() => Task.CompletedTask;

    private void StopEngine(bool keepStatusIdle)
    {
        revision++;
        StopEngineCore();
        if (keepStatusIdle) statusText = "返听已关闭";
        if (!disposed && homePageActive && !starting && !enumerating) _ = ResumeProbeAfterStopAsync(stopping);
    }

    private void StopEngineCore()
    {
        diagnostics.Stop();
        runningInfo = null;
        var current = engine;
        engine = null;
        if (current is not null)
        {
            current.SetSingingDeck(null);
            current.SetPreviewDeck(null);
            current.Dispose();
            stopping = current.Finished;
        }
    }

    private async Task ResumeProbeAfterStopAsync(Task priorStopping)
    {
        long currentRev = probeRevision;
        try { await priorStopping; }
        catch { /* Ignored during stop cleanup. */ }
        if (!disposed && currentRev == probeRevision) SyncProbe();
    }

    private void SyncProbe()
    {
        long request = ++probeRevision;
        StopProbe();
        if (disposed || !homePageActive || engine is { CaptureEnabled: true } || starting || enumerating) return;
        if (selectedInput is not { } source) return;
        _ = StartProbeAfterStopAsync(source.Id, request);
    }

    private async Task StartProbeAfterStopAsync(string inputId, long request)
    {
        try { await Task.WhenAll(stopping, probeStopping); }
        catch { /* Ignored during cleanup. */ }
        if (disposed || request != probeRevision || !homePageActive || engine is { CaptureEnabled: true } || starting || enumerating) return;
        if (selectedInput?.Id != inputId) return;

        WasapiMicMeter? meter = null;
        meter = new WasapiMicMeter(inputId, error => uiDispatcher?.TryEnqueue(() =>
        {
            if (disposed || !ReferenceEquals(probe, meter)) return;
            StopProbe();
            if (error.HResult == unchecked((int)0x80070005))
                statusText = "无法访问麦克风。请在 Windows 隐私设置中允许桌面应用使用麦克风。";
            else if (error.HResult == unchecked((int)0x8889000A))
                statusText = "麦克风正被其他程序独占占用，无法试麦预览电平。";
            NotifyStateChanged();
        }));
        probe = meter;
        probeStopping = meter.Finished;
        meter.Start();
        NotifyStateChanged();
    }

    private void StopProbe()
    {
        var current = probe;
        probe = null;
        if (current is not null)
        {
            current.Dispose();
            probeStopping = current.Finished;
        }
    }

    private void NotifyStateChanged()
    {
        if (!disposed && !suppressNotifications) StateChanged?.Invoke();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        homePageActive = false;
        monitoringWanted = false;
        singingDeck = null;
        previewDeck = null;
        probeRevision++;
        StopProbe();
        StopEngine(keepStatusIdle: true);
    }
}
