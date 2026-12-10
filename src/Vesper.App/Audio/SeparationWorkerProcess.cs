using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Vesper.Core;

namespace Vesper.App.Audio;

/// <summary>
/// Out-of-process low-priority AI accompaniment separation worker.
/// Launched as <c>Vesper.App.exe --separation-worker --parent-pid &lt;pid&gt;</c>
/// before WinUI / XAML initialization so large STFT / ONNX allocations and Gen2 GC
/// never suspend the main process's real-time WASAPI audio thread.
/// </summary>
internal static class SeparationWorkerProcess
{
    internal const string WorkerSwitch = "--separation-worker";
    internal const int PlaybackInterChunkDelayMs = 15;
    private const int IdleExitSeconds = 45;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly Lock StdoutLock = new();
    private static readonly Lock JobLock = new();
    private static readonly SeparationGpuYieldPolicy GpuYieldPolicy = new();

    private static StreamWriter? protocolOut;
    private static OnnxMdxSeparator? separator;
    private static CancellationTokenSource? workerCts;
    private static CancellationTokenSource? activeJobCts;
    private static string? activeJobId;
    private static System.Threading.Timer? idleExitTimer;
    private static int shuttingDown;

    internal static int Run(string[] args)
    {
        int parentPid = ParseParentPid(args);

        // Keep stdout exclusively for JSON-lines protocol; redirect any stray console logs to stderr.
        protocolOut = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        using var protocolIn = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        Console.SetOut(Console.Error);

        workerCts = new CancellationTokenSource();
        ApplyProcessThrottling(isPlaybackActive: false);

        if (parentPid > 0)
            StartParentWatchdog(parentPid);

        idleExitTimer = new System.Threading.Timer(_ => OnIdleTimeout(), null,
            TimeSpan.FromSeconds(IdleExitSeconds), Timeout.InfiniteTimeSpan);

        try
        {
            separator = new OnnxMdxSeparator();
            Emit(new WorkerMessage(
                Type: "ready",
                GpuDescription: separator.DetectedGpu.Description,
                IsHardware: separator.DetectedGpu.IsHardware));

            while (!workerCts.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = protocolIn.ReadLine();
                }
                catch
                {
                    break;
                }

                if (line is null)
                    break; // Parent closed stdin or exited.
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                HandleCommandLine(line);
            }
        }
        catch (Exception ex)
        {
            Emit(new WorkerMessage(Type: "fatal", Error: ex.Message));
            return 1;
        }
        finally
        {
            BeginShutdown();
            idleExitTimer?.Dispose();
            separator?.Dispose();
            workerCts?.Dispose();
            try { protocolOut?.Flush(); protocolOut?.Dispose(); }
            catch { /* Ignore stream teardown errors. */ }
        }

