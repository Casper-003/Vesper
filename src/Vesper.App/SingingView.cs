using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Vesper.Core;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.Text;

namespace Vesper.App;

internal sealed partial class SingingView : UserControl, IDisposable
{
    private static readonly Color MixerSecondaryTextColor = Color.FromArgb(0xC5, 0xFF, 0xFF, 0xFF);
    private static readonly Color MixerCautionTextColor = Color.FromArgb(0xFF, 0xFC, 0xE1, 0x00);
    private static readonly Color MixerDividerColor = Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF);
    private static readonly Color ToolbarDividerColor = Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF);

    private readonly SolidColorBrush mixerSecondaryTextBrush = new(MixerSecondaryTextColor);
    private readonly SolidColorBrush mixerCautionTextBrush = new(MixerCautionTextColor);
    private readonly SolidColorBrush mixerDividerBrush = new(MixerDividerColor);
    private readonly SolidColorBrush toolbarDividerBrush = new(ToolbarDividerColor);
    private readonly SolidColorBrush subtleNormalBrush = new(Colors.Transparent);
    private readonly SolidColorBrush subtleHoverBrush = new(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));
    private readonly SolidColorBrush subtlePressedBrush = new(Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF));
    private readonly SolidColorBrush subtleActiveBrush = new(Color.FromArgb(0x2C, 0xFF, 0xFF, 0xFF));

    private sealed class SeekSlider : Slider
    {
        protected override void OnPointerWheelChanged(PointerRoutedEventArgs e) => e.Handled = true;
    }

    internal readonly MediaPlayerElement Video = new() { AreTransportControlsEnabled = false, Stretch = Stretch.Uniform };
    private readonly Image firstFrame = new() { Stretch = Stretch.Uniform, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly FoliaLyricsStage lyricsStage = new() { Visibility = Visibility.Collapsed };
    private readonly Grid layout = new() { Background = new SolidColorBrush(Colors.Black) };
    private readonly Border toolbarBackdrop = new() { Height = 160, VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false };
    private readonly Grid toolbar = new() { RowSpacing = 10, Margin = new Thickness(32, 0, 32, 24), VerticalAlignment = VerticalAlignment.Bottom };
    internal readonly Slider Progress = new SeekSlider { Minimum = 0, Maximum = 1, HorizontalAlignment = HorizontalAlignment.Stretch, IsThumbToolTipEnabled = true };
    private readonly ProgressBar readOnlyProgress = new() { Minimum = 0, Maximum = 1, Height = 4, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock elapsed = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF)) };
    private readonly TextBlock duration = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, Foreground = new SolidColorBrush(Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF)) };
    private readonly TextBlock songTitleText = new() { FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Colors.White), TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
    private readonly TextBlock songArtistText = new() { FontSize = 12, Foreground = new SolidColorBrush(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF)), TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1, Visibility = Visibility.Collapsed };

    internal readonly Button Back = FluentVectorIconButton("arrow-left", 16, "返回选歌");
    internal readonly Button Previous = FluentVectorIconButton("previous", 16, "上一首");
    internal readonly Button Pause = PrimaryPlayButton("pause", "暂停演唱");
    internal readonly Button Next = FluentVectorIconButton("next", 16, "下一首");
    internal readonly Button BgmVolumeButton = FluentVectorIconButton("volume", 16, "音乐音量");
    internal readonly Button VocalVolumeButton = FluentVectorIconButton("mic", 16, "人声音量");
    internal readonly Button QueueShortcutButton = FluentVectorIconButton("queue", 16, "待播列表");
    internal readonly Button AccompanimentShortcutButton = FluentVectorIconButton("accompaniment", 16, "原/伴唱");
    internal readonly Button KeyShiftShortcutButton = FluentVectorIconButton("key-shift", 16, "伴奏升降调：原调");
    internal readonly Button ReverbShortcutButton = FluentVectorIconButton("reverb", 16, "混响：关闭");
    internal readonly Button LyricsButton = FluentVectorIconButton("lyrics", 16, "歌词与效果");
    internal readonly Button MixerButton = FluentVectorIconButton("mixer", 16, "调音");
    internal readonly Button DrawerOverflowButton = FluentVectorIconButton("more", 16, "更多面板");
    internal readonly Button ExitButton = FluentVectorIconButton("stop", 15, "退出本场");

    // Forced-fixed bottom-bar volume flyouts (music/accompaniment & vocal)
    private readonly Flyout bgmVolumeFlyout = new() { Placement = FlyoutPlacementMode.Top, ShouldConstrainToRootBounds = true };
    private readonly Flyout vocalVolumeFlyout = new() { Placement = FlyoutPlacementMode.Top, ShouldConstrainToRootBounds = true };
    private readonly Button toolbarBgmMuteButton = CreateMixerMuteButton("静音音乐");
    private readonly FontIcon toolbarBgmMuteIcon = new() { Glyph = "\uE994", FontSize = 15 };
    private readonly TextBlock toolbarBgmValueText = CreateTabularText("60%", 12.5, FontWeights.SemiBold, 38);
    private readonly Slider toolbarBgmSlider = CreateMixerSlider("音乐音量", 60);
    private readonly Button toolbarVocalMuteButton = CreateMixerMuteButton("静音人声");
    private readonly FontIcon toolbarVocalMuteIcon = new() { Glyph = "\uE720", FontSize = 15 };
    private readonly TextBlock toolbarVocalValueText = CreateTabularText("20%", 12.5, FontWeights.SemiBold, 38);
    private readonly Slider toolbarVocalSlider = CreateMixerSlider("人声音量", 20);
    private bool bgmFlyoutOpen, vocalFlyoutOpen, syncingToolbarVolumes;
    private bool lastToolbarBgmMuted, lastToolbarVocalMuted;

    internal readonly Button Start = new() { Content = "开始演唱", HorizontalAlignment = HorizontalAlignment.Center, MinWidth = 120, Height = 36, CornerRadius = new CornerRadius(6) };
    internal readonly Button WaitingExitButton = new() { Content = "退出本场", HorizontalAlignment = HorizontalAlignment.Center, MinWidth = 120, Height = 36, CornerRadius = new CornerRadius(6) };
    private readonly StackPanel waitingActions = new() { Orientation = Orientation.Horizontal, Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) };
    private bool waitingExitIsPrimary;
    private readonly TextBlock waitingTitle = new() { FontSize = 28, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center };
    private readonly TextBlock waitingText = new() { FontSize = 16, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 560 };
    private readonly StackPanel waiting = new() { Spacing = 18, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(32, 24, 32, 156) };
    private readonly ProgressRing loading = new() { Width = 32, Height = 32, IsActive = false, Visibility = Visibility.Collapsed };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly DispatcherTimer mixerMeterTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };

    private readonly CompositeTransform expansion = new();
    private readonly TranslateTransform toolbarTranslate = new();
    private readonly Windows.UI.ViewManagement.UISettings uiSettings = new();
    private MonitoringPanel? boundMonitoring;
    private bool monitoringSubscribed, syncingMixer;
    private double lastNonZeroBgmVolume = 60, lastNonZeroVocalVolume = 20, mixerSmoothedLevel;
    private Storyboard? transition, chromeTransition;
    private TaskCompletionSource? transitionCompletion;
    private bool syncing, dragging, keyboardInControls, active, pinned, wasPaused, allowSeek = true, controlsShown = true, dialogOpen;
    private int chromeAnimationRevision;
    private TimeSpan lastPosition, lastLength;
    private long lastInteraction;
    private string pauseLabel = "";
    private SingingKeyBindings currentKeyBindings = SingingKeyBindings.Defaults;

    internal bool ControlsVisible => controlsShown;
    internal int ChromeAnimationRevision => chromeAnimationRevision;
    internal Grid ToolbarElement => toolbar;
    internal bool IsDragging => dragging;
    internal bool IsDrawerOpen => drawerOpen;
    internal bool IsMixerOpen => drawerOpen && activeDrawerTab == SingingDrawerTab.Tuning;
    internal SingingDrawerTab ActiveDrawerTab => activeDrawerTab;
    internal SingingKeyBindings KeyBindings => currentKeyBindings;

    public event Action? ReturnRequested, PauseRequested, PreviousRequested, NextRequested, ExitRequested, StartRequested, ManageLyricsRequested;
    public event Action<TimeSpan>? SeekRequested;
    public event Action<SingingKeyBindings>? KeyBindingsChanged;

    public SingingView()
    {
        RequestedTheme = ElementTheme.Dark; IsTabStop = true; Content = layout;
        layout.Children.Add(Video); layout.Children.Add(firstFrame); layout.Children.Add(lyricsStage);
        InitializeSeparationWaitOverlay();
        waitingActions.Children.Add(Start); waitingActions.Children.Add(WaitingExitButton);
        waiting.Children.Add(loading); waiting.Children.Add(waitingTitle); waiting.Children.Add(waitingText); waiting.Children.Add(waitingActions);
        layout.Children.Add(waiting);

        InitializeDrawerOverlay();

        var backdropGrad = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        backdropGrad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0x00, 0, 0, 0), Offset = 0.0 });
        backdropGrad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0x88, 0, 0, 0), Offset = 0.55 });
        backdropGrad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xD8, 0, 0, 0), Offset = 1.0 });
        toolbarBackdrop.Background = backdropGrad;
        layout.Children.Add(toolbarBackdrop);

        Typography.SetNumeralAlignment(elapsed, FontNumeralAlignment.Tabular);
        Typography.SetNumeralAlignment(duration, FontNumeralAlignment.Tabular);
        toolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        toolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var timeline = new Grid { ColumnSpacing = 12 };
        timeline.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        timeline.ColumnDefinitions.Add(new ColumnDefinition());
        timeline.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        var track = new Grid(); track.Children.Add(readOnlyProgress); track.Children.Add(Progress);
        timeline.Children.Add(elapsed); Grid.SetColumn(track, 1); timeline.Children.Add(track);
        Grid.SetColumn(duration, 2); timeline.Children.Add(duration); toolbar.Children.Add(timeline);

        var buttons = new Grid { ColumnSpacing = 16 };
        buttons.ColumnDefinitions.Add(new ColumnDefinition());
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        buttons.ColumnDefinitions.Add(new ColumnDefinition());

        var songInfoPanel = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        songInfoPanel.Children.Add(songTitleText);
        songInfoPanel.Children.Add(songArtistText);
        var leftGroup = new Grid { ColumnSpacing = 10, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        leftGroup.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        leftGroup.ColumnDefinitions.Add(new ColumnDefinition());
        leftGroup.Children.Add(Back);
        Grid.SetColumn(songInfoPanel, 1);
        leftGroup.Children.Add(songInfoPanel);
        buttons.Children.Add(leftGroup);

        var central = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        central.Children.Add(Previous); central.Children.Add(Pause); central.Children.Add(Next); Grid.SetColumn(central, 1); buttons.Children.Add(central);

        var fixedVolumeTools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        fixedVolumeTools.Children.Add(BgmVolumeButton);
        fixedVolumeTools.Children.Add(VocalVolumeButton);
        var volumeSeparator = new Border
        {
            Width = 1, Height = 20, CornerRadius = new CornerRadius(0.5),
            Background = toolbarDividerBrush, Margin = new Thickness(8, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var rightTools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        KeyShiftShortcutButton.Visibility = Visibility.Collapsed;
        ReverbShortcutButton.Visibility = Visibility.Collapsed;
        rightTools.Children.Add(QueueShortcutButton);
        rightTools.Children.Add(AccompanimentShortcutButton);
        rightTools.Children.Add(KeyShiftShortcutButton);
        rightTools.Children.Add(ReverbShortcutButton);
        rightTools.Children.Add(LyricsButton);
        rightTools.Children.Add(MixerButton);
        rightTools.Children.Add(DrawerOverflowButton);
        var exitSeparator = new Border
        {
            Width = 1, Height = 20, CornerRadius = new CornerRadius(0.5),
            Background = toolbarDividerBrush, Margin = new Thickness(8, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var rightGroup = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        rightGroup.Children.Add(fixedVolumeTools);
        rightGroup.Children.Add(volumeSeparator);
        rightGroup.Children.Add(rightTools);
        rightGroup.Children.Add(exitSeparator);
        rightGroup.Children.Add(ExitButton);
        Grid.SetColumn(rightGroup, 2); buttons.Children.Add(rightGroup);
        Grid.SetRow(buttons, 1); toolbar.Children.Add(buttons);
        toolbar.RenderTransform = toolbarTranslate;
        layout.Children.Add(toolbar);

        InitializeToolbarVolumeFlyouts();

        AttachDrawerToLayout();
        RenderTransform = expansion; RenderTransformOrigin = new Point(.5, .5);
        TabFocusNavigation = KeyboardNavigationMode.Cycle;
        Back.Click += (_, _) => ReturnRequested?.Invoke();
        Previous.Click += (_, _) => PreviousRequested?.Invoke();
        Pause.Click += (_, _) => PauseRequested?.Invoke();
        Next.Click += (_, _) => NextRequested?.Invoke();
        QueueShortcutButton.Click += (_, _) => ToggleDrawer(SingingDrawerTab.Queue);
        AccompanimentShortcutButton.Click += (_, _) => { Interact(); AccompanimentShortcutClicked?.Invoke(); };
        KeyShiftShortcutButton.Click += (_, _) =>
        {
            OpenDrawer(SingingDrawerTab.Tuning);
            tuningTabScroll.ChangeView(null, 0, null, true);
        };
        ReverbShortcutButton.Click += (_, _) => { Interact(); boundMonitoring?.CycleReverbPreset(); };
        LyricsButton.Click += (_, _) => ToggleDrawer(SingingDrawerTab.Lyrics);
        MixerButton.Click += (_, _) => ToggleDrawer(SingingDrawerTab.Tuning);
        DrawerOverflowButton.Click += (_, _) => ToggleDrawer(activeDrawerTab);
        ExitButton.Click += (_, _) => ExitRequested?.Invoke();
        WaitingExitButton.Click += (_, _) => ExitRequested?.Invoke();
        Start.Click += (_, _) => StartRequested?.Invoke();
        lyricsStage.ManageLyricsRequested += () =>
        {
            ManageLyricsRequested?.Invoke();
            OpenDrawer(SingingDrawerTab.Lyrics);
        };
        lyricsStage.StylesChanged += () => DispatcherQueue?.TryEnqueue(SyncFoliaStyleSection);
        lyricsStage.SeekRequested += value => { if (allowSeek) { Interact(); SeekRequested?.Invoke(value); } };
        lyricsStage.Interacted += Interact;
        lyricsStage.KeyPressed += key => TryDispatchKey(key, originalSource: null, isRepeat: false);
        Progress.ValueChanged += (_, _) => { if (!syncing && allowSeek) { Interact(); SeekRequested?.Invoke(TimeSpan.FromSeconds(Progress.Value)); } };
        Progress.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => { dragging = true; Interact(); }), true);
        void EndDrag() { dragging = false; Interact(); }
        Progress.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, _) => EndDrag()), true);
        Progress.AddHandler(PointerCanceledEvent, new PointerEventHandler((_, _) => EndDrag()), true);
        Progress.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, _) => EndDrag()), true);
        AddHandler(PointerMovedEvent, new PointerEventHandler((_, _) => Interact()), true);
        AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => Interact()), true);
        toolbar.GotFocus += (_, e) => keyboardInControls = e.OriginalSource is Control { FocusState: FocusState.Keyboard };
        // Hiding the bar can itself move focus. That is not a new user action and
        // must not immediately reopen the controls after continuing the song.
        toolbar.LostFocus += (_, _) => keyboardInControls = false;
        PreviewKeyDown += OnSingingPreviewKeyDown;
        timer.Tick += (_, _) => RefreshVisibility();
        mixerMeterTimer.Tick += OnMixerMeterTick;
        Loaded += (_, _) =>
        {
            timer.Start();
            EnsureMonitoringSubscribed();
            SyncMixerFromMonitoring();
            SyncToolbarVolumeControls();
            SyncToolbarButtonStates();
            EnsurePivotIndicatorTransitions();
        };
        Unloaded += (_, _) =>
        {
            timer.Stop();
            StopChromeTransition();
            StopDrawerTabTransition();
            ClearPivotIndicatorTransitions();
            CloseDrawer(immediate: true);
            UnsubscribeMonitoring();
        };
        AutomationProperties.SetName(Progress, "演唱进度");
        AutomationProperties.SetName(readOnlyProgress, "演唱进度，仅显示");
        AutomationProperties.SetName(this, "演唱界面");
        ConfigureFluentToolbarStyles();
        ApplyToolbarShortcuts(currentShortcuts);
        ApplyKeyBindings(currentKeyBindings);
    }

    internal void BindMonitoring(MonitoringPanel controller)
    {
        if (ReferenceEquals(boundMonitoring, controller))
        {
            EnsureMonitoringSubscribed();
            SyncMixerFromMonitoring();
            return;
        }
        UnsubscribeMonitoring();
        boundMonitoring = controller;
        EnsureMonitoringSubscribed();
        SyncMixerFromMonitoring();
    }

    internal void UnbindMonitoring()
    {
        CloseDrawer(immediate: true);
        UnsubscribeMonitoring();
        boundMonitoring = null;
    }

    private void EnsureMonitoringSubscribed()
    {
        if (boundMonitoring is null || monitoringSubscribed) return;
        boundMonitoring.StateChanged += OnMonitoringStateChanged;
        monitoringSubscribed = true;
    }

    private void UnsubscribeMonitoring()
    {
        if (boundMonitoring is not null && monitoringSubscribed)
            boundMonitoring.StateChanged -= OnMonitoringStateChanged;
        monitoringSubscribed = false;
    }

    private void OnMonitoringStateChanged()
    {
        SyncReverbShortcutAppearance();
        SyncToolbarVolumeControls();
        if (!drawerOpen) return;
        SyncMixerFromMonitoring();
        SyncMixerMeterTimer();
    }

    private void ConfigureFluentToolbarStyles()
    {
        Start.Style = Application.Current.Resources["AccentButtonStyle"] as Style;
        waitingExitIsPrimary = true;
        ApplyGlassWaitButtonStyle(WaitingExitButton, asPrimaryAccent: true);
        AutomationProperties.SetName(WaitingExitButton, "退出本场");

        // 无外圈标准 Fluent 透明图标按钮（参考 Windows Media Player 底栏）
        var subtleDisabled = new SolidColorBrush(Colors.Transparent);
        var transparentBrush = new SolidColorBrush(Colors.Transparent);

        foreach (var button in new[] { Back, Previous, Next, BgmVolumeButton, VocalVolumeButton, QueueShortcutButton, AccompanimentShortcutButton, KeyShiftShortcutButton, ReverbShortcutButton, LyricsButton, MixerButton, DrawerOverflowButton })
            ApplyFluentIconButtonResources(button, subtleNormalBrush, subtleHoverBrush, subtlePressedBrush, subtleDisabled, transparentBrush);

        ApplyFluentIconButtonResources(
            ExitButton,
            subtleNormalBrush,
            new SolidColorBrush(Color.FromArgb(0x36, 0xE8, 0x11, 0x23)),
            new SolidColorBrush(Color.FromArgb(0x24, 0xE8, 0x11, 0x23)),
            subtleDisabled,
            transparentBrush);

        // 标准 Fluent 圆形主播放/暂停钮
        var playNormal = new SolidColorBrush(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));
        var playHover = new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
        var playPressed = new SolidColorBrush(Color.FromArgb(0xD8, 0xE8, 0xE8, 0xEC));
        var playDisabled = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
        var playForeground = new SolidColorBrush(Color.FromArgb(0xFF, 0x14, 0x16, 0x1A));
        var playDisabledFg = new SolidColorBrush(Color.FromArgb(0x70, 0x14, 0x16, 0x1A));

        Pause.Background = playNormal;
        Pause.Foreground = playForeground;
        Pause.BorderThickness = new Thickness(0);
        Pause.Resources["ButtonBackground"] = playNormal;
        Pause.Resources["ButtonBackgroundPointerOver"] = playHover;
        Pause.Resources["ButtonBackgroundPressed"] = playPressed;
        Pause.Resources["ButtonBackgroundDisabled"] = playDisabled;
        Pause.Resources["ButtonForeground"] = playForeground;
        Pause.Resources["ButtonForegroundPointerOver"] = playForeground;
        Pause.Resources["ButtonForegroundPressed"] = playForeground;
        Pause.Resources["ButtonForegroundDisabled"] = playDisabledFg;
        Pause.Resources["ButtonBorderBrush"] = transparentBrush;
        Pause.Resources["ButtonBorderBrushPointerOver"] = transparentBrush;
        Pause.Resources["ButtonBorderBrushPressed"] = transparentBrush;
        Pause.Resources["ButtonBorderBrushDisabled"] = transparentBrush;

        Progress.Resources["SliderTrackFill"] = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
        Progress.Resources["SliderTrackFillPointerOver"] = new SolidColorBrush(Color.FromArgb(0x58, 0xFF, 0xFF, 0xFF));
        Progress.Resources["SliderTrackFillPressed"] = new SolidColorBrush(Color.FromArgb(0x58, 0xFF, 0xFF, 0xFF));
    }

    private static void ApplyFluentIconButtonResources(
        Button button,
        Brush normal,
        Brush hover,
        Brush pressed,
        Brush disabled,
        Brush border)
    {
        button.Background = normal;
        button.BorderThickness = new Thickness(0);
        button.Resources["ButtonBackground"] = normal;
        button.Resources["ButtonBackgroundPointerOver"] = hover;
        button.Resources["ButtonBackgroundPressed"] = pressed;
        button.Resources["ButtonBackgroundDisabled"] = disabled;
        button.Resources["ButtonBorderBrush"] = border;
        button.Resources["ButtonBorderBrushPointerOver"] = border;
        button.Resources["ButtonBorderBrushPressed"] = border;
        button.Resources["ButtonBorderBrushDisabled"] = border;
    }

    internal static AcrylicBrush CreateGlassMaterial() => Material();

    private static AcrylicBrush Material() => new()
    {
        TintColor = Color.FromArgb(255, 28, 28, 32), TintOpacity = .35,
        TintLuminosityOpacity = .5, AlwaysUseFallback = false,
        FallbackColor = Color.FromArgb(255, 48, 48, 52)
    };

    private static Button FluentVectorIconButton(string kind, double size, string name)
    {
        var button = new Button
        {
            Width = 36, Height = 36, Padding = new Thickness(0), CornerRadius = new CornerRadius(6),
            Content = FluentMediaIcons.Create(kind, size)
        };
        AutomationProperties.SetName(button, name); ToolTipService.SetToolTip(button, name);
        return button;
    }

    private void InitializeToolbarVolumeFlyouts()
    {
        toolbarBgmMuteButton.Content = toolbarBgmMuteIcon;
        toolbarVocalMuteButton.Content = toolbarVocalMuteIcon;
        toolbarBgmSlider.Width = 176;
        toolbarVocalSlider.Width = 176;

        bgmVolumeFlyout.Content = BuildToolbarVolumeFlyoutContent("音乐音量", toolbarBgmValueText, toolbarBgmMuteButton, toolbarBgmSlider);
        vocalVolumeFlyout.Content = BuildToolbarVolumeFlyoutContent("人声音量", toolbarVocalValueText, toolbarVocalMuteButton, toolbarVocalSlider);

        Style presenterStyle = new(typeof(FlyoutPresenter));
        presenterStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(14, 12, 14, 12)));
        presenterStyle.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(8)));
        presenterStyle.Setters.Add(new Setter(Control.BackgroundProperty, CreateDrawerMaterial()));
        presenterStyle.Setters.Add(new Setter(Control.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF))));
        presenterStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        presenterStyle.Setters.Add(new Setter(FrameworkElement.RequestedThemeProperty, ElementTheme.Dark));
        bgmVolumeFlyout.FlyoutPresenterStyle = presenterStyle;
        vocalVolumeFlyout.FlyoutPresenterStyle = presenterStyle;

        BgmVolumeButton.Flyout = bgmVolumeFlyout;
        VocalVolumeButton.Flyout = vocalVolumeFlyout;

        bgmVolumeFlyout.Opened += (_, _) =>
        {
            bgmFlyoutOpen = true;
            Interact();
            SyncToolbarVolumeControls();
            SyncToolbarButtonStates();
        };
        bgmVolumeFlyout.Closed += (_, _) =>
        {
            bgmFlyoutOpen = false;
            Interact();
            SyncToolbarButtonStates();
            RefreshVisibility();
        };
        vocalVolumeFlyout.Opened += (_, _) =>
        {
            vocalFlyoutOpen = true;
            Interact();
            SyncToolbarVolumeControls();
            SyncToolbarButtonStates();
        };
        vocalVolumeFlyout.Closed += (_, _) =>
        {
            vocalFlyoutOpen = false;
            Interact();
            SyncToolbarButtonStates();
            RefreshVisibility();
        };

        toolbarBgmSlider.ValueChanged += (_, e) =>
        {
            toolbarBgmValueText.Text = $"{Math.Round(e.NewValue):0}%";
            if (syncingToolbarVolumes) return;
            Interact();
            if (e.NewValue > 0.5) lastNonZeroBgmVolume = e.NewValue;
            if (boundMonitoring is not null) boundMonitoring.BgmVolume = e.NewValue;
            SyncToolbarVolumeControls();
        };
        toolbarVocalSlider.ValueChanged += (_, e) =>
        {
            toolbarVocalValueText.Text = $"{Math.Round(e.NewValue):0}%";
            if (syncingToolbarVolumes) return;
            Interact();
            if (e.NewValue > 0.5) lastNonZeroVocalVolume = e.NewValue;
            if (boundMonitoring is not null) boundMonitoring.VocalVolume = e.NewValue;
            SyncToolbarVolumeControls();
        };
        toolbarBgmMuteButton.Click += OnMixerBgmMuteClicked;
        toolbarVocalMuteButton.Click += OnMixerVocalMuteClicked;

        BgmVolumeButton.PointerWheelChanged += (_, e) =>
        {
            int delta = e.GetCurrentPoint(BgmVolumeButton).Properties.MouseWheelDelta;
            if (delta == 0) return;
            e.Handled = true;
            Interact();
            double current = boundMonitoring?.BgmVolume ?? toolbarBgmSlider.Value;
            double next = Math.Clamp(Math.Round(current + (delta > 0 ? 5 : -5)), 0, 100);
            if (next > 0.5) lastNonZeroBgmVolume = next;
            if (boundMonitoring is not null) boundMonitoring.BgmVolume = next;
            else toolbarBgmSlider.Value = next;
            SyncToolbarVolumeControls();
        };
        VocalVolumeButton.PointerWheelChanged += (_, e) =>
        {
            int delta = e.GetCurrentPoint(VocalVolumeButton).Properties.MouseWheelDelta;
            if (delta == 0) return;
            e.Handled = true;
            Interact();
            double current = boundMonitoring?.VocalVolume ?? toolbarVocalSlider.Value;
            double next = Math.Clamp(Math.Round(current + (delta > 0 ? 5 : -5)), 0, 100);
            if (next > 0.5) lastNonZeroVocalVolume = next;
            if (boundMonitoring is not null) boundMonitoring.VocalVolume = next;
            else toolbarVocalSlider.Value = next;
            SyncToolbarVolumeControls();
        };
    }

    private StackPanel BuildToolbarVolumeFlyoutContent(string title, TextBlock valueText, Button muteButton, Slider slider)
    {
        var panel = new StackPanel { Spacing = 8, RequestedTheme = ElementTheme.Dark };
        var header = new Grid { ColumnSpacing = 10 };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Colors.White),
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(valueText, 1);
        header.Children.Add(valueText);
        panel.Children.Add(header);

        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(muteButton);
        Grid.SetColumn(slider, 1);
        row.Children.Add(slider);
        panel.Children.Add(row);
        return panel;
    }

    internal void SyncToolbarVolumeControls()
    {
        syncingToolbarVolumes = true;
        try
        {
            double bgm = boundMonitoring?.BgmVolume ?? toolbarBgmSlider.Value;
            double vocal = boundMonitoring?.VocalVolume ?? toolbarVocalSlider.Value;

            if (Math.Abs(toolbarBgmSlider.Value - bgm) > 0.05) toolbarBgmSlider.Value = bgm;
            toolbarBgmValueText.Text = $"{Math.Round(bgm):0}%";
            if (bgm > 0.5) lastNonZeroBgmVolume = bgm;

            if (Math.Abs(toolbarVocalSlider.Value - vocal) > 0.05) toolbarVocalSlider.Value = vocal;
            toolbarVocalValueText.Text = $"{Math.Round(vocal):0}%";
            if (vocal > 0.5) lastNonZeroVocalVolume = vocal;

            bool bgmMuted = bgm <= 0.5;
            if (bgmMuted != lastToolbarBgmMuted)
            {
                lastToolbarBgmMuted = bgmMuted;
                BgmVolumeButton.Content = FluentMediaIcons.Create(bgmMuted ? "mute" : "volume", 16);
            }
            toolbarBgmMuteIcon.Glyph = bgmMuted ? "\uE74F" : bgm <= 33 ? "\uE993" : bgm <= 66 ? "\uE994" : "\uE995";
            ToolTipService.SetToolTip(toolbarBgmMuteButton, bgmMuted ? "取消静音音乐" : "静音音乐");
            string bgmTip = bgmMuted ? "音乐音量：已静音（点击调节，滚轮微调）" : $"音乐音量 {Math.Round(bgm):0}%（点击调节，滚轮微调）";
            ToolTipService.SetToolTip(BgmVolumeButton, bgmTip);
            AutomationProperties.SetName(BgmVolumeButton, bgmTip);

            bool vocalMuted = vocal <= 0.5;
            if (vocalMuted != lastToolbarVocalMuted)
            {
                lastToolbarVocalMuted = vocalMuted;
                VocalVolumeButton.Content = FluentMediaIcons.Create(vocalMuted ? "mic-mute" : "mic", 16);
            }
            toolbarVocalMuteIcon.Glyph = vocalMuted ? "\uEC54" : "\uE720";
            ToolTipService.SetToolTip(toolbarVocalMuteButton, vocalMuted ? "取消静音人声" : "静音人声");
            string vocalTip = vocalMuted ? "人声音量：已静音（点击调节，滚轮微调）" : $"人声音量 {Math.Round(vocal):0}%（点击调节，滚轮微调）";
            ToolTipService.SetToolTip(VocalVolumeButton, vocalTip);
            AutomationProperties.SetName(VocalVolumeButton, vocalTip);
        }
        finally
        {
            syncingToolbarVolumes = false;
        }
    }

    private static Button PrimaryPlayButton(string kind, string name)
    {
        var button = new Button
        {
            Width = 44, Height = 44, Padding = new Thickness(0), CornerRadius = new CornerRadius(22),
            Content = FluentMediaIcons.Create(kind, 18)
        };
        AutomationProperties.SetName(button, name); ToolTipService.SetToolTip(button, name);
        return button;
    }

    public void Interact() { lastInteraction = Environment.TickCount64; SetChromeVisible(true); }

    private void RefreshVisibility()
    {
        bool visible = !active || pinned || dragging || keyboardInControls || drawerOpen || bgmFlyoutOpen || vocalFlyoutOpen || Environment.TickCount64 - lastInteraction < 3000;
        SetChromeVisible(visible);
    }

    private void StopChromeTransition()
    {
        chromeAnimationRevision++;
        chromeTransition?.Stop();
        chromeTransition = null;
    }

    private void SetChromeVisible(bool visible, bool immediate = false)
    {
        lyricsStage.SetChromeVisible(visible);

        if (!immediate && visible == controlsShown
            && (chromeTransition is not null || toolbar.Visibility == (visible ? Visibility.Visible : Visibility.Collapsed)))
            return;

        bool wasVisible = toolbar.Visibility == Visibility.Visible;
        double startY = wasVisible ? toolbarTranslate.Y : 20;
        double startBarOpacity = wasVisible ? toolbar.Opacity : 0;
        double startBackdropOpacity = wasVisible ? toolbarBackdrop.Opacity : 0;

        controlsShown = visible;
        int rev = ++chromeAnimationRevision;
        chromeTransition?.Stop();
        chromeTransition = null;

        if (immediate || !IsLoaded || !uiSettings.AnimationsEnabled || (!visible && !wasVisible))
        {
            var vis = visible ? Visibility.Visible : Visibility.Collapsed;
            toolbar.Visibility = vis;
            toolbarBackdrop.Visibility = vis;
            toolbar.IsHitTestVisible = visible;
            toolbar.Opacity = visible ? 1 : 0;
            toolbarBackdrop.Opacity = visible ? 1 : 0;
            toolbarTranslate.Y = 0;
            return;
        }

        toolbar.Opacity = startBarOpacity;
        toolbarBackdrop.Opacity = startBackdropOpacity;
        toolbarTranslate.Y = startY;

        var storyboard = new Storyboard();
        chromeTransition = storyboard;

        if (visible)
        {
            toolbar.Visibility = Visibility.Visible;
            toolbarBackdrop.Visibility = Visibility.Visible;
            toolbar.IsHitTestVisible = true;

            var slideIn = new DoubleAnimation
            {
                From = startY,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(220),
                EnableDependentAnimation = true,
                EasingFunction = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 4.0 }
            };
            Storyboard.SetTarget(slideIn, toolbarTranslate);
            Storyboard.SetTargetProperty(slideIn, nameof(TranslateTransform.Y));
            storyboard.Children.Add(slideIn);

            var fadeBarIn = new DoubleAnimation
            {
                From = startBarOpacity,
                To = 1,
                Duration = TimeSpan.FromMilliseconds(200),
                EnableDependentAnimation = true
            };
            Storyboard.SetTarget(fadeBarIn, toolbar);
            Storyboard.SetTargetProperty(fadeBarIn, nameof(Opacity));
            storyboard.Children.Add(fadeBarIn);

            var fadeBackdropIn = new DoubleAnimation
            {
                From = startBackdropOpacity,
                To = 1,
                Duration = TimeSpan.FromMilliseconds(220),
                EnableDependentAnimation = true
            };
            Storyboard.SetTarget(fadeBackdropIn, toolbarBackdrop);
            Storyboard.SetTargetProperty(fadeBackdropIn, nameof(Opacity));
            storyboard.Children.Add(fadeBackdropIn);
        }
        else
        {
            toolbar.IsHitTestVisible = false;

            var slideOut = new DoubleAnimation
            {
                From = startY,
                To = 20,
                Duration = TimeSpan.FromMilliseconds(180),
                EnableDependentAnimation = true,
                EasingFunction = new ExponentialEase { EasingMode = EasingMode.EaseIn, Exponent = 3.2 }
            };
            Storyboard.SetTarget(slideOut, toolbarTranslate);
            Storyboard.SetTargetProperty(slideOut, nameof(TranslateTransform.Y));
            storyboard.Children.Add(slideOut);

            var fadeBarOut = new DoubleAnimation
            {
                From = startBarOpacity,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(170),
                EnableDependentAnimation = true
            };
            Storyboard.SetTarget(fadeBarOut, toolbar);
            Storyboard.SetTargetProperty(fadeBarOut, nameof(Opacity));
            storyboard.Children.Add(fadeBarOut);

            var fadeBackdropOut = new DoubleAnimation
            {
                From = startBackdropOpacity,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(180),
                EnableDependentAnimation = true
            };
            Storyboard.SetTarget(fadeBackdropOut, toolbarBackdrop);
            Storyboard.SetTargetProperty(fadeBackdropOut, nameof(Opacity));
            storyboard.Children.Add(fadeBackdropOut);
        }

        storyboard.Completed += (_, _) =>
        {
            if (rev != chromeAnimationRevision) return;
            chromeTransition = null;
            if (controlsShown)
            {
                toolbar.Opacity = 1;
                toolbarBackdrop.Opacity = 1;
                toolbarTranslate.Y = 0;
                storyboard.Stop();
            }
            else
            {
                toolbar.Opacity = 0;
                toolbarBackdrop.Opacity = 0;
                toolbarTranslate.Y = 0;
                toolbar.Visibility = Visibility.Collapsed;
                toolbarBackdrop.Visibility = Visibility.Collapsed;
                storyboard.Stop();
            }
        };
        storyboard.Begin();
    }

    internal void UpdateSongInfo(string title, string artist)
    {
        songTitleText.Text = title;
        songTitleText.Visibility = string.IsNullOrWhiteSpace(title) ? Visibility.Collapsed : Visibility.Visible;
        bool hasArtist = !string.IsNullOrWhiteSpace(artist) && !string.Equals(artist, "未知艺人", StringComparison.Ordinal);
        songArtistText.Text = hasArtist ? artist : "";
        songArtistText.Visibility = hasArtist ? Visibility.Visible : Visibility.Collapsed;
    }

    public void SetActive(bool value)
    {
        active = value; dragging = keyboardInControls = false;
        if (!value)
        {
            bgmVolumeFlyout.Hide();
            vocalVolumeFlyout.Hide();
            CloseDrawer(immediate: true);
        }
        else
        {
            SyncMixerFromMonitoring();
            SyncToolbarVolumeControls();
        }
        lyricsStage.SetActive(value && lyricsStage.Visibility == Visibility.Visible);
        SyncSeparationWaitFluidActive();
        if (value) { Interact(); Focus(FocusState.Programmatic); }
    }

    internal void SetDialogOpen(bool open) => dialogOpen = open;

    internal void ApplyKeyBindings(SingingKeyBindings bindings)
    {
        currentKeyBindings = bindings;
        lyricsStage.SetShortcutKeys(bindings);
        RefreshToolbarShortcutTooltips();
        SyncDrawerKeyBindings();
    }

    internal bool TryHandleWindowKeyDown(KeyRoutedEventArgs e)
    {
        if (e.Handled) return false;
        bool handled = TryDispatchKey(e.Key, e.OriginalSource, isRepeat: e.KeyStatus.WasKeyDown);
        if (handled) e.Handled = true;
        return handled;
    }

    internal bool HandleShortcutKeyForTest(VirtualKey key) => TryDispatchKey(key, originalSource: null, isRepeat: false);

    private void OnSingingPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled) return;
        if (TryDispatchKey(e.Key, e.OriginalSource, isRepeat: e.KeyStatus.WasKeyDown))
            e.Handled = true;
    }

    private bool TryDispatchKey(VirtualKey key, object? originalSource, bool isRepeat)
    {
        if (!active || dialogOpen || isRepeat) return false;
        if (HasDisallowedModifierKeys()) return false;

        if (capturingShortcutAction is { } captureTarget)
        {
            Interact();
            if (SingingKeyBindings.IsBindable(key))
                CommitCapturedShortcutKey(captureTarget, key);
            return true;
        }

        if (IsTextInputFocused(originalSource))
        {
            if (drawerOpen && key == VirtualKey.Escape)
            {
                CloseDrawer();
                return true;
            }
            return false;
        }

        if (drawerOpen && key == VirtualKey.Escape)
        {
            CloseDrawer();
            return true;
        }

        if (drawerOpen && IsDrawerInteractiveControlFocused(originalSource)
            && key is VirtualKey.Space or VirtualKey.PageUp or VirtualKey.PageDown)
        {
            return false;
        }

        if (currentKeyBindings.Match(key) is not { } action) return false;

        Interact();
        switch (action)
        {
            case SingingShortcutAction.TogglePause:
                if (Pause.IsEnabled) PauseRequested?.Invoke();
                return true;
            case SingingShortcutAction.PreviousSong:
                if (Previous.IsEnabled) PreviousRequested?.Invoke();
                return true;
            case SingingShortcutAction.NextSong:
                if (Next.IsEnabled) NextRequested?.Invoke();
                return true;
            case SingingShortcutAction.ReturnToBrowse:
                ReturnRequested?.Invoke();
                return true;
            case SingingShortcutAction.ExitSinging:
                ExitRequested?.Invoke();
                return true;
            default:
                return false;
        }
    }

    private static bool HasDisallowedModifierKeys()
    {
        static bool IsDown(VirtualKey key) =>
            Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        return IsDown(VirtualKey.Control) || IsDown(VirtualKey.LeftControl) || IsDown(VirtualKey.RightControl)
            || IsDown(VirtualKey.Menu) || IsDown(VirtualKey.LeftMenu) || IsDown(VirtualKey.RightMenu)
            || IsDown(VirtualKey.LeftWindows) || IsDown(VirtualKey.RightWindows);
    }

    private bool IsTextInputFocused(object? originalSource)
    {
        if (HasTextInputAncestor(originalSource as DependencyObject)) return true;
        if (XamlRoot is null) return false;
        return HasTextInputAncestor(FocusManager.GetFocusedElement(XamlRoot) as DependencyObject);
    }

    private static bool HasTextInputAncestor(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is TextBox or RichEditBox or PasswordBox or AutoSuggestBox) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private bool IsDrawerInteractiveControlFocused(object? originalSource)
    {
        DependencyObject? node = originalSource as DependencyObject
            ?? (XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot) as DependencyObject);
        bool sawInteractive = false;
        while (node is not null)
        {
            if (node is ButtonBase or ToggleSwitch or ComboBox or Slider or ListViewItem)
                sawInteractive = true;
            if (ReferenceEquals(node, rightDrawer))
                return sawInteractive;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private void RefreshToolbarShortcutTooltips()
    {
        ToolTipService.SetToolTip(Back, $"返回选歌 ({SingingKeyBindings.FormatDisplayName(currentKeyBindings.ReturnKey)})");
        ToolTipService.SetToolTip(Previous, $"上一首 ({SingingKeyBindings.FormatDisplayName(currentKeyBindings.PreviousKey)})");
        ToolTipService.SetToolTip(Next, $"下一首 ({SingingKeyBindings.FormatDisplayName(currentKeyBindings.NextKey)})");
        ToolTipService.SetToolTip(ExitButton, $"退出本场 ({SingingKeyBindings.FormatDisplayName(currentKeyBindings.ExitKey)})");
        string effectivePauseLabel = string.IsNullOrEmpty(pauseLabel) ? "暂停演唱" : pauseLabel;
        ToolTipService.SetToolTip(Pause, $"{effectivePauseLabel} ({SingingKeyBindings.FormatDisplayName(currentKeyBindings.PauseKey)})");
    }

    internal void UpdateLyricsPresentation(bool showLyricsStage, string songKey, string title, string artist,
        string album, string? coverUrl, uint? dominantArgb, string? rawLyrics, string? translationLyrics,
        string? rawFormat, ParsedLyrics lyrics, int offsetMs, bool loadingLyrics, double durationSeconds)
    {
        Video.Visibility = showLyricsStage ? Visibility.Collapsed : Visibility.Visible;
        if (showLyricsStage) firstFrame.Visibility = Visibility.Collapsed;
        lyricsStage.Visibility = showLyricsStage ? Visibility.Visible : Visibility.Collapsed;
        if (showLyricsStage)
        {
            lyricsStage.SetSong(songKey, title, artist, album, coverUrl, dominantArgb, rawLyrics,
                translationLyrics, rawFormat, lyrics, offsetMs, loadingLyrics, allowSeek, durationSeconds);
            lyricsStage.SetActive(active);
            lyricsStage.UpdatePlaybackClock(lastPosition, lastLength, wasPaused);
        }
        else
        {
            lyricsStage.SetActive(false);
        }
    }

    internal void UpdateState(bool hasSong, bool preparing, bool ready, bool paused, int pending, string message, bool canSeek, bool canGoPrevious = false)
    {
        bool resumed = wasPaused && !paused && ready && !preparing;
        wasPaused = paused;
        pinned = paused || preparing || !hasSong || separationWaitActive;
        allowSeek = canSeek;
        lyricsStage.SetCanSeek(canSeek);
        if (lyricsStage.Visibility == Visibility.Visible) lyricsStage.UpdatePlaybackClock(lastPosition, lastLength, paused);
        Progress.Visibility = canSeek ? Visibility.Visible : Visibility.Collapsed;
        readOnlyProgress.Visibility = canSeek ? Visibility.Collapsed : Visibility.Visible;
        Progress.IsEnabled = canSeek && ready && !preparing && !separationWaitActive;
        Previous.IsEnabled = separationWaitActive ? canGoPrevious && !preparing : (hasSong || canGoPrevious) && !preparing;
        Pause.IsEnabled = ready && !preparing && !separationWaitActive; Next.IsEnabled = hasSong && !preparing;
        string label = paused ? "继续演唱" : "暂停演唱";
        if (pauseLabel != label)
        {
            pauseLabel = label; Pause.Content = FluentMediaIcons.Create(paused ? "play" : "pause", 18);
            AutomationProperties.SetName(Pause, label);
            ToolTipService.SetToolTip(Pause, $"{label} ({SingingKeyBindings.FormatDisplayName(currentKeyBindings.PauseKey)})");
        }
        waiting.Visibility = !separationWaitActive && (!hasSong || preparing && !ready) ? Visibility.Visible : Visibility.Collapsed;
        waitingTitle.Text = preparing ? "正在准备演唱" : message.Length > 0 ? "暂时无法演唱" : "等待演唱";
        waitingText.Text = message.Length > 0 ? message : pending > 0 ? $"待播 {pending} 首歌曲" : "暂无待播歌曲，返回选歌后添加歌曲。";
        loading.IsActive = preparing && !separationWaitActive; loading.Visibility = preparing && !separationWaitActive ? Visibility.Visible : Visibility.Collapsed;
        bool showStart = !separationWaitActive && !hasSong && !preparing && pending > 0;
        bool showWaitingExit = !separationWaitActive && !hasSong && !preparing;
        Start.Visibility = showStart ? Visibility.Visible : Visibility.Collapsed;
        WaitingExitButton.Visibility = showWaitingExit ? Visibility.Visible : Visibility.Collapsed;
        waitingActions.Visibility = showStart || showWaitingExit ? Visibility.Visible : Visibility.Collapsed;
        bool exitAsPrimary = showWaitingExit && !showStart;
        if (waitingExitIsPrimary != exitAsPrimary)
        {
            waitingExitIsPrimary = exitAsPrimary;
            ApplyGlassWaitButtonStyle(WaitingExitButton, asPrimaryAccent: exitAsPrimary);
        }
        if (!hasSong) { firstFrame.Source = null; firstFrame.Visibility = Visibility.Collapsed; }
        if (resumed && active)
        {
            Focus(FocusState.Programmatic); keyboardInControls = false;
            lastInteraction = Environment.TickCount64 - 3001;
        }
        RefreshVisibility();
    }

    internal void UpdateTime(TimeSpan position, TimeSpan length)
    {
        syncing = true;
        lastPosition = position;
        lastLength = length;
        try
        {
            Progress.Maximum = readOnlyProgress.Maximum = Math.Max(1, length.TotalSeconds);
            if (!dragging) Progress.Value = Math.Clamp(position.TotalSeconds, 0, Progress.Maximum);
            readOnlyProgress.Value = Math.Clamp(position.TotalSeconds, 0, readOnlyProgress.Maximum);
            elapsed.Text = Format(position); duration.Text = Format(length);
            if (position > TimeSpan.FromMilliseconds(100)) firstFrame.Visibility = Visibility.Collapsed;
            if (lyricsStage.Visibility == Visibility.Visible) lyricsStage.UpdatePlaybackClock(position, length, wasPaused);
        }
        finally { syncing = false; }
    }

    private static string Format(TimeSpan value) => value.TotalHours >= 1 ? value.ToString(@"h\:mm\:ss") : value.ToString(@"m\:ss");

    internal async Task PresentFrameAsync(Microsoft.UI.Xaml.Media.Imaging.BitmapImage? image)
    {
        firstFrame.Source = image; firstFrame.Visibility = image is null ? Visibility.Collapsed : Visibility.Visible;
        // The decoded image is the visible expansion surface. Two render ticks give
        // XAML a chance to commit it; native video presentation is verified manually.
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int frames = 0;
        void Rendering(object? sender, object e) { if (++frames >= 2) rendered.TrySetResult(); }
        CompositionTarget.Rendering += Rendering;
        try { await rendered.Task.WaitAsync(TimeSpan.FromSeconds(3)); }
        finally { CompositionTarget.Rendering -= Rendering; }
    }

    internal void PrepareExpansion(Rect origin, Size hostSize)
    {
        ResetTransition();
        if (!uiSettings.AnimationsEnabled) { ResetTransition(); return; }
        layout.CornerRadius = new CornerRadius(12);
        Opacity = .45;
        expansion.ScaleX = Math.Clamp(origin.Width / Math.Max(1, hostSize.Width), .05, 1);
        expansion.ScaleY = Math.Clamp(origin.Height / Math.Max(1, hostSize.Height), .05, 1);
        expansion.TranslateX = origin.X + origin.Width / 2 - hostSize.Width / 2;
        expansion.TranslateY = origin.Y + origin.Height / 2 - hostSize.Height / 2;
    }

    internal async Task ExpandAsync(Rect origin, Size hostSize)
    {
        PrepareExpansion(origin, hostSize);
        if (!uiSettings.AnimationsEnabled) return;
        var storyboard = new Storyboard(); transition = storyboard;
        foreach (var pair in new[] { ("ScaleX", 1d), ("ScaleY", 1d), ("TranslateX", 0d), ("TranslateY", 0d) })
        {
            var animation = new DoubleAnimation
            {
                To = pair.Item2, Duration = TimeSpan.FromMilliseconds(260),
                EnableDependentAnimation = true, EasingFunction = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 4.5 }
            };
            Storyboard.SetTarget(animation, expansion); Storyboard.SetTargetProperty(animation, pair.Item1); storyboard.Children.Add(animation);
        }
        var fade = new DoubleAnimation
        {
            To = 1d, Duration = TimeSpan.FromMilliseconds(160),
            EnableDependentAnimation = true, EasingFunction = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 3.5 }
        };
        Storyboard.SetTarget(fade, this); Storyboard.SetTargetProperty(fade, nameof(Opacity)); storyboard.Children.Add(fade);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transitionCompletion = completion;
        storyboard.Completed += (_, _) => completion.TrySetResult(); storyboard.Begin();
        try { await completion.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
        finally
        {
            // A replaced animation's continuation must not stop its successor.
            if (ReferenceEquals(transition, storyboard)) ResetTransition();
        }
    }

    internal async Task CollapseAsync(Rect target, Size hostSize)
    {
        ResetTransition();
        if (!uiSettings.AnimationsEnabled) return;
        layout.CornerRadius = new CornerRadius(12);
        double scaleX = Math.Clamp(target.Width / Math.Max(1, hostSize.Width), .05, 1);
        double scaleY = Math.Clamp(target.Height / Math.Max(1, hostSize.Height), .05, 1);
        double translateX = target.X + target.Width / 2 - hostSize.Width / 2;
        double translateY = target.Y + target.Height / 2 - hostSize.Height / 2;
        var storyboard = new Storyboard(); transition = storyboard;
        foreach (var pair in new[] { ("ScaleX", scaleX), ("ScaleY", scaleY), ("TranslateX", translateX), ("TranslateY", translateY) })
        {
            var animation = new DoubleAnimation
            {
                To = pair.Item2, Duration = TimeSpan.FromMilliseconds(240),
                EnableDependentAnimation = true, EasingFunction = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 4.5 }
            };
            Storyboard.SetTarget(animation, expansion); Storyboard.SetTargetProperty(animation, pair.Item1); storyboard.Children.Add(animation);
        }
        var fade = new DoubleAnimation
        {
            To = 0d, Duration = TimeSpan.FromMilliseconds(220),
            EnableDependentAnimation = true, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        Storyboard.SetTarget(fade, this); Storyboard.SetTargetProperty(fade, nameof(Opacity)); storyboard.Children.Add(fade);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transitionCompletion = completion;
        storyboard.Completed += (_, _) => completion.TrySetResult(); storyboard.Begin();
        try { await completion.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
        finally
        {
            if (ReferenceEquals(transition, storyboard)) ResetTransition();
        }
    }

    internal void ResetTransition()
    {
        transition?.Stop(); transition = null;
        // Stopping a Storyboard does not raise Completed. Returning to browsing
        // still needs to finish presentation so the same player can continue.
        transitionCompletion?.TrySetResult(); transitionCompletion = null;
        expansion.ScaleX = expansion.ScaleY = 1; expansion.TranslateX = expansion.TranslateY = 0;
        Opacity = 1; layout.CornerRadius = new CornerRadius(0);
    }

    public void Dispose()
    {
        timer.Stop();
        StopChromeTransition();
        StopDrawerTabTransition();
        drawerSearchCancellation?.Cancel();
        drawerSearchCancellation?.Dispose();
        drawerSearchCancellation = null;
        CloseDrawer(immediate: true);
        UnbindMonitoring();
        ResetTransition();
        lyricsStage.Dispose();
    }
}
