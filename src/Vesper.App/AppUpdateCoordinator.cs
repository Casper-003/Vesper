using System.Diagnostics;
using System.Reflection;
using Vesper.App.Audio;
using Vesper.Core;

namespace Vesper.App;

internal sealed record AppUpdateNotice(
    string Title,
    string Message,
    bool IsError,
    bool SuggestManualDownloadPage,
    string ReleasePageUrl);

internal sealed class AppUpdateCoordinator : IDisposable
{
    private static readonly TimeSpan StartupCheckDelay = TimeSpan.FromSeconds(5);

    private readonly IAppUpdateService updateService;
    private readonly bool ownsService;
    private readonly Func<bool> isOfflineModeProvider;
    private readonly Func<bool> isAutoCheckEnabledProvider;
    private readonly Func<string> getIgnoredVersionProvider;
    private readonly string appDirectory;
    private readonly string updatesRootDirectory;
    private readonly Lock stateLock = new();

    private CancellationTokenSource? startupCheckCts;
    private CancellationTokenSource? manualCheckCts;
    private CancellationTokenSource? downloadCts;

    private bool isChecking;
    private bool bannerDismissedForSession;
    private AppUpdateCheckResult? lastCheckResult;
    private AppUpdateReleaseInfo? availableRelease;
    private AppUpdateDownloadProgress? downloadProgress;
    private AppUpdateReleaseInfo? readyRelease;
    private string? readyPackagePath;
    private string? readyPackageSha256;
    private bool readyForStoreInstall;
    private AppUpdateNotice? activeNotice;
    private bool disposed;

    public event Action? StateChanged;
    public event Action<AppUpdateDownloadProgress>? DownloadStateChanged;
    public event Action<AppUpdateReleaseInfo, string, string>? PackageReadyToApply;

    public bool IsPackaged => updateService.IsPackaged;
    public AppUpdateChannel Channel => updateService.Channel;
    public AppSemanticVersion CurrentVersion => updateService.CurrentVersion;
    public string ArchitectureRid => updateService.ArchitectureRid;
    public string UpdatesRootDirectory => updatesRootDirectory;
    public string AppDirectory => appDirectory;

    public bool IsChecking { get { lock (stateLock) return isChecking; } }
    public bool IsDownloading { get { lock (stateLock) return downloadProgress?.IsActive == true; } }
    public bool BannerDismissedForSession { get { lock (stateLock) return bannerDismissedForSession; } }
    public AppUpdateCheckResult? LastCheckResult { get { lock (stateLock) return lastCheckResult; } }
    public AppUpdateReleaseInfo? AvailableRelease { get { lock (stateLock) return availableRelease; } }
    public AppUpdateDownloadProgress? DownloadProgress { get { lock (stateLock) return downloadProgress; } }
    public AppUpdateNotice? ActiveNotice { get { lock (stateLock) return activeNotice; } }
    public bool HasReadyPackage
    {
        get
        {
            lock (stateLock)
            {
                if (readyRelease is null)
                    return false;
                if (IsPackaged)
                    return readyForStoreInstall;
                return !string.IsNullOrWhiteSpace(readyPackagePath)
                    && !string.IsNullOrWhiteSpace(readyPackageSha256)
                    && File.Exists(readyPackagePath);
            }
        }
    }

