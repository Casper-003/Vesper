using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Vesper.Core;
using Windows.UI;
using Windows.UI.Text;

namespace Vesper.App;

internal sealed partial class SingingView
{
    private readonly Grid separationWaitRoot = new() { Visibility = Visibility.Collapsed };
    private readonly FoliaFluidBackground separationWaitFluid = new();
    private readonly Border separationWaitScrim = new()
    {
        Background = new SolidColorBrush(Color.FromArgb(0x52, 0x08, 0x0A, 0x0F)),
        IsHitTestVisible = false
    };
    private readonly Image separationWaitCoverImage = new() { Stretch = Stretch.UniformToFill, Visibility = Visibility.Collapsed };
    private readonly FontIcon separationWaitCoverFallback = new()
    {
        Glyph = "\uE93C",
        FontSize = 44,
        Foreground = new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)),
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock separationWaitTitleText = new()
    {
        FontSize = 26,
        FontWeight = FontWeights.SemiBold,
        Foreground = new SolidColorBrush(Colors.White),
        TextAlignment = TextAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
        TextWrapping = TextWrapping.Wrap,
        MaxLines = 2
    };
    private readonly TextBlock separationWaitArtistText = new()
    {
        FontSize = 14,
        Foreground = new SolidColorBrush(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF)),
        TextAlignment = TextAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
        MaxLines = 1,
        Visibility = Visibility.Collapsed
    };
    private readonly TextBlock separationWaitStageText = new()
    {
        FontSize = 14,
        FontWeight = FontWeights.SemiBold,
        Foreground = new SolidColorBrush(Colors.White),
        TextTrimming = TextTrimming.CharacterEllipsis,
        MaxLines = 1,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock separationWaitPercentText = new()
    {
        FontSize = 14,
        FontWeight = FontWeights.SemiBold,
        Foreground = new SolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF)),
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Center,
        Visibility = Visibility.Collapsed
    };
    private readonly ProgressBar separationWaitProgressBar = new()
    {
        Minimum = 0,
        Maximum = 100,
        Height = 4,
        CornerRadius = new CornerRadius(2),
        HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly TextBlock separationWaitDetailText = new()
    {
        FontSize = 12.5,
        Foreground = new SolidColorBrush(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF)),
        TextAlignment = TextAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        MaxLines = 2
    };
    private readonly StackPanel separationWaitActionsRow = new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 12,
        HorizontalAlignment = HorizontalAlignment.Center,
        Margin = new Thickness(0, 8, 0, 0)
    };
    internal readonly Button SeparationWaitSingOriginalButton = new()
    {
        Content = "直接唱原唱",
        MinWidth = 124,
        Height = 36,
        CornerRadius = new CornerRadius(6)
    };
    internal readonly Button SeparationWaitRetryButton = new()
    {
        Content = "重试分离",
        MinWidth = 112,
        Height = 36,
        CornerRadius = new CornerRadius(6),
        Visibility = Visibility.Collapsed
    };

    private bool separationWaitActive;
    private bool separationWaitWindowActive = true;
    private uint? separationWaitSwatchColor;
    private bool separationWaitHighlightOriginal;

    public event Action? SingOriginalNowRequested;
    public event Action? RetrySeparationRequested;

    internal bool IsSeparationWaitActive => separationWaitActive;

    private void InitializeSeparationWaitOverlay()
    {
        Typography.SetNumeralAlignment(separationWaitPercentText, FontNumeralAlignment.Tabular);
        separationWaitRoot.Children.Add(separationWaitFluid);
        separationWaitRoot.Children.Add(separationWaitScrim);

        var coverHost = new Grid();
        coverHost.Children.Add(separationWaitCoverFallback);
        coverHost.Children.Add(separationWaitCoverImage);

        var coverCard = new Border
        {
            Width = 160,
            Height = 160,
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = coverHost
        };

        var titleStack = new StackPanel
        {
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        titleStack.Children.Add(separationWaitTitleText);
        titleStack.Children.Add(separationWaitArtistText);

        var stageHeader = new Grid { ColumnSpacing = 12 };
        stageHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        stageHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        stageHeader.Children.Add(separationWaitStageText);
        Grid.SetColumn(separationWaitPercentText, 1);
        stageHeader.Children.Add(separationWaitPercentText);

        var progressSection = new StackPanel
        {
            Width = 360,
            Spacing = 8,
            Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        progressSection.Children.Add(stageHeader);
        progressSection.Children.Add(separationWaitProgressBar);
        progressSection.Children.Add(separationWaitDetailText);

        ApplyGlassWaitButtonStyle(SeparationWaitSingOriginalButton, asPrimaryAccent: false);
        ApplyGlassWaitButtonStyle(SeparationWaitRetryButton, asPrimaryAccent: false);
        AutomationProperties.SetName(SeparationWaitSingOriginalButton, "跳过分离等待，直接唱原唱");
        AutomationProperties.SetName(SeparationWaitRetryButton, "重试伴奏分离");
        ToolTipService.SetToolTip(SeparationWaitSingOriginalButton, "立即以原唱开唱，后台将继续完成分离并在就绪后平滑切入伴唱");
        ToolTipService.SetToolTip(SeparationWaitRetryButton, "重新开始 AI 伴奏分离");

        SeparationWaitSingOriginalButton.Click += (_, _) =>
        {
            Interact();
            SingOriginalNowRequested?.Invoke();
        };
        SeparationWaitRetryButton.Click += (_, _) =>
        {
            Interact();
            RetrySeparationRequested?.Invoke();
        };

        separationWaitActionsRow.Children.Add(SeparationWaitSingOriginalButton);
        separationWaitActionsRow.Children.Add(SeparationWaitRetryButton);

        var centerPanel = new StackPanel
        {
            Spacing = 18,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(32, 24, 32, 148),
            MaxWidth = 460
        };
        centerPanel.Children.Add(coverCard);
        centerPanel.Children.Add(titleStack);
        centerPanel.Children.Add(progressSection);
        centerPanel.Children.Add(separationWaitActionsRow);

        separationWaitRoot.Children.Add(centerPanel);
        layout.Children.Add(separationWaitRoot);
    }

    private static void ApplyGlassWaitButtonStyle(Button button, bool asPrimaryAccent)
    {
        if (asPrimaryAccent)
        {
            button.Style = Application.Current?.Resources["AccentButtonStyle"] as Style;
            button.ClearValue(Button.BackgroundProperty);
            button.ClearValue(Button.BorderBrushProperty);
            button.ClearValue(Button.ForegroundProperty);
            button.ClearValue(Button.BorderThicknessProperty);
            return;
        }

        button.Style = Application.Current?.Resources["DefaultButtonStyle"] as Style;
        var normal = new SolidColorBrush(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF));
        var hover = new SolidColorBrush(Color.FromArgb(0x32, 0xFF, 0xFF, 0xFF));
        var pressed = new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
        var border = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
        var fg = new SolidColorBrush(Colors.White);

        button.Background = normal;
        button.BorderBrush = border;
        button.BorderThickness = new Thickness(1);
        button.Foreground = fg;
        button.Resources["ButtonBackground"] = normal;
        button.Resources["ButtonBackgroundPointerOver"] = hover;
        button.Resources["ButtonBackgroundPressed"] = pressed;
        button.Resources["ButtonBorderBrush"] = border;
        button.Resources["ButtonBorderBrushPointerOver"] = border;
        button.Resources["ButtonBorderBrushPressed"] = border;
        button.Resources["ButtonForeground"] = fg;
        button.Resources["ButtonForegroundPointerOver"] = fg;
        button.Resources["ButtonForegroundPressed"] = fg;
    }

    internal void UpdateSeparationWaitPresentation(
        SeparationWaitPresentation presentation,
        ImageSource? coverImage,
        uint? dominantArgb,
        bool readOnly,
        bool windowIsActive)
    {
        separationWaitActive = presentation.IsActive;
        separationWaitSwatchColor = dominantArgb;
        separationWaitWindowActive = windowIsActive;

        separationWaitRoot.Visibility = presentation.IsActive ? Visibility.Visible : Visibility.Collapsed;
        SyncSeparationWaitFluidActive();

        if (!presentation.IsActive)
            return;

        separationWaitCoverImage.Source = coverImage;
        separationWaitCoverImage.Visibility = coverImage is null ? Visibility.Collapsed : Visibility.Visible;
        separationWaitCoverFallback.Visibility = coverImage is null ? Visibility.Visible : Visibility.Collapsed;

        separationWaitTitleText.Text = presentation.Title;
        separationWaitArtistText.Text = presentation.Artist;
        separationWaitArtistText.Visibility = string.IsNullOrWhiteSpace(presentation.Artist)
            ? Visibility.Collapsed
            : Visibility.Visible;

        bool isAttention = presentation.Status is SeparationWaitStatus.Failed or SeparationWaitStatus.Canceled;
        separationWaitStageText.Text = presentation.StageText;
        separationWaitStageText.Foreground = isAttention
            ? mixerCautionTextBrush
            : new SolidColorBrush(Colors.White);

        separationWaitPercentText.Visibility = presentation.ShowsPercentText ? Visibility.Visible : Visibility.Collapsed;
        if (presentation.ShowsPercentText)
            separationWaitPercentText.Text = $"{presentation.ProgressPercent:0}%";

        separationWaitProgressBar.Visibility = presentation.ShowsProgressBar ? Visibility.Visible : Visibility.Collapsed;
        separationWaitProgressBar.IsIndeterminate = presentation.IsIndeterminate;
        if (!presentation.IsIndeterminate)
            separationWaitProgressBar.Value = Math.Clamp(presentation.ProgressPercent, 0, 100);

        separationWaitDetailText.Text = presentation.DetailText;
        separationWaitDetailText.Visibility = string.IsNullOrWhiteSpace(presentation.DetailText)
            ? Visibility.Collapsed
            : Visibility.Visible;

        if (separationWaitHighlightOriginal != presentation.HighlightOriginalAsPrimary)
        {
            separationWaitHighlightOriginal = presentation.HighlightOriginalAsPrimary;
            ApplyGlassWaitButtonStyle(SeparationWaitSingOriginalButton, presentation.HighlightOriginalAsPrimary);
        }

        SeparationWaitSingOriginalButton.Visibility = presentation.CanSingOriginal ? Visibility.Visible : Visibility.Collapsed;
        SeparationWaitRetryButton.Visibility = presentation.CanRetrySeparation && !readOnly
            ? Visibility.Visible
            : Visibility.Collapsed;
        separationWaitActionsRow.Visibility = SeparationWaitSingOriginalButton.Visibility == Visibility.Visible
            || SeparationWaitRetryButton.Visibility == Visibility.Visible
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    internal void SetSeparationWaitWindowActive(bool windowIsActive)
    {
        if (separationWaitWindowActive == windowIsActive) return;
        separationWaitWindowActive = windowIsActive;
        SyncSeparationWaitFluidActive();
    }

    private void SyncSeparationWaitFluidActive()
    {
        bool shouldAnimate = active && separationWaitActive && separationWaitWindowActive;
        separationWaitFluid.SetPresentation(separationWaitActive ? separationWaitSwatchColor : null, shouldAnimate);
    }
}
