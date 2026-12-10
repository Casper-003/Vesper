using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Vesper.Core;

namespace Vesper.App.Audio;

/// <summary>
/// Manages the out-of-process <see cref="SeparationWorkerProcess"/> child process,
/// binds it to a Windows Job Object (<c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c>) so no
/// orphan workers can outlive the app, and relays real-time playback pacing signals.
/// </summary>
internal sealed class SeparationWorkerClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly Lock processLock = new();
    private readonly Lock stdinLock = new();
    private readonly string? workerExecutablePath;
    private nint jobObjectHandle;

    private Process? workerProcess;
    private StreamWriter? workerStdin;
    private StreamReader? workerStdout;
    private Task? stderrDrainTask;
    private int playbackActive;
    private int playbackPolicy = (int)SeparationPlaybackPolicies.Default;
    private int disposed;

    public bool IsSupported => !string.IsNullOrWhiteSpace(workerExecutablePath);

    public SeparationWorkerClient()
    {
        string? exe = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exe)
            && File.Exists(exe)
            && string.Equals(Path.GetFileName(exe), "Vesper.App.exe", StringComparison.OrdinalIgnoreCase))
        {
            workerExecutablePath = exe;
            jobObjectHandle = CreateKillOnCloseJobObject();
        }
    }

    public void SetPlaybackActive(bool active)
    {
        int next = active ? 1 : 0;
        if (Interlocked.Exchange(ref playbackActive, next) == next)
            return;

        SendCommandBestEffort(new SeparationWorkerProcess.WorkerCommand(
            Type: "playback",
            Active: active));
    }

    public void SetPlaybackPolicy(SeparationPlaybackPolicy policy)
    {
        int next = (int)policy;
        if (Interlocked.Exchange(ref playbackPolicy, next) == next)
            return;

        SendCommandBestEffort(new SeparationWorkerProcess.WorkerCommand(
            Type: "policy",
            PlaybackPolicy: SeparationPlaybackPolicies.ToStorageName(policy)));
    }

    public void ShutdownWorkerIfRunning()
    {
        lock (processLock)
        {
            TeardownWorkerLocked(forceKill: true);
        }
    }

    public async Task<string> RunSeparationJobAsync(
        string jobId,
        SeparationModelSpec spec,
        string modelPath,
        string mediaPath,
        int? preferredStreamIndex,
        string targetFlacPath,
        Action<SeparationJobStage, double, string, string?> onProgress,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (!IsSupported)
            throw new NotSupportedException("当前运行宿主不支持独立分离进程。");

        StreamReader stdout;
        Process proc;
        for (int attempt = 0; ; attempt++)
        {
            await EnsureWorkerStartedAsync(ct).ConfigureAwait(false);

            lock (processLock)
            {
                if (workerProcess is null || workerStdout is null || workerProcess.HasExited)
                    throw new IOException("独立分离进程未能保持运行。");
                proc = workerProcess;
                stdout = workerStdout;
            }

            try
            {
                SendCommandRequired(new SeparationWorkerProcess.WorkerCommand(
                    Type: "separate",
                    JobId: jobId,
                    ModelId: spec.Id,
                    ModelPath: modelPath,
                    MediaPath: mediaPath,
                    PreferredStreamIndex: preferredStreamIndex,
                    TargetFlacPath: targetFlacPath,
                    PlaybackActive: Volatile.Read(ref playbackActive) != 0,
                    PlaybackPolicy: SeparationPlaybackPolicies.ToStorageName((SeparationPlaybackPolicy)Volatile.Read(ref playbackPolicy))));
                break;
            }
            catch (IOException) when (attempt == 0 && !ct.IsCancellationRequested)
            {
                // Worker may have hit its idle-exit boundary between EnsureWorkerStartedAsync and stdin write; restart once.
                CleanupExitedWorker(proc);
            }
        }

        int jobFinished = 0;
        using var cancelReg = ct.Register(() =>
        {
            SendCommandBestEffort(new SeparationWorkerProcess.WorkerCommand(
                Type: "cancel",
                JobId: jobId));
            // If DirectML kernel is blocked synchronously and doesn't yield within 2.5s, kill worker so queue never stalls.
            _ = Task.Run(async () =>
            {
                await Task.Delay(2500).ConfigureAwait(false);
                if (Volatile.Read(ref jobFinished) == 0 && ct.IsCancellationRequested)
                {
                    lock (processLock)
                    {
                        if (ReferenceEquals(workerProcess, proc) && !proc.HasExited)
                        {
                            try { proc.Kill(entireProcessTree: true); }
                            catch { /* Ignore already exited. */ }
                        }
                    }
                }
            });
        });

        try
        {
            while (true)
            {
                string? line;
                try
                {
                    line = await stdout.ReadLineAsync().ConfigureAwait(false);
                }
                catch when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }

                if (line is null)
                {
                    CleanupExitedWorker(proc);
                    if (ct.IsCancellationRequested)
                        throw new OperationCanceledException(ct);
                    throw new IOException("AI 分离工作进程异常退出，请重试。");
                }

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                SeparationWorkerProcess.WorkerMessage? msg;
                try
                {
                    msg = JsonSerializer.Deserialize<SeparationWorkerProcess.WorkerMessage>(line, JsonOpts);
                }
                catch
                {
                    continue;
                }

                if (msg is null || string.IsNullOrWhiteSpace(msg.Type))
                    continue;

                if (!string.IsNullOrWhiteSpace(msg.JobId) && !string.Equals(msg.JobId, jobId, StringComparison.Ordinal))
                    continue;

                switch (msg.Type)
                {
                    case "progress":
                        SeparationJobStage stage = msg.Stage switch
                        {
                            "PreparingAudio" => SeparationJobStage.PreparingAudio,
                            "Separating" => SeparationJobStage.Separating,
                            "Encoding" => SeparationJobStage.Encoding,
                            _ => SeparationJobStage.Separating
                        };
                        onProgress(stage, msg.Fraction ?? 0.5, msg.StatusText ?? "AI 分离中…", msg.Provider);
                        break;

                    case "completed":
                        return msg.Provider ?? "AI";

                    case "canceled":
                        throw new OperationCanceledException(ct);

                    case "failed":
                        throw new InvalidOperationException(string.IsNullOrWhiteSpace(msg.Error) ? "AI 伴奏分离失败。" : msg.Error);

                    case "fatal":
                        CleanupExitedWorker(proc);
                        throw new InvalidOperationException(string.IsNullOrWhiteSpace(msg.Error) ? "AI 分离进程发生严重错误。" : msg.Error);
                }
            }
        }
        finally
        {
            Volatile.Write(ref jobFinished, 1);
        }
    }

    private async Task EnsureWorkerStartedAsync(CancellationToken ct)
    {
        Process? existing;
        lock (processLock)
        {
            existing = workerProcess;
            if (existing is not null && !existing.HasExited && workerStdin is not null && workerStdout is not null)
                return;
            TeardownWorkerLocked(forceKill: true);
        }

        var psi = new ProcessStartInfo
        {
            FileName = workerExecutablePath!,
            Arguments = $"{SeparationWorkerProcess.WorkerSwitch} --parent-pid {Environment.ProcessId}",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            WorkingDirectory = Path.GetDirectoryName(workerExecutablePath!) ?? AppContext.BaseDirectory
        };

        var proc = new Process { StartInfo = psi };
        if (!proc.Start())
        {
            proc.Dispose();
            throw new IOException("无法启动 AI 分离工作进程。");
        }

        try
        {
            if (jobObjectHandle != 0)
                AssignProcessToJobObject(jobObjectHandle, proc.Handle);
        }
        catch
        {
            // Parent PID watchdog + stdin EOF still guarantee worker cleanup.
        }

        var stdin = proc.StandardInput;
        stdin.AutoFlush = true;
        var stdout = proc.StandardOutput;
        var stderr = proc.StandardError;
        var drainTask = Task.Run(async () =>
        {
            try
            {
                while (await stderr.ReadLineAsync().ConfigureAwait(false) is not null)
                {
                    // Drain stderr so child never blocks on a full stderr pipe buffer.
                }
            }
            catch
            {
                // Ignore stream closure.
            }
        });

        // Wait for the worker's "ready" handshake.
        using var readyTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readyTimeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            while (true)
            {
                string? line = await stdout.ReadLineAsync(readyTimeout.Token).ConfigureAwait(false);
                if (line is null)
                    throw new IOException("AI 分离工作进程在初始化完成前退出。");

                SeparationWorkerProcess.WorkerMessage? msg;
                try
                {
                    msg = JsonSerializer.Deserialize<SeparationWorkerProcess.WorkerMessage>(line, JsonOpts);
                }
                catch
                {
                    continue;
                }

                if (msg?.Type == "ready")
                    break;
                if (msg?.Type == "fatal")
                    throw new InvalidOperationException(msg.Error ?? "AI 分离工作进程初始化失败。");
            }
        }
        catch
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            proc.Dispose();
            throw;
        }

        lock (processLock)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                proc.Dispose();
                throw new ObjectDisposedException(nameof(SeparationWorkerClient));
            }
            workerProcess = proc;
            workerStdin = stdin;
            workerStdout = stdout;
            stderrDrainTask = drainTask;
        }

        // Sync current playback pacing & policy immediately after startup.
        SendCommandBestEffort(new SeparationWorkerProcess.WorkerCommand(
            Type: "policy",
            PlaybackPolicy: SeparationPlaybackPolicies.ToStorageName((SeparationPlaybackPolicy)Volatile.Read(ref playbackPolicy))));
        if (Volatile.Read(ref playbackActive) != 0)
        {
            SendCommandBestEffort(new SeparationWorkerProcess.WorkerCommand(Type: "playback", Active: true));
        }
    }

    private void SendCommandRequired(SeparationWorkerProcess.WorkerCommand command)
    {
        string json = JsonSerializer.Serialize(command, JsonOpts);
        lock (stdinLock)
        {
            if (workerStdin is null)
                throw new IOException("AI 分离工作进程输入通道不可用。");
            workerStdin.WriteLine(json);
            workerStdin.Flush();
        }
    }

    private void SendCommandBestEffort(SeparationWorkerProcess.WorkerCommand command)
    {
        string json = JsonSerializer.Serialize(command, JsonOpts);
        lock (stdinLock)
        {
            if (workerStdin is null) return;
            try
            {
                workerStdin.WriteLine(json);
                workerStdin.Flush();
            }
            catch
            {
                // Worker already exited.
            }
        }
    }

    private void CleanupExitedWorker(Process proc)
    {
        lock (processLock)
        {
            if (ReferenceEquals(workerProcess, proc))
                TeardownWorkerLocked(forceKill: false);
        }
    }

    private void TeardownWorkerLocked(bool forceKill)
    {
        var proc = workerProcess;
        var stdin = workerStdin;
        workerProcess = null;
        workerStdin = null;
        workerStdout = null;
        stderrDrainTask = null;

        if (stdin is not null)
        {
            lock (stdinLock)
            {
                try
                {
                    stdin.WriteLine(JsonSerializer.Serialize(new SeparationWorkerProcess.WorkerCommand(Type: "shutdown"), JsonOpts));
                    stdin.Flush();
                }
                catch { }
                try { stdin.Dispose(); } catch { }
            }
        }

        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    if (!proc.WaitForExit(350) && forceKill)
                        proc.Kill(entireProcessTree: true);
                }
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        lock (processLock)
        {
            TeardownWorkerLocked(forceKill: true);
        }

        if (jobObjectHandle != 0)
        {
            CloseHandle(jobObjectHandle);
            jobObjectHandle = 0;
        }
    }

    private static nint CreateKillOnCloseJobObject()
    {
        nint handle = CreateJobObjectW(0, null);
        if (handle == 0) return 0;

        var info = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = JobObjectLimitKillOnJobClose
            }
        };

        int size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
        nint ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformationClass, ptr, (uint)size))
            {
                CloseHandle(handle);
                return 0;
            }
            return handle;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private const int JobObjectExtendedLimitInformationClass = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        nint hJob,
        int jobObjectInfoClass,
        nint lpJobObjectInfo,
        uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(nint hJob, nint hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);
}
