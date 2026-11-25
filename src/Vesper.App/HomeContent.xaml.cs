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
    private const double NarrowWidthBreakpoint = 860;
    private const double StandardWidthBreakpoint = 1120;
    private const double StandardHeightBreakpoint = 800;
    private const double CompactRow0Height = 152;
    private const double CompactRow1Height = 96;
    private const double CompactRow2Height = 158;
    private const double CompactQueueMinHeight = 180;
    private const double StandardRow0Height = 176;
    private const double StandardRow1Height = 108;
    private const double StandardRow2Height = 176;
    private const double StandardQueueMinHeight = 220;
    private const double MaxElasticQueueHeight = 560;
    private const float StageCornerRadius = 7f;

    private readonly FoliaFluidBackground stageFluid = new();
    private readonly DispatcherTimer meterTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly HomeCardKind[] slotCards = [.. HomeBentoLayout.DefaultOrder];
    private readonly Dictionary<HomeCardKind, FrameworkElement> cardElements;
    private readonly Border[] slotBorders;
    private readonly Grid[] slotRoots;
    private readonly Grid[] slotHosts;

    private MonitoringPanel? controller;
    private CompositionRoundedRectangleGeometry? stageClipGeometry;
    private bool initialized;
    private bool syncingFromController;
    private bool homeActive;
    private bool narrowLayout;
    private bool standardDensity;
    private bool responsiveApplied;
    private double lastWorkspaceWidth;
    private bool stagePointerInside;
    private bool stageButtonFocused;
    private bool stageLoading;
    private bool stageHasSong;
    private bool stageHasVideoFrame;
    private uint? stageSwatchColor;
    private double smoothedLevel;

    internal event Action? StartSingingRequested;
    internal event Action? LayoutOrderChanged;

    internal ListView QueueList => HomeQueueSongs;
    internal ContentControl CurrentQueueHost => HomeQueueCurrentContent;
    internal string[] CardOrder => HomeBentoLayout.Serialize(slotCards);

    public HomeContent()
    {
        InitializeComponent();

        slotBorders =
        [
            SlotBorder0, SlotBorder1, SlotBorder2, SlotBorder3,
            SlotBorder4, SlotBorder5, SlotBorder6, SlotBorder7
        ];
        slotRoots =
        [
            SlotRoot0, SlotRoot1, SlotRoot2, SlotRoot3,
            SlotRoot4, SlotRoot5, SlotRoot6, SlotRoot7
        ];
        slotHosts =
        [
            SlotHost0, SlotHost1, SlotHost2, SlotHost3,
            SlotHost4, SlotHost5, SlotHost6, SlotHost7
        ];
        cardElements = new Dictionary<HomeCardKind, FrameworkElement>
        {
            [HomeCardKind.SingingPreview] = SingingPreviewCard,
            [HomeCardKind.VocalVolume] = VocalVolumeCard,
            [HomeCardKind.BgmVolume] = BgmVolumeCard,
            [HomeCardKind.AudioDevices] = AudioDevicesCard,
            [HomeCardKind.WasapiMode] = WasapiModeCard,
            [HomeCardKind.SingingEffects] = SingingEffectsCard,
            [HomeCardKind.EarMonitoring] = EarMonitoringCard,
            [HomeCardKind.PendingQueue] = PendingQueueCard
        };

        InitializeEditOverlays();
        InitializeCardInteractions();
        ConfigureStageButtonVisuals();

        stageFluid.StageCornerRadius = StageCornerRadius;
        StageColorWash.Children.Add(stageFluid);
        StageScreenClip.SizeChanged += OnStageScreenClipSizeChanged;
        StageEnterButton.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(160) };
        StageEmptyPlaceholder.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(160) };
        StageCaptionBar.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(180) };

        InvalidateCardLayoutCache();
        ApplyAllCardLayouts();
        ApplySlotChromeTheme();

        meterTimer.Tick += OnMeterTick;
        Loaded += OnHomeLoaded;
        Unloaded += OnHomeUnloaded;
        ActualThemeChanged += OnActualThemeChanged;

        initialized = true;
    }

    internal void ApplyCardOrder(IReadOnlyList<string>? savedOrder)
    {
        HomeCardKind[] normalized = HomeBentoLayout.Normalize(savedOrder);
        bool same = true;
        for (int i = 0; i < HomeBentoLayout.SlotCount; i++)
        {
            if (slotCards[i] != normalized[i])
            {
                same = false;
                break;
            }
        }

        if (same && AreSlotHostsPopulated())
        {
            InvalidateCardLayoutCache();
            ApplyAllCardLayouts();
            ApplySlotChromeTheme();
            if (isEditing) RefreshEditOverlays();
            return;
        }

        for (int i = 0; i < HomeBentoLayout.SlotCount; i++)
            slotCards[i] = normalized[i];

        RebuildSlotAssignments();
        if (isEditing) RefreshEditOverlays();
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
        if (controller is not null)
        {
            controller.StateChanged -= OnControllerStateChanged;
            controller = null;
        }
    }

    internal void SetActive(bool active)
    {
        homeActive = active;
        if (!active)
        {
            if (isEditing) ExitEditMode();
            ClearCardHoverState();
        }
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
        HomeQueueEmptyTitle.Text = currentRow is null ? "暂无待播" : "暂无后续歌曲";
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

        StagePlayGlyph.Visibility = isLoading ? Visibility.Collapsed : Visibility.Visible;
        StageLoadingRing.IsActive = isLoading;
        StageLoadingRing.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        StageEnterButton.IsEnabled = !isLoading;

        string actionLabel = isPlayingSession ? "返回演唱" : "开始演唱";
        ToolTipService.SetToolTip(StageEnterButton, actionLabel);
        AutomationProperties.SetName(StageEnterButton, actionLabel);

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
        ApplySlotChromeTheme();
        RefreshStageEnterButtonVisibility();
    }

    internal Rect? GetStageScreenBounds(UIElement relativeTo)
    {
        if (!IsLoaded || StageScreenBorder.ActualWidth < 8 || StageScreenBorder.ActualHeight < 8) return null;
        return StageScreenBorder.TransformToVisual(relativeTo)
            .TransformBounds(new Rect(0, 0, StageScreenBorder.ActualWidth, StageScreenBorder.ActualHeight));
    }

    private bool AreSlotHostsPopulated()
    {
        for (int i = 0; i < HomeBentoLayout.SlotCount; i++)
        {
            if (slotHosts[i].Children.Count != 1 || !ReferenceEquals(slotHosts[i].Children[0], cardElements[slotCards[i]]))
                return false;
        }
        return true;
    }

    private void RebuildSlotAssignments()
    {
        for (int i = 0; i < HomeBentoLayout.SlotCount; i++)
            slotHosts[i].Children.Clear();

        for (int i = 0; i < HomeBentoLayout.SlotCount; i++)
        {
            HomeCardKind kind = slotCards[i];
            slotHosts[i].Children.Add(cardElements[kind]);
        }

        InvalidateCardLayoutCache();
        ApplyAllCardLayouts();
        ApplySlotChromeTheme();
        DispatcherQueue?.TryEnqueue(UpdateStageClipSize);
    }

    private void ApplySlotChromeTheme()
    {
        bool dark = ActualTheme != ElementTheme.Light;

        for (int i = 0; i < HomeBentoLayout.SlotCount; i++)
        {
            Border border = slotBorders[i];
            HomeCardKind kind = slotCards[i];
            bool isHovered = !isEditing && hoveredSlotIndex == i;

            if (kind == HomeCardKind.SingingPreview)
            {
                border.Background = new SolidColorBrush(Color.FromArgb(255, 0x16, 0x19, 0x20));
                if (stageHasSong && stageSwatchColor is { } argb)
                {
                    byte r = (byte)(argb >> 16);
                    byte g = (byte)(argb >> 8);
                    byte b = (byte)argb;
                    border.BorderBrush = new SolidColorBrush(Color.FromArgb(isHovered ? (byte)210 : (byte)148, r, g, b));
                }
                else if (isHovered)
                {
                    border.BorderBrush = new SolidColorBrush(Color.FromArgb(dark ? (byte)110 : (byte)120, 0x39, 0xC5, 0xBB));
                }
                else
                {
                    border.ClearValue(Border.BorderBrushProperty);
                }
            }
            else if (i == 0)
            {
                var gradient = new LinearGradientBrush
                {
                    StartPoint = new Point(0, 0),
                    EndPoint = new Point(1, 1)
                };
                if (dark)
                {
                    if (isHovered)
                    {
                        gradient.GradientStops.Add(new GradientStop { Color = Color.FromArgb(42, 0x39, 0xC5, 0xBB), Offset = 0.0 });
                        gradient.GradientStops.Add(new GradientStop { Color = Color.FromArgb(24, 0x39, 0xC5, 0xBB), Offset = 0.65 });
                        gradient.GradientStops.Add(new GradientStop { Color = Color.FromArgb(20, 0xFF, 0xFF, 0xFF), Offset = 1.0 });
                    }
                    else
                    {
                        gradient.GradientStops.Add(new GradientStop { Color = Color.FromArgb(32, 0x39, 0xC5, 0xBB), Offset = 0.0 });
                        gradient.GradientStops.Add(new GradientStop { Color = Color.FromArgb(18, 0x39, 0xC5, 0xBB), Offset = 0.65 });
                        gradient.GradientStops.Add(new GradientStop { Color = Color.FromArgb(13, 0xFF, 0xFF, 0xFF), Offset = 1.0 });
                    }
                }
                else
                {
                    if (isHovered)
                    {
                        gradient.GradientStops.Add(new GradientStop { Color = Color.FromArgb(48, 0x39, 0xC5, 0xBB), Offset = 0.0 });
                        gradient.GradientStops.Add(new GradientStop { Color = Color.FromArgb(24, 0x39, 0xC5, 0xBB), Offset = 0.65 });
                        gradient.GradientStops.Add(new GradientStop { Color = Color.FromArgb(228, 0xFF, 0xFF, 0xFF), Offset = 1.0 });
                    }
                    else
                    {
                        gradient.GradientStops.Add(new GradientStop { Color = Color.FromArgb(38, 0x39, 0xC5, 0xBB), Offset = 0.0 });
                        gradient.GradientStops.Add(new GradientStop { Color = Color.FromArgb(18, 0x39, 0xC5, 0xBB), Offset = 0.65 });
                        gradient.GradientStops.Add(new GradientStop { Color = Color.FromArgb(204, 0xFF, 0xFF, 0xFF), Offset = 1.0 });
                    }
                }

                border.Background = gradient;
                byte borderAlpha = !isHovered
                    ? (byte)118
                    : IsWheelControllableCard(kind)
                        ? (dark ? (byte)185 : (byte)175)
                        : (byte)165;
                border.BorderBrush = new SolidColorBrush(Color.FromArgb(borderAlpha, 0x39, 0xC5, 0xBB));
            }
            else if (isHovered && IsWheelControllableCard(kind))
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

        bool vocalHovered = !isEditing && hoveredSlotIndex is int vh && slotCards[vh] == HomeCardKind.VocalVolume;
        bool bgmHovered = !isEditing && hoveredSlotIndex is int bh && slotCards[bh] == HomeCardKind.BgmVolume;
        Color activeValueTint = dark ? Color.FromArgb(255, 0x5C, 0xDB, 0xD3) : Color.FromArgb(255, 0x16, 0x7A, 0x74);

        if (vocalHovered)
            VocalVolumeText.Foreground = new SolidColorBrush(activeValueTint);
        else
            VocalVolumeText.ClearValue(TextBlock.ForegroundProperty);

        if (bgmHovered)
            BgmVolumeText.Foreground = new SolidColorBrush(activeValueTint);
        else
            BgmVolumeText.ClearValue(TextBlock.ForegroundProperty);
    }

    private void ApplyStageAlbumColor(uint? swatchColor, bool hasSong, bool hasVideoFrame)
    {
        stageFluid.SetPresentation(hasSong ? swatchColor : null, homeActive && hasSong && !hasVideoFrame);
        if (!hasSong || swatchColor is not { } argb)
        {
            StageColorWash.Opacity = 0;
            StageScreenBorder.Background = new SolidColorBrush(Color.FromArgb(255, 0x16, 0x19, 0x20));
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
        if (!initialized || isEditing) return;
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
        if (isEditing && hoveredSlotIndex is not null)
        {
            hoveredSlotIndex = null;
            ApplySlotChromeTheme();
        }

        bool show = !isEditing && (stagePointerInside || stageButtonFocused || stageLoading);
        StageEnterButton.Opacity = show ? 1 : 0;
        StageEnterButton.IsHitTestVisible = show;
        StageEmptyPlaceholder.Opacity = !stageHasSong && show ? 0 : 1;
    }

    private void OnStageEnterClicked(object sender, RoutedEventArgs e)
    {
        if (!initialized || isEditing) return;
        StartSingingRequested?.Invoke();
    }

    private void OnHomeLoaded(object sender, RoutedEventArgs e)
    {
        UpdateResponsiveMetrics(HomeScrollViewer.ActualWidth, HomeScrollViewer.ActualHeight);
        InvalidateCardLayoutCache();
        ApplyAllCardLayouts();
        ApplySlotChromeTheme();
        UpdateStageClipSize();
        SyncFromController();
        SyncMeterTimer();
        stageFluid.SetPresentation(stageHasSong ? stageSwatchColor : null, homeActive && stageHasSong && !stageHasVideoFrame);
    }

    private void OnHomeUnloaded(object sender, RoutedEventArgs e)
    {
        if (isEditing) ExitEditMode();
        ClearCardHoverState();
        stagePointerInside = false;
        stageButtonFocused = false;
        RefreshStageEnterButtonVisibility();
        meterTimer.Stop();
        smoothedLevel = 0;
        MicLevelBar.Value = 0;
        MicLevelPercentText.Text = "0%";
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        if (!initialized) return;
        ApplySlotChromeTheme();
        if (isEditing) RefreshEditOverlays();
    }

    private void OnWorkspaceSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!initialized) return;
        UpdateResponsiveMetrics(e.NewSize.Width, e.NewSize.Height);
    }

    private void UpdateResponsiveMetrics(double width, double height)
    {
        if (width <= 0 || height <= 0) return;

        bool prevUltraNarrow = narrowLayout && lastWorkspaceWidth > 0 && lastWorkspaceWidth < 580;
        lastWorkspaceWidth = width;
        bool narrow = width < NarrowWidthBreakpoint;
        bool standard = !narrow && width >= StandardWidthBreakpoint && height >= StandardHeightBreakpoint;
        bool modeChanged = !responsiveApplied || narrow != narrowLayout || standard != standardDensity;
        bool nextUltraNarrow = narrow && width < 580;
        responsiveApplied = true;
        narrowLayout = narrow;
        standardDensity = standard;

        EditHintGroup.Visibility = width >= 480 ? Visibility.Visible : Visibility.Collapsed;
        EditHintText.Text = width >= 620 ? "拖动或依次点击两张卡片互换位置" : "拖动或点击互换";

        if (narrow)
        {
            if (modeChanged)
            {
                WorkspaceContainer.Padding = new Thickness(14, 10, 14, 16);
                BentoGrid.RowSpacing = 12;

                TopRowGrid.ColumnSpacing = 12;
                TopRowGrid.RowSpacing = 12;
                TopCol0.Width = new GridLength(1, GridUnitType.Star);
                TopCol1.Width = new GridLength(1, GridUnitType.Star);
                TopCol2.Width = new GridLength(0);
                TopSubRow0.Height = new GridLength(160);
                TopSubRow1.Height = new GridLength(136);
                Grid.SetRow(SlotBorder0, 0);
                Grid.SetColumn(SlotBorder0, 0);
                Grid.SetColumnSpan(SlotBorder0, 2);
                Grid.SetRow(SlotBorder1, 1);
                Grid.SetColumn(SlotBorder1, 0);
                Grid.SetColumnSpan(SlotBorder1, 1);
                Grid.SetRow(SlotBorder2, 1);
                Grid.SetColumn(SlotBorder2, 1);
                Grid.SetColumnSpan(SlotBorder2, 1);

                MiddleRowGrid.ColumnSpacing = 12;
                MiddleRowGrid.RowSpacing = 12;
                MidCol0.Width = new GridLength(1, GridUnitType.Star);
                MidCol1.Width = new GridLength(1, GridUnitType.Star);
                MidCol2.Width = new GridLength(0);
                MidSubRow0.Height = new GridLength(162);
                MidSubRow1.Height = new GridLength(144);
                Grid.SetRow(SlotBorder3, 0);
                Grid.SetColumn(SlotBorder3, 0);
                Grid.SetColumnSpan(SlotBorder3, 1);
                Grid.SetRow(SlotBorder4, 0);
                Grid.SetColumn(SlotBorder4, 1);
                Grid.SetColumnSpan(SlotBorder4, 1);
                Grid.SetRow(SlotBorder6, 1);
                Grid.SetColumn(SlotBorder6, 0);
                Grid.SetColumnSpan(SlotBorder6, 2);

                BentoRow0.Height = GridLength.Auto;
                BentoRow1.Height = GridLength.Auto;
                SlotBorder5.MinHeight = 96;
                BentoRow2.Height = GridLength.Auto;
                BentoRow3.Height = new GridLength(260);

                InvalidateCardLayoutCache();
                ApplyAllCardLayouts();
            }
            else if (prevUltraNarrow != nextUltraNarrow)
            {
                int effectsSlot = FindSlotIndex(HomeCardKind.SingingEffects);
                if (effectsSlot >= 0)
                {
                    appliedCardLayouts[effectsSlot] = null;
                    ApplyCardForSlot(effectsSlot);
                }
            }
            return;
        }

        double row0H = standard ? StandardRow0Height : CompactRow0Height;
        double row1H = standard ? StandardRow1Height : CompactRow1Height;
        double row2H = standard ? StandardRow2Height : CompactRow2Height;
        double minQueueH = standard ? StandardQueueMinHeight : CompactQueueMinHeight;

        if (modeChanged)
        {
            WorkspaceContainer.Padding = standard ? new Thickness(20, 10, 20, 18) : new Thickness(16, 8, 16, 16);
            BentoGrid.RowSpacing = 12;

            TopRowGrid.ColumnSpacing = 12;
            TopRowGrid.RowSpacing = 0;
            TopCol0.Width = new GridLength(2, GridUnitType.Star);
            TopCol1.Width = new GridLength(1, GridUnitType.Star);
            TopCol2.Width = new GridLength(1, GridUnitType.Star);
            TopSubRow0.Height = new GridLength(1, GridUnitType.Star);
            TopSubRow1.Height = new GridLength(0);
            Grid.SetRow(SlotBorder0, 0);
            Grid.SetColumn(SlotBorder0, 0);
            Grid.SetColumnSpan(SlotBorder0, 1);
            Grid.SetRow(SlotBorder1, 0);
            Grid.SetColumn(SlotBorder1, 1);
            Grid.SetColumnSpan(SlotBorder1, 1);
            Grid.SetRow(SlotBorder2, 0);
            Grid.SetColumn(SlotBorder2, 2);
            Grid.SetColumnSpan(SlotBorder2, 1);

            MiddleRowGrid.ColumnSpacing = 12;
            MiddleRowGrid.RowSpacing = 0;
            MidCol0.Width = new GridLength(1, GridUnitType.Star);
            MidCol1.Width = new GridLength(1, GridUnitType.Star);
            MidCol2.Width = new GridLength(1, GridUnitType.Star);
            MidSubRow0.Height = new GridLength(1, GridUnitType.Star);
            MidSubRow1.Height = new GridLength(0);
            Grid.SetRow(SlotBorder3, 0);
            Grid.SetColumn(SlotBorder3, 0);
            Grid.SetColumnSpan(SlotBorder3, 1);
            Grid.SetRow(SlotBorder4, 0);
            Grid.SetColumn(SlotBorder4, 1);
            Grid.SetColumnSpan(SlotBorder4, 1);
            Grid.SetRow(SlotBorder6, 0);
            Grid.SetColumn(SlotBorder6, 2);
            Grid.SetColumnSpan(SlotBorder6, 1);

            SlotBorder5.MinHeight = 0;
            BentoRow0.Height = new GridLength(row0H);
            BentoRow1.Height = new GridLength(row1H);
            BentoRow2.Height = new GridLength(row2H);

            InvalidateCardLayoutCache();
            ApplyAllCardLayouts();
        }

        double topRowH = TopUtilityRow.ActualHeight > 0 ? TopUtilityRow.ActualHeight : 32;
        double chromeH = WorkspaceContainer.Padding.Top + WorkspaceContainer.Padding.Bottom
            + topRowH + WorkspaceContainer.RowSpacing;
        double topThreeH = row0H + row1H + row2H + BentoGrid.RowSpacing * 3;
        double availableQueueH = Math.Floor(height - chromeH - topThreeH) - 1;
        double targetQueueH = Math.Min(MaxElasticQueueHeight, Math.Max(minQueueH, availableQueueH));
        if (!BentoRow3.Height.IsAbsolute || Math.Abs(BentoRow3.Height.Value - targetQueueH) >= 0.5)
            BentoRow3.Height = new GridLength(targetQueueH);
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
            ToolTipService.SetToolTip(InputDeviceBox, controller.SelectedInput?.Name ?? "麦克风输入设备");
            ToolTipService.SetToolTip(OutputDeviceBox, controller.SelectedOutput?.Name ?? "人声输出设备");

            bool controlsUnlocked = !controller.IsEnumerating && !controller.IsStarting;
            InputDeviceBox.IsEnabled = controlsUnlocked;
            OutputDeviceBox.IsEnabled = controlsUnlocked;
            AudioModeBox.IsEnabled = controlsUnlocked;
            RefreshDevicesButton.IsEnabled = controller.CanRefreshDevices;

            int modeIndex = controller.SelectedMode == MonitoringMode.Exclusive ? 1 : 0;
            if (AudioModeBox.SelectedIndex != modeIndex) AudioModeBox.SelectedIndex = modeIndex;
            AudioModeHintText.Text = controller.SelectedMode == MonitoringMode.Exclusive
                ? "独占模式占用所选设备，仅用于干声返听对照"
                : "共享低延迟可同时播放伴奏，适合日常演唱";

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

        string statusLine = controller.IsEnumerating ? "正在扫描音频设备…"
            : controller.IsStarting ? "正在准备实时返听…"
            : controller.StatusText;
        AudioStatusText.Text = statusLine;
        ToolTipService.SetToolTip(
            AudioStatusText,
            string.IsNullOrWhiteSpace(controller.StatusText) ? controller.UsageText : controller.StatusText);
    }

    private void UpdateMeterStateLabel()
    {
        if (controller is null)
        {
            MicLevelStateText.Text = "待机";
            return;
        }

        MicLevelStateText.Text = controller.IsMonitoringActive ? "耳返中"
            : controller.IsStarting ? "准备中"
            : controller.IsEnumerating ? "扫描中"
            : controller.IsMeterCapturing ? "试麦中"
            : controller.SelectedInput is null ? "无麦克风"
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
