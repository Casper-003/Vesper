using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
    private MonitoringMode selectedMode = MonitoringMode.LowLatency;
    private double vocalVolume;
    private double bgmVolume;
    private VocalReverbPreset reverbPreset;
    private double reverbIntensity;
    private bool howlingProtectionEnabled;
    private string statusText = "返听已关闭";
    private string usageText = "";
    private MonitoringInfo? runningInfo;
    private WasapiMonitoring? engine;
    private WasapiMicMeter? probe;
    private Task stopping = Task.CompletedTask;
    private Task probeStopping = Task.CompletedTask;
    private Task? deviceLoadTask;
    private long revision, probeRevision;
    private bool disposed, enumerating, loaded, starting, homePageActive, suppressNotifications;

    internal event Action? StateChanged;

    internal MonitoringPanel(ShellPreferences preferences, Func<bool> mediaActive)
    {
        this.mediaActive = mediaActive;
        uiDispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread() ?? DispatcherQueue;
        vocalVolume = Math.Clamp(double.IsFinite(preferences.VocalVolume) ? preferences.VocalVolume : 20, 0, 100);
        bgmVolume = Math.Clamp(double.IsFinite(preferences.BgmVolume) ? preferences.BgmVolume : 60, 0, 100);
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
            statusText = runningInfo + $" · 采集中断 {current.CaptureDiscontinuities}／输出缺帧 {current.OutputShortages}";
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
            if (!suppressNotifications) ConfigurationChanged();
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
            if (!suppressNotifications) ConfigurationChanged();
        }
    }

    internal MonitoringMode SelectedMode
    {
        get => selectedMode;
        set
        {
            if (selectedMode == value) return;
            selectedMode = value;
            if (!suppressNotifications) ConfigurationChanged();
        }
    }

    internal double VocalVolume
    {
        get => vocalVolume;
        set
        {
            double clamped = Math.Clamp(double.IsFinite(value) ? value : 20, 0, 100);
            if (Math.Abs(vocalVolume - clamped) <= 0.05) return;
            vocalVolume = clamped;
            if (engine is { } current) current.Gain = (float)(vocalVolume / 100);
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

    internal bool IsHowlingSuppressing => engine is { IsHowlingSuppressing: true } && howlingProtectionEnabled && vocalVolume > 0.5;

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

    internal bool IsMonitoringActive => engine is not null;
    internal bool IsEnumerating => enumerating;
    internal bool IsStarting => starting;
    internal bool CanToggleMonitoring => !enumerating && !starting && selectedInput is not null && selectedOutput is not null;
    internal bool CanRefreshDevices => !enumerating && !starting && engine is null;
    internal string StatusText => statusText;
    internal string UsageText => usageText;
    internal MonitoringInfo? RunningInfo => runningInfo;
    internal long CaptureDiscontinuities => engine?.CaptureDiscontinuities ?? 0;
    internal long OutputShortages => engine?.OutputShortages ?? 0;
    internal bool IsMeterCapturing => engine is not null || probe is not null;

    internal double ReadNormalizedLevel()
    {
        if (engine is { } activeEngine) return WasapiMonitoring.NormalizeMeterLevel(activeEngine.InputLevel);
        if (probe is { } activeProbe) return WasapiMonitoring.NormalizeMeterLevel(activeProbe.InputLevel);
        return 0;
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

    internal Task ToggleMonitoringAsync() => engine is null ? StartAsync() : StopAndNotifyAsync();

    internal Task SetMonitoringEnabledAsync(bool enable) => enable
        ? (engine is null ? StartAsync() : Task.CompletedTask)
        : (engine is not null ? StopAndNotifyAsync() : Task.CompletedTask);

    private Task StopAndNotifyAsync()
    {
        Stop();
        NotifyStateChanged();
        return Task.CompletedTask;
    }

    private void ConfigurationChanged()
    {
        if (engine is not null) Stop();
        else revision++; // Also invalidate a start waiting for the prior worker to stop.
        UpdateUsage();
        SyncProbe();
        NotifyStateChanged();
    }

    internal async Task RefreshDevicesAsync()
    {
        if (disposed || enumerating || engine is not null || starting) return;
        enumerating = true;
        StopProbe();
        NotifyStateChanged();
        try
        {
            await probeStopping;
            if (disposed) return;
            string? selectedInputId = selectedInput?.Id;
            string? selectedOutputId = selectedOutput?.Id;
            var devices = await Task.Run(() => (Inputs: WasapiMonitoring.Devices(true), Outputs: WasapiMonitoring.Devices(false)));
            if (disposed) return;
            suppressNotifications = true;
            try
            {
                inputDevices = devices.Inputs;
                outputDevices = devices.Outputs;
                selectedInput = inputDevices.FirstOrDefault(d => d.Id == selectedInputId) ?? inputDevices.FirstOrDefault();
                selectedOutput = outputDevices.FirstOrDefault(d => d.Id == selectedOutputId) ?? outputDevices.FirstOrDefault();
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
                ConfigurationChanged();
            }
        }
    }

    private async Task StartAsync()
    {
        if (disposed || starting || selectedInput is not { } source || selectedOutput is not { } destination) return;
        long request = ++revision;
        MonitoringMode modeToStart = selectedMode;
        if (modeToStart == MonitoringMode.Exclusive && mediaActive())
        {
            statusText = "请先停止歌曲预览并退出当前演唱，再开启独占返听。";
            NotifyStateChanged();
            return;
        }
        starting = true;
        statusText = "正在准备实时返听…";
        StopProbe();
        NotifyStateChanged();
        try
        {
            await Task.WhenAll(stopping, probeStopping);
            if (request != revision || disposed) return;
            WasapiMonitoring? current = null;
            current = new(source.Id, destination.Id, modeToStart,
                error => uiDispatcher?.TryEnqueue(() =>
                {
                    if (disposed || !ReferenceEquals(engine, current)) return;
                    Stop();
                    statusText = Describe(error);
                    NotifyStateChanged();
                }));
            engine = current;
            current.Gain = (float)(vocalVolume / 100);
            current.SetReverb(reverbPreset, reverbIntensity);
            current.HowlingProtectionEnabled = howlingProtectionEnabled;
            NotifyStateChanged();
            current.Start();
            MonitoringInfo info = await current.Started;
            if (request == revision && !disposed)
            {
                runningInfo = info;
                statusText = info.ToString();
                diagnostics.Start();
                NotifyStateChanged();
            }
        }
        catch (Exception error)
        {
            if (request != revision || disposed) return;
            Stop();
            statusText = Describe(error);
            NotifyStateChanged();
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
        : error.HResult == unchecked((int)0x8889000A) ? "设备正被占用。请关闭使用该设备的播放／录音程序，或改用共享低延迟。"
        : $"返听已停止（{error.HResult:X8}）。请检查设备连接与独占权限，或更换模式后重试。";

    private void UpdateUsage() => usageText = selectedMode == MonitoringMode.Exclusive
        ? "独占会占用所选麦克风和输出设备，其他程序可能无法使用。请先停止其他播放／录音，再开启；当前用于干声返听对照，开始预览或演唱会关闭独占返听。设备不支持时会报错，不会自动切换模式。"
        : "共享低延迟可同时播放伴奏；人声到达即送出，不等待多包缓冲。";

    internal async Task ReleaseForPlaybackAsync()
    {
        if (engine is null || selectedMode != MonitoringMode.Exclusive) return;
        Stop();
        await stopping;
        if (!disposed)
        {
            statusText = "为播放歌曲，独占返听已关闭；同时使用伴奏和返听请选择共享低延迟。";
            NotifyStateChanged();
        }
    }

    private void Stop()
    {
        revision++;
        diagnostics.Stop();
        runningInfo = null;
        var current = engine;
        engine = null;
        if (current is not null)
        {
            current.Dispose();
            stopping = current.Finished;
        }
        statusText = "返听已关闭";
        if (!disposed && homePageActive && !starting && !enumerating) _ = ResumeProbeAfterStopAsync(stopping);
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
        if (disposed || !homePageActive || engine is not null || starting || enumerating) return;
        if (selectedInput is not { } source) return;
        _ = StartProbeAfterStopAsync(source.Id, request);
    }

    private async Task StartProbeAfterStopAsync(string inputId, long request)
    {
        try { await Task.WhenAll(stopping, probeStopping); }
        catch { /* Ignored during cleanup. */ }
        if (disposed || request != probeRevision || !homePageActive || engine is not null || starting || enumerating) return;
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
        probeRevision++;
        StopProbe();
        Stop();
    }
}
