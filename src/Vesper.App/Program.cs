using System.Runtime.InteropServices;
using Vesper.App.Audio;

namespace Vesper.App;

public static class Program
{
    private const string SingleInstanceMutexName = @"Local\Vesper.App.SingleInstance";
    private const string ActivateEventName = @"Local\Vesper.App.ActivateWindow";
    private const uint AsfwAny = unchecked((uint)-1);

    private static readonly string[] IsolatedCheckEnvVars =
    [
        "VESPER_ARTWORK_CHECK_PATH",
        "VESPER_NAVIGATION_CHECK_PATH",
        "VESPER_SEARCH_CHECK_PATH",
        "VESPER_QUEUE_CHECK_PATH",
        "VESPER_RUNTIME_CHECK_PATH",
        "VESPER_COLOR_CHECK_PATH",
        "VESPER_CHROME_CHECK_PATH",
        "VESPER_PAGE_CHECK_PATH",
        "VESPER_SINGING_CHECK_PATH",
        "VESPER_PREVIEW_CHECK_PATH",
        "VESPER_PLAYBACK_CHECK_PATH",
        "VESPER_MONITORING_CHECK_PATH",
        "VESPER_MONITORING_INIT_CHECK_PATH"
    ];

    private static readonly Lock activationLock = new();
    private static Action? activationHandler;
    private static bool pendingActivation;

    internal static string? GetNonEmptyEnv(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    internal static string? FirstNonEmptyEnv(params string[] names)
    {
        foreach (string name in names)
        {
            if (GetNonEmptyEnv(name) is { } value) return value;
        }
        return null;
    }

    internal static bool HasEnv(string name) => GetNonEmptyEnv(name) is not null;

    internal static bool IsIsolatedCheckProcess() => IsolatedCheckEnvVars.Any(HasEnv);

    internal static void RegisterSingleInstanceActivationHandler(Action? handler)
    {
        bool fireNow = false;
        lock (activationLock)
        {
            activationHandler = handler;
            if (handler is not null && pendingActivation)
            {
                pendingActivation = false;
                fireNow = true;
            }
        }
        if (fireNow) handler?.Invoke();
    }

    private static void NotifySingleInstanceActivation()
    {
        Action? handler;
        lock (activationLock)
        {
            handler = activationHandler;
            if (handler is null)
            {
                pendingActivation = true;
                return;
            }
        }
        handler();
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && string.Equals(args[0], SeparationWorkerProcess.WorkerSwitch, StringComparison.Ordinal))
        {
            return SeparationWorkerProcess.Run(args);
        }

        Mutex? singleInstanceMutex = null;
        EventWaitHandle? activateEvent = null;
        ManualResetEventSlim? shutdownEvent = null;
        Thread? listenerThread = null;
        bool ownsMutex = false;

        if (!IsIsolatedCheckProcess())
        {
            singleInstanceMutex = new Mutex(initiallyOwned: true, name: SingleInstanceMutexName, createdNew: out bool createdNew);
            if (createdNew)
            {
                ownsMutex = true;
            }
            else
            {
                try
                {
                    ownsMutex = singleInstanceMutex.WaitOne(0);
                }
                catch (AbandonedMutexException)
                {
                    ownsMutex = true;
                }
            }

            if (!ownsMutex)
            {
                singleInstanceMutex.Dispose();
                SignalExistingInstance();
                return 0;
            }

            try
            {
                activateEvent = new EventWaitHandle(initialState: false, EventResetMode.AutoReset, name: ActivateEventName);
                shutdownEvent = new ManualResetEventSlim(false);
                var localActivate = activateEvent;
                var localShutdown = shutdownEvent;
                listenerThread = new Thread(() =>
                {
                    WaitHandle[] handles = [localActivate, localShutdown.WaitHandle];
                    while (true)
                    {
                        try
                        {
                            int signaled = WaitHandle.WaitAny(handles);
                            if (signaled == 1) break;
                            if (signaled == 0) NotifySingleInstanceActivation();
                        }
                        catch (ObjectDisposedException)
                        {
                            break;
                        }
                    }
                })
                {
                    IsBackground = true,
                    Name = "Vesper Single-Instance Activation Listener"
                };
                listenerThread.Start();
            }
            catch
            {
                // Best effort; mutex still prevents duplicate app instances.
            }
        }

        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Microsoft.UI.Xaml.Application.Start(p =>
            {
                var context = new global::Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(
                    global::Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                new App();
            });
            return 0;
        }
        finally
        {
            RegisterSingleInstanceActivationHandler(null);
            if (shutdownEvent is not null)
            {
                try { shutdownEvent.Set(); } catch { }
            }
            if (listenerThread is not null)
            {
                try { listenerThread.Join(300); } catch { }
            }
            shutdownEvent?.Dispose();
            activateEvent?.Dispose();
            if (singleInstanceMutex is not null)
            {
                if (ownsMutex)
                {
                    try { singleInstanceMutex.ReleaseMutex(); } catch { }
                }
                singleInstanceMutex.Dispose();
            }
        }
    }

    private static void SignalExistingInstance()
    {
        try { AllowSetForegroundWindow(AsfwAny); } catch { }
        try
        {
            if (EventWaitHandle.TryOpenExisting(ActivateEventName, out var existingEvent))
            {
                using (existingEvent)
                    existingEvent.Set();
            }
        }
        catch
        {
            // Ignore cross-process wake failure; existing instance remains running.
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);
}
