using System.Diagnostics;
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

        updateCoordinator = new AppUpdateCoordinator(
            isOfflineModeProvider: () => IsOfflineMode,
            isAutoCheckEnabledProvider: () => autoCheckUpdates,
            getIgnoredVersionProvider: () => ignoredUpdateVersion,
            dispatcherQueue: DispatcherQueue,
            windowHandleProvider: () => closed ? 0 : Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id));

        updateCoordinator.StateChanged += OnUpdateCoordinatorStateChanged;
        updateCoordinator.DownloadStateChanged += OnUpdateDownloadStateChanged;
        updateCoordinator.PackageReadyToApply += OnUpdatePackageReadyToApply;
        OfflineModeChanged += OnOfflineModeChangedForUpdates;

        SettingsUpdateVersionText.Text = $"当前版本：{updateCoordinator.FormatVersionBadge()}";
        RefreshUpdateUi();

        Closed += (_, _) =>
        {
            OfflineModeChanged -= OnOfflineModeChangedForUpdates;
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
        RefreshBackgroundActivity();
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
        RefreshUpdateSettingsUi();
        RefreshBackgroundActivity();
    }

    internal ActivityUpdateCardState? BuildActivityUpdateCardState()
    {
        if (closed || updateCoordinator is null || updateApplyInProgress || IsIsolatedUiCheck())
            return null;

        // While actively downloading/verifying, the active AppUpdateDownload task row already displays progress.
        if (updateCoordinator.DownloadProgress is { IsActive: true })
            return null;

        if (updateCoordinator.ActiveNotice is { } notice)
        {
            return new ActivityUpdateCardState(
                Title: notice.Title,
                Message: notice.Message,
                Glyph: notice.IsError ? "\uE7BA" : "\uE777",
                IsError: notice.IsError,
                IsReady: false,
                PrimaryActionText: notice.SuggestManualDownloadPage
                    ? (updateCoordinator.IsPackaged ? "打开 Microsoft Store" : "前往下载页")
                    : "",
                PrimaryActionTag: "open-release",
                ShowPrimaryAction: notice.SuggestManualDownloadPage,
                ShowChangelogAction: false,
                ShowIgnoreAction: false,
                ShowDismissAction: true,
                SlotLabel: notice.IsError ? "更新异常" : "更新提示",
                SlotTooltip: $"{notice.Title}\n{notice.Message}");
        }

        if (updateCoordinator.HasReadyPackage && !updateCoordinator.BannerDismissedForSession)
        {
            if (updateCoordinator.IsPackaged)
            {
                return new ActivityUpdateCardState(
                    Title: "商店更新已就绪",
                    Message: "已通过 Microsoft Store 下载完成，点击安全退出并完成增量更新。",
                    Glyph: "\uE73E",
                    IsError: false,
                    IsReady: true,
                    PrimaryActionText: "立即重启更新",
                    PrimaryActionTag: "apply-ready",
                    ShowPrimaryAction: !singingVisible,
                    ShowChangelogAction: false,
                    ShowIgnoreAction: false,
                    ShowDismissAction: true,
                    SlotLabel: "重启更新",
                    SlotTooltip: "Microsoft Store 更新已下载完成，点击重启更新。");
            }

            string ver = updateCoordinator.AvailableRelease?.Version.NormalizedTag
                ?? updateCoordinator.DownloadProgress?.VersionTag
                ?? "新版本";
            return new ActivityUpdateCardState(
                Title: $"新版本 {ver} 已就绪",
                Message: "已通过 SHA-256 校验，点击安全退出并完成原地更新。",
                Glyph: "\uE73E",
                IsError: false,
                IsReady: true,
                PrimaryActionText: "立即重启更新",
                PrimaryActionTag: "apply-ready",
                ShowPrimaryAction: !singingVisible,
                ShowChangelogAction: true,
                ShowIgnoreAction: false,
                ShowDismissAction: true,
                SlotLabel: "重启更新",
                SlotTooltip: $"新版本 {ver} 已下载并校验完成，点击重启更新。");
        }

        if (updateCoordinator.AvailableRelease is { } release && !updateCoordinator.BannerDismissedForSession)
        {
            if (updateCoordinator.IsPackaged)
            {
                bool canInApp = release.CanInPlaceUpdate;
                return new ActivityUpdateCardState(
                    Title: release.IsMandatory ? "发现重要商店更新" : "发现商店新版本",
                    Message: release.ReleaseNotesSummary,
                    Glyph: "\uE777",
                    IsError: false,
                    IsReady: false,
                    PrimaryActionText: canInApp ? "立即更新" : "打开 Microsoft Store",
                    PrimaryActionTag: canInApp ? "start-download" : "open-release",
                    ShowPrimaryAction: true,
                    ShowChangelogAction: false,
                    ShowIgnoreAction: false,
                    ShowDismissAction: true,
                    SlotLabel: "商店更新",
                    SlotTooltip: "Microsoft Store 有可用更新，点击左下角查看并更新。");
            }

            bool canInPlace = release.CanInPlaceUpdate;
            string primaryText = canInPlace ? "立即更新" : "前往下载页";
            string primaryTag = canInPlace ? "start-download" : "open-release";

            return new ActivityUpdateCardState(
                Title: $"发现新版本 {release.Version.NormalizedTag}",
                Message: release.ReleaseNotesSummary,
                Glyph: "\uE777",
                IsError: false,
                IsReady: false,
                PrimaryActionText: primaryText,
                PrimaryActionTag: primaryTag,
                ShowPrimaryAction: true,
                ShowChangelogAction: canInPlace,
                ShowIgnoreAction: true,
                ShowDismissAction: true,
                SlotLabel: $"新版 {release.Version.NormalizedTag}",
                SlotTooltip: $"发现新版本 {release.Version.NormalizedTag}，点击左下角查看并更新。");
        }

        return null;
    }

    private void RefreshUpdateSettingsUi()
    {
        if (closed || updateCoordinator is null || SettingsUpdateVersionText is null) return;

        try
        {
            SettingsUpdateVersionText.Text = $"当前版本：{updateCoordinator.FormatVersionBadge()}";
            bool busy = updateCoordinator.IsChecking || updateCoordinator.IsDownloading || updateApplyInProgress;
            SettingsCheckUpdatesButton.IsEnabled = !busy;
            SettingsCheckUpdatesButton.Content = updateCoordinator.IsChecking ? "正在检查…" : "检查更新";

            var dl = updateCoordinator.DownloadProgress;
            if (dl is { IsActive: true })
            {
                SettingsUpdateProgressPanel.Visibility = Visibility.Visible;
                SettingsUpdateProgressText.Text = dl.Stage == AppUpdateDownloadStage.Verifying
                    ? (updateCoordinator.IsPackaged
                        ? "正在由 Microsoft Store 安装更新…"
                        : $"正在校验 {dl.VersionTag} 的 SHA-256 摘要…")
                    : (updateCoordinator.IsPackaged
                        ? $"正在从 Microsoft Store 下载更新 · {dl.StatusText}"
                        : $"正在下载 {dl.VersionTag} · {dl.StatusText}");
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
                if (updateCoordinator.IsPackaged)
                {
                    SettingsOpenReleasePageButton.Visibility = Visibility.Collapsed;
                }
                else
                {
                    SettingsOpenReleasePageButton.Content = "查看更新日志";
                    SettingsOpenReleasePageButton.Visibility = Visibility.Visible;
                }
                SettingsUpdateStatusText.Text = dl.StatusText;
                SettingsUpdateStatusText.Visibility = Visibility.Visible;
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
                SettingsUpdateStatusText.Text = "";
                SettingsUpdateStatusText.Visibility = Visibility.Collapsed;
                SettingsInstallUpdateButton.Visibility = Visibility.Collapsed;
                SettingsOpenReleasePageButton.Content = updateCoordinator.IsPackaged ? "打开 Microsoft Store" : "前往下载页";
                SettingsOpenReleasePageButton.Visibility = notice.SuggestManualDownloadPage ? Visibility.Visible : Visibility.Collapsed;
                return;
            }

            if (updateCoordinator.HasReadyPackage)
            {
                SettingsInstallUpdateButton.Content = "立即重启更新";
                SettingsInstallUpdateButton.Tag = "apply-ready";
                SettingsInstallUpdateButton.Visibility = Visibility.Visible;
                SettingsInstallUpdateButton.IsEnabled = !updateApplyInProgress;
                if (updateCoordinator.IsPackaged)
                {
                    SettingsOpenReleasePageButton.Content = "打开 Microsoft Store";
                    SettingsOpenReleasePageButton.Visibility = Visibility.Visible;
                    SettingsUpdateStatusText.Text = "Microsoft Store 更新已下载完成，随时可以安全退出并完成增量更新。";
                }
                else
                {
                    string ver = updateCoordinator.AvailableRelease?.Version.NormalizedTag ?? "新版本";
                    SettingsOpenReleasePageButton.Content = "查看更新日志";
                    SettingsOpenReleasePageButton.Visibility = Visibility.Visible;
                    SettingsUpdateStatusText.Text = $"新版本 {ver} 已通过 SHA-256 校验，随时可以重启应用更新。";
                }
                SettingsUpdateStatusText.Visibility = Visibility.Visible;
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
                    ? "点击「检查更新」可通过 Microsoft Store 检查并应用增量更新。"
                    : "点击「检查更新」可立即获取最新正式版信息。";
                SettingsUpdateStatusText.Visibility = Visibility.Visible;
                return;
            }

            switch (lastCheck.Status)
            {
                case AppUpdateCheckStatus.SkippedOffline:
                    SettingsUpdateNoticeBar.Severity = InfoBarSeverity.Warning;
                    SettingsUpdateNoticeBar.Title = "离线模式已开启";
                    SettingsUpdateNoticeBar.Message = AppUpdateConstants.OfflineModeBlockedMessage;
                    SettingsUpdateNoticeBar.IsOpen = true;
                    SettingsUpdateStatusText.Text = "";
                    SettingsUpdateStatusText.Visibility = Visibility.Collapsed;
                    SettingsInstallUpdateButton.Visibility = Visibility.Collapsed;
                    SettingsOpenReleasePageButton.Visibility = Visibility.Collapsed;
                    break;

                case AppUpdateCheckStatus.UpToDate:
                    SettingsUpdateNoticeBar.IsOpen = false;
                    SettingsUpdateStatusText.Text = lastCheck.Message ?? $"已是最新版本（{updateCoordinator.CurrentVersion.NormalizedTag}）";
                    SettingsUpdateStatusText.Visibility = Visibility.Visible;
                    SettingsInstallUpdateButton.Visibility = Visibility.Collapsed;
                    SettingsOpenReleasePageButton.Visibility = Visibility.Collapsed;
                    break;

                case AppUpdateCheckStatus.UpdateAvailable when lastCheck.Release is { } release:
                    SettingsUpdateNoticeBar.IsOpen = false;
                    SettingsUpdateStatusText.Visibility = Visibility.Visible;
                    if (updateCoordinator.IsPackaged)
                    {
                        SettingsUpdateStatusText.Text = release.ReleaseNotesSummary;
                        if (release.CanInPlaceUpdate)
                        {
                            SettingsInstallUpdateButton.Content = "立即更新";
                            SettingsInstallUpdateButton.Tag = "start-download";
                            SettingsInstallUpdateButton.Visibility = Visibility.Visible;
                            SettingsInstallUpdateButton.IsEnabled = true;
                            SettingsOpenReleasePageButton.Content = "打开 Microsoft Store";
                            SettingsOpenReleasePageButton.Visibility = Visibility.Visible;
                        }
                        else
                        {
                            SettingsInstallUpdateButton.Content = "打开 Microsoft Store";
                            SettingsInstallUpdateButton.Tag = "open-release";
                            SettingsInstallUpdateButton.Visibility = Visibility.Visible;
                            SettingsInstallUpdateButton.IsEnabled = true;
                            SettingsOpenReleasePageButton.Visibility = Visibility.Collapsed;
                        }
                    }
                    else
                    {
                        SettingsUpdateStatusText.Text = $"发现新版本 {release.Version.NormalizedTag}：{release.ReleaseNotesSummary}";
                        if (release.CanInPlaceUpdate)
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
                            SettingsInstallUpdateButton.Content = "前往下载页";
                            SettingsInstallUpdateButton.Tag = "open-release";
                            SettingsInstallUpdateButton.Visibility = Visibility.Visible;
                            SettingsInstallUpdateButton.IsEnabled = true;
                            SettingsOpenReleasePageButton.Visibility = Visibility.Collapsed;
                        }
                    }
                    break;

                case AppUpdateCheckStatus.Ignored when lastCheck.Release is { } ignoredRelease:
                    SettingsUpdateNoticeBar.IsOpen = false;
                    SettingsUpdateStatusText.Text = $"已忽略版本 {ignoredRelease.Version.NormalizedTag}（点击「检查更新」可重新获取）。";
                    SettingsUpdateStatusText.Visibility = Visibility.Visible;
                    SettingsInstallUpdateButton.Visibility = Visibility.Collapsed;
                    SettingsOpenReleasePageButton.Content = "查看更新日志";
                    SettingsOpenReleasePageButton.Visibility = Visibility.Visible;
                    break;

                case AppUpdateCheckStatus.UnsupportedInCurrentMode:
                    SettingsUpdateNoticeBar.IsOpen = false;
                    SettingsUpdateStatusText.Text = string.IsNullOrWhiteSpace(lastCheck.ErrorDetail)
                        ? (lastCheck.Message ?? "当前通过 Microsoft Store 分发与更新。")
                        : $"{lastCheck.Message ?? "当前通过 Microsoft Store 分发与更新。"}（{lastCheck.ErrorDetail}）";
                    SettingsUpdateStatusText.Visibility = Visibility.Visible;
                    SettingsInstallUpdateButton.Visibility = Visibility.Collapsed;
                    SettingsOpenReleasePageButton.Content = "打开 Microsoft Store";
                    SettingsOpenReleasePageButton.Visibility = updateCoordinator.IsPackaged ? Visibility.Visible : Visibility.Collapsed;
                    break;

                default:
                    string failedBaseMsg = lastCheck.Message ?? "无法连接到更新服务器，请稍后重试。";
                    SettingsUpdateNoticeBar.Severity = InfoBarSeverity.Warning;
                    SettingsUpdateNoticeBar.Title = "检查更新失败";
                    SettingsUpdateNoticeBar.Message = string.IsNullOrWhiteSpace(lastCheck.ErrorDetail)
                        ? failedBaseMsg
                        : $"{failedBaseMsg}（{lastCheck.ErrorDetail}）";
                    SettingsUpdateNoticeBar.IsOpen = true;
                    SettingsUpdateStatusText.Text = "";
                    SettingsUpdateStatusText.Visibility = Visibility.Collapsed;
                    SettingsInstallUpdateButton.Visibility = Visibility.Collapsed;
                    SettingsOpenReleasePageButton.Content = updateCoordinator.IsPackaged ? "打开 Microsoft Store" : "前往下载页";
                    SettingsOpenReleasePageButton.Visibility = Visibility.Visible;
                    break;
            }
        }
        finally
        {
            RefreshSettingsHeroSummary();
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
            if (activityFlyoutOpen) ActivityFlyout.Hide();
            OpenExternalUpdateUrl(updateCoordinator.GetBestReleasePageUrl());
            return;
        }

        if (string.Equals(action, "apply-ready", StringComparison.Ordinal) || updateCoordinator.HasReadyPackage)
        {
            if (activityFlyoutOpen) ActivityFlyout.Hide();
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
        if (activityFlyoutOpen) ActivityFlyout.Hide();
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

    private void OnActivityUpdateDismissClicked(object sender, RoutedEventArgs e)
    {
        if (closed) return;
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

        string targetVersion = updateCoordinator.AvailableRelease?.DisplayVersionLabel
            ?? updateCoordinator.DownloadProgress?.VersionTag
            ?? "新版本";

        var activeActivities = CollectActiveActivitiesBeforeUpdate();
        if (activeActivities.Count > 0 && Root.XamlRoot is not null)
        {
            string summary = string.Join("、", activeActivities);
            string dialogContent = updateCoordinator.IsPackaged
                ? $"当前正在进行：{summary}。\n立即更新将安全停止音频与后台任务，并交由 Microsoft Store 完成增量安装与重启（个人曲库与设置将被完整保留）。"
                : $"当前正在进行：{summary}。\n立即更新将安全停止音频与后台任务，退出程序并原地升级至 {targetVersion}（个人曲库、设置与目录内自建文件将被完整保留）。";
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = "确认退出并更新？",
                Content = dialogContent,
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

            if (updateCoordinator.IsPackaged)
            {
                // Reversibly stop active playback, mic monitoring, and separation so canceling the OS Store prompt
                // leaves the app cleanly usable without permanently disposing window-owned controllers.
                try { preview?.Close(); } catch { }
                try { singing?.Playback.Pause(); } catch { }
                if (monitoring?.IsMonitoringActive == true || monitoring?.IsStarting == true)
                {
                    try { await monitoring.SetMonitoringEnabledAsync(false); } catch { }
                }
                if (separationCoordinator is not null)
                {
                    try { await separationCoordinator.CancelAllJobsAsync(); } catch { }
                }

                // Allow OS-initiated shutdown during Store deployment without minimize-to-tray interception.
                trayExitRequested = true;
                windowHiddenToTray = false;
                queueCloseApproved = true;

                await updateCoordinator.InstallReadyStoreUpdateAsync();

                if (!closed)
                {
                    trayExitRequested = false;
                    queueCloseApproved = false;
                    Root.IsHitTestVisible = true;
                    updateApplyInProgress = false;
                    StartLibraryEnrichment();
                    RefreshUpdateUi();
                }
                return;
            }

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
        if (!AppUpdateConstants.TryNormalizeAllowedExternalUpdateUri(url, out var uri))
            uri = AppUpdateConstants.ResolveFallbackExternalUpdateUri(updateCoordinator?.IsPackaged == true);

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            if (string.Equals(uri.Scheme, "ms-windows-store", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(AppUpdateConstants.MicrosoftStoreWebUrl) { UseShellExecute = true });
                    return;
                }
                catch
                {
                    // Fall through to report original error.
                }
            }
            viewModel.ReportProblem($"无法打开外部商店或浏览器页面：{ex.Message}");
        }
    }
}
