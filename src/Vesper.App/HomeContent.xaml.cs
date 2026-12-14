using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Vesper.Core;
using Windows.Foundation;
using Windows.UI;

namespace Vesper.App;

public sealed partial class HomeContent : UserControl
{
    private const double NarrowWidthBreakpoint = 780;
    private const double StandardWidthBreakpoint = 1100;
    private const double StandardHeightBreakpoint = 760;
    private const double CompactHeaderHeight = 48;
    private const float StageCornerRadius = 6f;

    private readonly FoliaFluidBackground stageFluid = new();
    private readonly DispatcherTimer meterTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly DispatcherTimer scrollHideTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Border[] cards;
    private readonly Border?[] hoverLayers;

    private MonitoringPanel? controller;
    private CompositionRoundedRectangleGeometry? stageClipGeometry;
    private InsetClip? heroClip;
    private CompositionPropertySet? scrollProps;
    private CompositionPropertySet? scrollMetrics;
    private double titleWidthPerFontUnit;
    private double titleHeightPerFontUnit;
    private double titleLineHeightPerFontUnit;
    private double boundTitleFontSize = double.NaN;
    private ExpressionAnimation? titleScaleAnimation;
    private bool titleProportionsMeasured;
    private bool scrollExpressionsBound;
    private float metricHeroHeight = 248f;
    private float metricCollapseDist = 200f;
    private float metricExpandedTitleY = 88f;
    private float metricCompactTitleScale = 0.25f;
    private float metricStageDeltaY = 36f;
    private float metricStageDockedScale = 1f;
    private float metricQueueDockShiftY;
    private float metricQueueStickyEnabled = 1f;
    private float metricWorkspaceDockShiftY;

    private bool initialized;
    private bool syncingFromController;
    private bool syncingAiControls;
    private string currentAiModelId = SeparationModelCatalog.Default.Id;
    private bool currentAiModelDownloaded;
    private bool currentAiModelDownloading;
    private bool homeActive;
    private bool narrowLayout;
    private bool standardDensity;
    private bool responsiveApplied;
    private double largeScale;
    private double currentDeckWidth;
    private double heroCollapseDistance = 160;
    private bool stagePointerInside;
    private bool stageButtonFocused;
    private bool stageLoading;
    private bool stageHasSong;
    private bool stageHasVideoFrame;
    private uint? stageSwatchColor;
    private double smoothedLevel;
    private bool lastHomeHowlingSuppressing;

    private bool scrollCanScroll, scrollHovered, scrollPressed, scrollDragging, scrollMoving, scrollSyncing;
    private double lastScrollOffset;

    internal event Action? StartSingingRequested;
    internal event Action? ToggleSingingPauseRequested;
    internal event Action? AudioDiagnosticsRequested;
    internal event Action? AddFolderRequested;
    internal event Action<string>? AiModelSelected;
    internal event Action<string>? AiModelDownloadRequested;
    internal event Action<string>? AiModelDownloadCancelRequested;
    internal event Action? ManageModelsRequested;
    internal event Action<bool>? AutoPreSeparateToggled;
    internal event Action? PreSeparateAllRequested;

    internal ListView QueueList => HomeQueueSongs;
    internal ContentControl CurrentQueueHost => HomeQueueCurrentContent;
    internal ScrollViewer ScrollHost => HomeScrollViewer;
    internal FrameworkElement ControlsDeck => ControlsDeckGrid;
    internal FrameworkElement PendingQueueFrame => PendingQueueBorder;
    internal bool EmptyLibraryGuideVisible => EmptyLibraryBannerBorder.Visibility == Visibility.Visible;
    internal double HeroCollapseDistance => heroCollapseDistance;

    public HomeContent()
    {
        InitializeComponent();

        cards =
        [
            SingingPreviewBorder,
            EmptyLibraryBannerBorder,
            VocalVolumeBorder,
            BgmVolumeBorder,
            EarMonitoringBorder,
            ReverbBorder,
            AiModelBorder,
            AiAutoPreSepBorder,
            InputDeviceBorder,
            OutputDeviceBorder,
            WasapiModeBorder,
            PendingQueueBorder
        ];
        hoverLayers =
        [
            null,
            EmptyLibraryHoverLayer,
            VocalHoverLayer,
            BgmHoverLayer,
            EarMonitoringHoverLayer,
            ReverbHoverLayer,
            AiModelHoverLayer,
            AiAutoPreSepHoverLayer,
            InputDeviceHoverLayer,
            OutputDeviceHoverLayer,
            WasapiModeHoverLayer,
            PendingQueueHoverLayer
        ];
        foreach (Border? layer in hoverLayers)
        {
            if (layer is not null)
                layer.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(160) };
        }

        InitializeCardInteractions();
        PopulateHomeAiModels();
        ConfigureStageButtonVisuals();
        ConfigureHomeScrollRail();