    public AppUpdateCoordinator(
        Func<bool> isOfflineModeProvider,
        Func<bool> isAutoCheckEnabledProvider,
        Func<string> getIgnoredVersionProvider,
        IAppUpdateService? updateService = null,
        string? appDirectory = null,
        string? updatesRootDirectory = null,
        Microsoft.UI.Dispatching.DispatcherQueue? dispatcherQueue = null,
        Func<nint>? windowHandleProvider = null,
        IStorePackageUpdateClient? storeUpdateClient = null)
    {
        this.isOfflineModeProvider = isOfflineModeProvider;
        this.isAutoCheckEnabledProvider = isAutoCheckEnabledProvider;
        this.getIgnoredVersionProvider = getIgnoredVersionProvider;
        this.appDirectory = Path.GetFullPath(appDirectory ?? AppContext.BaseDirectory);
        this.updatesRootDirectory = Path.GetFullPath(updatesRootDirectory
            ?? AppStoragePaths.GetUpdatesDirectory());

        if (updateService is not null)
        {
            this.updateService = updateService;
            ownsService = false;
        }
        else
        {
            Assembly asm = typeof(MainWindow).Assembly;
            string? infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var currentVer = AppSemanticVersion.FromAssemblyVersion(infoVer, asm.GetName().Version);
            bool isPackaged = AppStoragePaths.IsPackaged();
            if (isPackaged && storeUpdateClient is null && dispatcherQueue is not null && windowHandleProvider is not null)
                storeUpdateClient = new WindowsStorePackageUpdateClient(dispatcherQueue, windowHandleProvider);
            this.updateService = AppUpdateServiceFactory.Create(
                isPackaged: isPackaged,
                currentVersion: currentVer,
                architectureRid: AppUpdateConstants.GetCurrentProcessArchitectureRid(),
                storeClient: storeUpdateClient);
            ownsService = true;
        }
    }

    public string FormatVersionBadge()
    {
        string modeLabel = IsPackaged
            ? "Microsoft Store"
            : string.IsNullOrWhiteSpace(ArchitectureRid)
                ? "Portable"
                : $"Portable · {ArchitectureRid}";
        return $"{CurrentVersion.NormalizedTag} · {modeLabel}";
    }

    public void InitializeAfterStartup(bool skipNetworkChecks)
    {
        if (disposed) return;

        // Portable-only: MSIX Store installs never use PortableUpdateInstaller and must not
        // consume or display stale portable updater errors exposed via MSIX VFS.
        if (!IsPackaged)
        {
            _ = Task.Run(() => PortableUpdateInstaller.CleanupStaleUpdateArtifacts(updatesRootDirectory));

            var previousError = PortableUpdateInstaller.TryConsumeLastUpdateError(updatesRootDirectory);
            if (previousError is not null)
            {
                string rollbackNote = previousError.RolledBack
                    ? "已自动回滚至原版本，您的曲库与文件未受影响。"
                    : "请前往下载页手动下载最新版覆盖。";
                string targetPart = string.IsNullOrWhiteSpace(previousError.TargetVersion) ? "" : $"（目标版本 {previousError.TargetVersion}）";
                SetNotice(new AppUpdateNotice(
                    Title: $"上次更新未完成{targetPart}",
                    Message: $"{previousError.Message} {rollbackNote}",
                    IsError: true,
                    SuggestManualDownloadPage: true,
                    ReleasePageUrl: string.IsNullOrWhiteSpace(previousError.ReleasePageUrl)
                        ? AppUpdateConstants.ReleasesPageUrl
                        : previousError.ReleasePageUrl));
            }
        }

        if (!skipNetworkChecks)
            ScheduleStartupCheck();
    }

    public void ScheduleStartupCheck()
    {
        if (disposed) return;
        if (isOfflineModeProvider() || !isAutoCheckEnabledProvider())
            return;

        CancellationTokenSource cts;
        lock (stateLock)
        {
            startupCheckCts?.Cancel();
            startupCheckCts?.Dispose();
            startupCheckCts = new CancellationTokenSource();
            cts = startupCheckCts;
        }

        _ = RunStartupCheckAsync(cts.Token);
    }

    public void OnOfflineModeChanged(bool isOffline)
    {
        if (disposed) return;
        if (isOffline)
        {
            CancelStartupCheck();
            CancelManualCheck();
            CancelDownload();
        }
        else
        {
            bool changed = false;
            lock (stateLock)
            {
                if (lastCheckResult?.Status == AppUpdateCheckStatus.SkippedOffline)
                {
                    lastCheckResult = null;
                    changed = true;
                }
                if (activeNotice is { Message: AppUpdateConstants.OfflineModeBlockedMessage })
                {
                    activeNotice = null;
                    changed = true;
                }
            }
            if (changed)
                NotifyStateChanged();
        }
    }