        return 0;
    }

    private static void HandleCommandLine(string line)
    {
        WorkerCommand? cmd;
        try
        {
            cmd = JsonSerializer.Deserialize<WorkerCommand>(line, JsonOpts);
        }
        catch
        {
            return;
        }

        if (cmd is null || string.IsNullOrWhiteSpace(cmd.Type))
            return;

        switch (cmd.Type)
        {
            case "playback":
                bool active = cmd.Active == true;
                GpuYieldPolicy.SetPlaybackActive(active, Environment.TickCount64);
                ApplyProcessThrottling(active);
                break;

            case "policy":
                GpuYieldPolicy.Policy = SeparationPlaybackPolicies.Parse(cmd.PlaybackPolicy);
                break;

            case "cancel":
                CancelActiveJob(cmd.JobId);
                break;

            case "shutdown":
                BeginShutdown();
                break;

            case "separate":
                if (!string.IsNullOrWhiteSpace(cmd.PlaybackPolicy))
                {
                    GpuYieldPolicy.Policy = SeparationPlaybackPolicies.Parse(cmd.PlaybackPolicy);
                }
                if (cmd.PlaybackActive.HasValue)
                {
                    bool pb = cmd.PlaybackActive.Value;
                    GpuYieldPolicy.SetPlaybackActive(pb, Environment.TickCount64);
                    ApplyProcessThrottling(pb);
                }
                StartSeparationJob(cmd);
                break;
        }
    }

    private static void StartSeparationJob(WorkerCommand cmd)
    {
        if (Volatile.Read(ref shuttingDown) != 0)
            return;

        string jobId = cmd.JobId ?? "";
        if (string.IsNullOrWhiteSpace(jobId)
            || string.IsNullOrWhiteSpace(cmd.ModelId)
            || string.IsNullOrWhiteSpace(cmd.ModelPath)
            || string.IsNullOrWhiteSpace(cmd.MediaPath)
            || string.IsNullOrWhiteSpace(cmd.TargetFlacPath))
        {
            Emit(new WorkerMessage(Type: "failed", JobId: jobId, Error: "分离任务参数不完整。"));
            return;
        }

        CancellationTokenSource jobCts;
        lock (JobLock)
        {
            activeJobCts?.Cancel();
            activeJobCts = new CancellationTokenSource();
            activeJobId = jobId;
            jobCts = activeJobCts;
            idleExitTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }

        var thread = new Thread(() => ExecuteJob(cmd, jobCts))
        {
            IsBackground = true,
            Priority = ThreadPriority.Lowest,
            Name = "Vesper Separation Worker Job"
        };
        thread.Start();
    }

    private static void ExecuteJob(WorkerCommand cmd, CancellationTokenSource jobCts)
    {
        string jobId = cmd.JobId!;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(workerCts!.Token, jobCts.Token);
        CancellationToken ct = linked.Token;

        try
        {
            ct.ThrowIfCancellationRequested();
            var spec = SeparationModelCatalog.GetById(cmd.ModelId);

            Emit(new WorkerMessage(
                Type: "progress",
                JobId: jobId,
                Stage: "PreparingAudio",
                Fraction: 0.21,
                StatusText: "正在解码原始音频…"));

            double lastFraction = 0.21;
            void WaitWhilePaused(CancellationToken token)
            {
                bool announced = false;
                while (GpuYieldPolicy.ShouldPauseWork(Environment.TickCount64))
                {
                    token.ThrowIfCancellationRequested();
                    if (!announced)
                    {
                        announced = true;
                        Emit(new WorkerMessage(
                            Type: "progress",
                            JobId: jobId,
                            Stage: "Separating",
                            Fraction: lastFraction,
                            StatusText: "已暂停分离（播放中让路）",
                            Provider: "已暂停"));
                    }
                    if (token.WaitHandle.WaitOne(150))
                        token.ThrowIfCancellationRequested();
                }
            }

            WaitWhilePaused(ct);

            var (left, right) = FfmpegFlacCodec.DecodeAllTo44k1StereoFloat32(
                cmd.MediaPath!,
                cmd.PreferredStreamIndex,
                ct,
                onProgress: decodeFrac =>
                {
                    lastFraction = 0.21 + decodeFrac * 0.09;
                    Emit(new WorkerMessage(
                        Type: "progress",
                        JobId: jobId,
                        Stage: "PreparingAudio",
                        Fraction: lastFraction,
                        StatusText: $"正在解码音频 ({decodeFrac * 100:F0}%)…"));
                },
                shouldYield: () => GpuYieldPolicy.IsPlaybackActive);

            var (instL, instR, providerUsed) = separator!.SeparateAsync(
                spec,
                cmd.ModelPath!,
                left,
                right,
                onChunkProgress: (chunk, total, provider) =>
                {
                    double sepFrac = total > 0 ? (double)chunk / total : 0;
                    lastFraction = 0.30 + sepFrac * 0.58;
                    Emit(new WorkerMessage(
                        Type: "progress",
                        JobId: jobId,
                        Stage: "Separating",
                        Fraction: lastFraction,
                        StatusText: $"AI 分离中 ({chunk}/{total}) · {provider}",
                        Provider: provider));
                },
                ct: ct,
                getInterChunkDelayMs: () => GpuYieldPolicy.IsPlaybackActive ? PlaybackInterChunkDelayMs : 0,
                shouldYieldGpuToCpu: () => GpuYieldPolicy.ShouldYieldGpuToCpu(Environment.TickCount64),
                waitWhilePaused: WaitWhilePaused)
                .GetAwaiter()
                .GetResult();

            left = [];
            right = [];

            Emit(new WorkerMessage(
                Type: "progress",
                JobId: jobId,
                Stage: "Encoding",
                Fraction: 0.90,
                StatusText: "正在写入无损 FLAC 伴奏缓存…",
                Provider: providerUsed));

            FfmpegFlacCodec.EncodeStereoFlac16Bit(
                cmd.TargetFlacPath!,
                instL,
                instR,
                MdxStftProcessor.TargetSampleRate,
                ct,
                shouldYield: () => GpuYieldPolicy.IsPlaybackActive);

            Emit(new WorkerMessage(
                Type: "completed",
                JobId: jobId,
                Provider: providerUsed,
                TargetFlacPath: cmd.TargetFlacPath));
        }
        catch (OperationCanceledException)
        {
            Emit(new WorkerMessage(Type: "canceled", JobId: jobId));
        }
        catch (Exception ex)
        {
            Emit(new WorkerMessage(Type: "failed", JobId: jobId, Error: ex.Message));
        }
        finally
        {
            lock (JobLock)
            {
                if (ReferenceEquals(activeJobCts, jobCts))
                {
                    activeJobCts = null;
                    activeJobId = null;
                    if (Volatile.Read(ref shuttingDown) == 0)
                    {
                        idleExitTimer?.Change(TimeSpan.FromSeconds(IdleExitSeconds), Timeout.InfiniteTimeSpan);
                    }
                }
            }
            jobCts.Dispose();
        }
    }

    private static void CancelActiveJob(string? jobId)
    {
        lock (JobLock)
        {
            if (activeJobCts is null) return;
            if (string.IsNullOrWhiteSpace(jobId) || string.Equals(activeJobId, jobId, StringComparison.Ordinal))
            {
                try { activeJobCts.Cancel(); }
                catch { /* Ignore already-disposed CTS. */ }
            }
        }
    }

    private static void OnIdleTimeout()
    {
        lock (JobLock)
        {
            if (activeJobCts is not null)
                return;
        }
        BeginShutdown();
        Environment.Exit(0);
    }

    private static void BeginShutdown()
    {
        if (Interlocked.Exchange(ref shuttingDown, 1) != 0)
            return;
        CancelActiveJob(null);
        try { workerCts?.Cancel(); }
        catch { /* Ignore already-disposed CTS. */ }
    }

    private static void StartParentWatchdog(int parentPid)
    {
        var thread = new Thread(() =>
        {
            try
            {
                using var parent = Process.GetProcessById(parentPid);
                parent.WaitForExit();
            }
            catch
            {
                // Parent already exited or inaccessible.
            }
            BeginShutdown();
            Environment.Exit(0);
        })
        {
            IsBackground = true,
            Name = "Vesper Separation Parent Watchdog"
        };
        thread.Start();
    }

    private static int ParseParentPid(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--parent-pid", StringComparison.Ordinal)
                && int.TryParse(args[i + 1], out int pid)
                && pid > 0)
            {
                return pid;
            }
        }
        return 0;
    }

    private static void Emit(WorkerMessage message)
    {
        if (protocolOut is null) return;
        string json = JsonSerializer.Serialize(message, JsonOpts);
        lock (StdoutLock)
        {
            try
            {
                protocolOut.WriteLine(json);
                protocolOut.Flush();
            }
            catch
            {
                // Parent pipe closed.
            }
        }
    }

    private static void ApplyProcessThrottling(bool isPlaybackActive)
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            proc.PriorityClass = isPlaybackActive ? ProcessPriorityClass.Idle : ProcessPriorityClass.BelowNormal;
        }
        catch
        {
            // Best effort.
        }

        try
        {
            var state = new ProcessPowerThrottlingState
            {
                Version = 1,
                ControlMask = ProcessPowerThrottlingExecutionSpeed,
                StateMask = isPlaybackActive ? ProcessPowerThrottlingExecutionSpeed : 0u
            };
            SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottlingClass, ref state, Marshal.SizeOf<ProcessPowerThrottlingState>());
        }
        catch
        {
            // EcoQoS is optional on older Windows 10 builds.
        }
    }

    private const int ProcessPowerThrottlingClass = 4;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(
        nint hProcess,
        int processInformationClass,
        ref ProcessPowerThrottlingState processInformation,
        int processInformationSize);

    internal sealed record WorkerCommand(
        string Type,
        string? JobId = null,
        string? ModelId = null,
        string? ModelPath = null,
        string? MediaPath = null,
        int? PreferredStreamIndex = null,
        string? TargetFlacPath = null,
        bool? Active = null,
        bool? PlaybackActive = null,
        string? PlaybackPolicy = null);

    internal sealed record WorkerMessage(
        string Type,
        string? JobId = null,
        string? Stage = null,
        double? Fraction = null,
        string? StatusText = null,
        string? Provider = null,
        string? TargetFlacPath = null,
        string? Error = null,
        string? GpuDescription = null,
        bool? IsHardware = null);
}