        stageFluid.StageCornerRadius = StageCornerRadius;
        StageColorWash.Children.Add(stageFluid);
        StageScreenClip.SizeChanged += OnStageScreenClipSizeChanged;
        StageActionsPanel.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(160) };
        StageEmptyPlaceholder.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(160) };
        StageCaptionBar.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(180) };

        ApplyCardDensityVisuals();
        ApplyCardChromeTheme();

        meterTimer.Tick += OnMeterTick;
        Loaded += OnHomeLoaded;
        Unloaded += OnHomeUnloaded;
        ActualThemeChanged += OnActualThemeChanged;

        initialized = true;
    }

    internal void ApplyHeroTheme(Brush heroBrush, Brush titleForeground)
    {
        HomeHeroBackdrop.Background = heroBrush;
        HomeTitleBold.Foreground = titleForeground;
        HomeTitleExpanded.Foreground = titleForeground;
        HomeTitleCompact.Foreground = titleForeground;
    }

    internal void Bind(MonitoringPanel monitoringController)
    {
        if (ReferenceEquals(controller, monitoringController))
        {
            SyncFromController();
            return;
        }

        if (controller is not null) controller.StateChanged -= OnControllerStateChanged;
        controller = monitoringController;
        controller.StateChanged += OnControllerStateChanged;
        SyncFromController();
        _ = controller.EnsureDevicesLoadedAsync();
    }

    internal void Unbind()
    {
        meterTimer.Stop();
        scrollHideTimer.Stop();
        if (controller is not null)
        {
            controller.StateChanged -= OnControllerStateChanged;
            controller = null;
        }
    }

    internal void SetActive(bool active)
    {
        homeActive = active;
        if (!active) ClearCardHoverState();
        controller?.SetHomePageActive(active);
        if (active) _ = controller?.EnsureDevicesLoadedAsync();
        SyncMeterTimer();
        SyncFromController();
        stageFluid.SetPresentation(stageHasSong ? stageSwatchColor : null, homeActive && stageHasSong && !stageHasVideoFrame);
    }

    internal void SetEmptyLibraryGuide(bool visible, bool canAddFolder)
    {
        EmptyLibraryBannerBorder.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        EmptyLibraryAddButton.IsEnabled = canAddFolder;
        if (!visible && hoveredCardIndex is int idx && idx < cards.Length && ReferenceEquals(cards[idx], EmptyLibraryBannerBorder))
            ClearCardHoverState();
        SyncHomeScrollBar();
    }

    internal void ConfigureQueue(object itemsSource, DataTemplate itemTemplate, Style itemContainerStyle)
    {
        HomeQueueSongs.ItemsSource = itemsSource;
        HomeQueueSongs.ItemTemplate = itemTemplate;
        HomeQueueSongs.ItemContainerStyle = itemContainerStyle;
        HomeQueueCurrentContent.ContentTemplate = itemTemplate;
    }

    internal void UpdateQueueChrome(QueueSongItem? currentRow, string currentStateText, int pendingCount, int hiddenUnavailableCount = 0)
    {
        HomeQueueCurrentContent.Content = currentRow;
        HomeQueueCurrentArea.Visibility = currentRow is null ? Visibility.Collapsed : Visibility.Visible;
        HomeQueueCurrentState.Text = currentStateText;
        HomeQueueCount.Text = pendingCount.ToString();
        HomeQueueEmpty.Visibility = pendingCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (pendingCount == 0 && hiddenUnavailableCount > 0)
        {
            HomeQueueEmptyTitle.Text = currentRow is null ? "暂无可用待播" : "暂无后续可用";
            HomeQueueEmptyHint.Text = $"已隐藏 {hiddenUnavailableCount} 首不可用歌曲，重连磁盘后自动恢复";
        }
        else
        {
            HomeQueueEmptyTitle.Text = currentRow is null ? "暂无待播" : "暂无后续";
            HomeQueueEmptyHint.Text = "点击歌曲旁的 ＋ 点歌";
        }
    }

    internal void UpdateQueuePreSeparationState(QueuePreSeparationHeaderState header, bool visible, bool canManage)
    {
        HomePreSeparateAllButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        HomePreSeparateAllButton.IsEnabled = visible && canManage && header.CanTriggerPreSeparateAll;
        ToolTipService.SetToolTip(HomePreSeparateAllButton, header.TooltipText);
        AutomationProperties.SetName(HomePreSeparateAllButton, header.TooltipText);
    }

    private void OnHomePreSeparateAllClicked(object sender, RoutedEventArgs e)
    {
        if (!initialized) return;
        PreSeparateAllRequested?.Invoke();
    }

    internal void SetStagePresentation(
        ImageSource? image,
        bool isVideoFrame,
        string caption,
        uint? swatchColor,
        bool hasSong,
        bool isLoading,
        bool isPlayingSession,
        bool isPaused = false,
        bool isSeparationWaiting = false,
        bool isSeparationReady = false)
    {
        stageLoading = isLoading;
        stageHasSong = hasSong;
        stageHasVideoFrame = isVideoFrame && image is not null;
        stageSwatchColor = swatchColor;

        StageLoadingRing.IsActive = isLoading;
        StageLoadingRing.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        StageEnterButton.IsEnabled = !isLoading;

        if (isLoading)
        {
            StagePauseButton.Visibility = Visibility.Collapsed;
            StagePlayVectorHost.Visibility = Visibility.Collapsed;
            StageReturnVectorHost.Visibility = Visibility.Collapsed;
            StagePlayGlyph.Visibility = Visibility.Collapsed;
        }
        else if (isSeparationWaiting)
        {
            StagePauseButton.Visibility = Visibility.Collapsed;
            StagePlayVectorHost.Visibility = isSeparationReady ? Visibility.Visible : Visibility.Collapsed;
            StageReturnVectorHost.Visibility = isSeparationReady ? Visibility.Collapsed : Visibility.Visible;
            StagePlayGlyph.Visibility = Visibility.Collapsed;
        }
        else if (isPlayingSession)
        {
            StagePauseButton.Visibility = Visibility.Visible;
            StagePauseButton.IsEnabled = true;
            StagePauseVector.Visibility = isPaused ? Visibility.Collapsed : Visibility.Visible;
            StageResumeVector.Visibility = isPaused ? Visibility.Visible : Visibility.Collapsed;
            ToolTipService.SetToolTip(StagePauseButton, isPaused ? "继续" : "暂停");
            AutomationProperties.SetName(StagePauseButton, isPaused ? "继续当前演唱" : "暂停当前演唱");

            StagePlayVectorHost.Visibility = Visibility.Collapsed;
            StageReturnVectorHost.Visibility = Visibility.Visible;
            StagePlayGlyph.Visibility = Visibility.Collapsed;
        }
        else
        {
            StagePauseButton.Visibility = Visibility.Collapsed;
            StageReturnVectorHost.Visibility = Visibility.Collapsed;
            if (hasSong)
            {
                StagePlayVectorHost.Visibility = Visibility.Visible;
                StagePlayGlyph.Visibility = Visibility.Collapsed;
            }
            else
            {
                StagePlayVectorHost.Visibility = Visibility.Collapsed;
                StagePlayGlyph.Glyph = "\uE8F1";
                StagePlayGlyph.Visibility = Visibility.Visible;
            }
        }

        string actionTip = !hasSong ? "去点歌"
            : isSeparationWaiting ? (isSeparationReady ? "伴奏已就绪 · 开始演唱" : "回到分离等待")
            : isPlayingSession ? "回到演唱" : "演唱";
        string actionName = !hasSong ? "前往曲库点歌"
            : isSeparationWaiting ? (isSeparationReady ? "伴奏已就绪，开始演唱" : "回到分离等待界面")
            : isPlayingSession ? "回到演唱界面" : "开始演唱";
        ToolTipService.SetToolTip(StageEnterButton, actionTip);
        AutomationProperties.SetName(StageEnterButton, actionName);

        if (hasSong && image is not null)
        {
            StagePreviewImage.Source = image;
            StagePreviewImage.Stretch = isVideoFrame ? Stretch.UniformToFill : Stretch.Uniform;
            UpdateStageImageMargin();
            StagePreviewImage.Visibility = Visibility.Visible;
            StageEmptyPlaceholder.Visibility = Visibility.Collapsed;
        }
        else
        {
            StagePreviewImage.Source = null;
            StagePreviewImage.Visibility = Visibility.Collapsed;
            // 未点歌显示黑白 Logo +「点歌」，已点纯音频则在动态流体背景上显示彩色 Logo
            StageEmptyPlaceholder.Visibility = Visibility.Visible;
            StageEmptyTitle.Visibility = hasSong ? Visibility.Collapsed : Visibility.Visible;
            ApplyStageLogoAppearance(colorized: hasSong);
        }

        StageCaptionText.Text = hasSong ? caption : "";
        StageCaptionBar.Opacity = hasSong && !string.IsNullOrWhiteSpace(caption) ? 1 : 0;

        ApplyStageAlbumColor(hasSong ? swatchColor : null, hasSong, stageHasVideoFrame);
        ApplyCardChromeTheme();
        RefreshStageEnterButtonVisibility();
    }

    internal Rect? GetStageScreenBounds(UIElement relativeTo)
    {
        if (!IsLoaded || StageScreenBorder.ActualWidth < 8 || StageScreenBorder.ActualHeight < 8) return null;
        return StageScreenBorder.TransformToVisual(relativeTo)
            .TransformBounds(new Rect(0, 0, StageScreenBorder.ActualWidth, StageScreenBorder.ActualHeight));
    }

    private void ApplyCardChromeTheme()
    {
        bool dark = ActualTheme != ElementTheme.Light;

        for (int i = 0; i < cards.Length; i++)
        {
            Border border = cards[i];
            bool isHovered = hoveredCardIndex == i;

            if (ReferenceEquals(border, SingingPreviewBorder))
            {
                border.Background = new SolidColorBrush(dark
                    ? Color.FromArgb(255, 0x12, 0x14, 0x18)
                    : Color.FromArgb(255, 0x1A, 0x1D, 0x23));

                if (stageHasSong && stageSwatchColor is { } argb)
                {
                    byte r = (byte)(argb >> 16);
                    byte g = (byte)(argb >> 8);
                    byte b = (byte)argb;
                    border.BorderBrush = new SolidColorBrush(Color.FromArgb(isHovered ? (byte)220 : (byte)165, r, g, b));
                }
                else if (isHovered)
                {
                    border.BorderBrush = new SolidColorBrush(dark
                        ? Color.FromArgb(0x48, 0xFF, 0xFF, 0xFF)
                        : Color.FromArgb(0x66, 0x00, 0x00, 0x00));
                }
                else
                {
                    border.BorderBrush = new SolidColorBrush(dark
                        ? Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF)
                        : Color.FromArgb(0x46, 0x00, 0x00, 0x00));
                }
                continue;
            }

            if (hoverLayers[i] is { } overlay)
                overlay.Opacity = isHovered ? 1 : 0;
        }
    }

    private void ApplyStageAlbumColor(uint? swatchColor, bool hasSong, bool hasVideoFrame)
    {
        stageFluid.SetPresentation(hasSong ? swatchColor : null, homeActive && hasSong && !hasVideoFrame);
        if (!hasSong || swatchColor is not { } argb)
        {
            StageColorWash.Opacity = 0;
            StageScreenBorder.Background = new SolidColorBrush(Color.FromArgb(255, 0x0F, 0x11, 0x16));
            return;
        }

        byte r = (byte)(argb >> 16);
        byte g = (byte)(argb >> 8);
        byte b = (byte)argb;

        static byte Blend(byte baseVal, byte target, double factor) =>
            (byte)Math.Clamp((int)Math.Round(baseVal + (target - baseVal) * factor), 0, 255);

        Color topScreen = Color.FromArgb(255, Blend(0x14, r, 0.34), Blend(0x17, g, 0.34), Blend(0x1E, b, 0.34));
        Color botScreen = Color.FromArgb(255, Blend(0x0E, r, 0.18), Blend(0x10, g, 0.18), Blend(0x16, b, 0.18));
        var screenGrad = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        screenGrad.GradientStops.Add(new GradientStop { Color = topScreen, Offset = 0 });
        screenGrad.GradientStops.Add(new GradientStop { Color = botScreen, Offset = 1 });
        StageScreenBorder.Background = screenGrad;
        StageColorWash.Opacity = hasVideoFrame ? 0.25 : 1.0;
    }

    private void ConfigureStageButtonVisuals()
    {
        foreach (Button button in new[] { StageEnterButton, StagePauseButton })
        {
            button.Background = SingingView.CreateGlassMaterial();
            foreach (string state in new[] { "ButtonBackground", "ButtonBackgroundPointerOver", "ButtonBackgroundPressed", "ButtonBackgroundDisabled" })
                button.Resources[state] = SingingView.CreateGlassMaterial();
            foreach (string state in new[] { "ButtonBorderBrush", "ButtonBorderBrushPointerOver", "ButtonBorderBrushPressed", "ButtonBorderBrushDisabled" })
                button.Resources[state] = new SolidColorBrush(Colors.Transparent);

            button.PointerEntered += (_, _) => AnimateStageButtonScale(button, 1.06f);
            button.PointerExited += (_, _) => AnimateStageButtonScale(button, 1f);
            button.PointerPressed += (_, _) => AnimateStageButtonScale(button, 0.94f);
            button.PointerReleased += (_, _) => AnimateStageButtonScale(button, 1.06f);
            button.PointerCanceled += (_, _) => AnimateStageButtonScale(button, 1f);
            button.PointerCaptureLost += (_, _) => AnimateStageButtonScale(button, 1f);
        }
    }

    private void AnimateStageButtonScale(Button button, float scale)
    {
        float half = (float)Math.Max(16, button.Width * 0.5);
        button.CenterPoint = new Vector3(half, half, 0);
        Compositor compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
        Vector3KeyFrameAnimation animation = compositor.CreateVector3KeyFrameAnimation();
        animation.Target = "Scale";
        animation.InsertExpressionKeyFrame(0, "this.StartingValue");
        animation.InsertKeyFrame(1, new Vector3(scale));
        animation.Duration = TimeSpan.FromMilliseconds(120);
        button.StartAnimation(animation);
    }

    private void OnStageScreenClipSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (!initialized) return;
        UpdateStageClipSize(args.NewSize.Width, args.NewSize.Height);
    }

    private void UpdateStageClipSize()
    {
        if (!IsLoaded) return;
        UpdateStageClipSize(StageScreenClip.ActualWidth, StageScreenClip.ActualHeight);
    }

    private void UpdateStageClipSize(double width, double height)
    {
        Visual visual = ElementCompositionPreview.GetElementVisual(StageScreenClip);
        if (stageClipGeometry is null)
        {
            stageClipGeometry = visual.Compositor.CreateRoundedRectangleGeometry();
            stageClipGeometry.CornerRadius = new Vector2(StageCornerRadius);
            visual.Clip = visual.Compositor.CreateGeometricClip(stageClipGeometry);
        }
        stageClipGeometry.Size = new Vector2((float)Math.Max(0, width), (float)Math.Max(0, height));
    }

    private void OnStagePointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!initialized) return;
        stagePointerInside = true;
        RefreshStageEnterButtonVisibility();
    }

    private void OnStagePointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!initialized) return;
        Point point = e.GetCurrentPoint(StageScreenBorder).Position;
        if (point.X >= 0 && point.Y >= 0 && point.X <= StageScreenBorder.ActualWidth && point.Y <= StageScreenBorder.ActualHeight)
            return;
        stagePointerInside = false;
        RefreshStageEnterButtonVisibility();
    }

    private void OnStageButtonFocusChanged(object sender, RoutedEventArgs e)
    {
        if (!initialized) return;
        stageButtonFocused = StageEnterButton.FocusState != FocusState.Unfocused
            || StagePauseButton.FocusState != FocusState.Unfocused;
        RefreshStageEnterButtonVisibility();
    }

    private void RefreshStageEnterButtonVisibility()
    {
        bool show = stagePointerInside || stageButtonFocused || stageLoading;
        StageActionsPanel.Opacity = show ? 1 : 0;
        StageActionsPanel.IsHitTestVisible = show;
        bool hideCenterLogo = show && (!stageHasSong || !stageHasVideoFrame);
        StageEmptyPlaceholder.Opacity = hideCenterLogo ? 0 : 1;
    }

    private void ApplyStageLogoAppearance(bool colorized)
    {
        var bg = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        var border = new LinearGradientBrush { StartPoint = new Point(0.03, 0), EndPoint = new Point(0.92, 0.98) };
        var mark = new LinearGradientBrush { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };

        if (colorized)
        {
            bg.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0x1B, 0x15, 0x30), Offset = 0 });
            bg.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0x0E, 0x0C, 0x1D), Offset = 1 });
            border.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0x47, 0xFF, 0xD0, 0x8A), Offset = 0 });
            border.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF), Offset = 0.5 });
            border.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0x26, 0x8B, 0x4E, 0x9A), Offset = 1 });
            mark.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0xFF, 0xD0, 0x8A), Offset = 0 });
            mark.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0xE2, 0x7D, 0x73), Offset = 0.52 });
            mark.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0x8B, 0x4E, 0x9A), Offset = 1 });
            StageLogoGlow.Opacity = 1;
        }
        else
        {
            bg.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0x1E, 0x20, 0x26), Offset = 0 });
            bg.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0x11, 0x13, 0x18), Offset = 1 });
            border.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF), Offset = 0 });
            border.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF), Offset = 0.5 });
            border.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF), Offset = 1 });
            mark.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0xE2, 0xE8, 0xF0), Offset = 0 });
            mark.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0xB8, 0xC2, 0xD0), Offset = 0.52 });
            mark.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0x7C, 0x86, 0x96), Offset = 1 });
            StageLogoGlow.Opacity = 0;
        }

        StageEmptyBadge.Background = bg;
        StageEmptyBadge.BorderBrush = border;
        StageLogoMark.Fill = mark;
    }

    private void OnStageEnterClicked(object sender, RoutedEventArgs e)
    {
        if (!initialized) return;
        StartSingingRequested?.Invoke();
    }

    private void OnStagePauseClicked(object sender, RoutedEventArgs e)
    {
        if (!initialized) return;
        ToggleSingingPauseRequested?.Invoke();
    }

    private void OnHomeLoaded(object sender, RoutedEventArgs e)
    {
        UpdateHomeMetrics(HomeRoot.ActualWidth, HomeRoot.ActualHeight);
        EnsureScrollMotionBound();
        ApplyCardDensityVisuals();
        ApplyCardChromeTheme();
        UpdateStageClipSize();
        SyncHomeScrollBar();
        SyncFromController();
        SyncMeterTimer();
        stageFluid.SetPresentation(stageHasSong ? stageSwatchColor : null, homeActive && stageHasSong && !stageHasVideoFrame);
    }

    private void OnHomeUnloaded(object sender, RoutedEventArgs e)
    {
        ClearCardHoverState();
        stagePointerInside = false;
        stageButtonFocused = false;
        RefreshStageEnterButtonVisibility();
        meterTimer.Stop();
        scrollHideTimer.Stop();
        smoothedLevel = 0;
        MicLevelBar.Value = 0;
        MicLevelPercentText.Text = "0%";
        ResetHowlingSuppressingBadge();
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        if (!initialized) return;
        ApplyCardChromeTheme();
        ApplyHomeAiActionButtonTheme();
    }

    private void OnHomeRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!initialized) return;
        UpdateHomeMetrics(e.NewSize.Width, e.NewSize.Height);
        EnsureScrollMotionBound();
        SyncHomeScrollBar();
    }

    private void SyncScrollMetrics()
    {
        if (scrollMetrics is null) return;
        scrollMetrics.InsertScalar("HeroHeight", metricHeroHeight);
        scrollMetrics.InsertScalar("CollapseDist", metricCollapseDist);
        scrollMetrics.InsertScalar("ExpandedTitleY", metricExpandedTitleY);
        scrollMetrics.InsertScalar("CompactTitleScale", metricCompactTitleScale);
        scrollMetrics.InsertScalar("StageDeltaY", metricStageDeltaY);
        scrollMetrics.InsertScalar("StageDockedScale", metricStageDockedScale);
        scrollMetrics.InsertScalar("QueueDockShiftY", metricQueueDockShiftY);
        scrollMetrics.InsertScalar("QueueStickyEnabled", metricQueueStickyEnabled);
        scrollMetrics.InsertScalar("WorkspaceDockShiftY", metricWorkspaceDockShiftY);
    }

    private void EnsureScrollMotionBound()
    {
        if (scrollExpressionsBound || !IsLoaded) return;
        var currentProps = ElementCompositionPreview.GetScrollViewerManipulationPropertySet(HomeScrollViewer);
        if (currentProps is null) return;

        var heroVisual = ElementCompositionPreview.GetElementVisual(HomeHeroLayer);
        var compositor = heroVisual.Compositor;
        scrollProps = currentProps;
        scrollMetrics ??= compositor.CreatePropertySet();
        SyncScrollMetrics();

        heroClip ??= compositor.CreateInsetClip();
        heroVisual.Clip = heroClip;

        const string progress = "Clamp(-scroll.Translation.Y / Max(1, metrics.CollapseDist), 0, 1)";
        const string excessScroll = "Max(0, -scroll.Translation.Y - metrics.CollapseDist)";
        ExpressionAnimation Expr(string formula)
        {
            var anim = compositor.CreateExpressionAnimation(formula);
            anim.SetReferenceParameter("scroll", scrollProps);
            anim.SetReferenceParameter("metrics", scrollMetrics);
            return anim;
        }

        heroClip.StartAnimation("BottomInset", Expr($"({progress}) * metrics.CollapseDist"));

        var titleTranslation = Expr($"Vector3(-16 * ({progress}), metrics.ExpandedTitleY * (1 - ({progress})) + 11 * ({progress}), 0)");
        titleTranslation.Target = "Translation";
        HomeTitleMotion.StartAnimation(titleTranslation);

        string titleScaleExpr = $"(1 - ({progress})) + metrics.CompactTitleScale * ({progress})";
        titleScaleAnimation = Expr($"Vector3({titleScaleExpr}, {titleScaleExpr}, 1)");
        titleScaleAnimation.Target = "Scale";
        HomeTitleMotion.StartAnimation(titleScaleAnimation);
        boundTitleFontSize = HomeTitleBold.FontSize;

        const string expandedGate = $"1 - Clamp((({progress}) - 0.001) * 1000, 0, 1)";
        const string compactGate = $"Clamp((({progress}) - 0.995) * 1000, 0, 1)";
        var expandedOpacity = Expr(expandedGate);
        expandedOpacity.Target = "Opacity";
        HomeTitleExpanded.StartAnimation(expandedOpacity);

        var motionOpacity = Expr($"(1 - ({expandedGate})) * (1 - ({compactGate}))");
        motionOpacity.Target = "Opacity";
        HomeTitleMotion.StartAnimation(motionOpacity);

        var compactOpacity = Expr(compactGate);
        compactOpacity.Target = "Opacity";
        HomeTitleCompact.StartAnimation(compactOpacity);

        var stageTranslation = Expr($"Vector3(0, metrics.StageDeltaY * ({progress}), 0)");
        stageTranslation.Target = "Translation";
        SingingPreviewBorder.StartAnimation(stageTranslation);

        string stageScaleExpr = $"1 + (metrics.StageDockedScale - 1) * ({progress})";
        var stageScale = Expr($"Vector3({stageScaleExpr}, {stageScaleExpr}, 1)");
        stageScale.Target = "Scale";
        SingingPreviewBorder.StartAnimation(stageScale);

        var queueTranslation = Expr($"Vector3(0, metrics.QueueDockShiftY * ({progress}) + metrics.QueueStickyEnabled * ({excessScroll}), 0)");
        queueTranslation.Target = "Translation";
        PendingQueueBorder.StartAnimation(queueTranslation);

        var workspaceTranslation = Expr($"Vector3(0, metrics.WorkspaceDockShiftY * ({progress}), 0)");
        workspaceTranslation.Target = "Translation";
        HomeWorkspaceGrid.StartAnimation(workspaceTranslation);

        scrollExpressionsBound = true;
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    private void UpdateHomeMetrics(double width, double height)
    {
        if (width <= 0 || height <= 0) return;

        bool narrow = width < NarrowWidthBreakpoint;
        bool standard = !narrow && width >= StandardWidthBreakpoint && height >= StandardHeightBreakpoint;
        bool compact = narrow || !standard;
        bool modeChanged = !responsiveApplied || narrow != narrowLayout || standard != standardDensity;

        double nextLargeScale = 0;
        if (!compact)
        {
            double widthT = Math.Clamp((width - StandardWidthBreakpoint) / 1100.0, 0.0, 1.0);
            double heightT = Math.Clamp((height - StandardHeightBreakpoint) / 560.0, 0.0, 1.0);
            nextLargeScale = Math.Min(widthT, heightT) * 0.7 + ((widthT + heightT) * 0.5) * 0.3;
        }
        bool scaleChanged = Math.Abs(nextLargeScale - largeScale) > 0.015;

        responsiveApplied = true;
        narrowLayout = narrow;
        standardDensity = standard;
        if (modeChanged || scaleChanged) largeScale = nextLargeScale;

        // 0.382 Hero height matching Library / Favorites
        double heroHeight = Math.Max(160, Math.Round(height * 0.382));
        double collapseDist = Math.Max(48, heroHeight - CompactHeaderHeight);
        heroCollapseDistance = collapseDist;
        HomeHeroLayer.Height = heroHeight;
        HomeHeaderSpace.Height = heroHeight - CompactHeaderHeight;
        HomeBodyHost.MinHeight = Math.Max(0, height - CompactHeaderHeight);

        double rightPad = 24;
        double leftPad = narrow ? 20 : 32;
        double topPad = compact ? 16 : Math.Round(Lerp(16, 24, largeScale));
        double deckGap = compact ? 20 : Math.Round(Lerp(20, 28, largeScale));
        double dockGap = compact ? 12 : Math.Round(Lerp(12, 16, largeScale));

        // Compute exact 16:9 expanded stage inside Hero right
        double maxStageH = Math.Clamp(Math.Floor(heroHeight * 0.74), 138, 380);
        double maxStageW = Math.Max(220, Math.Min(Math.Floor(width * 0.44), Math.Floor(width - leftPad - rightPad - 170)));
        double innerH0 = Math.Floor(Math.Min(maxStageH - 12, (maxStageW - 12) * 9.0 / 16.0));
        innerH0 = Math.Max(108, innerH0);
        double innerW0 = Math.Round(innerH0 * 16.0 / 9.0);
        double stageW0 = innerW0 + 12;
        double stageH0 = innerH0 + 12;
        double stageY0 = Math.Round((heroHeight - stageH0) / 2.0);

        double rightColTarget = Math.Clamp(Math.Round(width * 0.25), 300, 480);
        double maxRightColForShrink = Math.Max(260, stageW0 - 28);
        double rightColWidth = narrow
            ? Math.Max(240, width - leftPad - rightPad)
            : Math.Min(rightColTarget, maxRightColForShrink);

        SingingPreviewBorder.Width = stageW0;
        SingingPreviewBorder.Height = stageH0;
        SingingPreviewBorder.Margin = new Thickness(0, stageY0, rightPad, 0);
        SingingPreviewBorder.CenterPoint = new Vector3((float)stageW0, 0f, 0f);

        // Docked stage size at top of right column (progress == 1)
        double dockedWidth = narrow ? Math.Min(320, Math.Max(220, width - leftPad - rightPad)) : rightColWidth;
        double dockedScale = dockedWidth / stageW0;
        double stageH1 = stageH0 * dockedScale;
        double stageY1 = CompactHeaderHeight + topPad;

        // Fit "Home" title in Hero left beside expanded stage
        if (!titleProportionsMeasured)
        {
            HomeTitleBold.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            titleWidthPerFontUnit = HomeTitleBold.DesiredSize.Width / HomeTitleBold.FontSize;
            titleHeightPerFontUnit = HomeTitleBold.DesiredSize.Height / HomeTitleBold.FontSize;
            titleLineHeightPerFontUnit = HomeTitleBold.LineHeight / HomeTitleBold.FontSize;
            titleProportionsMeasured = true;
        }
        double titleAvailW = Math.Max(80, width - 32 - stageW0 - rightPad - 24);
        double fitFont = Math.Max(20, Math.Min(
            heroHeight * 0.46 / Math.Max(0.01, titleHeightPerFontUnit),
            Math.Max(1, titleAvailW - 2) / Math.Max(0.01, titleWidthPerFontUnit)));
        if (Math.Abs(HomeTitleBold.FontSize - fitFont) > 0.01)
        {
            HomeTitleBold.FontSize = fitFont;
            HomeTitleBold.LineHeight = fitFont * titleLineHeightPerFontUnit;
        }
        double titleHeight = HomeTitleBold.FontSize * titleHeightPerFontUnit;
        double expandedTitleY = Math.Round(heroHeight - titleHeight - 16);
        double compactTitleScale = Math.Min(1, 24.0 / HomeTitleBold.FontSize);

        if (Math.Abs(HomeTitleExpanded.FontSize - HomeTitleBold.FontSize) > 0.01)
        {
            HomeTitleExpanded.FontSize = HomeTitleBold.FontSize;
            HomeTitleExpanded.LineHeight = HomeTitleBold.LineHeight;
        }
        HomeTitleExpanded.Margin = new Thickness(32, expandedTitleY, 0, 0);

        double compactFont = Math.Min(24.0, HomeTitleBold.FontSize);
        if (Math.Abs(HomeTitleCompact.FontSize - compactFont) > 0.01)
        {
            HomeTitleCompact.FontSize = compactFont;
            HomeTitleCompact.LineHeight = compactFont * titleLineHeightPerFontUnit;
        }

        if (scrollExpressionsBound && titleScaleAnimation is not null && Math.Abs(HomeTitleBold.FontSize - boundTitleFontSize) > 1.0)
        {
            boundTitleFontSize = HomeTitleBold.FontSize;
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (!IsLoaded || titleScaleAnimation is null) return;
                HomeTitleMotion.StopAnimation(titleScaleAnimation);
                HomeTitleMotion.Scale = Vector3.One;
                HomeTitleMotion.StartAnimation(titleScaleAnimation);
            });
        }

        // Workspace columns & fixed ControlsDeck width (eliminates horizontal center shift bug)
        HomeWorkspaceGrid.Padding = new Thickness(leftPad, topPad, rightPad, topPad);
        double deckWidth;
        if (narrow)
        {
            HomeLeftCol.Width = new GridLength(1, GridUnitType.Star);
            HomeRightCol.Width = new GridLength(0);
            HomeBodyRow0.Height = GridLength.Auto;
            HomeBodyRow1.Height = GridLength.Auto;
            HomeWorkspaceGrid.ColumnSpacing = 0;
            HomeWorkspaceGrid.RowSpacing = 12;
            Grid.SetRow(ControlsDeckGrid, 0);
            Grid.SetColumn(ControlsDeckGrid, 0);
            Grid.SetRow(PendingQueueBorder, 1);
            Grid.SetColumn(PendingQueueBorder, 0);

            deckWidth = Math.Max(220, width - leftPad - rightPad);
            ControlsDeckGrid.Width = deckWidth;
            PendingQueueBorder.Width = double.NaN;
            PendingQueueBorder.Height = 260;
        }
        else
        {
            HomeLeftCol.Width = new GridLength(1, GridUnitType.Star);
            HomeRightCol.Width = new GridLength(rightColWidth);
            HomeBodyRow0.Height = GridLength.Auto;
            HomeBodyRow1.Height = new GridLength(0);
            HomeWorkspaceGrid.ColumnSpacing = deckGap;
            HomeWorkspaceGrid.RowSpacing = 0;
            Grid.SetRow(ControlsDeckGrid, 0);
            Grid.SetColumn(ControlsDeckGrid, 0);
            Grid.SetRow(PendingQueueBorder, 0);
            Grid.SetColumn(PendingQueueBorder, 1);

            deckWidth = Math.Max(300, width - leftPad - rightPad - deckGap - rightColWidth);
            ControlsDeckGrid.Width = deckWidth;
            PendingQueueBorder.Width = rightColWidth;
            double queueH = Math.Max(240, Math.Floor(height - (stageY1 + stageH1 + dockGap) - topPad));
            PendingQueueBorder.Height = queueH;
        }

        bool deckWidthChanged = Math.Abs(deckWidth - currentDeckWidth) > 2;
        if (modeChanged || scaleChanged || deckWidthChanged) currentDeckWidth = deckWidth;

        metricHeroHeight = (float)heroHeight;
        metricCollapseDist = (float)collapseDist;
        metricExpandedTitleY = (float)expandedTitleY;
        metricCompactTitleScale = (float)compactTitleScale;
        metricStageDeltaY = (float)(stageY1 - stageY0);
        metricStageDockedScale = (float)dockedScale;
        metricQueueDockShiftY = narrow ? 0f : (float)(stageH1 + dockGap);
        metricQueueStickyEnabled = narrow ? 0f : 1f;
        metricWorkspaceDockShiftY = narrow ? (float)(stageH1 + dockGap) : 0f;
        SyncScrollMetrics();

        if (modeChanged || scaleChanged || deckWidthChanged)
        {
            ApplyCardDensityVisuals();
            DispatcherQueue?.TryEnqueue(UpdateStageClipSize);
        }
    }

    private void ConfigureHomeScrollRail()
    {
        scrollHideTimer.Tick += (_, _) =>
        {
            scrollHideTimer.Stop();
            if (!scrollHovered && !scrollPressed && !scrollDragging && !scrollMoving)
                HomeScrollBar.IndicatorMode = ScrollingIndicatorMode.None;
        };
        foreach (var property in new[]
        {
            ScrollViewer.ExtentHeightProperty,
            ScrollViewer.ViewportHeightProperty,
            ScrollViewer.ScrollableHeightProperty
        })
        {
            HomeScrollViewer.RegisterPropertyChangedCallback(property, (_, _) => SyncHomeScrollBar());
        }
        HomeScrollRail.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            scrollPressed = true;
            ShowHomeScrollBar();
        }), true);
        void ReleaseRail(object _, PointerRoutedEventArgs __)
        {
            scrollPressed = scrollDragging = false;
            ScheduleHomeScrollBarHide();
        }
        HomeScrollRail.AddHandler(PointerReleasedEvent, new PointerEventHandler(ReleaseRail), true);
        HomeScrollRail.AddHandler(PointerCanceledEvent, new PointerEventHandler(ReleaseRail), true);
        HomeScrollRail.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(ReleaseRail), true);
    }

    private void SyncHomeScrollBar()
    {
        if (scrollSyncing) return;
        scrollSyncing = true;
        double maximum = Math.Max(0, HomeScrollViewer.ScrollableHeight);
        bool canScroll = HomeScrollViewer.ViewportHeight > 0.5 && maximum > 0.5
            && HomeScrollViewer.ExtentHeight > HomeScrollViewer.ViewportHeight + 0.5;
        try
        {
            scrollCanScroll = canScroll;
            HomeScrollViewer.VerticalScrollMode = canScroll ? ScrollMode.Enabled : ScrollMode.Disabled;
            HomeScrollBar.ViewportSize = Math.Max(0, HomeScrollViewer.ViewportHeight);
            HomeScrollBar.LargeChange = Math.Max(1, HomeScrollViewer.ViewportHeight * 0.9);
            HomeScrollBar.SmallChange = 48;
            HomeScrollBar.Maximum = canScroll ? maximum : 0;
            if (!scrollDragging) HomeScrollBar.Value = canScroll ? Math.Clamp(HomeScrollViewer.VerticalOffset, 0, maximum) : 0;
            HomeScrollRail.Visibility = canScroll ? Visibility.Visible : Visibility.Collapsed;
            if (!canScroll)
            {
                scrollHideTimer.Stop();
                scrollHovered = scrollPressed = scrollDragging = scrollMoving = false;
                HomeScrollBar.IndicatorMode = ScrollingIndicatorMode.None;
            }
        }
        finally { scrollSyncing = false; }
    }

    private void OnHomeScrollViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        SyncHomeScrollBar();
        bool moved = Math.Abs(lastScrollOffset - HomeScrollViewer.VerticalOffset) > 0.01;
        lastScrollOffset = HomeScrollViewer.VerticalOffset;
        scrollMoving = e.IsIntermediate;
        if (moved || e.IsIntermediate) ShowHomeScrollBar();
        if (!e.IsIntermediate) ScheduleHomeScrollBarHide();
    }

    private void OnHomeScrollBarScroll(object sender, ScrollEventArgs e)
    {
        if (!scrollCanScroll || scrollSyncing) return;
        scrollDragging = e.ScrollEventType == ScrollEventType.ThumbTrack;
        if (e.ScrollEventType == ScrollEventType.EndScroll) scrollPressed = false;
        ShowHomeScrollBar();
        HomeScrollViewer.ChangeView(null, Math.Clamp(e.NewValue, 0, HomeScrollViewer.ScrollableHeight), null, true);
        ScheduleHomeScrollBarHide();
    }

    private void OnHomeScrollRailEntered(object sender, PointerRoutedEventArgs e)
    {
        scrollHovered = true;
        ShowHomeScrollBar();
    }

    private void OnHomeScrollRailExited(object sender, PointerRoutedEventArgs e)
    {
        Point point = e.GetCurrentPoint(HomeScrollRail).Position;
        if (point.X >= 0 && point.Y >= 0 && point.X <= HomeScrollRail.ActualWidth && point.Y <= HomeScrollRail.ActualHeight)
            return;
        scrollHovered = false;
        ScheduleHomeScrollBarHide();
    }

    private void ShowHomeScrollBar()
    {
        if (!scrollCanScroll) return;
        scrollHideTimer.Stop();
        HomeScrollBar.IndicatorMode = ScrollingIndicatorMode.MouseIndicator;
    }

    private void ScheduleHomeScrollBarHide()
    {
        scrollHideTimer.Stop();
        if (scrollCanScroll && !scrollHovered && !scrollPressed && !scrollDragging && !scrollMoving)
            scrollHideTimer.Start();
    }

    private void OnControllerStateChanged()
    {
        SyncFromController();
        SyncMeterTimer();
    }

    private void SyncFromController()
    {
        if (controller is null) return;
        syncingFromController = true;
        try
        {
            if (!ReferenceEquals(InputDeviceBox.ItemsSource, controller.InputDevices))
                InputDeviceBox.ItemsSource = controller.InputDevices;
            if (!ReferenceEquals(OutputDeviceBox.ItemsSource, controller.OutputDevices))
                OutputDeviceBox.ItemsSource = controller.OutputDevices;

            InputDeviceBox.SelectedItem = controller.SelectedInput;
            OutputDeviceBox.SelectedItem = controller.SelectedOutput;
            ToolTipService.SetToolTip(InputDeviceBox, controller.SelectedInput?.Name);
            ToolTipService.SetToolTip(OutputDeviceBox, controller.SelectedOutput?.Name);

            bool controlsUnlocked = !controller.IsEnumerating && !controller.IsStarting;
            InputDeviceBox.IsEnabled = controlsUnlocked;
            OutputDeviceBox.IsEnabled = controlsUnlocked;
            AudioModeBox.IsEnabled = controlsUnlocked;
            RefreshDevicesButton.IsEnabled = controller.CanRefreshDevices;

            int modeIndex = controller.SelectedMode == MonitoringMode.Exclusive ? 1 : 0;
            if (AudioModeBox.SelectedIndex != modeIndex) AudioModeBox.SelectedIndex = modeIndex;

            bool toggleOn = controller.IsMonitoringActive || controller.IsStarting;
            if (MonitoringToggleSwitch.IsOn != toggleOn) MonitoringToggleSwitch.IsOn = toggleOn;
            MonitoringToggleSwitch.IsEnabled = controller.CanToggleMonitoring;

            if (Math.Abs(VocalVolumeSlider.Value - controller.VocalVolume) > 0.05)
                VocalVolumeSlider.Value = controller.VocalVolume;
            VocalVolumeText.Text = $"{Math.Round(controller.VocalVolume):0}%";
            if (controller.VocalVolume > 0.5) lastNonZeroVocalVolume = controller.VocalVolume;

            if (Math.Abs(BgmVolumeSlider.Value - controller.BgmVolume) > 0.05)
                BgmVolumeSlider.Value = controller.BgmVolume;
            BgmVolumeText.Text = $"{Math.Round(controller.BgmVolume):0}%";
            if (controller.BgmVolume > 0.5) lastNonZeroBgmVolume = controller.BgmVolume;

            SyncReverbControls(controller.ReverbPreset, controller.ReverbIntensity);
            SyncHowlingControls(controller.HowlingProtectionEnabled);

            SyncMuteIcons();
            UpdateStatusReadout();
            UpdateMeterStateLabel();
        }
        finally
        {
            syncingFromController = false;
        }
    }

    private void UpdateStatusReadout()
    {
        if (controller is null) return;

        bool isActive = controller.IsMonitoringActive;
        bool isCaution = !isActive && (controller.IsEnumerating
            || controller.IsStarting
            || controller.SelectedInput is null
            || controller.SelectedOutput is null
            || controller.StatusText.Contains("无法", StringComparison.Ordinal)
            || controller.StatusText.Contains("占用", StringComparison.Ordinal)
            || controller.StatusText.Contains("请先", StringComparison.Ordinal)
            || controller.StatusText.Contains("失败", StringComparison.Ordinal)
            || controller.StatusText.Contains("已停止（", StringComparison.Ordinal)
            || controller.StatusText.Contains("独占返听已关闭", StringComparison.Ordinal));

        StatusActiveIcon.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
        StatusCautionIcon.Visibility = isCaution ? Visibility.Visible : Visibility.Collapsed;
        StatusIdleIcon.Visibility = !isActive && !isCaution ? Visibility.Visible : Visibility.Collapsed;

        string shortLabel = controller.IsEnumerating ? "扫描中"
            : controller.IsStarting ? "准备中"
            : isActive ? (controller.SelectedMode == MonitoringMode.Exclusive ? "独占" : "运行中")
            : controller.SelectedInput is null ? "无麦"
            : controller.SelectedOutput is null ? "无输出"
            : controller.StatusText.Contains("占用", StringComparison.Ordinal) ? "被占用"
            : controller.StatusText.Contains("无法访问", StringComparison.Ordinal) ? "无权限"
            : controller.StatusText.Contains("请先停止", StringComparison.Ordinal) || controller.StatusText.Contains("独占返听已关闭", StringComparison.Ordinal) ? "需停播"
            : isCaution ? "异常"
            : "已关闭";
        AudioStatusText.Text = shortLabel;

        bool showCautionBorder = isCaution && !controller.IsEnumerating && !controller.IsStarting;
        AudioStatusCautionBorder.Visibility = showCautionBorder ? Visibility.Visible : Visibility.Collapsed;

        string tip = showCautionBorder && !string.IsNullOrWhiteSpace(controller.StatusText)
            ? $"{controller.StatusText}\n点击前往设置查看音频诊断"
            : (isActive || isCaution) && !string.IsNullOrWhiteSpace(controller.StatusText)
                ? controller.StatusText
                : "音频诊断";
        ToolTipService.SetToolTip(AudioStatusBar, tip);
        AutomationProperties.SetName(AudioStatusBar, showCautionBorder
            ? "音频异常，前往设置查看诊断"
            : isActive ? "音频运行中，前往设置查看诊断" : "前往设置查看音频诊断");
    }

    private void UpdateMeterStateLabel()
    {
        if (controller is null)
        {
            MicLevelStateText.Text = "待机";
            return;
        }

        MicLevelStateText.Text = controller.IsMonitoringActive ? "耳返"
            : controller.IsStarting ? "准备"
            : controller.IsEnumerating ? "扫描"
            : controller.IsMeterCapturing ? "试麦"
            : controller.SelectedInput is null ? "无麦"
            : "待机";
    }

    private void SyncMeterTimer()
    {
        bool shouldRun = IsLoaded && homeActive && controller is not null
            && (controller.IsMeterCapturing || smoothedLevel > 0.002);
        if (shouldRun && !meterTimer.IsEnabled)
        {
            meterTimer.Start();
        }
        else if (!shouldRun && meterTimer.IsEnabled)
        {
            meterTimer.Stop();
            smoothedLevel = 0;
            MicLevelBar.Value = 0;
            MicLevelPercentText.Text = "0%";
            ResetHowlingSuppressingBadge();
        }
        else if (!shouldRun && !homeActive)
        {
            smoothedLevel = 0;
            MicLevelBar.Value = 0;
            MicLevelPercentText.Text = "0%";
            ResetHowlingSuppressingBadge();
        }

        UpdateMeterStateLabel();
        UpdateHowlingSuppressingBadge();
    }

    private void OnMeterTick(object? sender, object e)
    {
        if (controller is null)
        {
            meterTimer.Stop();
            ResetHowlingSuppressingBadge();
            return;
        }

        bool capturing = controller.IsMeterCapturing;
        double raw = homeActive && capturing ? controller.ReadNormalizedLevel() : 0;
        smoothedLevel = raw >= smoothedLevel ? raw : Math.Max(raw, smoothedLevel * 0.84);
        if (smoothedLevel < 0.004) smoothedLevel = 0;

        double percent = Math.Clamp(smoothedLevel * 100.0, 0, 100);
        MicLevelBar.Value = percent;
        MicLevelPercentText.Text = $"{Math.Round(percent):0}%";
        UpdateHowlingSuppressingBadge();

        if (!capturing && smoothedLevel <= 0)
        {
            meterTimer.Stop();
            UpdateMeterStateLabel();
        }
    }

    private async void OnMonitoringToggled(object sender, RoutedEventArgs e)
    {
        if (!initialized || syncingFromController || controller is null) return;
        bool desired = MonitoringToggleSwitch.IsOn;
        await controller.SetMonitoringEnabledAsync(desired);
        if (controller is not null && MonitoringToggleSwitch.IsOn != (controller.IsMonitoringActive || controller.IsStarting))
            DispatcherQueue.TryEnqueue(SyncFromController);
    }

    private void OnVocalVolumeChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!initialized) return;
        VocalVolumeText.Text = $"{Math.Round(e.NewValue):0}%";
        if (syncingFromController) return;
        if (e.NewValue > 0.5) lastNonZeroVocalVolume = e.NewValue;
        if (controller is not null) controller.VocalVolume = e.NewValue;
        SyncMuteIcons();
    }

    private void OnBgmVolumeChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!initialized) return;
        BgmVolumeText.Text = $"{Math.Round(e.NewValue):0}%";
        if (syncingFromController) return;
        if (e.NewValue > 0.5) lastNonZeroBgmVolume = e.NewValue;
        if (controller is not null) controller.BgmVolume = e.NewValue;
        SyncMuteIcons();
    }

    private void OnInputDeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || syncingFromController || controller is null) return;
        if (InputDeviceBox.SelectedItem is MonitoringDevice device) controller.SelectedInput = device;
    }

    private void OnOutputDeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || syncingFromController || controller is null) return;
        if (OutputDeviceBox.SelectedItem is MonitoringDevice device) controller.SelectedOutput = device;
    }

    private void OnAudioModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || syncingFromController || controller is null) return;
        controller.SelectedMode = AudioModeBox.SelectedIndex == 1
            ? MonitoringMode.Exclusive
            : MonitoringMode.LowLatency;
    }

    private async void OnRefreshDevicesClicked(object sender, RoutedEventArgs e)
    {
        if (!initialized || controller is null) return;
        await controller.RefreshDevicesAsync();
    }

    private void OnAudioStatusClicked(object sender, RoutedEventArgs e)
    {
        if (!initialized) return;
        AudioDiagnosticsRequested?.Invoke();
    }

    private void OnEmptyLibraryAddFolderClicked(object sender, RoutedEventArgs e)
    {
        if (!initialized) return;
        AddFolderRequested?.Invoke();
    }

    private void SyncReverbControls(VocalReverbPreset preset, double intensity)
    {
        Style? accentStyle = Application.Current?.Resources.TryGetValue("AccentButtonStyle", out object? aObj) == true ? aObj as Style : null;
        Style? subtleStyle = Application.Current?.Resources.TryGetValue("SubtleButtonStyle", out object? sObj) == true ? sObj as Style : null;

        (Button Button, VocalReverbPreset Value)[] options =
        [
            (ReverbPresetOffButton, VocalReverbPreset.Off),
            (ReverbPresetSoftButton, VocalReverbPreset.Soft),
            (ReverbPresetKtvButton, VocalReverbPreset.Ktv),
            (ReverbPresetHallButton, VocalReverbPreset.Hall)
        ];
        foreach ((Button button, VocalReverbPreset value) in options)
            button.Style = preset == value ? accentStyle : subtleStyle;

        bool enabled = preset != VocalReverbPreset.Off;
        ReverbIntensitySlider.IsEnabled = enabled;
        if (Math.Abs(ReverbIntensitySlider.Value - intensity) > 0.05)
            ReverbIntensitySlider.Value = intensity;
        ReverbIntensityText.Text = $"{Math.Round(intensity):0}%";
        double labelOpacity = enabled ? 1.0 : 0.55;
        ReverbIntensityLabelText.Opacity = labelOpacity;
        ReverbIntensityText.Opacity = labelOpacity;
    }

    private void OnReverbPresetClicked(object sender, RoutedEventArgs e)
    {
        if (!initialized || syncingFromController || controller is null) return;
        if (sender is Button { Tag: string tag })
            controller.SelectReverbPreset(VocalReverbPresets.Parse(tag));
    }

    private void OnReverbIntensityChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!initialized) return;
        ReverbIntensityText.Text = $"{Math.Round(e.NewValue):0}%";
        if (syncingFromController || controller is null) return;
        controller.SetReverbIntensity(e.NewValue);
    }

    private void SyncHowlingControls(bool enabled)
    {
        if (HowlingToggleSwitch.IsOn != enabled) HowlingToggleSwitch.IsOn = enabled;
        AutomationProperties.SetName(HowlingToggleSwitch, enabled ? "防啸叫保护：已开启" : "防啸叫保护：已关闭");
        UpdateHowlingSuppressingBadge();
    }

    private void UpdateHowlingSuppressingBadge()
    {
        bool suppressing = homeActive && controller is { IsHowlingSuppressing: true };
        if (suppressing == lastHomeHowlingSuppressing) return;
        lastHomeHowlingSuppressing = suppressing;
        HowlingActiveBadge.Visibility = suppressing ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ResetHowlingSuppressingBadge()
    {
        if (!lastHomeHowlingSuppressing && HowlingActiveBadge.Visibility == Visibility.Collapsed) return;
        lastHomeHowlingSuppressing = false;
        HowlingActiveBadge.Visibility = Visibility.Collapsed;
    }

    private void OnHowlingToggled(object sender, RoutedEventArgs e)
    {
        if (!initialized || syncingFromController || controller is null) return;
        controller.HowlingProtectionEnabled = HowlingToggleSwitch.IsOn;
    }

    private void PopulateHomeAiModels()
    {
        syncingAiControls = true;
        try
        {
            HomeAiModelBox.Items.Clear();
            foreach (var spec in SeparationModelCatalog.All)
            {
                HomeAiModelBox.Items.Add(new ComboBoxItem
                {
                    Content = spec.ShortLabel,
                    Tag = spec.Id
                });
            }
            if (HomeAiModelBox.Items.Count > 0)
                HomeAiModelBox.SelectedIndex = 0;
        }
        finally
        {
            syncingAiControls = false;
        }
    }

    internal void UpdateAiAccompanimentState(
        string selectedModelId,
        bool isDownloaded,
        long partialBytes,
        ModelDownloadState? downloadState,
        bool autoPreSeparate,
        bool canManage)
    {
        var spec = SeparationModelCatalog.GetById(selectedModelId);
        currentAiModelId = spec.Id;
        currentAiModelDownloaded = isDownloaded;
        bool isDownloading = downloadState is { IsActive: true };
        currentAiModelDownloading = isDownloading;

        syncingAiControls = true;
        try
        {
            foreach (ComboBoxItem item in HomeAiModelBox.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Tag as string, spec.Id, StringComparison.OrdinalIgnoreCase))
                {
                    HomeAiModelBox.SelectedItem = item;
                    break;
                }
            }
            ToolTipService.SetToolTip(HomeAiModelBox, $"{spec.DisplayName}\n{spec.Description}");

            if (HomeAutoPreSeparateSwitch.IsOn != autoPreSeparate)
                HomeAutoPreSeparateSwitch.IsOn = autoPreSeparate;
            HomeAutoPreSeparateSwitch.IsEnabled = canManage;
            AiAutoPreSepHint.Text = autoPreSeparate
                ? (isDownloaded ? "待播队列按序后台分离伴奏" : "已开启，下载模型后自动生效")
                : "仅手动按需分离";

            Style? accentStyle = Application.Current?.Resources.TryGetValue("AccentButtonStyle", out object? aObj) == true ? aObj as Style : null;
            Style? statusStyle = Resources.TryGetValue("AudioStatusButtonStyle", out object? sObj) == true ? sObj as Style : null;

            if (isDownloading)
            {
                HomeAiModelActionButton.Style = statusStyle;
                HomeAiModelActionButton.IsEnabled = true;
                HomeAiModelActionIcon.Glyph = "\uE711";
                HomeAiModelActionIcon.ClearValue(ForegroundProperty);
                HomeAiModelActionText.Text = "取消";
                HomeAiModelActionText.ClearValue(ForegroundProperty);
                ToolTipService.SetToolTip(HomeAiModelActionButton, "取消下载（保留断点，下次可续传）");
                AutomationProperties.SetName(HomeAiModelActionButton, $"取消下载 {spec.ShortLabel}");
            }
            else if (isDownloaded)
            {
                HomeAiModelActionButton.Style = statusStyle;
                HomeAiModelActionButton.IsEnabled = true;
                HomeAiModelActionIcon.Glyph = "\uE73E";
                HomeAiModelActionText.Text = "已就绪";
                ApplyHomeAiActionButtonTheme();
                ToolTipService.SetToolTip(HomeAiModelActionButton, $"{spec.ShortLabel} 已就绪（约 {spec.SizeMb:F1} MB）\n点击前往模型管理");
                AutomationProperties.SetName(HomeAiModelActionButton, $"{spec.ShortLabel} 已就绪，点击管理模型");
            }
            else
            {
                HomeAiModelActionButton.Style = accentStyle ?? statusStyle;
                HomeAiModelActionButton.IsEnabled = canManage;
                HomeAiModelActionIcon.Glyph = "\uE896";
                HomeAiModelActionIcon.ClearValue(ForegroundProperty);
                HomeAiModelActionText.Text = partialBytes > 0 ? "继续" : "下载";
                HomeAiModelActionText.ClearValue(ForegroundProperty);
                ToolTipService.SetToolTip(HomeAiModelActionButton, partialBytes > 0
                    ? $"继续下载 {spec.ShortLabel}（已缓存 {partialBytes / (1024.0 * 1024.0):F1} / {spec.SizeMb:F1} MB）"
                    : $"下载 {spec.ShortLabel}（约 {spec.SizeMb:F1} MB，自动 SHA-256 校验）");
                AutomationProperties.SetName(HomeAiModelActionButton, $"下载伴奏模型 {spec.ShortLabel}");
            }

            bool showProgressPanel = isDownloading
                || (!isDownloaded && downloadState is { Stage: ModelDownloadStage.Failed or ModelDownloadStage.Canceled });
            AiModelProgressDivider.Visibility = showProgressPanel ? Visibility.Visible : Visibility.Collapsed;
            AiModelDownloadPanel.Visibility = showProgressPanel ? Visibility.Visible : Visibility.Collapsed;

            if (showProgressPanel && downloadState is not null)
            {
                HomeAiDownloadStatusText.Text = downloadState.StatusText;
                if (downloadState.Stage == ModelDownloadStage.Verifying)
                {
                    HomeAiDownloadBar.IsIndeterminate = true;
                    HomeAiDownloadBar.Visibility = Visibility.Visible;
                    HomeAiDownloadPercentText.Text = "校验中";
                }
                else if (downloadState.Stage == ModelDownloadStage.Downloading)
                {
                    HomeAiDownloadBar.IsIndeterminate = downloadState.TotalBytes <= 0;
                    HomeAiDownloadBar.Visibility = Visibility.Visible;
                    double pct = Math.Clamp(downloadState.Progress01 * 100.0, 0, 100);
                    HomeAiDownloadBar.Value = pct;
                    HomeAiDownloadPercentText.Text = $"{pct:F0}%";
                }
                else
                {
                    HomeAiDownloadBar.IsIndeterminate = false;
                    HomeAiDownloadBar.Visibility = Visibility.Collapsed;
                    HomeAiDownloadPercentText.Text = downloadState.Stage == ModelDownloadStage.Failed ? "失败" : "已取消";
                }
            }
        }
        finally
        {
            syncingAiControls = false;
        }
    }

    private void OnHomeAiModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || syncingAiControls) return;
        if (HomeAiModelBox.SelectedItem is ComboBoxItem { Tag: string modelId })
            AiModelSelected?.Invoke(modelId);
    }

    private void OnHomeAiModelActionClicked(object sender, RoutedEventArgs e)
    {
        if (!initialized) return;
        if (currentAiModelDownloading)
            AiModelDownloadCancelRequested?.Invoke(currentAiModelId);
        else if (currentAiModelDownloaded)
            ManageModelsRequested?.Invoke();
        else
            AiModelDownloadRequested?.Invoke(currentAiModelId);
    }

    private void OnHomeManageModelsClicked(object sender, RoutedEventArgs e)
    {
        if (!initialized) return;
        ManageModelsRequested?.Invoke();
    }

    private void OnHomeAutoPreSeparateToggled(object sender, RoutedEventArgs e)
    {
        if (!initialized || syncingAiControls) return;
        AutoPreSeparateToggled?.Invoke(HomeAutoPreSeparateSwitch.IsOn);
    }

    private void ApplyHomeAiActionButtonTheme()
    {
        if (currentAiModelDownloading || !currentAiModelDownloaded)
        {
            HomeAiModelActionIcon.ClearValue(ForegroundProperty);
            HomeAiModelActionText.ClearValue(ForegroundProperty);
            return;
        }

        if (Application.Current?.Resources.TryGetValue("SystemFillColorSuccessBrush", out object? okBrush) == true && okBrush is Brush b)
            HomeAiModelActionIcon.Foreground = b;
        if (Application.Current?.Resources.TryGetValue("TextFillColorSecondaryBrush", out object? secBrush) == true && secBrush is Brush sb)
            HomeAiModelActionText.Foreground = sb;
    }
}
