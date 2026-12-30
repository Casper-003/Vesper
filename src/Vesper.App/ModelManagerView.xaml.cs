using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Vesper.Core;

namespace Vesper.App;

public sealed partial class ModelManagerView : UserControl
{
    private sealed class ModelCardRow
    {
        public required SeparationModelSpec Spec { get; init; }
        public required Border DefaultBadge { get; init; }
        public required Border ReadyBadge { get; init; }
        public required Border DownloadingBadge { get; init; }
        public required Border NotDownloadedBadge { get; init; }
        public required TextBlock MetaText { get; init; }
        public required Button SetDefaultButton { get; init; }
        public required Button DownloadButton { get; init; }
        public required TextBlock DownloadButtonText { get; init; }
        public required Button CancelButton { get; init; }
        public required Button DeleteButton { get; init; }
        public required StackPanel ProgressSection { get; init; }
        public required TextBlock ProgressStatusText { get; init; }
        public required TextBlock ProgressPercentText { get; init; }
        public required ProgressBar ProgressBar { get; init; }
    }

    private readonly MainWindow host;
    private readonly Dictionary<string, ModelCardRow> cardRows = new(StringComparer.OrdinalIgnoreCase);

    private double lastAppliedScale = -1;

    public ModelManagerView(MainWindow host)
    {
        this.host = host;
        InitializeComponent();
        EdgeScrollBinding.Bind(ModelManagerScroll, ModelDivider);
        BuildModelCards();
        RefreshAll();
        ActualThemeChanged += (_, _) =>
        {
            BuildModelCards();
            RefreshAll();
            lastAppliedScale = -1;
            UpdateResponsiveWidth(ModelManagerScroll.ActualWidth, ModelManagerScroll.ActualHeight);
        };
        UpdateResponsiveWidth(host.GetSettingsViewportWidth(), host.GetSettingsViewportHeight());
    }

    internal void UpdateResponsiveWidth(double viewportWidth, double viewportHeight = 0)
    {
        if (viewportWidth <= 0)
            viewportWidth = ModelManagerScroll.ActualWidth > 0 ? ModelManagerScroll.ActualWidth : host.GetSettingsViewportWidth();
        if (viewportHeight <= 0)
            viewportHeight = ModelManagerScroll.ActualHeight > 0 ? ModelManagerScroll.ActualHeight : host.GetSettingsViewportHeight();
        if (viewportWidth <= 0) return;

        double targetWidth = MainWindow.ComputeSettingsContentWidth(viewportWidth);
        if (double.IsNaN(ModelManagerRoot.Width) || Math.Abs(ModelManagerRoot.Width - targetWidth) >= 0.5)
            ModelManagerRoot.Width = targetWidth;

        if (ModelManagerScroll.IsLoaded)
        {
            double scaleT = MainWindow.ComputeSettingsScaleFactor(viewportWidth, viewportHeight);
            if (ModelManagerScroll.Content is Grid outerGrid && Math.Abs(lastAppliedScale - scaleT) >= 0.008)
            {
                lastAppliedScale = scaleT;
                MainWindow.ApplySettingsResponsiveMetrics(outerGrid, ModelManagerRoot, scaleT);
            }
        }
    }

