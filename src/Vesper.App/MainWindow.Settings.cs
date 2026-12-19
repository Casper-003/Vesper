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

    internal static double ComputeSettingsContentWidth(double viewportWidth)
    {
        if (double.IsNaN(viewportWidth) || double.IsInfinity(viewportWidth) || viewportWidth <= 0)
            return 960;

        const double minHorizontalPadding = 28;
        const double compactBreakpoint = 900;
        const double maxContentWidth = 1920;

        double maxAvailable = Math.Max(320, viewportWidth - minHorizontalPadding * 2);
        if (viewportWidth <= compactBreakpoint)
            return Math.Floor(maxAvailable);

        double adaptive = (compactBreakpoint - minHorizontalPadding * 2) + (viewportWidth - compactBreakpoint) * 0.64;
        return Math.Floor(Math.Min(maxAvailable, Math.Min(maxContentWidth, adaptive)));
    }

    internal double GetSettingsViewportWidth() => PageArea.ActualWidth;

    internal void UpdateSettingsPageWidth(ScrollViewer scroller, double? explicitViewportWidth = null)
    {
        if (closed) return;
        double viewportWidth = explicitViewportWidth ?? (scroller.ActualWidth > 0 ? scroller.ActualWidth : PageArea.ActualWidth);
        if (viewportWidth <= 0) return;

        double targetWidth = ComputeSettingsContentWidth(viewportWidth);
        if (scroller.Content is Grid hostGrid && hostGrid.Children.Count > 0 && hostGrid.Children[0] is FrameworkElement contentHost)
        {
            if (double.IsNaN(contentHost.Width) || Math.Abs(contentHost.Width - targetWidth) >= 0.5)
                contentHost.Width = targetWidth;
        }

        if (ReferenceEquals(scroller, AppearancePanel) && SettingsHeroChips is not null)
        {
            bool stackHero = targetWidth < 600;
            Grid.SetRow(SettingsHeroChips, stackHero ? 1 : 0);
            Grid.SetColumn(SettingsHeroChips, stackHero ? 0 : 1);
            Grid.SetColumnSpan(SettingsHeroChips, stackHero ? 2 : 1);
            SettingsHeroChips.HorizontalAlignment = stackHero ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        }
    }

    private void OnSettingsScrollViewerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is ScrollViewer scroller && e.NewSize.Width > 0)
            UpdateSettingsPageWidth(scroller, e.NewSize.Width);
    }

    private void OnSettingsScrollViewerLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is ScrollViewer scroller)
            UpdateSettingsPageWidth(scroller);
    }
}
