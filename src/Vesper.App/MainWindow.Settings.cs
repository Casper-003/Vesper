using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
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

    private sealed record SettingsElementBaseline(
        double FontSize,
        Thickness Padding,
        Thickness Margin,
        double MinHeight,
        double Width,
        double Height,
        CornerRadius CornerRadius,
        double Spacing,
        double ColumnSpacing,
        double RowSpacing,
        double IconColumnWidth);

    private static readonly ConditionalWeakTable<DependencyObject, SettingsElementBaseline> settingsBaselines = new();
    private readonly ConditionalWeakTable<ScrollViewer, StrongBox<double>> settingsAppliedScales = new();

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
        SettingsGeneralPageKey => SettingsGeneralPageHost,
        SettingsLibraryPageKey => SettingsLibraryPageHost,
        SettingsSingingPageKey => SettingsSingingPageHost,
        SettingsAudioAiPageKey => SettingsAudioAiPageHost,
        SettingsStoragePageKey => SettingsStoragePageHost,
        SettingsAboutPageKey => SettingsAboutPageHost,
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
        if (ResolveSettingsSubpageContent(routeKey) is Grid host
            && host.Children.OfType<ScrollViewer>().FirstOrDefault() is { } scroller)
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
        string channel = updateCoordinator?.IsPackaged == true ? "Microsoft Store" : "Portable";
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
        else if (updateCoordinator?.HasReadyPackage == true)
        {
            SettingsHeroUpdateStatusText.Text = "更新已就绪";
        }
        else if (updateCoordinator?.AvailableRelease is { } release)
        {
            SettingsHeroUpdateStatusText.Text = release.HasKnownVersion
                ? $"发现新版 {release.Version.NormalizedTag}"
                : "发现商店更新";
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
        const double maxContentWidth = 2200;

        double maxAvailable = Math.Max(320, viewportWidth - minHorizontalPadding * 2);
        if (viewportWidth <= compactBreakpoint)
            return Math.Floor(maxAvailable);

        double adaptive = (compactBreakpoint - minHorizontalPadding * 2) + (viewportWidth - compactBreakpoint) * 0.78;
        return Math.Floor(Math.Min(maxAvailable, Math.Min(maxContentWidth, adaptive)));
    }

    internal static double ComputeSettingsScaleFactor(double viewportWidth, double viewportHeight)
    {
        if (double.IsNaN(viewportWidth) || double.IsInfinity(viewportWidth) || viewportWidth <= 0
            || double.IsNaN(viewportHeight) || double.IsInfinity(viewportHeight) || viewportHeight <= 0)
            return 0.0;

        const double baseWidth = 1120.0;
        const double baseHeight = 720.0;
        if (viewportWidth <= baseWidth && viewportHeight <= baseHeight)
            return 0.0;

        double widthT = Math.Clamp((viewportWidth - baseWidth) / 1120.0, 0.0, 1.0);
        double heightT = Math.Clamp((viewportHeight - baseHeight) / 560.0, 0.0, 1.0);
        return Math.Clamp(Math.Min(widthT, heightT) * 0.65 + ((widthT + heightT) * 0.5) * 0.35, 0.0, 1.0);
    }

    internal double GetSettingsViewportWidth() => PageArea.ActualWidth;
    internal double GetSettingsViewportHeight() => PageArea.ActualHeight;

    internal void UpdateSettingsPageWidth(ScrollViewer scroller, double? explicitViewportWidth = null, double? explicitViewportHeight = null)
    {
        if (closed) return;
        double viewportWidth = explicitViewportWidth ?? (scroller.ActualWidth > 0 ? scroller.ActualWidth : PageArea.ActualWidth);
        double viewportHeight = explicitViewportHeight ?? (scroller.ActualHeight > 0 ? scroller.ActualHeight : PageArea.ActualHeight);
        if (viewportWidth <= 0) return;

        double targetWidth = ComputeSettingsContentWidth(viewportWidth);
        if (scroller.Content is Grid hostGrid && hostGrid.Children.Count > 0 && hostGrid.Children[0] is FrameworkElement contentHost)
        {
            if (double.IsNaN(contentHost.Width) || Math.Abs(contentHost.Width - targetWidth) >= 0.5)
                contentHost.Width = targetWidth;

            if (scroller.IsLoaded)
            {
                double scaleT = ComputeSettingsScaleFactor(viewportWidth, viewportHeight > 0 ? viewportHeight : PageArea.ActualHeight);
                var appliedBox = settingsAppliedScales.GetValue(scroller, static _ => new StrongBox<double>(-1));
                if (Math.Abs(appliedBox.Value - scaleT) >= 0.008)
                {
                    appliedBox.Value = scaleT;
                    ApplySettingsResponsiveMetrics(hostGrid, contentHost, scaleT);
                }
            }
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

    internal static void ApplySettingsResponsiveMetrics(Grid outerHostGrid, FrameworkElement contentHost, double t)
    {
        static double Lerp(double a, double b, double k) => a + (b - a) * k;

        var outerBase = CaptureBaseline(outerHostGrid);
        outerHostGrid.Padding = new Thickness(
            outerBase.Padding.Left,
            Math.Round(Lerp(outerBase.Padding.Top, outerBase.Padding.Top + 12, t)),
            outerBase.Padding.Right,
            Math.Round(Lerp(outerBase.Padding.Bottom, outerBase.Padding.Bottom + 20, t)));

        ScaleSettingsTree(contentHost, t, isRootHost: true);
    }

    private static SettingsElementBaseline CaptureBaseline(DependencyObject element)
    {
        return settingsBaselines.GetValue(element, static obj =>
        {
            double fontSize = obj switch
            {
                TextBlock tb => tb.FontSize,
                FontIcon fi => fi.FontSize,
                Control ctrl => ctrl.FontSize,
                _ => 0
            };
            Thickness padding = obj switch
            {
                Border b => b.Padding,
                Grid g => g.Padding,
                Control c => c.Padding,
                _ => default
            };
            Thickness margin = obj is FrameworkElement fe ? fe.Margin : default;
            double minHeight = obj is FrameworkElement fe2 ? fe2.MinHeight : 0;
            double width = obj is FrameworkElement fe3 ? fe3.Width : double.NaN;
            double height = obj is FrameworkElement fe4 ? fe4.Height : double.NaN;
            CornerRadius radius = obj switch
            {
                Border b => b.CornerRadius,
                Control c => c.CornerRadius,
                _ => default
            };
            double spacing = obj is StackPanel sp ? sp.Spacing : 0;
            double colSpacing = obj is Grid g2 ? g2.ColumnSpacing : 0;
            double rowSpacing = obj is Grid g3 ? g3.RowSpacing : 0;
            double iconColWidth = obj is Grid g4 && g4.ColumnDefinitions.Count > 0 && g4.ColumnDefinitions[0].Width.IsAbsolute
                ? g4.ColumnDefinitions[0].Width.Value : 0;

            return new SettingsElementBaseline(fontSize, padding, margin, minHeight, width, height, radius, spacing, colSpacing, rowSpacing, iconColWidth);
        });
    }

    private static void ScaleSettingsTree(DependencyObject element, double t, bool isRootHost = false)
    {
        static double Lerp(double a, double b, double k) => a + (b - a) * k;

        var b = CaptureBaseline(element);

        switch (element)
        {
            case Viewbox vb when !double.IsNaN(b.Width) && b.Width >= 32 && !double.IsNaN(b.Height) && b.Height >= 32:
            {
                double size = Math.Round(Lerp(b.Width, b.Width * 1.36, t));
                vb.Width = size;
                vb.Height = size;
                return; // Do not walk vector Canvas inside pixel logo Viewbox
            }
            case StackPanel sp:
            {
                if (isRootHost && b.Spacing >= 12)
                    sp.Spacing = Math.Round(Lerp(b.Spacing, b.Spacing * 1.4, t));
                else if (b.Spacing > 0 && b.Spacing <= 6)
                    sp.Spacing = Math.Round(Lerp(b.Spacing, b.Spacing * 1.75, t));
                else if (b.Spacing > 6)
                    sp.Spacing = Math.Round(Lerp(b.Spacing, b.Spacing * 1.32, t));

                foreach (UIElement child in sp.Children)
                    ScaleSettingsTree(child, t);
                return;
            }
            case Grid grid:
            {
                if (b.ColumnSpacing >= 8)
                    grid.ColumnSpacing = Math.Round(Lerp(b.ColumnSpacing, b.ColumnSpacing * 1.35, t));
                if (b.RowSpacing >= 4)
                    grid.RowSpacing = Math.Round(Lerp(b.RowSpacing, b.RowSpacing * 1.35, t));
                if (b.Margin.Bottom >= 16)
                    grid.Margin = new Thickness(b.Margin.Left, b.Margin.Top, b.Margin.Right, Math.Round(Lerp(b.Margin.Bottom, b.Margin.Bottom * 1.35, t)));
                if (b.IconColumnWidth is >= 24 and <= 36 && grid.ColumnDefinitions.Count > 0)
                    grid.ColumnDefinitions[0].Width = new GridLength(Math.Round(Lerp(b.IconColumnWidth, b.IconColumnWidth * 1.28, t)));

                foreach (UIElement child in grid.Children)
                    ScaleSettingsTree(child, t);
                return;
            }
            case Border border:
            {
                // Skip 1px horizontal dividers
                if (!double.IsNaN(b.Height) && b.Height <= 2)
                    return;

                bool isCard = b.Padding.Left >= 14 && b.Padding.Top >= 10;
                if (isCard)
                {
                    double padX = Math.Round(Lerp(b.Padding.Left, b.Padding.Left + 8, t));
                    double padY = Math.Round(Lerp(b.Padding.Top, b.Padding.Top + 6, t));
                    border.Padding = new Thickness(padX, padY, padX, padY);
                    if (b.CornerRadius.TopLeft >= 6)
                        border.CornerRadius = new CornerRadius(Math.Round(Lerp(b.CornerRadius.TopLeft, b.CornerRadius.TopLeft + 2, t)));
                }
                if (b.MinHeight >= 52)
                    border.MinHeight = Math.Round(Lerp(b.MinHeight, b.MinHeight + 24, t));

                if (border.Child is UIElement child)
                    ScaleSettingsTree(child, t);
                return;
            }
            case Button button:
            {
                bool isNavCard = b.MinHeight >= 60 && b.Padding.Left >= 14;
                bool isBreadcrumb = b.FontSize >= 24;
                bool isHeroChip = b.Padding.Left >= 10 && b.Padding.Top >= 6 && button.Content is StackPanel;

                if (isNavCard)
                {
                    button.MinHeight = Math.Round(Lerp(b.MinHeight, b.MinHeight + 24, t));
                    double padX = Math.Round(Lerp(b.Padding.Left, b.Padding.Left + 8, t));
                    double padY = Math.Round(Lerp(b.Padding.Top, b.Padding.Top + 6, t));
                    button.Padding = new Thickness(padX, padY, padX, padY);
                    button.CornerRadius = new CornerRadius(Math.Round(Lerp(b.CornerRadius.TopLeft, b.CornerRadius.TopLeft + 2, t)));
                }
                else if (isBreadcrumb)
                {
                    button.FontSize = Math.Round(Lerp(b.FontSize, b.FontSize + 6, t), 1);
                }
                else if (isHeroChip)
                {
                    double padX = Math.Round(Lerp(b.Padding.Left, b.Padding.Left + 5, t));
                    double padY = Math.Round(Lerp(b.Padding.Top, b.Padding.Top + 4, t));
                    button.Padding = new Thickness(padX, padY, padX, padY);
                    button.CornerRadius = new CornerRadius(Math.Round(Lerp(b.CornerRadius.TopLeft, b.CornerRadius.TopLeft + 2, t)));
                }
                else if (b.FontSize > 0)
                {
                    button.FontSize = Math.Round(Lerp(b.FontSize, b.FontSize * 1.12, t), 1);
                }

                if (button.Content is DependencyObject contentObj)
                    ScaleSettingsTree(contentObj, t);
                return;
            }
            case RadioButton radio:
            {
                if (b.FontSize > 0)
                    radio.FontSize = Math.Round(Lerp(b.FontSize, b.FontSize * 1.14, t), 1);
                return;
            }
            case CheckBox check:
            {
                if (b.FontSize > 0)
                    check.FontSize = Math.Round(Lerp(b.FontSize, b.FontSize * 1.14, t), 1);
                return;
            }
            case ToggleSwitch toggle:
            {
                if (b.FontSize > 0)
                    toggle.FontSize = Math.Round(Lerp(b.FontSize, b.FontSize * 1.12, t), 1);
                return;
            }
            case ComboBox combo:
            {
                if (b.FontSize > 0)
                    combo.FontSize = Math.Round(Lerp(b.FontSize, b.FontSize * 1.12, t), 1);
                return;
            }
            case HyperlinkButton link:
            {
                if (b.FontSize > 0)
                    link.FontSize = Math.Round(Lerp(b.FontSize, b.FontSize * 1.12, t), 1);
                return;
            }
            case FontIcon icon:
            {
                double target = b.FontSize switch
                {
                    >= 17 => Lerp(b.FontSize, b.FontSize + 5, t),
                    >= 13 => Lerp(b.FontSize, b.FontSize + 3, t),
                    _ => Lerp(b.FontSize, b.FontSize + 2.5, t)
                };
                icon.FontSize = Math.Round(target, 1);
                return;
            }
            case TextBlock text:
            {
                double target = b.FontSize switch
                {
                    >= 26 => Lerp(b.FontSize, b.FontSize + 7, t),
                    >= 17 => Lerp(b.FontSize, b.FontSize + 4.5, t),
                    >= 13.5 => Lerp(b.FontSize, b.FontSize + 2.8, t),
                    >= 12 => Lerp(b.FontSize, b.FontSize + 2.0, t),
                    _ => Lerp(b.FontSize, b.FontSize * 1.14, t)
                };
                text.FontSize = Math.Round(target, 1);
                if (b.Margin.Bottom >= 14)
                    text.Margin = new Thickness(b.Margin.Left, b.Margin.Top, b.Margin.Right, Math.Round(Lerp(b.Margin.Bottom, b.Margin.Bottom + 8, t)));
                return;
            }
        }
    }

    private void OnSettingsScrollViewerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is ScrollViewer scroller && e.NewSize.Width > 0)
            UpdateSettingsPageWidth(scroller, e.NewSize.Width, e.NewSize.Height);
    }

    private void OnSettingsScrollViewerLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is ScrollViewer scroller)
            UpdateSettingsPageWidth(scroller);
    }
}