    private void OnModelManagerScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 0)
            UpdateResponsiveWidth(e.NewSize.Width, e.NewSize.Height);
    }

    private void OnModelManagerScrollLoaded(object sender, RoutedEventArgs e) =>
        UpdateResponsiveWidth(ModelManagerScroll.ActualWidth, ModelManagerScroll.ActualHeight);

    private void BuildModelCards()
    {
        ModelListPanel.Children.Clear();
        cardRows.Clear();

        foreach (var spec in SeparationModelCatalog.All)
        {
            var card = CreateModelCard(spec, out var row);
            cardRows[spec.Id] = row;
            ModelListPanel.Children.Add(card);
        }
    }

    private Border CreateModelCard(SeparationModelSpec spec, out ModelCardRow row)
    {
        var cardBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(18, 16, 18, 16),
            BorderThickness = new Thickness(1)
        };
        if (TryGetThemeBrush("CardBackgroundFillColorDefaultBrush", out var cardBg)) cardBorder.Background = cardBg;
        if (TryGetThemeBrush("CardStrokeColorDefaultBrush", out var cardStroke)) cardBorder.BorderBrush = cardStroke;

        var rootStack = new StackPanel { Spacing = 10 };

        // Header row: title + badges | action buttons
        var headerGrid = new Grid { ColumnSpacing = 12 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleArea = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var titleText = new TextBlock
        {
            Text = spec.ShortLabel,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleArea.Children.Add(titleText);

        var defaultBadge = CreatePillBadge("默认", "AccentFillColorDefaultBrush", "TextOnAccentFillColorPrimaryBrush");
        var readyBadge = CreatePillBadge("已就绪", "SystemFillColorSuccessBackgroundBrush", "SystemFillColorSuccessBrush");
        var downloadingBadge = CreatePillBadge("下载中", "SystemFillColorAttentionBackgroundBrush", "AccentTextFillColorPrimaryBrush");
        var notDownloadedBadge = CreatePillBadge("未下载", "ControlFillColorSecondaryBrush", "TextFillColorSecondaryBrush");

        titleArea.Children.Add(defaultBadge);
        titleArea.Children.Add(readyBadge);
        titleArea.Children.Add(downloadingBadge);
        titleArea.Children.Add(notDownloadedBadge);
        headerGrid.Children.Add(titleArea);

        var actionButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };

        var setDefaultButton = new Button
        {
            Content = "设为默认",
            Padding = new Thickness(12, 5, 12, 5)
        };
        AutomationProperties.SetName(setDefaultButton, $"将 {spec.ShortLabel} 设为默认模型");
        setDefaultButton.Click += (_, _) => host.SelectSeparationModel(spec.Id);

        var downloadButtonText = new TextBlock { Text = "下载", VerticalAlignment = VerticalAlignment.Center };
        var downloadButtonContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        downloadButtonContent.Children.Add(new FontIcon { Glyph = "\uE896", FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        downloadButtonContent.Children.Add(downloadButtonText);
        var downloadButton = new Button
        {
            Content = downloadButtonContent,
            Padding = new Thickness(12, 5, 12, 5)
        };
        if (TryGetStyle("AccentButtonStyle", out var accentStyle)) downloadButton.Style = accentStyle;
        AutomationProperties.SetName(downloadButton, $"下载 {spec.ShortLabel}");
        downloadButton.Click += (_, _) => host.StartStandaloneModelDownload(spec.Id);

        var cancelButton = new Button
        {
            Content = "取消下载",
            Padding = new Thickness(12, 5, 12, 5),
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetName(cancelButton, $"取消下载 {spec.ShortLabel}");
        cancelButton.Click += (_, _) => host.CancelStandaloneModelDownload(spec.Id);

        var deleteButtonContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        deleteButtonContent.Children.Add(new FontIcon { Glyph = "\uE74D", FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        deleteButtonContent.Children.Add(new TextBlock { Text = "删除", VerticalAlignment = VerticalAlignment.Center });
        var deleteButton = new Button
        {
            Content = deleteButtonContent,
            Padding = new Thickness(10, 5, 10, 5)
        };
        if (TryGetStyle("SubtleButtonStyle", out var subtleStyle)) deleteButton.Style = subtleStyle;
        ToolTipService.SetToolTip(deleteButton, "删除本地模型文件（默认保留已生成的伴奏缓存）");
        AutomationProperties.SetName(deleteButton, $"删除本地模型 {spec.ShortLabel}");
        deleteButton.Click += async (_, _) => await ConfirmAndDeleteModelAsync(spec);

        actionButtons.Children.Add(setDefaultButton);
        actionButtons.Children.Add(downloadButton);
        actionButtons.Children.Add(cancelButton);
        actionButtons.Children.Add(deleteButton);
        Grid.SetColumn(actionButtons, 1);
        headerGrid.Children.Add(actionButtons);
        rootStack.Children.Add(headerGrid);

        // Description
        var descText = new TextBlock
        {
            Text = spec.Description,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap
        };
        if (TryGetThemeBrush("TextFillColorSecondaryBrush", out var secBrush)) descText.Foreground = secBrush;
        rootStack.Children.Add(descText);

        // Metadata line
        var metaText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        if (TryGetThemeBrush("TextFillColorTertiaryBrush", out var tertBrush)) metaText.Foreground = tertBrush;
        rootStack.Children.Add(metaText);

        // Progress / error area
        var progressSection = new StackPanel
        {
            Spacing = 6,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 2, 0, 0)
        };
        var progressHeader = new Grid { ColumnSpacing = 8 };
        progressHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        progressHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var progressStatusText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (secBrush is not null) progressStatusText.Foreground = secBrush;
        progressHeader.Children.Add(progressStatusText);

        var progressPercentText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(progressPercentText, FontNumeralAlignment.Tabular);
        if (secBrush is not null) progressPercentText.Foreground = secBrush;
        Grid.SetColumn(progressPercentText, 1);
        progressHeader.Children.Add(progressPercentText);

        var progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Height = 5
        };
        AutomationProperties.SetName(progressBar, $"{spec.ShortLabel} 下载进度");

        progressSection.Children.Add(progressHeader);
        progressSection.Children.Add(progressBar);
        rootStack.Children.Add(progressSection);

        cardBorder.Child = rootStack;

        row = new ModelCardRow
        {
            Spec = spec,
            DefaultBadge = defaultBadge,
            ReadyBadge = readyBadge,
            DownloadingBadge = downloadingBadge,
            NotDownloadedBadge = notDownloadedBadge,
            MetaText = metaText,
            SetDefaultButton = setDefaultButton,
            DownloadButton = downloadButton,
            DownloadButtonText = downloadButtonText,
            CancelButton = cancelButton,
            DeleteButton = deleteButton,
            ProgressSection = progressSection,
            ProgressStatusText = progressStatusText,
            ProgressPercentText = progressPercentText,
            ProgressBar = progressBar
        };

        return cardBorder;
    }

    internal void RefreshAll()
    {
        var coord = host.SeparationCoordinator;
        if (coord is null) return;

        string selectedId = coord.SelectedModelId;
        var selectedSpec = SeparationModelCatalog.GetById(selectedId);
        bool selectedDownloaded = coord.IsModelDownloaded(selectedSpec.Id);

        int downloadedCount = 0;
        double downloadedSizeMb = 0;
        foreach (var spec in SeparationModelCatalog.All)
        {
            if (coord.IsModelDownloaded(spec.Id))
            {
                downloadedCount++;
                downloadedSizeMb += spec.SizeMb;
            }
        }

        SummaryDefaultModelText.Text = selectedDownloaded
            ? $"{selectedSpec.ShortLabel}（已就绪）"
            : $"{selectedSpec.ShortLabel}（未下载）";
        SummaryDownloadedCountText.Text = downloadedCount > 0
            ? $"已下载 {downloadedCount} / {SeparationModelCatalog.All.Count} 个模型 · 约 {downloadedSizeMb:F1} MB"
            : $"尚未下载模型（共 {SeparationModelCatalog.All.Count} 个内置模型可选）";
        SummaryBackendText.Text = host.GetSeparationBackendLabel();
        SummaryModelsPathText.Text = coord.ModelsDirectory;

        bool canManage = !host.IsLibraryReadOnly;
        TryGetStyle("AccentButtonStyle", out var accentStyle);

        foreach (var spec in SeparationModelCatalog.All)
        {
            if (!cardRows.TryGetValue(spec.Id, out var row)) continue;

            bool isDefault = string.Equals(selectedId, spec.Id, StringComparison.OrdinalIgnoreCase);
            bool isDownloaded = coord.IsModelDownloaded(spec.Id);
            long partialBytes = isDownloaded ? 0 : coord.GetPartialModelDownloadBytes(spec.Id);
            var dlState = coord.GetModelDownloadState(spec.Id);
            bool isDownloading = dlState is { IsActive: true };
            var (cacheBytes, cacheCount) = coord.GetCacheUsageStatsForModel(spec.Id);

            row.DefaultBadge.Visibility = isDefault ? Visibility.Visible : Visibility.Collapsed;
            row.ReadyBadge.Visibility = isDownloaded && !isDownloading ? Visibility.Visible : Visibility.Collapsed;
            row.DownloadingBadge.Visibility = isDownloading ? Visibility.Visible : Visibility.Collapsed;
            row.NotDownloadedBadge.Visibility = !isDownloaded && !isDownloading ? Visibility.Visible : Visibility.Collapsed;

            string cacheInfo = cacheCount > 0
                ? $"已生成伴奏缓存：{cacheCount} 首（{MainWindow.FormatByteSizeStatic(cacheBytes)}）"
                : "暂无该模型伴奏缓存";
            row.MetaText.Text = $"文件：{spec.FileName} · 约 {spec.SizeMb:F1} MB · {cacheInfo}";

            row.SetDefaultButton.Visibility = !isDefault ? Visibility.Visible : Visibility.Collapsed;
            row.SetDefaultButton.IsEnabled = canManage;
            row.SetDefaultButton.Style = isDownloaded && accentStyle is not null ? accentStyle : null;

            row.DownloadButton.Visibility = !isDownloaded && !isDownloading ? Visibility.Visible : Visibility.Collapsed;
            row.DownloadButton.IsEnabled = canManage;
            row.DownloadButtonText.Text = partialBytes > 0 ? "继续下载" : "下载";

            row.CancelButton.Visibility = isDownloading ? Visibility.Visible : Visibility.Collapsed;
            row.DeleteButton.Visibility = isDownloaded && !isDownloading ? Visibility.Visible : Visibility.Collapsed;
            row.DeleteButton.IsEnabled = canManage;

            bool showProgress = isDownloading
                || (!isDownloaded && dlState is { Stage: ModelDownloadStage.Failed or ModelDownloadStage.Canceled })
                || (!isDownloaded && partialBytes > 0);
            row.ProgressSection.Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;

            if (showProgress)
            {
                if (dlState is { Stage: ModelDownloadStage.Verifying })
                {
                    row.ProgressStatusText.Text = dlState.StatusText;
                    row.ProgressPercentText.Text = "校验中";
                    row.ProgressBar.Visibility = Visibility.Visible;
                    row.ProgressBar.IsIndeterminate = true;
                }
                else if (dlState is { Stage: ModelDownloadStage.Downloading })
                {
                    double pct = Math.Clamp(dlState.Progress01 * 100.0, 0, 100);
                    row.ProgressStatusText.Text = dlState.StatusText;
                    row.ProgressPercentText.Text = $"{pct:F0}%";
                    row.ProgressBar.Visibility = Visibility.Visible;
                    row.ProgressBar.IsIndeterminate = dlState.TotalBytes <= 0;
                    row.ProgressBar.Value = pct;
                }
                else if (dlState is { Stage: ModelDownloadStage.Failed })
                {
                    row.ProgressStatusText.Text = dlState.StatusText;
                    row.ProgressPercentText.Text = "失败";
                    row.ProgressBar.Visibility = Visibility.Collapsed;
                }
                else if (dlState is { Stage: ModelDownloadStage.Canceled })
                {
                    row.ProgressStatusText.Text = dlState.StatusText;
                    row.ProgressPercentText.Text = partialBytes > 0
                        ? $"{Math.Clamp(partialBytes * 100.0 / spec.ExpectedBytes, 0, 100):F0}%"
                        : "已取消";
                    row.ProgressBar.Visibility = partialBytes > 0 ? Visibility.Visible : Visibility.Collapsed;
                    row.ProgressBar.IsIndeterminate = false;
                    row.ProgressBar.Value = Math.Clamp(partialBytes * 100.0 / spec.ExpectedBytes, 0, 100);
                }
                else if (partialBytes > 0)
                {
                    double pct = Math.Clamp(partialBytes * 100.0 / spec.ExpectedBytes, 0, 100);
                    row.ProgressStatusText.Text = $"已缓存 {partialBytes / (1024.0 * 1024.0):F1} / {spec.SizeMb:F1} MB 断点，点击「继续下载」可断点续传";
                    row.ProgressPercentText.Text = $"{pct:F0}%";
                    row.ProgressBar.Visibility = Visibility.Visible;
                    row.ProgressBar.IsIndeterminate = false;
                    row.ProgressBar.Value = pct;
                }
            }
        }
    }

    private async Task ConfirmAndDeleteModelAsync(SeparationModelSpec spec)
    {
        var coord = host.SeparationCoordinator;
        if (coord is null || XamlRoot is null) return;

        var (cacheBytes, cacheCount) = coord.GetCacheUsageStatsForModel(spec.Id);
        bool isCurrentDefault = string.Equals(coord.SelectedModelId, spec.Id, StringComparison.OrdinalIgnoreCase);

        var remainingDownloaded = SeparationModelCatalog.All
            .Where(m => !string.Equals(m.Id, spec.Id, StringComparison.OrdinalIgnoreCase) && coord.IsModelDownloaded(m.Id))
            .Select(m => m.Id)
            .ToList();
        string fallbackId = SeparationModelCatalog.ResolveFallbackModelAfterDelete(spec.Id, coord.SelectedModelId, remainingDownloaded);
        var fallbackSpec = SeparationModelCatalog.GetById(fallbackId);

        var contentStack = new StackPanel { Spacing = 12 };
        string mainMessage = $"将删除本地模型文件 {spec.FileName}（约 {spec.SizeMb:F1} MB）。\n默认仅删除模型本体，保留已生成的无损 FLAC 伴奏缓存。";
        if (isCurrentDefault)
        {
            mainMessage += remainingDownloaded.Count > 0
                ? $"\n删除后默认模型将自动切换为：{fallbackSpec.ShortLabel}。"
                : $"\n删除后默认模型将回退为：{fallbackSpec.ShortLabel}（未下载）。";
        }

        contentStack.Children.Add(new TextBlock
        {
            Text = mainMessage,
            TextWrapping = TextWrapping.Wrap
        });

        var deleteCachesCheck = new CheckBox
        {
            IsChecked = false,
            IsEnabled = cacheCount > 0,
            Content = cacheCount > 0
                ? $"同时清理该模型生成的伴奏缓存（{cacheCount} 首 · {MainWindow.FormatByteSizeStatic(cacheBytes)}）"
                : "同时清理该模型生成的伴奏缓存（当前无缓存）"
        };
        contentStack.Children.Add(deleteCachesCheck);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"删除模型「{spec.ShortLabel}」？",
            Content = contentStack,
            PrimaryButtonText = "删除模型",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        bool alsoDeleteCaches = deleteCachesCheck.IsChecked == true && cacheCount > 0;
        await host.DeleteSeparationModelAsync(spec.Id, alsoDeleteCaches);
    }

    private void OnOpenModelsFolderClicked(object sender, RoutedEventArgs e)
    {
        host.OpenModelsDirectory();
    }

    private Border CreatePillBadge(string text, string bgKey, string fgKey)
    {
        var badge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 2),
            VerticalAlignment = VerticalAlignment.Center
        };
        if (TryGetThemeBrush(bgKey, out var bg)) badge.Background = bg;

        var label = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.NoWrap,
            MaxLines = 1
        };
        if (TryGetThemeBrush(fgKey, out var fg)) label.Foreground = fg;

        badge.Child = label;
        return badge;
    }

    private bool TryGetThemeBrush(string key, out Brush? brush)
    {
        string themeKey = ActualTheme == ElementTheme.Light ? "Light" : "Dark";
        if (TryFindThemeResource(Application.Current?.Resources, themeKey, key, out brush))
            return true;
        if (Application.Current?.Resources.TryGetValue(key, out object? obj) == true && obj is Brush b)
        {
            brush = b;
            return true;
        }
        brush = null;
        return false;
    }

    private static bool TryFindThemeResource(ResourceDictionary? dict, string themeKey, string key, out Brush? brush)
    {
        if (dict is null)
        {
            brush = null;
            return false;
        }

        if (dict.ThemeDictionaries.TryGetValue(themeKey, out object? themeObj)
            && themeObj is ResourceDictionary themeDict
            && themeDict.TryGetValue(key, out object? val)
            && val is Brush found)
        {
            brush = found;
            return true;
        }

        for (int i = dict.MergedDictionaries.Count - 1; i >= 0; i--)
        {
            if (TryFindThemeResource(dict.MergedDictionaries[i], themeKey, key, out brush))
                return true;
        }

        brush = null;
        return false;
    }

    private static bool TryGetStyle(string key, out Style? style)
    {
        if (Application.Current?.Resources.TryGetValue(key, out object? obj) == true && obj is Style s)
        {
            style = s;
            return true;
        }
        style = null;
        return false;
    }
}
