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
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.Text;

namespace Vesper.App;

internal sealed class SingingView : UserControl, IDisposable
{
    private static readonly Color MixerSecondaryTextColor = Color.FromArgb(0xC5, 0xFF, 0xFF, 0xFF);
    private static readonly Color MixerCautionTextColor = Color.FromArgb(0xFF, 0xFC, 0xE1, 0x00);
    private static readonly Color MixerDividerColor = Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF);
    private static readonly Color ToolbarDividerColor = Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF);

    private readonly SolidColorBrush mixerSecondaryTextBrush = new(MixerSecondaryTextColor);
    private readonly SolidColorBrush mixerCautionTextBrush = new(MixerCautionTextColor);
    private readonly SolidColorBrush mixerDividerBrush = new(MixerDividerColor);
    private readonly SolidColorBrush toolbarDividerBrush = new(ToolbarDividerColor);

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
    internal readonly Button Back = FluentIconButton("\uE72B", "返回选歌");
    internal readonly Button Pause = PrimaryPlayButton("\uE769", "暂停演唱");
    internal readonly Button Next = FluentIconButton("\uE893", "切歌");
    internal readonly Button LyricsButton = FluentIconButton("\uE90B", "匹配/修改歌词");
    internal readonly Button MixerButton = FluentIconButton("\uE9E9", "调音");
    internal readonly Button ExitButton = FluentIconButton("\uE8BB", "退出本场");
    internal readonly Button Start = new() { Content = "开始演唱", HorizontalAlignment = HorizontalAlignment.Center, MinWidth = 120 };
    private readonly TextBlock waitingTitle = new() { FontSize = 28, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center };
    private readonly TextBlock waitingText = new() { FontSize = 16, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 560 };
    private readonly StackPanel waiting = new() { Spacing = 18, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(32, 24, 32, 156) };
    private readonly ProgressRing loading = new() { Width = 32, Height = 32, IsActive = false, Visibility = Visibility.Collapsed };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly DispatcherTimer mixerMeterTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Flyout mixerFlyout = new() { Placement = FlyoutPlacementMode.Top, ShouldConstrainToRootBounds = true };
    private readonly Button bgmMuteButton = CreateMixerMuteButton("静音伴奏");
    private readonly FontIcon bgmMuteIcon = new() { Glyph = "\uE994", FontSize = 15 };
    private readonly TextBlock bgmValueText = CreateTabularText("60%", 12.5, FontWeights.SemiBold, 36);
    private readonly Slider bgmSlider = CreateMixerSlider("伴奏音量", 60);
    private readonly Button vocalMuteButton = CreateMixerMuteButton("静音人声");
    private readonly FontIcon vocalMuteIcon = new() { Glyph = "\uE720", FontSize = 15 };
    private readonly TextBlock vocalValueText = CreateTabularText("20%", 12.5, FontWeights.SemiBold, 36);
    private readonly Slider vocalSlider = CreateMixerSlider("人声音量", 20);
    private readonly ToggleSwitch monitoringToggle = new()
    {
        MinWidth = 0, Padding = new Thickness(0), OnContent = "", OffContent = "",
        IsEnabled = false, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly ProgressBar micLevelBar = new()
    {
        Minimum = 0, Maximum = 100, Value = 0, Height = 4,
        CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock micLevelPercentText = CreateTabularText("0%", 12, FontWeights.Normal, 32);
    private readonly TextBlock micLevelStateText = new()
    {
        Text = "待机", FontSize = 12, MinWidth = 36, TextAlignment = TextAlignment.Right,
        Foreground = new SolidColorBrush(MixerSecondaryTextColor), VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock monitoringHintText = new()
    {
        FontSize = 11.5, TextWrapping = TextWrapping.Wrap, MaxLines = 2,
        TextTrimming = TextTrimming.CharacterEllipsis, Foreground = new SolidColorBrush(MixerCautionTextColor),
        Visibility = Visibility.Collapsed
    };
    private readonly CompositeTransform expansion = new();
    private MonitoringPanel? boundMonitoring;
    private bool monitoringSubscribed, mixerOpen, syncingMixer;
    private double lastNonZeroBgmVolume = 60, lastNonZeroVocalVolume = 20, mixerSmoothedLevel;
    private Storyboard? transition;
    private TaskCompletionSource? transitionCompletion;
    private bool syncing, dragging, keyboardInControls, active, pinned, wasPaused, allowSeek = true;
    private TimeSpan lastPosition, lastLength;
    private long lastInteraction;
    private string pauseLabel = "";
    internal bool ControlsVisible => toolbar.Visibility == Visibility.Visible;
    internal bool IsDragging => dragging;
    internal bool IsMixerOpen => mixerOpen;
    public event Action? ReturnRequested, PauseRequested, NextRequested, ExitRequested, StartRequested, ManageLyricsRequested;
    public event Action<TimeSpan>? SeekRequested;

    public SingingView()
    {
        RequestedTheme = ElementTheme.Dark; IsTabStop = true; Content = layout;
        layout.Children.Add(Video); layout.Children.Add(firstFrame); layout.Children.Add(lyricsStage);
        waiting.Children.Add(loading); waiting.Children.Add(waitingTitle); waiting.Children.Add(waitingText); waiting.Children.Add(Start);
        layout.Children.Add(waiting);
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
        central.Children.Add(Pause); central.Children.Add(Next); Grid.SetColumn(central, 1); buttons.Children.Add(central);

        var rightTools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        LyricsButton.Visibility = Visibility.Collapsed;
        rightTools.Children.Add(LyricsButton);
        rightTools.Children.Add(MixerButton);
        var exitSeparator = new Border
        {
            Width = 1, Height = 20, CornerRadius = new CornerRadius(0.5),
            Background = toolbarDividerBrush, Margin = new Thickness(10, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var rightGroup = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        rightGroup.Children.Add(rightTools);
        rightGroup.Children.Add(exitSeparator);
        rightGroup.Children.Add(ExitButton);
        Grid.SetColumn(rightGroup, 2); buttons.Children.Add(rightGroup);
        Grid.SetRow(buttons, 1); toolbar.Children.Add(buttons); layout.Children.Add(toolbar);
        ConfigureMixerFlyout();
        RenderTransform = expansion; RenderTransformOrigin = new Point(.5, .5);
        TabFocusNavigation = KeyboardNavigationMode.Cycle;
        Back.Click += (_, _) => ReturnRequested?.Invoke();
        Pause.Click += (_, _) => PauseRequested?.Invoke();
        Next.Click += (_, _) => NextRequested?.Invoke();
        LyricsButton.Click += (_, _) => ManageLyricsRequested?.Invoke();
        ExitButton.Click += (_, _) => ExitRequested?.Invoke();
        Start.Click += (_, _) => StartRequested?.Invoke();
        lyricsStage.ManageLyricsRequested += () => ManageLyricsRequested?.Invoke();
        lyricsStage.SeekRequested += value => { if (allowSeek) { Interact(); SeekRequested?.Invoke(value); } };
        lyricsStage.Interacted += Interact;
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
        KeyDown += (_, e) =>
        {
            Interact();
            if (e.Key == VirtualKey.Escape)
            {
                if (mixerOpen) CloseMixerFlyout();
                else ReturnRequested?.Invoke();
                e.Handled = true;
            }
        };
        timer.Tick += (_, _) => RefreshVisibility();
        mixerMeterTimer.Tick += OnMixerMeterTick;
        Loaded += (_, _) =>
        {
            timer.Start();
            EnsureMonitoringSubscribed();
            SyncMixerFromMonitoring();
        };
        Unloaded += (_, _) =>
        {
            timer.Stop();
            CloseMixerFlyout();
            UnsubscribeMonitoring();
        };
        AutomationProperties.SetName(Progress, "演唱进度");
        AutomationProperties.SetName(readOnlyProgress, "演唱进度，仅显示");
        AutomationProperties.SetName(this, "演唱界面");
        ConfigureFluentToolbarStyles();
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
        CloseMixerFlyout();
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

    private void ConfigureMixerFlyout()
    {
        var presenterStyle = new Style(typeof(FlyoutPresenter));
        presenterStyle.Setters.Add(new Setter(FrameworkElement.RequestedThemeProperty, ElementTheme.Dark));
        presenterStyle.Setters.Add(new Setter(Control.BackgroundProperty, CreateMixerFlyoutMaterial()));
        presenterStyle.Setters.Add(new Setter(Control.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF))));
        presenterStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        presenterStyle.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(8)));
        presenterStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(16, 14, 16, 14)));
        presenterStyle.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 320d));
        presenterStyle.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, 360d));
        presenterStyle.Setters.Add(new Setter(ScrollViewer.HorizontalScrollModeProperty, ScrollMode.Disabled));
        presenterStyle.Setters.Add(new Setter(ScrollViewer.VerticalScrollModeProperty, ScrollMode.Disabled));
        presenterStyle.Setters.Add(new Setter(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled));
        presenterStyle.Setters.Add(new Setter(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled));
        mixerFlyout.FlyoutPresenterStyle = presenterStyle;

        bgmMuteButton.Content = bgmMuteIcon;
        vocalMuteButton.Content = vocalMuteIcon;
        AutomationProperties.SetName(monitoringToggle, "实时人声耳返");
        AutomationProperties.SetName(micLevelBar, "麦克风实时电平");

        var content = new StackPanel { Width = 300, Spacing = 12, RequestedTheme = ElementTheme.Dark };
        content.Children.Add(BuildVolumeRow("伴奏", bgmValueText, bgmMuteButton, bgmSlider));
        content.Children.Add(BuildVolumeRow("人声", vocalValueText, vocalMuteButton, vocalSlider));
        content.Children.Add(new Border { Height = 1, Background = mixerDividerBrush, Margin = new Thickness(0, 2, 0, 0) });

        var monitoringSection = new StackPanel { Spacing = 8 };
        var monitoringHeader = new Grid { ColumnSpacing = 12 };
        monitoringHeader.ColumnDefinitions.Add(new ColumnDefinition());
        monitoringHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var monitoringTitle = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        monitoringTitle.Children.Add(new FontIcon { Glyph = "\uE7F6", FontSize = 15, Foreground = mixerSecondaryTextBrush, VerticalAlignment = VerticalAlignment.Center });
        monitoringTitle.Children.Add(new TextBlock { Text = "耳返", FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        monitoringHeader.Children.Add(monitoringTitle);
        Grid.SetColumn(monitoringToggle, 1);
        monitoringHeader.Children.Add(monitoringToggle);
        monitoringSection.Children.Add(monitoringHeader);

        var meterRow = new Grid { ColumnSpacing = 10, VerticalAlignment = VerticalAlignment.Center };
        meterRow.ColumnDefinitions.Add(new ColumnDefinition());
        meterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        meterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        meterRow.Children.Add(micLevelBar);
        Grid.SetColumn(micLevelPercentText, 1);
        meterRow.Children.Add(micLevelPercentText);
        Grid.SetColumn(micLevelStateText, 2);
        meterRow.Children.Add(micLevelStateText);
        monitoringSection.Children.Add(meterRow);
        monitoringSection.Children.Add(monitoringHintText);
        content.Children.Add(monitoringSection);

        mixerFlyout.Content = content;
        MixerButton.Flyout = mixerFlyout;

        bgmSlider.ValueChanged += OnMixerBgmSliderChanged;
        vocalSlider.ValueChanged += OnMixerVocalSliderChanged;
        bgmMuteButton.Click += OnMixerBgmMuteClicked;
        vocalMuteButton.Click += OnMixerVocalMuteClicked;
        monitoringToggle.Toggled += OnMixerMonitoringToggled;

        mixerFlyout.Opening += (_, _) =>
        {
            mixerOpen = true;
            Interact();
            if (boundMonitoring is not null) _ = boundMonitoring.EnsureDevicesLoadedAsync();
            SyncMixerFromMonitoring();
            SyncMixerMeterTimer();
        };
        mixerFlyout.Closed += (_, _) =>
        {
            mixerOpen = false;
            StopMixerMeterTimer(resetMeter: true);
            if (active)
            {
                Interact();
                RefreshVisibility();
            }
        };

        SyncMixerMuteIcons();
    }

    private static StackPanel BuildVolumeRow(string title, TextBlock valueText, Button muteButton, Slider slider)
    {
        var section = new StackPanel { Spacing = 2 };
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(valueText, 1);
        header.Children.Add(valueText);
        section.Children.Add(header);

        var controls = new Grid { ColumnSpacing = 10 };
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        controls.ColumnDefinitions.Add(new ColumnDefinition());
        controls.Children.Add(muteButton);
        Grid.SetColumn(slider, 1);
        controls.Children.Add(slider);
        section.Children.Add(controls);
        return section;
    }

    private static Button CreateMixerMuteButton(string automationName)
    {
        var button = new Button
        {
            Width = 32, Height = 32, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center
        };
        if (Application.Current?.Resources.TryGetValue("SubtleButtonStyle", out object? styleObj) == true && styleObj is Style subtleStyle)
            button.Style = subtleStyle;
        AutomationProperties.SetName(button, automationName);
        return button;
    }

    private static Slider CreateMixerSlider(string automationName, double initialValue)
    {
        var slider = new Slider
        {
            Minimum = 0, Maximum = 100, StepFrequency = 1, Value = initialValue,
            IsThumbToolTipEnabled = false, VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(slider, automationName);
        return slider;
    }

    private static TextBlock CreateTabularText(string text, double fontSize, FontWeight fontWeight, double minWidth)
    {
        var block = new TextBlock
        {
            Text = text, FontSize = fontSize, FontWeight = fontWeight, MinWidth = minWidth,
            TextAlignment = TextAlignment.Right, Foreground = new SolidColorBrush(MixerSecondaryTextColor),
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(block, FontNumeralAlignment.Tabular);
        return block;
    }

    private static AcrylicBrush CreateMixerFlyoutMaterial() => new()
    {
        TintColor = Color.FromArgb(255, 28, 28, 32), TintOpacity = .72,
        TintLuminosityOpacity = .85, AlwaysUseFallback = false,
        FallbackColor = Color.FromArgb(255, 36, 36, 40)
    };

    internal void CloseMixerFlyout()
    {
        if (mixerOpen)
        {
            mixerOpen = false;
            mixerFlyout.Hide();
        }
        StopMixerMeterTimer(resetMeter: true);
    }

    private void OnMonitoringStateChanged()
    {
        if (!mixerOpen) return;
        SyncMixerFromMonitoring();
        SyncMixerMeterTimer();
    }

    private void SyncMixerFromMonitoring()
    {
        syncingMixer = true;
        try
        {
            if (boundMonitoring is null)
            {
                monitoringToggle.IsOn = false;
                monitoringToggle.IsEnabled = false;
                monitoringHintText.Visibility = Visibility.Collapsed;
                SyncMixerMuteIcons();
                UpdateMixerMeterStateLabel();
                return;
            }

            double bgm = boundMonitoring.BgmVolume;
            if (Math.Abs(bgmSlider.Value - bgm) > 0.05) bgmSlider.Value = bgm;
            bgmValueText.Text = $"{Math.Round(bgm):0}%";
            if (bgm > 0.5) lastNonZeroBgmVolume = bgm;

            double vocal = boundMonitoring.VocalVolume;
            if (Math.Abs(vocalSlider.Value - vocal) > 0.05) vocalSlider.Value = vocal;
            vocalValueText.Text = $"{Math.Round(vocal):0}%";
            if (vocal > 0.5) lastNonZeroVocalVolume = vocal;

            bool toggleOn = boundMonitoring.IsMonitoringActive || boundMonitoring.IsStarting;
            if (monitoringToggle.IsOn != toggleOn) monitoringToggle.IsOn = toggleOn;
            monitoringToggle.IsEnabled = boundMonitoring.CanToggleMonitoring;

            SyncMixerMuteIcons();
            UpdateMixerMeterStateLabel();
        }
        finally
        {
            syncingMixer = false;
        }
    }

    private void SyncMixerMuteIcons()
    {
        double bgm = boundMonitoring?.BgmVolume ?? bgmSlider.Value;
        double vocal = boundMonitoring?.VocalVolume ?? vocalSlider.Value;

        if (bgm <= 0.5)
        {
            bgmMuteIcon.Glyph = "\uE74F";
            ToolTipService.SetToolTip(bgmMuteButton, "取消静音伴奏");
            AutomationProperties.SetName(bgmMuteButton, "恢复伴奏音量");
        }
        else
        {
            bgmMuteIcon.Glyph = bgm <= 33 ? "\uE993" : bgm <= 66 ? "\uE994" : "\uE995";
            ToolTipService.SetToolTip(bgmMuteButton, "静音伴奏");
            AutomationProperties.SetName(bgmMuteButton, "静音伴奏");
        }

        if (vocal <= 0.5)
        {
            vocalMuteIcon.Glyph = "\uEC54";
            ToolTipService.SetToolTip(vocalMuteButton, "取消静音人声");
            AutomationProperties.SetName(vocalMuteButton, "恢复人声音量");
        }
        else
        {
            vocalMuteIcon.Glyph = "\uE720";
            ToolTipService.SetToolTip(vocalMuteButton, "静音人声");
            AutomationProperties.SetName(vocalMuteButton, "静音人声");
        }
    }

    private void UpdateMixerMeterStateLabel()
    {
        if (boundMonitoring is null)
        {
            micLevelStateText.Text = "待机";
            micLevelStateText.Foreground = mixerSecondaryTextBrush;
            ToolTipService.SetToolTip(micLevelStateText, null);
            monitoringHintText.Visibility = Visibility.Collapsed;
            return;
        }

        bool isActive = boundMonitoring.IsMonitoringActive;
        string statusText = boundMonitoring.StatusText;
        bool isCaution = !isActive && !boundMonitoring.IsEnumerating && !boundMonitoring.IsStarting
            && (boundMonitoring.SelectedInput is null
                || boundMonitoring.SelectedOutput is null
                || statusText.Contains("无法", StringComparison.Ordinal)
                || statusText.Contains("占用", StringComparison.Ordinal)
                || statusText.Contains("请先", StringComparison.Ordinal)
                || statusText.Contains("失败", StringComparison.Ordinal)
                || statusText.Contains("已停止（", StringComparison.Ordinal)
                || statusText.Contains("独占返听已关闭", StringComparison.Ordinal));

        string shortState = boundMonitoring.IsMonitoringActive ? "耳返"
            : boundMonitoring.IsStarting ? "准备"
            : boundMonitoring.IsEnumerating ? "扫描"
            : boundMonitoring.IsMeterCapturing ? "试麦"
            : boundMonitoring.SelectedInput is null ? "无麦"
            : boundMonitoring.SelectedOutput is null ? "无输出"
            : statusText.Contains("占用", StringComparison.Ordinal) ? "被占用"
            : statusText.Contains("无法访问", StringComparison.Ordinal) ? "无权限"
            : statusText.Contains("请先停止", StringComparison.Ordinal) || statusText.Contains("独占返听已关闭", StringComparison.Ordinal) ? "需停播"
            : isCaution ? "异常"
            : "待机";

        micLevelStateText.Text = shortState;
        micLevelStateText.Foreground = isCaution ? mixerCautionTextBrush : mixerSecondaryTextBrush;
        ToolTipService.SetToolTip(micLevelStateText, (isActive || isCaution) && !string.IsNullOrWhiteSpace(statusText) ? statusText : null);

        if (isCaution && !string.IsNullOrWhiteSpace(statusText))
        {
            monitoringHintText.Text = statusText;
            monitoringHintText.Visibility = Visibility.Visible;
        }
        else
        {
            monitoringHintText.Visibility = Visibility.Collapsed;
        }
    }

    private void SyncMixerMeterTimer()
    {
        bool shouldRun = IsLoaded && mixerOpen && boundMonitoring is not null
            && (boundMonitoring.IsMeterCapturing || mixerSmoothedLevel > 0.002);
        if (shouldRun)
        {
            if (!mixerMeterTimer.IsEnabled) mixerMeterTimer.Start();
        }
        else
        {
            StopMixerMeterTimer(resetMeter: true);
        }
        UpdateMixerMeterStateLabel();
    }

    private void StopMixerMeterTimer(bool resetMeter)
    {
        if (mixerMeterTimer.IsEnabled) mixerMeterTimer.Stop();
        if (resetMeter)
        {
            mixerSmoothedLevel = 0;
            micLevelBar.Value = 0;
            micLevelPercentText.Text = "0%";
        }
    }

    private void OnMixerMeterTick(object? sender, object e)
    {
        if (!mixerOpen || boundMonitoring is null)
        {
            StopMixerMeterTimer(resetMeter: true);
            return;
        }

        bool capturing = boundMonitoring.IsMeterCapturing;
        double raw = capturing ? boundMonitoring.ReadNormalizedLevel() : 0;
        mixerSmoothedLevel = raw >= mixerSmoothedLevel ? raw : Math.Max(raw, mixerSmoothedLevel * 0.84);
        if (mixerSmoothedLevel < 0.004) mixerSmoothedLevel = 0;

        double percent = Math.Clamp(mixerSmoothedLevel * 100.0, 0, 100);
        micLevelBar.Value = percent;
        micLevelPercentText.Text = $"{Math.Round(percent):0}%";

        if (!capturing && mixerSmoothedLevel <= 0)
        {
            mixerMeterTimer.Stop();
            UpdateMixerMeterStateLabel();
        }
    }

    private void OnMixerBgmSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        bgmValueText.Text = $"{Math.Round(e.NewValue):0}%";
        if (syncingMixer) return;
        Interact();
        if (e.NewValue > 0.5) lastNonZeroBgmVolume = e.NewValue;
        if (boundMonitoring is not null) boundMonitoring.BgmVolume = e.NewValue;
        SyncMixerMuteIcons();
    }

    private void OnMixerVocalSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        vocalValueText.Text = $"{Math.Round(e.NewValue):0}%";
        if (syncingMixer) return;
        Interact();
        if (e.NewValue > 0.5) lastNonZeroVocalVolume = e.NewValue;
        if (boundMonitoring is not null) boundMonitoring.VocalVolume = e.NewValue;
        SyncMixerMuteIcons();
    }

    private void OnMixerBgmMuteClicked(object sender, RoutedEventArgs e)
    {
        Interact();
        double current = boundMonitoring?.BgmVolume ?? bgmSlider.Value;
        double next;
        if (current > 0.5)
        {
            lastNonZeroBgmVolume = current;
            next = 0;
        }
        else
        {
            next = Math.Clamp(lastNonZeroBgmVolume > 0.5 ? lastNonZeroBgmVolume : 60, 1, 100);
        }
        if (boundMonitoring is not null) boundMonitoring.BgmVolume = next;
        else bgmSlider.Value = next;
        SyncMixerMuteIcons();
    }

    private void OnMixerVocalMuteClicked(object sender, RoutedEventArgs e)
    {
        Interact();
        double current = boundMonitoring?.VocalVolume ?? vocalSlider.Value;
        double next;
        if (current > 0.5)
        {
            lastNonZeroVocalVolume = current;
            next = 0;
        }
        else
        {
            next = Math.Clamp(lastNonZeroVocalVolume > 0.5 ? lastNonZeroVocalVolume : 20, 1, 100);
        }
        if (boundMonitoring is not null) boundMonitoring.VocalVolume = next;
        else vocalSlider.Value = next;
        SyncMixerMuteIcons();
    }

    private async void OnMixerMonitoringToggled(object sender, RoutedEventArgs e)
    {
        if (syncingMixer || boundMonitoring is null) return;
        Interact();
        bool desired = monitoringToggle.IsOn;
        await boundMonitoring.SetMonitoringEnabledAsync(desired);
        if (boundMonitoring is not null && mixerOpen
            && monitoringToggle.IsOn != (boundMonitoring.IsMonitoringActive || boundMonitoring.IsStarting))
        {
            DispatcherQueue.TryEnqueue(() => { if (mixerOpen) SyncMixerFromMonitoring(); });
        }
    }

    private void ConfigureFluentToolbarStyles()
    {
        Start.Style = Application.Current.Resources["AccentButtonStyle"] as Style;

        // 无外圈标准 Fluent 透明图标按钮（参考 Windows Media Player 底栏）
        var subtleNormal = new SolidColorBrush(Colors.Transparent);
        var subtleHover = new SolidColorBrush(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));
        var subtlePressed = new SolidColorBrush(Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF));
        var subtleDisabled = new SolidColorBrush(Colors.Transparent);
        var transparentBrush = new SolidColorBrush(Colors.Transparent);

        foreach (var button in new[] { Back, Next, LyricsButton, MixerButton })
            ApplyFluentIconButtonResources(button, subtleNormal, subtleHover, subtlePressed, subtleDisabled, transparentBrush);

        ApplyFluentIconButtonResources(
            ExitButton,
            subtleNormal,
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
        TintColor = Windows.UI.Color.FromArgb(255, 28, 28, 32), TintOpacity = .35,
        TintLuminosityOpacity = .5, AlwaysUseFallback = false,
        FallbackColor = Windows.UI.Color.FromArgb(255, 48, 48, 52)
    };
    private static Button FluentIconButton(string glyph, string name)
    {
        var button = new Button { Width = 38, Height = 38, Padding = new Thickness(0), CornerRadius = new CornerRadius(6),
            Content = new FontIcon { Glyph = glyph, FontSize = 16 } };
        AutomationProperties.SetName(button, name); ToolTipService.SetToolTip(button, name);
        return button;
    }
    private static Button PrimaryPlayButton(string glyph, string name)
    {
        var button = new Button { Width = 44, Height = 44, Padding = new Thickness(0), CornerRadius = new CornerRadius(22),
            Content = new FontIcon { Glyph = glyph, FontSize = 18 } };
        AutomationProperties.SetName(button, name); ToolTipService.SetToolTip(button, name);
        return button;
    }
    public void Interact() { lastInteraction = Environment.TickCount64; toolbar.Visibility = Visibility.Visible; toolbarBackdrop.Visibility = Visibility.Visible; lyricsStage.SetChromeVisible(true); }
    private void RefreshVisibility()
    {
        bool visible = !active || pinned || dragging || keyboardInControls || mixerOpen || Environment.TickCount64 - lastInteraction < 3000;
        var vis = visible ? Visibility.Visible : Visibility.Collapsed;
        toolbar.Visibility = vis;
        toolbarBackdrop.Visibility = vis;
        lyricsStage.SetChromeVisible(visible);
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
        if (!value) CloseMixerFlyout();
        else SyncMixerFromMonitoring();
        lyricsStage.SetActive(value && lyricsStage.Visibility == Visibility.Visible);
        if (value) { Interact(); Back.Focus(FocusState.Programmatic); }
    }
    internal void UpdateLyricsPresentation(bool showLyricsStage, string songKey, string title, string artist,
        string album, string? coverUrl, uint? dominantArgb, string? rawLyrics, string? translationLyrics,
        string? rawFormat, Vesper.Core.ParsedLyrics lyrics, int offsetMs, bool loadingLyrics, double durationSeconds)
    {
        Video.Visibility = showLyricsStage ? Visibility.Collapsed : Visibility.Visible;
        if (showLyricsStage) firstFrame.Visibility = Visibility.Collapsed;
        lyricsStage.Visibility = showLyricsStage ? Visibility.Visible : Visibility.Collapsed;
        LyricsButton.Visibility = showLyricsStage ? Visibility.Visible : Visibility.Collapsed;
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
    internal void UpdateState(bool hasSong, bool preparing, bool ready, bool paused, int pending, string message, bool canSeek)
    {
        bool resumed = wasPaused && !paused && ready && !preparing;
        wasPaused = paused;
        pinned = paused || preparing || !hasSong;
        allowSeek = canSeek;
        lyricsStage.SetCanSeek(canSeek);
        if (lyricsStage.Visibility == Visibility.Visible) lyricsStage.UpdatePlaybackClock(lastPosition, lastLength, paused);
        Progress.Visibility = canSeek ? Visibility.Visible : Visibility.Collapsed;
        readOnlyProgress.Visibility = canSeek ? Visibility.Collapsed : Visibility.Visible;
        Progress.IsEnabled = canSeek && ready && !preparing;
        Pause.IsEnabled = ready && !preparing; Next.IsEnabled = hasSong && !preparing;
        string label = paused ? "继续演唱" : "暂停演唱";
        if (pauseLabel != label)
        {
            pauseLabel = label; Pause.Content = new FontIcon { Glyph = paused ? "\uE768" : "\uE769", FontSize = 18 };
            AutomationProperties.SetName(Pause, label); ToolTipService.SetToolTip(Pause, label);
        }
        waiting.Visibility = !hasSong || preparing && !ready ? Visibility.Visible : Visibility.Collapsed;
        waitingTitle.Text = preparing ? "正在准备演唱" : message.Length > 0 ? "暂时无法演唱" : "等待演唱";
        waitingText.Text = message.Length > 0 ? message : pending > 0 ? $"待播 {pending} 首歌曲" : "暂无待播歌曲，返回选歌后添加歌曲。";
        loading.IsActive = preparing; loading.Visibility = preparing ? Visibility.Visible : Visibility.Collapsed;
        Start.Visibility = !hasSong && !preparing && pending > 0 ? Visibility.Visible : Visibility.Collapsed;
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
        if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled) { ResetTransition(); return; }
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
        if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled) return;
        var storyboard = new Storyboard(); transition = storyboard;
        foreach (var pair in new[] { ("ScaleX", 1d), ("ScaleY", 1d), ("TranslateX", 0d), ("TranslateY", 0d) })
        {
            var animation = new DoubleAnimation { To = pair.Item2, Duration = TimeSpan.FromMilliseconds(260),
                EnableDependentAnimation = true, EasingFunction = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 4.5 } };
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
        if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled) return;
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
        UnbindMonitoring();
        ResetTransition();
        lyricsStage.Dispose();
    }
}