    public async Task<AppUpdateCheckResult> CheckManuallyAsync()
    {
        if (disposed)
            return new AppUpdateCheckResult(AppUpdateCheckStatus.Failed, CurrentVersion, Message: "窗口已关闭。");

        if (isOfflineModeProvider())
        {
            var offlineResult = new AppUpdateCheckResult(
                AppUpdateCheckStatus.SkippedOffline,
                CurrentVersion,
                Message: AppUpdateConstants.OfflineModeBlockedMessage);
            lock (stateLock)
            {
                lastCheckResult = offlineResult;
            }
            NotifyStateChanged();
            return offlineResult;
        }

        CancellationTokenSource cts;
        lock (stateLock)
        {
            manualCheckCts?.Cancel();
            manualCheckCts?.Dispose();
            manualCheckCts = new CancellationTokenSource();
            cts = manualCheckCts;
            isChecking = true;
            activeNotice = null;
        }
        NotifyStateChanged();

        try
        {
            var result = await updateService.CheckForUpdatesAsync(
                isOfflineMode: false,
                ignoredVersion: getIgnoredVersionProvider(),
                respectIgnoredVersion: false,
                ct: cts.Token).ConfigureAwait(false);

            lock (stateLock)
            {
                isChecking = false;
                lastCheckResult = result;
                if (result.HasActionableUpdate && result.Release is not null)
                {
                    availableRelease = result.Release;
                    bannerDismissedForSession = false;
                }
                else if (result.Status == AppUpdateCheckStatus.UpToDate)
                {
                    availableRelease = null;
                }
            }
            NotifyStateChanged();
            return result;
        }
        catch (OperationCanceledException)
        {
            AppUpdateCheckResult canceledResult = isOfflineModeProvider()
                ? new AppUpdateCheckResult(AppUpdateCheckStatus.SkippedOffline, CurrentVersion, Message: AppUpdateConstants.OfflineModeBlockedMessage)
                : new AppUpdateCheckResult(AppUpdateCheckStatus.Failed, CurrentVersion, Message: "已取消检查更新。");
            lock (stateLock)
            {
                isChecking = false;
                if (canceledResult.Status == AppUpdateCheckStatus.SkippedOffline)
                    lastCheckResult = canceledResult;
            }
            NotifyStateChanged();
            return canceledResult;
        }
        catch (Exception ex)
        {
            var failed = new AppUpdateCheckResult(
                AppUpdateCheckStatus.Failed,
                CurrentVersion,
                Message: $"检查更新失败：{ex.Message}",
                ErrorDetail: ex.Message);
            lock (stateLock)
            {
                isChecking = false;
                lastCheckResult = failed;
            }
            NotifyStateChanged();
            return failed;
        }
    }

    public void DismissBannerForSession()
    {
        lock (stateLock)
        {
            bannerDismissedForSession = true;
            activeNotice = null;
        }
        NotifyStateChanged();
    }

    public string? IgnoreCurrentRelease()
    {
        string? ignoredTag;
        lock (stateLock)
        {
            AppUpdateReleaseInfo? target = availableRelease
                ?? (lastCheckResult?.HasActionableUpdate == true ? lastCheckResult.Release : null);
            ignoredTag = target?.Version.NormalizedTag;
            bannerDismissedForSession = true;
            availableRelease = null;
            activeNotice = null;
            readyRelease = null;
            readyPackagePath = null;
            readyPackageSha256 = null;
            readyForStoreInstall = false;
            if (target is not null)
            {
                lastCheckResult = new AppUpdateCheckResult(
                    AppUpdateCheckStatus.Ignored,
                    CurrentVersion,
                    Release: target,
                    Message: $"已忽略版本 {target.Version.NormalizedTag}");
            }
        }
        NotifyStateChanged();
        return ignoredTag;
    }

    public void ClearNotice()
    {
        lock (stateLock)
        {
            activeNotice = null;
        }
        NotifyStateChanged();
    }

    public void ReportApplyFailure(string title, string message, bool suggestManualDownloadPage = true)
    {
        string url = GetBestReleasePageUrl();
        SetNotice(new AppUpdateNotice(
            Title: title,
            Message: message,
            IsError: true,
            SuggestManualDownloadPage: suggestManualDownloadPage,
            ReleasePageUrl: url));
    }

