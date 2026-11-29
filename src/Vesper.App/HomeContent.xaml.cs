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
using Windows.Foundation;
using Windows.UI;

namespace Vesper.App;

public sealed partial class HomeContent : UserControl
{
    private const double NarrowWidthBreakpoint = 780;
    private const double HardwareStackBreakpoint = 620;
    private const double StandardWidthBreakpoint = 1100;
    private const double StandardHeightBreakpoint = 760;
    private const double CompactHeaderHeight = 48;
    private const float StageCornerRadius = 6f;

    private readonly FoliaFluidBackground stageFluid = new();
    private readonly DispatcherTimer meterTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly DispatcherTimer scrollHideTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Border[] cards;

    private MonitoringPanel? controller;
    private CompositionRoundedRectangleGeometry? stageClipGeometry;
    private InsetClip? heroClip;
    private CompositionPropertySet? scrollProps;
    private CompositionPropertySet? scrollMetrics;
    private double titleWidthPerFontUnit;
    private double titleHeightPerFontUnit;
    private double titleLineHeightPerFontUnit;
    private bool titleProportionsMeasured;
    private bool scrollExpressionsBound;

    private bool initialized;
    private bool syncingFromController;
    private bool homeActive;
    private bool narrowLayout;
    private bool stackedHardware;
    private bool standardDensity;
    private bool responsiveApplied;
    private double largeScale;
    private double heroCollapseDistance = 160;
    private bool stagePointerInside;
    private bool stageButtonFocused;
    private bool stageLoading;
    private bool stageHasSong;
    private bool stageHasVideoFrame;
    private uint? stageSwatchColor;
    private double smoothedLevel;

    private bool scrollCanScroll, scrollHovered, scrollPressed, scrollDragging, scrollMoving, scrollSyncing;
    private double lastScrollOffset;

    internal event Action? StartSingingRequested;

    internal ListView QueueList => HomeQueueSongs;
    internal ContentControl CurrentQueueHost => HomeQueueCurrentContent;
    internal ScrollViewer ScrollHost => HomeScrollViewer;
    internal FrameworkElement ControlsDeck => ControlsDeckGrid;
    internal FrameworkElement PendingQueueFrame => PendingQueueBorder;
    internal double HeroCollapseDistance => heroCollapseDistance;

    public HomeContent()
    {
        InitializeComponent();

        cards =
        [
            SingingPreviewBorder,
            VocalVolumeBorder,
            BgmVolumeBorder,
            EarMonitoringBorder,
            AudioDevicesBorder,
            WasapiModeBorder,
            PendingQueueBorder
        ];

        InitializeCardInteractions();
        ConfigureStageButtonVisuals();
        ConfigureHomeScrollRail();

        stageFluid.StageCornerRadius = StageCornerRadius;
        StageColorWash.Children.Add(stageFluid);
        StageScreenClip.SizeChanged += OnStageScreenClipSizeChanged;
        StageEnterButton.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(160) };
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

    internal void ConfigureQueue(object itemsSource, DataTemplate itemTemplate, Style itemContainerStyle)
    {
        HomeQueueSongs.ItemsSource = itemsSource;
        HomeQueueSongs.ItemTemplate = itemTemplate;
        HomeQueueSongs.ItemContainerStyle = itemContainerStyle;
        HomeQueueCurrentContent.ContentTemplate = itemTemplate;
    }

    internal void UpdateQueueChrome(QueueSongItem? currentRow, string currentStateText, int pendingCount)
    {
        HomeQueueCurrentContent.Content = currentRow;
        HomeQueueCurrentArea.Visibility = currentRow is null ? Visibility.Collapsed : Visibility.Visible;
        HomeQueueCurrentState.Text = currentStateText;
        HomeQueueCount.Text = pendingCount.ToString();
        HomeQueueEmpty.Visibility = pendingCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        HomeQueueEmptyTitle.Text = currentRow is null ? "暂无待播" : "暂无后续";
    }

