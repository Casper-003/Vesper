using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Vesper.Core;

namespace Vesper.App;

public sealed partial class MainWindow
{
    internal const string SettingsGeneralPageKey = "设置:General";
    internal const string SettingsLibraryPageKey = "设置:Library";
    internal const string SettingsSingingPageKey = "设置:Singing";
    internal const string SettingsAudioAiPageKey = "设置:AudioAi";
    internal const string SettingsStoragePageKey = "设置:Storage";
    internal const string SettingsAboutPageKey = "设置:About";

    internal static bool IsSettingsSubpageKey(string? key) =>
        key is not null && key.StartsWith("设置:", StringComparison.Ordinal);

    private static string ResolveSettingsRouteKey(string? categoryOrRoute) => categoryOrRoute switch
    {
        "General" or SettingsGeneralPageKey => SettingsGeneralPageKey,
        "Library" or SettingsLibraryPageKey => SettingsLibraryPageKey,
        "Singing" or SettingsSingingPageKey => SettingsSingingPageKey,
        "AudioAi" or SettingsAudioAiPageKey => SettingsAudioAiPageKey,
        "Storage" or SettingsStoragePageKey => SettingsStoragePageKey,
        "About" or SettingsAboutPageKey => SettingsAboutPageKey,
        _ => "设置"
    };

    private FrameworkElement? ResolveSettingsSubpageContent(string key) => key switch
    {
        SettingsGeneralPageKey => SettingsGeneralPage,
        SettingsLibraryPageKey => SettingsLibraryPage,
        SettingsSingingPageKey => SettingsSingingPage,
        SettingsAudioAiPageKey => SettingsAudioAiPage,
        SettingsStoragePageKey => SettingsStoragePage,
        SettingsAboutPageKey => SettingsAboutPage,
        _ => null
    };

    internal void OpenSettingsSubpage(string categoryOrRoute)
    {
        if (closed) return;
        string routeKey = ResolveSettingsRouteKey(categoryOrRoute);
        if (routeKey == "设置")
        {
            ReturnToSettingsRoot();
            return;
        }
        if (ResolveSettingsSubpageContent(routeKey) is ScrollViewer scroller)
            scroller.ChangeView(null, 0, null, disableAnimation: true);
        NavigateShell(new ShellNavigationRequest(routeKey, this));
    }

    internal void ReturnToSettingsRoot()
    {
        if (closed) return;
        if (ContentFrame.BackStack.LastOrDefault()?.Parameter is ShellNavigationRequest { Key: "设置" })
            GoShellBack();
        else
            NavigateShell(new ShellNavigationRequest("设置", this));
    }

    private void OnSettingsNavCardClicked(object sender, RoutedEventArgs e)
    {
        if (closed) return;
        if ((sender as FrameworkElement)?.Tag is string tag && !string.IsNullOrWhiteSpace(tag))
            OpenSettingsSubpage(tag);
    }

    private void OnSettingsBreadcrumbRootClicked(object sender, RoutedEventArgs e) =>
        ReturnToSettingsRoot();

    private void OnNavigationItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (!ready || changingSelection || closed) return;
        if (args.IsSettingsInvoked && IsSettingsSubpageKey((ContentFrame.Content as ShellPage)?.PageKey))
            ReturnToSettingsRoot();
    }

    private void RefreshSettingsHeroSummary()
    {
        if (closed || SettingsHeroVersionText is null || SettingsHeroAudioStatusText is null || SettingsHeroUpdateStatusText is null)
            return;

        string arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "ARM64" : "x64";
        string channel = updateCoordinator?.IsPackaged == true ? "商店版" : "便携版";
        SettingsHeroVersionText.Text = $"{GetAppDisplayVersion()} · {arch} · {channel}";

        if (monitoring is not null)
        {
            string modeLabel = monitoring.SelectedMode == MonitoringMode.Exclusive
                ? "WASAPI 独占混音" : "WASAPI 共享低延迟";
            SettingsHeroAudioStatusText.Text = monitoring.IsMonitoringActive
                ? $"耳返开启 · {modeLabel}"
                : modeLabel;
        }

        if (offlineMode)
        {
            SettingsHeroUpdateStatusText.Text = "离线模式";
        }
        else if (updateCoordinator?.IsDownloading == true)
        {
            SettingsHeroUpdateStatusText.Text = "正在下载更新…";
        }
        else if (updateCoordinator?.AvailableRelease is { } release)
        {
            SettingsHeroUpdateStatusText.Text = $"发现新版 {release.Version.NormalizedTag}";
        }
        else if (updateCoordinator?.LastCheckResult?.Status == AppUpdateCheckStatus.UpToDate)
        {
            SettingsHeroUpdateStatusText.Text = "已是最新版本";
        }
        else
        {
            SettingsHeroUpdateStatusText.Text = "点击检查更新";
        }
    }
}