    public async Task<bool> StartDownloadAndPrepareAsync()
    {
        if (disposed) return false;

        AppUpdateReleaseInfo? release;
        lock (stateLock)
        {
            if (downloadProgress?.IsActive == true)
                return false;
            release = availableRelease
                ?? (lastCheckResult?.HasActionableUpdate == true ? lastCheckResult.Release : null);
        }

        if (release is null)
            return false;

        if (isOfflineModeProvider())
        {
            SetNotice(new AppUpdateNotice(
                Title: "当前处于离线模式",
                Message: AppUpdateConstants.OfflineModeBlockedMessage,
                IsError: true,
                SuggestManualDownloadPage: false,
                ReleasePageUrl: release.ReleasePageUrl));
            return false;
        }

        if (IsPackaged)
        {
            bool storeAlreadyReady;
            lock (stateLock)
            {
                storeAlreadyReady = readyForStoreInstall && readyRelease is not null;
            }
            if (storeAlreadyReady)
            {
                PackageReadyToApply?.Invoke(release, "", "");
                return true;
            }
        }
        else
        {
            // If already downloaded & verified in this session, trigger apply immediately.
            string? existingReadyPath;
            string? existingReadySha;
            lock (stateLock)
            {
                existingReadyPath = readyRelease?.Version == release.Version ? readyPackagePath : null;
                existingReadySha = readyRelease?.Version == release.Version ? readyPackageSha256 : null;
            }
            if (!string.IsNullOrWhiteSpace(existingReadyPath)
                && !string.IsNullOrWhiteSpace(existingReadySha)
                && File.Exists(existingReadyPath))
            {
                if (!PortableUpdateInstaller.ProbeAppDirectoryWritable(appDirectory, out string? permErr))
                {
                    SetNotice(new AppUpdateNotice(
                        Title: "程序目录不可写入",
                        Message: permErr ?? "当前程序目录不可写，请前往下载页手动更新。",
                        IsError: true,
                        SuggestManualDownloadPage: true,
                        ReleasePageUrl: release.ReleasePageUrl));
                    return false;
                }

                PackageReadyToApply?.Invoke(release, existingReadyPath, existingReadySha);
                return true;
            }

            // Pre-flight check #1: probe write permission BEFORE downloading ~100 MB archive.
            if (!PortableUpdateInstaller.ProbeAppDirectoryWritable(appDirectory, out string? preflightPermError))
            {
                SetNotice(new AppUpdateNotice(
                    Title: "无法执行原地更新",
                    Message: preflightPermError ?? "当前程序目录没有写入权限，请前往下载页手动下载覆盖。",
                    IsError: true,
                    SuggestManualDownloadPage: true,
                    ReleasePageUrl: release.ReleasePageUrl));
                return false;
            }
        }

        // Pre-flight check #2: verify matching architecture asset & mandatory SHA-256 asset (or Store package).
        if (!release.CanInPlaceUpdate)
        {
            string msg = IsPackaged
                ? "请打开 Microsoft Store 完成更新。"
                : release.PackageAsset is null
                    ? $"版本 {release.Version.NormalizedTag} 未提供适用于 {ArchitectureRid} 的便携安装包，请前往下载页手动获取。"
                    : $"版本 {release.Version.NormalizedTag} 缺少 SHA-256 校验文件，为保障安全已中止自动更新，请前往下载页手动更新。";
            SetNotice(new AppUpdateNotice(
                Title: IsPackaged ? "请前往 Microsoft Store 更新" : "无法自动更新此版本",
                Message: msg,
                IsError: true,
                SuggestManualDownloadPage: true,
                ReleasePageUrl: release.ReleasePageUrl));
            return false;
        }

        CancellationTokenSource cts;
        lock (stateLock)
        {
            downloadCts?.Cancel();
            downloadCts?.Dispose();
            downloadCts = new CancellationTokenSource();
            cts = downloadCts;
            activeNotice = null;
            readyRelease = null;
            readyPackagePath = null;
            readyPackageSha256 = null;
            readyForStoreInstall = false;
            downloadProgress = new AppUpdateDownloadProgress(
                release.DisplayVersionLabel,
                AppUpdateDownloadStage.Downloading,
                0,
                IsPackaged ? 0 : (release.PackageAsset?.SizeBytes ?? 0),
                IsPackaged ? "正在请求 Microsoft Store 下载更新…" : "准备下载更新包…");
        }
        NotifyDownloadAndStateChanged();

        var progress = new Progress<AppUpdateDownloadProgress>(p =>
        {
            if (disposed) return;
            lock (stateLock)
            {
                downloadProgress = p;
            }
            DownloadStateChanged?.Invoke(p);
            NotifyStateChanged();
        });

        var result = await updateService.DownloadAndVerifyPackageAsync(
            release,
            updatesRootDirectory,
            progress,
            cts.Token).ConfigureAwait(false);

        if (disposed) return false;

        if (result.Succeeded && IsPackaged)
        {
            var readyProg = new AppUpdateDownloadProgress(
                release.DisplayVersionLabel,
                AppUpdateDownloadStage.ReadyToInstall,
                0,
                0,
                "商店更新已下载完成，准备安装",
                ExplicitProgress01: 1.0);
            lock (stateLock)
            {
                downloadProgress = readyProg;
                readyRelease = release;
                readyPackagePath = null;
                readyPackageSha256 = null;
                readyForStoreInstall = true;
                bannerDismissedForSession = false;
            }
            DownloadStateChanged?.Invoke(readyProg);
            NotifyStateChanged();
            PackageReadyToApply?.Invoke(release, "", "");
            return true;
        }

        if (result.Succeeded
            && !string.IsNullOrWhiteSpace(result.PackagePath)
            && !string.IsNullOrWhiteSpace(result.ExpectedSha256))
        {
            var readyProg = new AppUpdateDownloadProgress(
                release.Version.NormalizedTag,
                AppUpdateDownloadStage.ReadyToInstall,
                release.PackageAsset?.SizeBytes ?? 0,
                release.PackageAsset?.SizeBytes ?? 0,
                "校验通过，准备重启更新");
            lock (stateLock)
            {
                downloadProgress = readyProg;
                readyRelease = release;
                readyPackagePath = result.PackagePath;
                readyPackageSha256 = result.ExpectedSha256;
                readyForStoreInstall = false;
                bannerDismissedForSession = false;
            }
            DownloadStateChanged?.Invoke(readyProg);
            NotifyStateChanged();
            PackageReadyToApply?.Invoke(release, result.PackagePath, result.ExpectedSha256);
            return true;
        }

        if (result.Canceled)
        {
            var canceledProg = new AppUpdateDownloadProgress(
                release.DisplayVersionLabel,
                AppUpdateDownloadStage.Canceled,
                0,
                0,
                IsPackaged ? "已取消商店更新下载" : "已取消下载更新");
            lock (stateLock)
            {
                downloadProgress = canceledProg;
            }
            DownloadStateChanged?.Invoke(canceledProg);
            NotifyStateChanged();
            return false;
        }

        string errMsg = result.ErrorMessage ?? "下载或校验更新包失败，请重试或前往下载页手动更新。";
        var failedProg = new AppUpdateDownloadProgress(
            release.DisplayVersionLabel,
            AppUpdateDownloadStage.Failed,
            0,
            0,
            errMsg,
            errMsg);
        lock (stateLock)
        {
            downloadProgress = failedProg;
            activeNotice = new AppUpdateNotice(
                Title: IsPackaged ? "商店更新下载失败" : "更新下载或校验失败",
                Message: errMsg,
                IsError: true,
                SuggestManualDownloadPage: result.SuggestManualDownloadPage,
                ReleasePageUrl: release.ReleasePageUrl);
            bannerDismissedForSession = false;
        }
        DownloadStateChanged?.Invoke(failedProg);
        NotifyStateChanged();
        return false;
    }