    internal void SetStagePresentation(
        ImageSource? image,
        bool isVideoFrame,
        string caption,
        uint? swatchColor,
        bool hasSong,
        bool isLoading,
        bool isPlayingSession)
    {
        stageLoading = isLoading;
        stageHasSong = hasSong;
        stageHasVideoFrame = isVideoFrame && image is not null;
        stageSwatchColor = swatchColor;

        StagePlayGlyph.Glyph = hasSong ? "\uE768" : "\uE8F1";
        StagePlayGlyph.Visibility = isLoading ? Visibility.Collapsed : Visibility.Visible;
        StageLoadingRing.IsActive = isLoading;
        StageLoadingRing.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        StageEnterButton.IsEnabled = !isLoading;

        string actionTip = !hasSong ? "去点歌" : isPlayingSession ? "返回" : "演唱";
        string actionName = !hasSong ? "前往曲库点歌" : isPlayingSession ? "返回演唱" : "开始演唱";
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
            StageEmptyPlaceholder.Visibility = hasSong ? Visibility.Collapsed : Visibility.Visible;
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
                    border.BorderBrush = new SolidColorBrush(Color.FromArgb(200, 0x39, 0xC5, 0xBB));
                }
                else
                {
                    border.BorderBrush = new SolidColorBrush(dark
                        ? Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF)
                        : Color.FromArgb(0x46, 0x00, 0x00, 0x00));
                }
                continue;
            }

            if (isHovered && IsWheelControllableCard(border))
            {
                border.Background = new SolidColorBrush(dark
                    ? Color.FromArgb(24, 0xFF, 0xFF, 0xFF)
                    : Color.FromArgb(232, 0xFF, 0xFF, 0xFF));
                border.BorderBrush = new SolidColorBrush(Color.FromArgb(dark ? (byte)165 : (byte)155, 0x39, 0xC5, 0xBB));
            }
            else if (isHovered)
            {
                border.Background = new SolidColorBrush(dark
                    ? Color.FromArgb(21, 0xFF, 0xFF, 0xFF)
                    : Color.FromArgb(224, 0xFF, 0xFF, 0xFF));
                border.BorderBrush = new SolidColorBrush(dark
                    ? Color.FromArgb(36, 0xFF, 0xFF, 0xFF)
                    : Color.FromArgb(31, 0x00, 0x00, 0x00));
            }
            else
            {
                border.ClearValue(Border.BackgroundProperty);
                border.ClearValue(Border.BorderBrushProperty);
            }
        }

        bool vocalHovered = hoveredCardIndex is int vh && ReferenceEquals(cards[vh], VocalVolumeBorder);
        bool bgmHovered = hoveredCardIndex is int bh && ReferenceEquals(cards[bh], BgmVolumeBorder);
        Color activeValueTint = dark ? Color.FromArgb(255, 0x5C, 0xDB, 0xD3) : Color.FromArgb(255, 0x16, 0x7A, 0x74);

        if (vocalHovered) VocalVolumeText.Foreground = new SolidColorBrush(activeValueTint);
        else VocalVolumeText.ClearValue(TextBlock.ForegroundProperty);

        if (bgmHovered) BgmVolumeText.Foreground = new SolidColorBrush(activeValueTint);
        else BgmVolumeText.ClearValue(TextBlock.ForegroundProperty);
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
        StageEnterButton.Background = SingingView.CreateGlassMaterial();
        foreach (string state in new[] { "ButtonBackground", "ButtonBackgroundPointerOver", "ButtonBackgroundPressed", "ButtonBackgroundDisabled" })
            StageEnterButton.Resources[state] = SingingView.CreateGlassMaterial();
        foreach (string state in new[] { "ButtonBorderBrush", "ButtonBorderBrushPointerOver", "ButtonBorderBrushPressed", "ButtonBorderBrushDisabled" })
            StageEnterButton.Resources[state] = new SolidColorBrush(Colors.Transparent);

        StageEnterButton.PointerEntered += (_, _) => AnimateStageButtonScale(1.06f);
        StageEnterButton.PointerExited += (_, _) => AnimateStageButtonScale(1f);
        StageEnterButton.PointerPressed += (_, _) => AnimateStageButtonScale(0.94f);
        StageEnterButton.PointerReleased += (_, _) => AnimateStageButtonScale(1.06f);
        StageEnterButton.PointerCanceled += (_, _) => AnimateStageButtonScale(1f);
        StageEnterButton.PointerCaptureLost += (_, _) => AnimateStageButtonScale(1f);
    }

    private void AnimateStageButtonScale(float scale)
    {
        float half = (float)Math.Max(16, StageEnterButton.Width * 0.5);
        StageEnterButton.CenterPoint = new Vector3(half, half, 0);
        Compositor compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
        Vector3KeyFrameAnimation animation = compositor.CreateVector3KeyFrameAnimation();
        animation.Target = "Scale";
        animation.InsertExpressionKeyFrame(0, "this.StartingValue");
        animation.InsertKeyFrame(1, new Vector3(scale));
        animation.Duration = TimeSpan.FromMilliseconds(120);
        StageEnterButton.StartAnimation(animation);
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
        stageButtonFocused = StageEnterButton.FocusState != FocusState.Unfocused;
        RefreshStageEnterButtonVisibility();
    }

    private void RefreshStageEnterButtonVisibility()
    {
        bool show = stagePointerInside || stageButtonFocused || stageLoading;
        StageEnterButton.Opacity = show ? 1 : 0;
        StageEnterButton.IsHitTestVisible = show;
        StageEmptyPlaceholder.Opacity = !stageHasSong && show ? 0 : 1;
    }

    private void OnStageEnterClicked(object sender, RoutedEventArgs e)
    {
        if (!initialized) return;
        StartSingingRequested?.Invoke();
    }

    private void OnHomeLoaded(object sender, RoutedEventArgs e)
    {
        EnsureScrollMotionBound();
        UpdateHomeMetrics(HomeRoot.ActualWidth, HomeRoot.ActualHeight);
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
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        if (!initialized) return;
        ApplyCardChromeTheme();
    }

    private void OnHomeRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!initialized) return;
        EnsureScrollMotionBound();
        UpdateHomeMetrics(e.NewSize.Width, e.NewSize.Height);
        SyncHomeScrollBar();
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
        scrollMetrics.InsertScalar("HeroHeight", 248f);
        scrollMetrics.InsertScalar("CollapseDist", 200f);
        scrollMetrics.InsertScalar("ExpandedTitleY", 88f);
        scrollMetrics.InsertScalar("CompactTitleScale", 0.25f);
        scrollMetrics.InsertScalar("StageDeltaY", 36f);
        scrollMetrics.InsertScalar("StageDockedScale", 1f);
        scrollMetrics.InsertScalar("QueueDockShiftY", 0f);
        scrollMetrics.InsertScalar("WorkspaceDockShiftY", 0f);

        heroClip ??= compositor.CreateInsetClip();
        heroVisual.Clip = heroClip;

        const string progress = "Clamp(-scroll.Translation.Y / Max(1, metrics.CollapseDist), 0, 1)";
        ExpressionAnimation Expr(string formula)
        {
            var anim = compositor.CreateExpressionAnimation(formula);
            anim.SetReferenceParameter("scroll", scrollProps);
            anim.SetReferenceParameter("metrics", scrollMetrics);
            return anim;
        }

        heroClip.StartAnimation("BottomInset", Expr($"({progress}) * metrics.CollapseDist"));

        var titleTranslation = Expr($"Vector3(0, metrics.ExpandedTitleY * (1 - ({progress})) + 9 * ({progress}), 0)");
        titleTranslation.Target = "Translation";
        HomeTitleMotion.StartAnimation(titleTranslation);

        string titleScaleExpr = $"(1 - ({progress})) + metrics.CompactTitleScale * ({progress})";
        var titleScale = Expr($"Vector3({titleScaleExpr}, {titleScaleExpr}, 1)");
        titleScale.Target = "Scale";
        HomeTitleMotion.StartAnimation(titleScale);

        var stageTranslation = Expr($"Vector3(0, metrics.StageDeltaY * ({progress}), 0)");
        stageTranslation.Target = "Translation";
        SingingPreviewBorder.StartAnimation(stageTranslation);

        string stageScaleExpr = $"1 + (metrics.StageDockedScale - 1) * ({progress})";
        var stageScale = Expr($"Vector3({stageScaleExpr}, {stageScaleExpr}, 1)");
        stageScale.Target = "Scale";
        SingingPreviewBorder.StartAnimation(stageScale);

        var queueTranslation = Expr($"Vector3(0, metrics.QueueDockShiftY * ({progress}), 0)");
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
        bool stackHw = narrow && width < HardwareStackBreakpoint;
        bool standard = !narrow && width >= StandardWidthBreakpoint && height >= StandardHeightBreakpoint;
        bool compact = narrow || !standard;
        bool modeChanged = !responsiveApplied || narrow != narrowLayout || stackHw != stackedHardware || standard != standardDensity;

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
        stackedHardware = stackHw;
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
        double expandedTitleY = heroHeight - titleHeight - 16;
        double compactTitleScale = Math.Min(1, 24.0 / HomeTitleBold.FontSize);

        // Workspace columns & fixed ControlsDeck width (eliminates horizontal center shift bug)
        HomeWorkspaceGrid.Padding = new Thickness(leftPad, topPad, rightPad, topPad);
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

            double deckWidth = Math.Max(220, width - leftPad - rightPad);
            ControlsDeckGrid.Width = deckWidth;
            PendingQueueBorder.Width = double.NaN;
            PendingQueueBorder.Height = 260;

            if (modeChanged || scaleChanged)
            {
                ControlsDeckGrid.RowSpacing = 12;
                VolumeStackGrid.RowSpacing = 10;
            }

            if (modeChanged)
            {
                AudioTopRow.ColumnSpacing = 0;
                AudioTopRow.RowSpacing = 10;
                AudioTopCol0.Width = new GridLength(1, GridUnitType.Star);
                AudioTopCol1.Width = new GridLength(0);
                AudioTopSubRow0.Height = GridLength.Auto;
                AudioTopSubRow1.Height = GridLength.Auto;
                Grid.SetRow(VolumeStackGrid, 0);
                Grid.SetColumn(VolumeStackGrid, 0);
                Grid.SetRow(EarMonitoringBorder, 1);
                Grid.SetColumn(EarMonitoringBorder, 0);

                if (stackHw)
                {
                    HardwareRowGrid.ColumnSpacing = 0;
                    HardwareRowGrid.RowSpacing = 10;
                    HardwareCol0.Width = new GridLength(1, GridUnitType.Star);
                    HardwareCol1.Width = new GridLength(0);
                    HardwareRow0.Height = GridLength.Auto;
                    HardwareRow1.Height = GridLength.Auto;
                    Grid.SetRow(AudioDevicesBorder, 0);
                    Grid.SetColumn(AudioDevicesBorder, 0);
                    Grid.SetRow(WasapiModeBorder, 1);
                    Grid.SetColumn(WasapiModeBorder, 0);
                }
                else
                {
                    HardwareRowGrid.ColumnSpacing = 12;
                    HardwareRowGrid.RowSpacing = 0;
                    HardwareCol0.Width = new GridLength(1.35, GridUnitType.Star);
                    HardwareCol1.Width = new GridLength(1, GridUnitType.Star);
                    HardwareRow0.Height = GridLength.Auto;
                    HardwareRow1.Height = new GridLength(0);
                    Grid.SetRow(AudioDevicesBorder, 0);
                    Grid.SetColumn(AudioDevicesBorder, 0);
                    Grid.SetRow(WasapiModeBorder, 0);
                    Grid.SetColumn(WasapiModeBorder, 1);
                }
            }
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

            double leftAvailable = Math.Max(300, width - leftPad - rightPad - deckGap - rightColWidth);
            ControlsDeckGrid.Width = leftAvailable;
            PendingQueueBorder.Width = rightColWidth;
            double queueH = Math.Max(240, Math.Floor(height - (stageY1 + stageH1 + dockGap) - topPad));
            PendingQueueBorder.Height = queueH;

            if (modeChanged || scaleChanged)
            {
                double rowGap = compact ? 12 : Math.Round(Lerp(14, 22, largeScale));
                double innerColGap = compact ? 12 : Math.Round(Lerp(14, 22, largeScale));
                double volGap = compact ? 10 : Math.Round(Lerp(12, 18, largeScale));
                ControlsDeckGrid.RowSpacing = rowGap;
                AudioTopRow.ColumnSpacing = innerColGap;
                HardwareRowGrid.ColumnSpacing = innerColGap;
                VolumeStackGrid.RowSpacing = volGap;
            }

            if (modeChanged)
            {
                AudioTopRow.RowSpacing = 0;
                AudioTopCol0.Width = new GridLength(1.1, GridUnitType.Star);
                AudioTopCol1.Width = new GridLength(1, GridUnitType.Star);
                AudioTopSubRow0.Height = GridLength.Auto;
                AudioTopSubRow1.Height = new GridLength(0);
                Grid.SetRow(VolumeStackGrid, 0);
                Grid.SetColumn(VolumeStackGrid, 0);
                Grid.SetRow(EarMonitoringBorder, 0);
                Grid.SetColumn(EarMonitoringBorder, 1);

                HardwareRowGrid.RowSpacing = 0;
                HardwareCol0.Width = new GridLength(1.35, GridUnitType.Star);
                HardwareCol1.Width = new GridLength(1, GridUnitType.Star);
                HardwareRow0.Height = GridLength.Auto;
                HardwareRow1.Height = new GridLength(0);
                Grid.SetRow(AudioDevicesBorder, 0);
                Grid.SetColumn(AudioDevicesBorder, 0);
                Grid.SetRow(WasapiModeBorder, 0);
                Grid.SetColumn(WasapiModeBorder, 1);
            }
        }

        if (scrollMetrics is not null)
        {
            scrollMetrics.InsertScalar("HeroHeight", (float)heroHeight);
            scrollMetrics.InsertScalar("CollapseDist", (float)collapseDist);
            scrollMetrics.InsertScalar("ExpandedTitleY", (float)expandedTitleY);
            scrollMetrics.InsertScalar("CompactTitleScale", (float)compactTitleScale);
            scrollMetrics.InsertScalar("StageDeltaY", (float)(stageY1 - stageY0));
            scrollMetrics.InsertScalar("StageDockedScale", (float)dockedScale);
            scrollMetrics.InsertScalar("QueueDockShiftY", narrow ? 0f : (float)(stageH1 + dockGap));
            scrollMetrics.InsertScalar("WorkspaceDockShiftY", narrow ? (float)(stageH1 + dockGap) : 0f);
        }

        if (modeChanged || scaleChanged)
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

        string? tip = (isActive || isCaution) && !string.IsNullOrWhiteSpace(controller.StatusText)
            ? controller.StatusText
            : null;
        ToolTipService.SetToolTip(AudioStatusBar, tip);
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
        }
        else if (!shouldRun && !homeActive)
        {
            smoothedLevel = 0;
            MicLevelBar.Value = 0;
            MicLevelPercentText.Text = "0%";
        }

        UpdateMeterStateLabel();
    }

    private void OnMeterTick(object? sender, object e)
    {
        if (controller is null)
        {
            meterTimer.Stop();
            return;
        }

        bool capturing = controller.IsMeterCapturing;
        double raw = homeActive && capturing ? controller.ReadNormalizedLevel() : 0;
        smoothedLevel = raw >= smoothedLevel ? raw : Math.Max(raw, smoothedLevel * 0.84);
        if (smoothedLevel < 0.004) smoothedLevel = 0;

        double percent = Math.Clamp(smoothedLevel * 100.0, 0, 100);
        MicLevelBar.Value = percent;
        MicLevelPercentText.Text = $"{Math.Round(percent):0}%";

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
}
