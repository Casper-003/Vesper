using Microsoft.UI.Xaml;

namespace Vesper.App;

public partial class App : Application
{
    private Window? window;
    public App()
    {
        InitializeComponent();
        UnhandledException += OnAppUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private void OnAppUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        TryWriteCrashLog("WinUI.UnhandledException", e.Exception);
        (window as MainWindow)?.TryFlushStateOnCrash();
    }

    private void OnDomainUnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        TryWriteCrashLog("AppDomain.UnhandledException", e.ExceptionObject as Exception);
        if (e.IsTerminating)
            (window as MainWindow)?.TryFlushStateOnCrash();
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        TryWriteCrashLog("TaskScheduler.UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    private static void TryWriteCrashLog(string source, Exception? ex)
    {
        try
        {
            string logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Vesper",
                "logs");
            Directory.CreateDirectory(logDir);
            string logPath = Path.Combine(logDir, "unhandled-exception.log");
            string entry = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] [{source}]{Environment.NewLine}"
                + (ex is null ? "(null exception)" : ex.ToString())
                + Environment.NewLine + new string('-', 60) + Environment.NewLine;

            if (File.Exists(logPath) && new FileInfo(logPath).Length > 512 * 1024)
                File.WriteAllText(logPath, entry);
            else
                File.AppendAllText(logPath, entry);
        }
        catch
        {
            // Ignore crash-log IO failures so teardown never throws recursively.
        }
    }
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (Environment.GetEnvironmentVariable("VESPER_MONITORING_INIT_CHECK_PATH") is { Length: > 0 } initializationReport)
        {
            window = new MonitoringCheckWindow(initializationReport, initialize: true);
            window.Activate();
            return;
        }
        if (Environment.GetEnvironmentVariable("VESPER_MONITORING_CHECK_PATH") is { Length: > 0 } monitoringReport)
        {
            window = new MonitoringCheckWindow(monitoringReport);
            window.Activate();
            return;
        }
        if (Environment.GetEnvironmentVariable("VESPER_SINGING_CHECK_PATH") is { Length: > 0 } singingReport)
        {
            window = new SingingCheckWindow(singingReport);
            window.Activate();
            return;
        }
        if (Environment.GetEnvironmentVariable("VESPER_PREVIEW_CHECK_PATH") is { Length: > 0 } previewReport)
        {
            window = new PreviewCheckWindow(previewReport);
            window.Activate();
            return;
        }
        if (Environment.GetEnvironmentVariable("VESPER_PLAYBACK_CHECK_PATH") is { Length: > 0 } report)
        {
            window = new PlaybackCheckWindow(report);
            window.Activate();
            return;
        }
        window = new MainWindow();
        window.Activate();
    }
}