    public async Task<AppStoreInstallResult> InstallReadyStoreUpdateAsync(CancellationToken ct = default)
    {
        if (disposed || !IsPackaged)
        {
            return new AppStoreInstallResult(
                Succeeded: false,
                Canceled: false,
                ErrorMessage: "当前环境不支持 Microsoft Store 应用内安装。");
        }

        AppUpdateReleaseInfo? release;
        lock (stateLock)
        {
            if (!readyForStoreInstall || readyRelease is null)
            {
                return new AppStoreInstallResult(
                    Succeeded: false,
                    Canceled: false,
                    ErrorMessage: "尚未下载完成的 Microsoft Store 更新，请先检查并下载更新。");
            }
            release = readyRelease;
            activeNotice = null;
            downloadProgress = new AppUpdateDownloadProgress(
                release.DisplayVersionLabel,
                AppUpdateDownloadStage.Verifying,
                0,
                0,
                "正在交由 Microsoft Store 安装更新…");
        }
        NotifyDownloadAndStateChanged();

        var progress = new Progress<AppUpdateDownloadProgress>(p =>
        {
            if (disposed) return;
            lock (stateLock)
            {
                downloadProgress = p;
            }
            DownloadStateChanged?.Invoke(p);
            NotifyStateChanged();
        });

        var result = await updateService.InstallDownloadedStoreUpdateAsync(progress, ct).ConfigureAwait(false);
        if (disposed)
            return result;

        if (result.Succeeded)
        {
            lock (stateLock)
            {
                readyRelease = null;
                readyForStoreInstall = false;
                availableRelease = null;
                downloadProgress = null;
                activeNotice = new AppUpdateNotice(
                    Title: "商店更新已安装",
                    Message: "Microsoft Store 更新已安装完成，重启应用后生效。",
                    IsError: false,
                    SuggestManualDownloadPage: false,
                    ReleasePageUrl: release.ReleasePageUrl);
                bannerDismissedForSession = false;
            }
            NotifyStateChanged();
            return result;
        }

        if (result.Canceled)
        {
            var readyProg = new AppUpdateDownloadProgress(
                release.DisplayVersionLabel,
                AppUpdateDownloadStage.ReadyToInstall,
                0,
                0,
                "商店更新已下载完成，可随时重启安装",
                ExplicitProgress01: 1.0);
            lock (stateLock)
            {
                downloadProgress = readyProg;
                readyRelease = release;
                readyForStoreInstall = true;
            }
            DownloadStateChanged?.Invoke(readyProg);
            NotifyStateChanged();
            return result;
        }

        string errMsg = result.ErrorMessage ?? "Microsoft Store 安装更新失败，请打开 Microsoft Store 重试。";
        string pageUrl = GetBestReleasePageUrl();
        lock (stateLock)
        {
            readyForStoreInstall = false;
            downloadProgress = null;
            activeNotice = new AppUpdateNotice(
                Title: "商店更新安装失败",
                Message: errMsg,
                IsError: true,
                SuggestManualDownloadPage: result.SuggestStorePage,
                ReleasePageUrl: pageUrl);
            bannerDismissedForSession = false;
        }
        NotifyStateChanged();
        return result;
    }

