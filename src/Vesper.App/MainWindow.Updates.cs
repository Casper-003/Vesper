using System.Diagnostics;
using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Vesper.Core;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private AppUpdateCoordinator? updateCoordinator;
    private bool autoCheckUpdates = true;
    private string ignoredUpdateVersion = "";
    private bool syncingUpdateSettings;
    private bool updateApplyInProgress;
    private Action? unsubscribeOfflineModeForUpdates;
    private Func<bool> readOfflineModeForUpdates = static () => false;

    private void InitializeUpdates(ShellPreferences preferences)
    {
        autoCheckUpdates = preferences.AutoCheckUpdates;
        ignoredUpdateVersion = preferences.IgnoredUpdateVersion?.Trim() ?? "";

        syncingUpdateSettings = true;
        try
        {
            SettingsAutoCheckUpdatesSwitch.IsOn = autoCheckUpdates;
        }
        finally
        {
            syncingUpdateSettings = false;
        }

        readOfflineModeForUpdates = ResolveOfflineModeGetterForUpdates();
        updateCoordinator = new AppUpdateCoordinator(
            isOfflineModeProvider: () => readOfflineModeForUpdates(),
            isAutoCheckEnabledProvider: () => autoCheckUpdates,
            getIgnoredVersionProvider: () => ignoredUpdateVersion);

        updateCoordinator.StateChanged += OnUpdateCoordinatorStateChanged;
        updateCoordinator.DownloadStateChanged += OnUpdateDownloadStateChanged;
        updateCoordinator.PackageReadyToApply += OnUpdatePackageReadyToApply;
        unsubscribeOfflineModeForUpdates = SubscribeOfflineModeChangedForUpdates(OnOfflineModeChangedForUpdates);

        SettingsUpdateVersionText.Text = $"当前版本：{updateCoordinator.FormatVersionBadge()}";
        RefreshUpdateUi();

        Closed += (_, _) =>
        {
            unsubscribeOfflineModeForUpdates?.Invoke();
            unsubscribeOfflineModeForUpdates = null;
            if (updateCoordinator is { } coord)
            {
                coord.StateChanged -= OnUpdateCoordinatorStateChanged;
                coord.DownloadStateChanged -= OnUpdateDownloadStateChanged;
                coord.PackageReadyToApply -= OnUpdatePackageReadyToApply;
                coord.Dispose();
                updateCoordinator = null;
            }
        };
    }

    private void StartUpdateChecksAfterLoad()
    {
        if (closed || updateCoordinator is null) return;
        bool skipNetwork = IsIsolatedUiCheck()
            || Environment.GetEnvironmentVariable("VESPER_PAGE_CHECK_PATH") is { Length: > 0 };
        updateCoordinator.InitializeAfterStartup(skipNetworkChecks: skipNetwork);
    }

    private void OnFullscreenSingingVisibilityChangedForUpdates()
    {
        if (closed) return;
        RefreshUpdateBanner();
    }

    internal AppUpdateDownloadProgress? GetActiveAppUpdateDownload()
    {
        var dl = updateCoordinator?.DownloadProgress;
        return dl is { IsActive: true } ? dl : null;
    }

    internal void CancelAppUpdateDownload()
    {
        if (closed) return;
        updateCoordinator?.CancelDownload();
    }

    internal void RetryAppUpdateDownload()
    {
        if (closed || updateCoordinator is null) return;
        _ = updateCoordinator.StartDownloadAndPrepareAsync();
    }

    private void OnOfflineModeChangedForUpdates(bool isOffline)
    {
        if (closed) return;
        updateCoordinator?.OnOfflineModeChanged(isOffline);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!closed) RefreshUpdateUi();
        });
    }

    private void OnUpdateCoordinatorStateChanged()
    {
        if (closed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!closed) RefreshUpdateUi();
        });
    }

    private void OnUpdateDownloadStateChanged(AppUpdateDownloadProgress progress)
    {
        if (closed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closed) return;
            RecordAppUpdateDownloadActivity(progress);
            RefreshBackgroundActivity();
            RefreshUpdateUi();
        });
    }

    private void OnUpdatePackageReadyToApply(AppUpdateReleaseInfo release, string packagePath, string expectedSha256)
    {
        if (closed) return;
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (closed) return;
            // FULLSCREEN SINGING RED LINE: NEVER show dialogs or force exit while singing fullscreen
            // (or while hidden in tray where a confirmation dialog cannot be presented safely).
            if (singingVisible || windowHiddenToTray)
            {
                RefreshUpdateUi();
                return;
            }

            await TryApplyReadyUpdateAsync();
        });
    }

    private void RefreshUpdateUi()
    {
        if (closed || updateCoordinator is null) return;
        RefreshUpdateBanner();
        RefreshUpdateSettingsUi();
    }

    private void RefreshUpdateBanner()
    {
        if (closed || AppUpdateInfoBar is null || updateCoordinator is null) return;

        // FULLSCREEN SINGING RED LINE: never show update banner while fullscreen singing is active.
        if (singingVisible || updateApplyInProgress || IsIsolatedUiCheck())
        {
            AppUpdateInfoBar.IsOpen = false;
            return;
        }

        if (updateCoordinator.ActiveNotice is { } notice)
        {
            AppUpdateInfoBar.Severity = notice.IsError ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
            AppUpdateInfoBar.Title = notice.Title;
            AppUpdateInfoBar.Message = notice.Message;

            if (notice.SuggestManualDownloadPage)
            {
                AppUpdatePrimaryButton.Content = "前往下载页";
                AppUpdatePrimaryButton.Tag = "open-release";
                AppUpdatePrimaryButton.Visibility = Visibility.Visible;
                AppUpdatePrimaryButton.IsEnabled = true;
            }
            else
            {
                AppUpdatePrimaryButton.Visibility = Visibility.Collapsed;
            }

            AppUpdateCancelButton.Visibility = Visibility.Collapsed;
            AppUpdateChangelogButton.Visibility = Visibility.Collapsed;
            AppUpdateIgnoreButton.Visibility = Visibility.Collapsed;
            AppUpdateInfoBar.IsOpen = true;
            return;
        }

        if (updateCoordinator.HasReadyPackage && !updateCoordinator.BannerDismissedForSession)
        {
            string ver = updateCoordinator.AvailableRelease?.Version.NormalizedTag
                ?? updateCoordinator.DownloadProgress?.VersionTag
                ?? "新版本";
            AppUpdateInfoBar.Severity = InfoBarSeverity.Success;
            AppUpdateInfoBar.Title = $"新版本 {ver} 已下载并校验完成";
            AppUpdateInfoBar.Message = "安装包已通过 SHA-256 完整性校验，点击即可安全退出并完成原地更新。";
            AppUpdatePrimaryButton.Content = "立即重启更新";
            AppUpdatePrimaryButton.Tag = "apply-ready";
            AppUpdatePrimaryButton.Visibility = Visibility.Visible;
            AppUpdatePrimaryButton.IsEnabled = !updateApplyInProgress;
            AppUpdateCancelButton.Visibility = Visibility.Collapsed;
            AppUpdateChangelogButton.Content = "查看更新日志";
            AppUpdateChangelogButton.Visibility = Visibility.Visible;
            AppUpdateIgnoreButton.Visibility = Visibility.Collapsed;
            AppUpdateInfoBar.IsOpen = true;
            return;
        }

        if (updateCoordinator.DownloadProgress is { IsActive: true } dl && !updateCoordinator.BannerDismissedForSession)
        {
            AppUpdateInfoBar.Severity = InfoBarSeverity.Informational;
            AppUpdateInfoBar.Title = dl.Stage == AppUpdateDownloadStage.Verifying
                ? $"正在校验更新 {dl.VersionTag}"
                : $"正在下载更新 {dl.VersionTag}";
            AppUpdateInfoBar.Message = dl.StatusText;
            AppUpdatePrimaryButton.Visibility = Visibility.Collapsed;
            AppUpdateCancelButton.Visibility = Visibility.Visible;
            AppUpdateCancelButton.IsEnabled = dl.Stage == AppUpdateDownloadStage.Downloading;
            AppUpdateChangelogButton.Content = "查看更新日志";
            AppUpdateChangelogButton.Visibility = Visibility.Visible;
            AppUpdateIgnoreButton.Visibility = Visibility.Collapsed;
            AppUpdateInfoBar.IsOpen = true;
            return;
        }

        if (updateCoordinator.AvailableRelease is { } release && !updateCoordinator.BannerDismissedForSession)
        {
            AppUpdateInfoBar.Severity = InfoBarSeverity.Informational;
            AppUpdateInfoBar.Title = $"发现新版本 {release.Version.NormalizedTag}";
            AppUpdateInfoBar.Message = release.ReleaseNotesSummary;

            if (!updateCoordinator.IsPackaged && release.CanInPlaceUpdate)
            {
                AppUpdatePrimaryButton.Content = "立即更新";
                AppUpdatePrimaryButton.Tag = "start-download";
                AppUpdatePrimaryButton.Visibility = Visibility.Visible;
                AppUpdatePrimaryButton.IsEnabled = true;
                AppUpdateChangelogButton.Content = "查看更新日志";
                AppUpdateChangelogButton.Visibility = Visibility.Visible;
            }
            else
            {
                AppUpdatePrimaryButton.Content = updateCoordinator.IsPackaged ? "前往商店更新" : "前往下载页";
                AppUpdatePrimaryButton.Tag = "open-release";
                AppUpdatePrimaryButton.Visibility = Visibility.Visible;
                AppUpdatePrimaryButton.IsEnabled = true;
                AppUpdateChangelogButton.Visibility = Visibility.Collapsed;
            }

            AppUpdateCancelButton.Visibility = Visibility.Collapsed;
            AppUpdateIgnoreButton.Visibility = Visibility.Visible;
            AppUpdateInfoBar.IsOpen = true;
            return;
        }

        AppUpdateInfoBar.IsOpen = false;
    }

    private void RefreshUpdateSettingsUi()
    {
        if (closed || updateCoordinator is null || SettingsUpdateVersionText is null) return;

        SettingsUpdateVersionText.Text = $"当前版本：{updateCoordinator.FormatVersionBadge()}";
        bool busy = updateCoordinator.IsChecking || updateCoordinator.IsDownloading || updateApplyInProgress;
        SettingsCheckUpdatesButton.IsEnabled = !busy;
        SettingsCheckUpdatesButton.Content = updateCoordinator.IsChecking ? "正在检查…" : "检查更新";

        var dl = updateCoordinator.DownloadProgress;
        if (dl is { IsActive: true })
        {
            SettingsUpdateProgressPanel.Visibility = Visibility.Visible;
            SettingsUpdateProgressText.Text = dl.Stage == AppUpdateDownloadStage.Verifying
                ? $"正在校验 {dl.VersionTag} 的 SHA-256 摘要…"
                : $"正在下载 {dl.VersionTag} · {dl.StatusText}";
            if (dl.Progress01 is { } p)
            {
                SettingsUpdateProgressBar.IsIndeterminate = false;
                SettingsUpdateProgressBar.Value = Math.Clamp(p * 100.0, 0.0, 100.0);
            }
            else
            {
                SettingsUpdateProgressBar.IsIndeterminate = true;
            }
            SettingsInstallUpdateButton.Visibility = Visibility.Collapsed;
            SettingsCancelUpdateButton.Visibility = Visibility.Visible;
            SettingsCancelUpdateButton.IsEnabled = dl.Stage == AppUpdateDownloadStage.Downloading;
            SettingsOpenReleasePageButton.Content = "查看更新日志";
            SettingsOpenReleasePageButton.Visibility = Visibility.Visible;
            SettingsUpdateStatusText.Text = dl.StatusText;
            SettingsUpdateNoticeBar.IsOpen = false;
            return;
        }

        SettingsUpdateProgressPanel.Visibility = Visibility.Collapsed;
        SettingsCancelUpdateButton.Visibility = Visibility.Collapsed;

        if (updateCoordinator.ActiveNotice is { } notice)
        {
            SettingsUpdateNoticeBar.Severity = notice.IsError ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
            SettingsUpdateNoticeBar.Title = notice.Title;
            SettingsUpdateNoticeBar.Message = notice.Message;
            SettingsUpdateNoticeBar.IsOpen = true;
            SettingsUpdateStatusText.Text = notice.Message;
            SettingsInstallUpdateButton.Visibility = Visibility.Collapsed;
            SettingsOpenReleasePageButton.Content = "前往下载页";
            SettingsOpenReleasePageButton.Visibility = notice.SuggestManualDownloadPage ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        if (updateCoordinator.HasReadyPackage)
        {
            string ver = updateCoordinator.AvailableRelease?.Version.NormalizedTag ?? "新版本";
            SettingsInstallUpdateButton.Content = "立即重启更新";
            SettingsInstallUpdateButton.Tag = "apply-ready";
            SettingsInstallUpdateButton.Visibility = Visibility.Visible;
            SettingsInstallUpdateButton.IsEnabled = !updateApplyInProgress;
            SettingsOpenReleasePageButton.Content = "查看更新日志";
            SettingsOpenReleasePageButton.Visibility = Visibility.Visible;
            SettingsUpdateStatusText.Text = $"新版本 {ver} 已通过 SHA-256 校验，随时可以重启应用更新。";
            SettingsUpdateNoticeBar.IsOpen = false;
            return;
        }

        var lastCheck = updateCoordinator.LastCheckResult;
        if (lastCheck is null)
        {
            SettingsUpdateNoticeBar.IsOpen = false;
            SettingsInstallUpdateButton.Visibility = Visibility.Collapsed;
            SettingsOpenReleasePageButton.Visibility = Visibility.Collapsed;
            SettingsUpdateStatusText.Text = updateCoordinator.IsPackaged
                ? "当前为 Microsoft Store 打包版，更新将由商店渠道管理。"
                : "点击「检查更新」可立即获取最新正式版信息。";
            return;
        }

        switch (lastCheck.Status)
        {
            case AppUpdateCheckStatus.SkippedOffline:
                SettingsUpdateNoticeBar.Severity = InfoBarSeverity.Warning;
                SettingsUpdateNoticeBar.Title = "离线模式已开启";
                SettingsUpdateNoticeBar.Message = AppUpdateConstants.OfflineModeBlockedMessage;
                SettingsUpdateNoticeBar.IsOpen = true;
                SettingsUpdateStatusText.Text = AppUpdateConstants.OfflineModeBlockedMessage;
                SettingsInstallUpdateButton.Visibility = Visibility.Collapsed;
                SettingsOpenReleasePageButton.Visibility = Visibility.Collapsed;
                break;

            case AppUpdateCheckStatus.UpToDate:
                SettingsUpdateNoticeBar.IsOpen = false;
                SettingsUpdateStatusText.Text = lastCheck.Message ?? $"已是最新版本（{updateCoordinator.CurrentVersion.NormalizedTag}）";
                SettingsInstallUpdateButton.Visibility = Visibility.Collapsed;
                SettingsOpenReleasePageButton.Visibility = Visibility.Collapsed;
                break;

            case AppUpdateCheckStatus.UpdateAvailable when lastCheck.Release is { } release:
                SettingsUpdateNoticeBar.IsOpen = false;
                SettingsUpdateStatusText.Text = $"发现新版本 {release.Version.NormalizedTag}：{release.ReleaseNotesSummary}";
                if (!updateCoordinator.IsPackaged && release.CanInPlaceUpdate)
                {
                    SettingsInstallUpdateButton.Content = "立即更新";
                    SettingsInstallUpdateButton.Tag = "start-download";
                    SettingsInstallUpdateButton.Visibility = Visibility.Visible;
                    SettingsInstallUpdateButton.IsEnabled = true;
                    SettingsOpenReleasePageButton.Content = "查看更新日志";
                    SettingsOpenReleasePageButton.Visibility = Visibility.Visible;
                }
                else
                {
                    SettingsInstallUpdateButton.Content = updateCoordinator.IsPackaged ? "前往商店更新" : "前往下载页";
                    SettingsInstallUpdateButton.Tag = "open-release";
                    SettingsInstallUpdateButton.Visibility = Visibility.Visible;
                    SettingsInstallUpdateButton.IsEnabled = true;
                    SettingsOpenReleasePageButton.Visibility = Visibility.Collapsed;
                }
                break;

            case AppUpdateCheckStatus.Ignored when lastCheck.Release is { } ignoredRelease:
                SettingsUpdateNoticeBar.IsOpen = false;
                SettingsUpdateStatusText.Text = $"已忽略版本 {ignoredRelease.Version.NormalizedTag}（点击「检查更新」可重新获取）。";
                SettingsInstallUpdateButton.Visibility = Visibility.Collapsed;
                SettingsOpenReleasePageButton.Content = "查看更新日志";
                SettingsOpenReleasePageButton.Visibility = Visibility.Visible;
                break;

            case AppUpdateCheckStatus.UnsupportedInCurrentMode:
                SettingsUpdateNoticeBar.IsOpen = false;
                SettingsUpdateStatusText.Text = lastCheck.Message ?? "当前为 Microsoft Store 打包版，更新将由商店渠道管理。";
                SettingsInstallUpdateButton.Visibility = Visibility.Collapsed;
                SettingsOpenReleasePageButton.Visibility = Visibility.Collapsed;
                break;

            default:
                SettingsUpdateNoticeBar.Severity = InfoBarSeverity.Warning;
                SettingsUpdateNoticeBar.Title = "检查更新失败";
                SettingsUpdateNoticeBar.Message = lastCheck.Message ?? "无法连接到更新服务器，请稍后重试。";
                SettingsUpdateNoticeBar.IsOpen = true;
                SettingsUpdateStatusText.Text = string.IsNullOrWhiteSpace(lastCheck.ErrorDetail)
                    ? (lastCheck.Message ?? "检查更新失败")
                    : $"{lastCheck.Message}（{lastCheck.ErrorDetail}）";
                SettingsInstallUpdateButton.Visibility = Visibility.Collapsed;
                SettingsOpenReleasePageButton.Content = "前往下载页";
                SettingsOpenReleasePageButton.Visibility = Visibility.Visible;
                break;
        }
    }

    private void OnSettingsAutoCheckUpdatesToggled(object sender, RoutedEventArgs e)
    {
        if (!ready || syncingUpdateSettings) return;
        autoCheckUpdates = SettingsAutoCheckUpdatesSwitch.IsOn;
        SavePreferences();
    }

    private async void OnSettingsCheckUpdatesClicked(object sender, RoutedEventArgs e)
    {
        if (closed || updateCoordinator is null) return;
        await updateCoordinator.CheckManuallyAsync();
    }

    private async void OnAppUpdatePrimaryClicked(object sender, RoutedEventArgs e)
    {
        if (closed || updateCoordinator is null) return;
        string action = (sender as FrameworkElement)?.Tag as string ?? "";

        if (string.Equals(action, "open-release", StringComparison.Ordinal))
        {
            OpenExternalUpdateUrl(updateCoordinator.GetBestReleasePageUrl());
            return;
        }

        if (string.Equals(action, "apply-ready", StringComparison.Ordinal) || updateCoordinator.HasReadyPackage)
        {
            await TryApplyReadyUpdateAsync();
            return;
        }

        await updateCoordinator.StartDownloadAndPrepareAsync();
    }

    private void OnAppUpdateCancelClicked(object sender, RoutedEventArgs e)
    {
        if (closed) return;
        updateCoordinator?.CancelDownload();
    }

    private void OnAppUpdateChangelogClicked(object sender, RoutedEventArgs e)
    {
        if (closed || updateCoordinator is null) return;
        OpenExternalUpdateUrl(updateCoordinator.GetBestReleasePageUrl());
    }

    private void OnAppUpdateIgnoreClicked(object sender, RoutedEventArgs e)
    {
        if (closed || updateCoordinator is null) return;
        if (updateCoordinator.IgnoreCurrentRelease() is { Length: > 0 } ignoredTag)
        {
            ignoredUpdateVersion = ignoredTag;
            SavePreferences();
        }
    }

    private void OnAppUpdateBannerClosed(InfoBar sender, object args)
    {
        if (closed || singingVisible) return;
        updateCoordinator?.DismissBannerForSession();
    }

    private void OnSettingsUpdateNoticeClosed(InfoBar sender, object args)
    {
        if (closed) return;
        updateCoordinator?.ClearNotice();
    }

    private async Task TryApplyReadyUpdateAsync()
    {
        if (closed || updateApplyInProgress || updateCoordinator is null || !updateCoordinator.HasReadyPackage)
            return;

        // FULLSCREEN SINGING RED LINE: never show dialogs or auto-exit while fullscreen singing.
        if (singingVisible)
            return;

        string targetVersion = updateCoordinator.AvailableRelease?.Version.NormalizedTag
            ?? updateCoordinator.DownloadProgress?.VersionTag
            ?? "新版本";

        var activeActivities = CollectActiveActivitiesBeforeUpdate();
        if (activeActivities.Count > 0 && Root.XamlRoot is not null)
        {
            string summary = string.Join("、", activeActivities);
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = "确认退出并更新？",
                Content = $"当前正在进行：{summary}。\n立即更新将安全停止音频与后台任务，退出程序并原地升级至 {targetVersion}（个人曲库、设置与目录内自建文件将被完整保留）。",
                PrimaryButtonText = "停止并立即更新",
                CloseButtonText = "稍后再说",
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return;

            // Re-check fullscreen singing red line after dialog completes.
            if (closed || singingVisible)
                return;
        }

        updateApplyInProgress = true;
        RefreshUpdateUi();
        Root.IsHitTestVisible = false;

        try
        {
            CloseLibraryEnrichment();
            await viewModel.FlushBackgroundMetadataAsync();
            await viewModel.FlushQueueAsync();
            SavePreferences();

            if (!updateCoordinator.TryLaunchExternalUpdater(out string? launchError))
            {
                Root.IsHitTestVisible = true;
                updateApplyInProgress = false;
                StartLibraryEnrichment();
                updateCoordinator.ReportApplyFailure(
                    "无法启动更新助手",
                    launchError ?? "请前往下载页手动下载覆盖更新。",
                    suggestManualDownloadPage: true);
                return;
            }

            // Bypass minimize-to-tray interception and cleanly release WASAPI, WebView2, worker process, and tray icon.
            trayExitRequested = true;
            windowHiddenToTray = false;
            queueCloseApproved = true;

            try { monitoring?.Dispose(); } catch { }
            try { singing?.Dispose(); } catch { }
            try { singingView?.Dispose(); } catch { }
            try { preview?.Dispose(); } catch { }
            try { separationCoordinator?.Dispose(); } catch { }
            try { DisposeTrayIcon(); } catch { }

            Close();
        }
        catch (Exception ex)
        {
            Root.IsHitTestVisible = true;
            updateApplyInProgress = false;
            StartLibraryEnrichment();
            viewModel.ReportProblem($"准备应用更新失败：{ex.Message}");
            RefreshUpdateUi();
        }
    }

    private List<string> CollectActiveActivitiesBeforeUpdate()
    {
        var active = new List<string>();
        bool hasSinging = viewModel.Queue.Current is not null
            && (viewModel.Queue.State == PlaybackState.Playing || singing?.WaitingForSeparation == true);
        if (hasSinging)
            active.Add("后台演唱播放");

        bool hasPreview = preview?.SongId is not null
            && preview.Playback.State == Windows.Media.Playback.MediaPlaybackState.Playing
            && !preview.Ended;
        if (hasPreview)
            active.Add("试听预览");

        if (monitoring?.IsMonitoringActive == true || monitoring?.IsStarting == true)
            active.Add("麦克风耳返／试麦");

        if ((separationCoordinator?.GetActiveJobsSnapshot().Count ?? 0) > 0)
            active.Add("AI 伴奏分离");

        if ((separationCoordinator?.GetActiveModelDownloads().Count ?? 0) > 0)
            active.Add("AI 模型下载");

        if (cacheMigrationBusy)
            active.Add("缓存迁移");

        return active;
    }

    private void OpenExternalUpdateUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            uri = new Uri(AppUpdateConstants.ReleasesPageUrl);

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            viewModel.ReportProblem($"无法打开浏览器：{ex.Message}");
        }
    }

    private Func<bool> ResolveOfflineModeGetterForUpdates()
    {
        var prop = typeof(MainWindow).GetProperty(
            "IsOfflineMode",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (prop?.PropertyType == typeof(bool))
            return () => prop.GetValue(this) is true;

        return static () => false;
    }

    private Action? SubscribeOfflineModeChangedForUpdates(Action<bool> handler)
    {
        var ev = typeof(MainWindow).GetEvent(
            "OfflineModeChanged",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (ev?.EventHandlerType == typeof(Action<bool>))
        {
            ev.AddEventHandler(this, handler);
            return () => ev.RemoveEventHandler(this, handler);
        }

        return null;
    }
}