    public void CancelDownload()
    {
        lock (stateLock)
        {
            try { downloadCts?.Cancel(); }
            catch { /* Ignore already disposed. */ }
        }
    }

    public bool TryLaunchExternalUpdater(out string? errorMessage)
    {
        errorMessage = null;
        AppUpdateReleaseInfo? release;
        string? zipPath;
        string? sha256;
        lock (stateLock)
        {
            release = readyRelease;
            zipPath = readyPackagePath;
            sha256 = readyPackageSha256;
        }

        if (release is null || string.IsNullOrWhiteSpace(zipPath) || string.IsNullOrWhiteSpace(sha256) || !File.Exists(zipPath))
        {
            errorMessage = "未找到已校验的更新安装包，请重新下载。";
            return false;
        }

        if (!PortableUpdateInstaller.ProbeAppDirectoryWritable(appDirectory, out string? permError))
        {
            errorMessage = permError;
            return false;
        }

        try
        {
            string runToken = Guid.NewGuid().ToString("N")[..10];
            var jobConfig = new PortableUpdateJobConfig(
                TargetPid: Environment.ProcessId,
                AppDirectory: appDirectory,
                ZipPath: zipPath,
                ExpectedSha256: sha256,
                TargetVersion: release.Version.NormalizedTag,
                ArchitectureRid: ArchitectureRid,
                StagingDirectory: Path.Combine(updatesRootDirectory, $"staging-{runToken}"),
                BackupDirectory: Path.Combine(updatesRootDirectory, $"backup-{runToken}"),
                ErrorLogPath: Path.Combine(updatesRootDirectory, AppUpdateErrorRecord.FileName),
                RelaunchExeName: AppUpdateConstants.PrimaryExecutableName,
                ReleasePageUrl: release.ReleasePageUrl,
                SkipRelaunch: false);

            var (scriptPath, configPath) = PortableUpdateInstaller.StageExternalUpdaterHelper(updatesRootDirectory, jobConfig);
            var startInfo = PortableUpdateInstaller.BuildExternalUpdaterStartInfo(updatesRootDirectory, scriptPath, configPath);
            using var proc = Process.Start(startInfo);
            if (proc is null)
            {
                errorMessage = "无法启动外部更新助手，请前往下载页手动覆盖更新。";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"启动更新助手失败：{ex.Message}";
            return false;
        }
    }

    public string GetBestReleasePageUrl()
    {
        lock (stateLock)
        {
            return activeNotice?.ReleasePageUrl
                ?? readyRelease?.ReleasePageUrl
                ?? availableRelease?.ReleasePageUrl
                ?? lastCheckResult?.Release?.ReleasePageUrl
                ?? (IsPackaged ? AppUpdateConstants.MicrosoftStoreAppUri : AppUpdateConstants.ReleasesPageUrl);
        }
    }

    private async Task RunStartupCheckAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(StartupCheckDelay, ct).ConfigureAwait(false);
            if (disposed || ct.IsCancellationRequested) return;
            if (isOfflineModeProvider() || !isAutoCheckEnabledProvider()) return;

            var result = await updateService.CheckForUpdatesAsync(
                isOfflineMode: false,
                ignoredVersion: getIgnoredVersionProvider(),
                respectIgnoredVersion: true,
                ct: ct).ConfigureAwait(false);

            if (disposed || ct.IsCancellationRequested) return;

            lock (stateLock)
            {
                if (result.HasActionableUpdate && result.Release is not null)
                {
                    lastCheckResult = result;
                    availableRelease = result.Release;
                    bannerDismissedForSession = false;
                }
                else if (result.Status is AppUpdateCheckStatus.UpToDate or AppUpdateCheckStatus.Ignored)
                {
                    lastCheckResult = result;
                }
            }

            if (result.HasActionableUpdate)
                NotifyStateChanged();
        }
        catch (OperationCanceledException)
        {
            // Normal cancellation on shutdown or offline toggle.
        }
        catch
        {
            // Startup silent check intentionally stays silent on transient errors.
        }
    }

    private void CancelStartupCheck()
    {
        lock (stateLock)
        {
            try { startupCheckCts?.Cancel(); }
            catch { }
        }
    }

    private void CancelManualCheck()
    {
        lock (stateLock)
        {
            try { manualCheckCts?.Cancel(); }
            catch { }
        }
    }

    private void SetNotice(AppUpdateNotice notice)
    {
        lock (stateLock)
        {
            activeNotice = notice;
            bannerDismissedForSession = false;
        }
        NotifyStateChanged();
    }

    private void NotifyDownloadAndStateChanged()
    {
        AppUpdateDownloadProgress? snap;
        lock (stateLock) snap = downloadProgress;
        if (snap is not null)
            DownloadStateChanged?.Invoke(snap);
        NotifyStateChanged();
    }

    private void NotifyStateChanged()
    {
        if (!disposed)
            StateChanged?.Invoke();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lock (stateLock)
        {
            try { startupCheckCts?.Cancel(); } catch { }
            try { manualCheckCts?.Cancel(); } catch { }
            try { downloadCts?.Cancel(); } catch { }
            startupCheckCts?.Dispose();
            manualCheckCts?.Dispose();
            downloadCts?.Dispose();
            startupCheckCts = null;
            manualCheckCts = null;
            downloadCts = null;
        }
        if (ownsService && updateService is IDisposable d)
            d.Dispose();
    }
}
