using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Vesper.App.Audio;
using Vesper.Core;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.Text;

namespace Vesper.App;

internal enum SingingDrawerTab
{
    Queue = 0,
    Tuning = 1,
    Lyrics = 2,
    Settings = 3
}

internal sealed record SingingToolbarShortcuts(
    bool ShowQueue = true,
    bool ShowAccompaniment = true,
    bool ShowKeyShift = false,
    bool ShowLyrics = true,
    bool ShowMixer = true,
    bool ShowReverb = false);

internal sealed record SingingAudioSnapshot(
    string? SongId,
    bool HasSong,
    bool ReadOnly,
    AccompanimentMode AccompanimentMode,
    AccompanimentSourceKind ActiveSourceKind,
    bool HasExternalInstrumental,
    string? ExternalInstrumentalName,
    bool ExternalIsManual,
    IReadOnlyList<FfmpegAudioTrackInfo> Tracks,
    int ActiveTrackIndex,
    StereoChannelMode ChannelMode,
    int KeyShiftSemitones,
    bool RememberKeyShift,
    bool IsUsingCompatibilityFallback,
    string FallbackReason,
    bool SupportsThreeTierGuide = false,
    bool HasAiCache = false,
    string? AiCachedModelId = null,
    bool AiCacheMatchesSelectedModel = false,
    string SelectedModelId = "kara_2",
    string SelectedModelShortLabel = "KTV 留和声 (KARA_2)",
    double SelectedModelSizeMb = 50.3,
    bool IsSelectedModelDownloaded = false,
    SeparationJobProgress? ActiveSeparationJob = null);

internal sealed record SingingLyricsSnapshot(
    string? SongId,
    string Title,
    string Artist,
    string Album,
    double DurationSeconds,
    int OffsetMs,
    string RawLyrics,
    bool IsLyricsStageMode,
    bool ReadOnly);

internal sealed partial class SingingView
{
    private const double DrawerWidth = 384;

    private readonly Grid drawerDismissLayer = new()
    {
        Background = new SolidColorBrush(Colors.Transparent),
        Visibility = Visibility.Collapsed
    };
    private readonly TranslateTransform drawerTranslate = new();
    private readonly Border rightDrawer = new()
    {
        Width = DrawerWidth,
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Stretch,
        Margin = new Thickness(0, 14, 14, 116),
        CornerRadius = new CornerRadius(10),
        BorderThickness = new Thickness(1),
        BorderBrush = new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)),
        Visibility = Visibility.Collapsed,
        RequestedTheme = ElementTheme.Dark
    };

    private readonly record struct PivotTab(Button Button, TextBlock Label, Border Indicator);

    private readonly PivotTab queueTab = CreatePivotTab("待播");
    private readonly PivotTab tuningTab = CreatePivotTab("调音");
    private readonly PivotTab lyricsTab = CreatePivotTab("歌词与效果");
    private readonly PivotTab settingsTab = CreatePivotTab("设置");
    private readonly StackPanel tabStrip = new() { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button closeDrawerButton = CreateDrawerHeaderIconButton("\uE711", "关闭面板");

    private readonly CheckBox shortcutQueueCheck = new() { Content = "待播列表", IsChecked = true };
    private readonly CheckBox shortcutAccompanimentCheck = new() { Content = "原/伴唱", IsChecked = true };
    private readonly CheckBox shortcutKeyShiftCheck = new() { Content = "升降调", IsChecked = false };
    private readonly CheckBox shortcutLyricsCheck = new() { Content = "歌词与效果", IsChecked = true };
    private readonly CheckBox shortcutMixerCheck = new() { Content = "调音", IsChecked = true };
    private readonly CheckBox shortcutReverbCheck = new() { Content = "混响（一键切换预设）", IsChecked = false };
    private readonly Dictionary<SingingShortcutAction, Button> drawerKeyButtons = [];
    private readonly Button resetShortcutsButton = new()
    {
        Content = "恢复默认",
        FontSize = 11.5,
        Padding = new Thickness(8, 3, 8, 3),
        MinHeight = 0,
        CornerRadius = new CornerRadius(5)
    };
    private SingingShortcutAction? capturingShortcutAction;

    private readonly TranslateTransform tuningTabTranslate = new();
    private readonly TranslateTransform lyricsTabTranslate = new();
    private readonly TranslateTransform settingsTabTranslate = new();
    private readonly RectangleGeometry drawerBodyClip = new();

    private readonly ScrollViewer tuningTabScroll = new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
    };
    private readonly ScrollViewer lyricsTabScroll = new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Visibility = Visibility.Collapsed
    };
    private readonly ScrollViewer settingsTabScroll = new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Visibility = Visibility.Collapsed
    };

    // Tuning tab controls — 4B Accompaniment & Key Shift + 4A/4A+ Volume, Monitoring, Reverb
    private readonly List<string> tuningCardTitles = [];
    private readonly Border fallbackBanner = new()
    {
        Visibility = Visibility.Collapsed,
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(10, 8, 10, 8),
        BorderThickness = new Thickness(1),
        BorderBrush = new SolidColorBrush(Color.FromArgb(0x60, 0xFC, 0xE1, 0x00)),
        Background = new SolidColorBrush(Color.FromArgb(0x1E, 0xFC, 0xE1, 0x00))
    };
    private readonly TextBlock fallbackReasonText = new()
    {
        FontSize = 11.5,
        TextWrapping = TextWrapping.Wrap,
        Foreground = new SolidColorBrush(MixerCautionTextColor)
    };

    private readonly Button accompOffButton = new() { Content = "伴唱", HorizontalAlignment = HorizontalAlignment.Stretch, Height = 30, Padding = new Thickness(0), FontSize = 12, CornerRadius = new CornerRadius(4) };
    private readonly Button accompGuideButton = new() { Content = "弱导唱 25%", HorizontalAlignment = HorizontalAlignment.Stretch, Height = 30, Padding = new Thickness(0), FontSize = 11.5, CornerRadius = new CornerRadius(4), Visibility = Visibility.Collapsed };
    private readonly Button accompOrigButton = new() { Content = "原唱", HorizontalAlignment = HorizontalAlignment.Stretch, Height = 30, Padding = new Thickness(0), FontSize = 12, CornerRadius = new CornerRadius(4) };
    private readonly ColumnDefinition accompGuideCol = new() { Width = new GridLength(0) };
    private readonly TextBlock accompSourceBadgeText = new() { FontSize = 11.5, Foreground = new SolidColorBrush(MixerSecondaryTextColor), TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
    private readonly Grid trackSelectorRow = new() { ColumnSpacing = 8, Visibility = Visibility.Collapsed };
    private readonly ComboBox audioTrackCombo = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Dictionary<StereoChannelMode, Button> channelButtons = [];
    private readonly TextBlock localInstrumentalNameText = new() { FontSize = 11.5, Foreground = new SolidColorBrush(MixerSecondaryTextColor), TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button associateInstrumentalButton = new() { Content = "关联伴奏", FontSize = 11.5, Padding = new Thickness(8, 3, 8, 3), MinHeight = 0, CornerRadius = new CornerRadius(5) };
    private readonly Button clearInstrumentalButton = new() { Content = "解除", FontSize = 11.5, Padding = new Thickness(8, 3, 8, 3), MinHeight = 0, CornerRadius = new CornerRadius(5), Visibility = Visibility.Collapsed };

    private readonly TextBlock aiStatusText = new() { FontSize = 11.5, Foreground = new SolidColorBrush(MixerSecondaryTextColor), TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button generateAiButton = new() { Content = "一键生成伴奏", FontSize = 11.5, Padding = new Thickness(9, 4, 9, 4), MinHeight = 0, CornerRadius = new CornerRadius(5) };
    private readonly Button manageModelsButton = new() { Content = "管理模型", FontSize = 11.5, Padding = new Thickness(8, 4, 8, 4), MinHeight = 0, CornerRadius = new CornerRadius(5) };
    private readonly Button switchToAiButton = new() { Content = "切至 AI 伴奏", FontSize = 11.5, Padding = new Thickness(8, 4, 8, 4), MinHeight = 0, CornerRadius = new CornerRadius(5), Visibility = Visibility.Collapsed };
    private readonly Button regenerateAiButton = new() { Content = "用当前模型重新生成", FontSize = 11.5, Padding = new Thickness(8, 4, 8, 4), MinHeight = 0, CornerRadius = new CornerRadius(5), Visibility = Visibility.Collapsed };
    private readonly Border inlineDownloadConfirmPanel = new()
    {
        Visibility = Visibility.Collapsed,
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(10, 8, 10, 8),
        BorderThickness = new Thickness(1),
        BorderBrush = new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)),
        Background = new SolidColorBrush(Color.FromArgb(0x16, 0x00, 0x00, 0x00))
    };
    private readonly TextBlock inlineDownloadConfirmText = new() { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(MixerSecondaryTextColor) };
    private readonly Button confirmDownloadAiButton = new() { Content = "确认下载并分离", FontSize = 11.5, Padding = new Thickness(10, 4, 10, 4), MinHeight = 0, CornerRadius = new CornerRadius(5) };
    private readonly Button cancelDownloadConfirmButton = new() { Content = "取消", FontSize = 11.5, Padding = new Thickness(8, 4, 8, 4), MinHeight = 0, CornerRadius = new CornerRadius(5) };
    private readonly StackPanel aiProgressPanel = new() { Spacing = 5, Visibility = Visibility.Collapsed };
    private readonly ProgressBar aiProgressBar = new() { Minimum = 0, Maximum = 100, Value = 0, Height = 4, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock aiProgressText = new() { FontSize = 11.5, Foreground = new SolidColorBrush(MixerSecondaryTextColor), TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button cancelAiButton = new() { Content = "取消", FontSize = 11.5, Padding = new Thickness(8, 3, 8, 3), MinHeight = 0, CornerRadius = new CornerRadius(5) };

    private readonly TextBlock accompHintText = new() { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(MixerSecondaryTextColor), Visibility = Visibility.Collapsed };

    private readonly Button keyShiftMinusButton = new() { Content = "-1", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, Padding = new Thickness(4, 5, 4, 5), FontSize = 12, MinWidth = 0, CornerRadius = new CornerRadius(6) };
    private readonly TextBlock keyShiftReadoutText = new() { FontFamily = new FontFamily("Consolas"), FontSize = 13, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Text = "原调 (0)" };
    private readonly Button keyShiftResetButton = new() { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, Padding = new Thickness(4, 5, 4, 5), MinWidth = 0, CornerRadius = new CornerRadius(6) };
    private readonly Button keyShiftPlusButton = new() { Content = "+1", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, Padding = new Thickness(4, 5, 4, 5), FontSize = 12, MinWidth = 0, CornerRadius = new CornerRadius(6) };
    private readonly ToggleSwitch rememberKeyShiftToggle = new() { MinWidth = 0, Padding = new Thickness(0), OnContent = "", OffContent = "", VerticalAlignment = VerticalAlignment.Center };

    private SingingAudioSnapshot currentAudioSnapshot = new(null, false, false, AccompanimentMode.Original, AccompanimentSourceKind.Auto, false, null, false, [], -1, StereoChannelMode.Stereo, 0, false, false, "");
    private bool syncingAudioControls;
    private bool awaitingDownloadConfirm;
    private bool awaitingConfirmForceRegenerate;
    private string? lastAudioSnapshotSongId;

    internal IReadOnlyList<string> TuningCardTitles => tuningCardTitles;
    internal bool IsCompatibilityFallbackBannerVisible => fallbackBanner.Visibility == Visibility.Visible;
    internal TextBlock KeyShiftValueReadout => keyShiftReadoutText;
    internal Button KeyShiftMinusButton => keyShiftMinusButton;
    internal Button KeyShiftPlusButton => keyShiftPlusButton;
    internal Button KeyShiftResetButton => keyShiftResetButton;
    internal ToggleSwitch RememberKeyShiftToggle => rememberKeyShiftToggle;
    internal Button AccompanimentOffButton => accompOffButton;
    internal Button AccompanimentGuideButton => accompGuideButton;
    internal Button AccompanimentOriginalButton => accompOrigButton;
    internal Button GenerateAiButton => generateAiButton;
    internal Button ConfirmDownloadAiButton => confirmDownloadAiButton;
    internal Button CancelAiButton => cancelAiButton;
    internal Button RegenerateAiButton => regenerateAiButton;
    internal ProgressBar AiProgressBar => aiProgressBar;
    internal TextBlock AiStatusText => aiStatusText;
    internal Border InlineDownloadConfirmPanel => inlineDownloadConfirmPanel;

    // Tuning tab controls (volume, monitoring, reverb)
    private readonly Button bgmMuteButton = CreateMixerMuteButton("静音伴奏");
    private readonly FontIcon bgmMuteIcon = new() { Glyph = "\uE994", FontSize = 15 };
    private readonly TextBlock bgmValueText = CreateTabularText("60%", 12.5, FontWeights.SemiBold, 38);
    private readonly Slider bgmSlider = CreateMixerSlider("伴奏音量", 60);
    private readonly Button vocalMuteButton = CreateMixerMuteButton("静音人声");
    private readonly FontIcon vocalMuteIcon = new() { Glyph = "\uE720", FontSize = 15 };
    private readonly TextBlock vocalValueText = CreateTabularText("20%", 12.5, FontWeights.SemiBold, 38);
    private readonly Slider vocalSlider = CreateMixerSlider("人声音量", 20);
    private readonly ToggleSwitch monitoringToggle = new()
    {
        MinWidth = 0, Padding = new Thickness(0), OnContent = "", OffContent = "",
        IsEnabled = false, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly ProgressBar micLevelBar = new()
    {
        Minimum = 0, Maximum = 100, Value = 0, Height = 5,
        CornerRadius = new CornerRadius(2.5), VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock micLevelPercentText = CreateTabularText("0%", 12, FontWeights.Normal, 34);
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
    private readonly ToggleSwitch drawerHowlingToggle = new()
    {
        MinWidth = 0, Padding = new Thickness(0), OnContent = "", OffContent = "",
        IsEnabled = false, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Border drawerHowlingActiveBadge = new()
    {
        Visibility = Visibility.Collapsed,
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(6, 2, 6, 2),
        BorderThickness = new Thickness(1),
        BorderBrush = new SolidColorBrush(Color.FromArgb(0x70, 0xFF, 0xCC, 0x66)),
        Background = new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xCC, 0x66)),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = "防护中",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(MixerCautionTextColor),
            TextWrapping = TextWrapping.NoWrap,
            MaxLines = 1
        }
    };
    private bool lastDrawerHowlingSuppressing;
    internal ToggleSwitch HowlingToggle => drawerHowlingToggle;
    private readonly Dictionary<VocalReverbPreset, Button> drawerReverbButtons = [];
    private readonly TextBlock drawerReverbValueText = CreateTabularText("0%", 12, FontWeights.SemiBold, 38);
    private readonly Slider drawerReverbSlider = CreateMixerSlider("人声混响强度", 0);

    // Lyrics & Effects tab controls
    private readonly StackPanel foliaStylesContainer = new() { Spacing = 8 };
    private readonly Grid foliaModeGrid = new() { ColumnSpacing = 6, RowSpacing = 6 };
    private readonly Grid foliaBgGrid = new() { ColumnSpacing = 6, RowSpacing = 6 };
    private readonly TextBlock foliaSyncingText = new()
    {
        Text = "正在加载 Folia 视觉引擎样式…",
        FontSize = 12,
        Foreground = new SolidColorBrush(MixerSecondaryTextColor),
        Visibility = Visibility.Collapsed
    };
    private readonly TextBlock foliaMvNoticeText = new()
    {
        Text = "当前为 MV 视频演唱模式，歌词视觉样式与背景氛围仅在纯音频演唱时生效。",
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        Foreground = new SolidColorBrush(MixerSecondaryTextColor),
        Visibility = Visibility.Collapsed
    };

    private readonly TextBlock offsetReadoutText = new()
    {
        FontFamily = new FontFamily("Consolas"),
        FontSize = 13,
        FontWeight = FontWeights.SemiBold,
        TextAlignment = TextAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Button offsetResetButton = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Center,
        Padding = new Thickness(4, 5, 4, 5),
        MinWidth = 0,
        CornerRadius = new CornerRadius(6)
    };
    private readonly Grid offsetControlsGrid = new() { ColumnSpacing = 6 };

    private readonly TextBox lyricsTitleBox = new() { Header = "歌名", PlaceholderText = "歌名" };
    private readonly TextBox lyricsArtistBox = new() { Header = "艺人（可选）", PlaceholderText = "艺人" };
    private readonly Button lyricsSearchButton = new() { Content = "搜索", VerticalAlignment = VerticalAlignment.Bottom, MinWidth = 60 };
    private readonly ProgressRing lyricsSearchProgress = new() { Width = 20, Height = 20, IsActive = false, Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock lyricsResultsPlaceholderText = new()
    {
        Text = "搜索并选中一条歌词后点击应用",
        FontSize = 12,
        TextAlignment = TextAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        Foreground = new SolidColorBrush(MixerSecondaryTextColor)
    };
    private readonly StackPanel lyricsResultsEmptyOverlay = new()
    {
        Spacing = 8,
        Padding = new Thickness(16, 8, 16, 8),
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false
    };
    private readonly TextBlock lyricsSearchStatusText = new()
    {
        Text = "可检索 QQ 音乐 / 网易云 / 酷狗 / LRCLIB 逐字或逐行歌词",
        FontSize = 11.5,
        MaxLines = 1,
        TextTrimming = TextTrimming.CharacterEllipsis,
        Foreground = new SolidColorBrush(MixerSecondaryTextColor)
    };
    private readonly ListView lyricsResultsList = new()
    {
        SelectionMode = ListViewSelectionMode.Single,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch
    };
    private readonly Button applyCandidateButton = new() { Content = "应用选中歌词", IsEnabled = false };

    private bool drawerOpen, syncingShortcuts, lyricsSearchBusy;
    private int drawerAnimationRevision, drawerTabAnimationRevision;
    private Storyboard? drawerTransition, drawerTabTransition;
    private SingingDrawerTab activeDrawerTab = SingingDrawerTab.Tuning;
    private SingingToolbarShortcuts currentShortcuts = new();
    private SingingLyricsSnapshot currentLyricsSnapshot = new(null, "", "", "", 0, 0, "", false, false);
    private LyricsCandidate? selectedDrawerCandidate;
    private string? lastAutoSearchedSongId;
    private string? lastPopulatedDrawerSongId;
    private CancellationTokenSource? drawerSearchCancellation;
    private int drawerOffsetMs;

    public event Action<SingingToolbarShortcuts>? ToolbarShortcutsChanged;
    public event Func<string, string, string, double, CancellationToken, Task<IReadOnlyList<MainWindow.LyricsCandidateOption>>>? LyricsSearchRequested;
    public event Func<string, int, Task>? LyricsOffsetChanged;
    public event Func<string, LyricsCandidate, int, Task>? ApplyLyricsCandidateRequested;
    public event Action? AccompanimentShortcutClicked;
    public event Action<AccompanimentMode>? AccompanimentModeChanged;
    public event Action<int>? AudioTrackChanged;
    public event Action<StereoChannelMode>? ChannelModeChanged;
    public event Action<int>? KeyShiftChanged;
    public event Action<bool>? RememberKeyShiftChanged;
    public event Action? AssociateInstrumentalRequested;
    public event Action? ClearInstrumentalRequested;
    public event Action<bool>? GenerateAiAccompanimentRequested;
    public event Action? CancelAiAccompanimentRequested;
    public event Action? SwitchToAiAccompanimentRequested;
    public event Action? OpenModelManagerRequested;

    private void InitializeDrawerOverlay()
    {
        drawerDismissLayer.PointerPressed += (_, _) => CloseDrawer();
        layout.Children.Add(drawerDismissLayer);
    }

    private void AttachDrawerToLayout()
    {
        rightDrawer.Background = CreateDrawerMaterial();
        rightDrawer.RenderTransform = drawerTranslate;
        rightDrawer.PointerPressed += (_, _) => Interact();
        rightDrawer.PointerMoved += (_, _) => Interact();

        var rootGrid = new Grid { RowSpacing = 12, Padding = new Thickness(16, 12, 16, 14) };
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Header with WinUI 3 Pivot-style underline tabs + close button + 1px bottom divider
        var headerShell = new StackPanel { Spacing = 8 };
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        queueTab.Button.Click += (_, _) => SwitchDrawerTab(SingingDrawerTab.Queue);
        tuningTab.Button.Click += (_, _) => SwitchDrawerTab(SingingDrawerTab.Tuning);
        lyricsTab.Button.Click += (_, _) => SwitchDrawerTab(SingingDrawerTab.Lyrics);
        settingsTab.Button.Click += (_, _) => SwitchDrawerTab(SingingDrawerTab.Settings);
        AutomationProperties.SetName(queueTab.Button, "待播分页");
        AutomationProperties.SetName(tuningTab.Button, "调音分页");
        AutomationProperties.SetName(lyricsTab.Button, "歌词与效果分页");
        AutomationProperties.SetName(settingsTab.Button, "设置分页");
        tabStrip.Children.Add(queueTab.Button);
        tabStrip.Children.Add(tuningTab.Button);
        tabStrip.Children.Add(lyricsTab.Button);
        tabStrip.Children.Add(settingsTab.Button);
        header.Children.Add(tabStrip);

        closeDrawerButton.Click += (_, _) => CloseDrawer();
        Grid.SetColumn(closeDrawerButton, 1);
        header.Children.Add(closeDrawerButton);
        headerShell.Children.Add(header);
        headerShell.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)) });
        rootGrid.Children.Add(headerShell);

        // Build peer Settings tab content (bottom toolbar shortcuts + singing keyboard shortcuts)
        BuildSettingsTabContent();

        // Tab content host with horizontal slide transforms & clip
        BuildQueueTabContent();
        BuildTuningTabContent();
        BuildLyricsTabContent();
        queueTabHost.RenderTransform = queueTabTranslate;
        tuningTabScroll.RenderTransform = tuningTabTranslate;
        lyricsTabScroll.RenderTransform = lyricsTabTranslate;
        settingsTabScroll.RenderTransform = settingsTabTranslate;

        var bodyHost = new Grid { Clip = drawerBodyClip };
        bodyHost.SizeChanged += (_, e) => drawerBodyClip.Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
        bodyHost.Children.Add(queueTabHost);
        bodyHost.Children.Add(tuningTabScroll);
        bodyHost.Children.Add(lyricsTabScroll);
        bodyHost.Children.Add(settingsTabScroll);
        Grid.SetRow(bodyHost, 1);
        rootGrid.Children.Add(bodyHost);

        rightDrawer.Child = rootGrid;
        layout.Children.Add(rightDrawer);

        UpdateDrawerHeaderAppearance();
        SyncDrawerBodyVisibility();
        SyncMixerMuteIcons();
        SyncDrawerKeyBindings();
    }

    private void BuildSettingsTabContent()
    {
        var customizeBody = new StackPanel { Spacing = 8 };
        customizeBody.Children.Add(shortcutQueueCheck);
        customizeBody.Children.Add(shortcutAccompanimentCheck);
        customizeBody.Children.Add(shortcutKeyShiftCheck);
        customizeBody.Children.Add(shortcutLyricsCheck);
        customizeBody.Children.Add(shortcutMixerCheck);
        customizeBody.Children.Add(shortcutReverbCheck);
        customizeBody.Children.Add(new TextBlock
        {
            Text = "音乐音量与人声音量调节按钮固定常驻于底栏；上方快捷按钮可按需勾选，点「•••」可随时展开完整面板",
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = mixerSecondaryTextBrush,
            Margin = new Thickness(0, 4, 0, 0)
        });

        shortcutQueueCheck.Checked += OnShortcutCheckChanged;
        shortcutQueueCheck.Unchecked += OnShortcutCheckChanged;
        shortcutAccompanimentCheck.Checked += OnShortcutCheckChanged;
        shortcutAccompanimentCheck.Unchecked += OnShortcutCheckChanged;
        shortcutKeyShiftCheck.Checked += OnShortcutCheckChanged;
        shortcutKeyShiftCheck.Unchecked += OnShortcutCheckChanged;
        shortcutLyricsCheck.Checked += OnShortcutCheckChanged;
        shortcutLyricsCheck.Unchecked += OnShortcutCheckChanged;
        shortcutMixerCheck.Checked += OnShortcutCheckChanged;
        shortcutMixerCheck.Unchecked += OnShortcutCheckChanged;
        shortcutReverbCheck.Checked += OnShortcutCheckChanged;
        shortcutReverbCheck.Unchecked += OnShortcutCheckChanged;

        if (Application.Current?.Resources.TryGetValue("SubtleButtonStyle", out object? sObj) == true && sObj is Style subtleStyle)
            resetShortcutsButton.Style = subtleStyle;
        resetShortcutsButton.Click += (_, _) =>
        {
            Interact();
            CancelShortcutCapture();
            ApplyKeyBindings(SingingKeyBindings.Defaults);
            KeyBindingsChanged?.Invoke(currentKeyBindings);
        };

        var shortcutsBody = new StackPanel { Spacing = 8 };
        (SingingShortcutAction Action, string Label)[] actions =
        [
            (SingingShortcutAction.TogglePause, "暂停 / 继续"),
            (SingingShortcutAction.PreviousSong, "上一首"),
            (SingingShortcutAction.NextSong, "下一首"),
            (SingingShortcutAction.ReturnToBrowse, "暂时返回选歌"),
            (SingingShortcutAction.ExitSinging, "退出本场")
        ];
        foreach ((SingingShortcutAction action, string label) in actions)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            row.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 12.5,
                Foreground = new SolidColorBrush(Colors.White),
                VerticalAlignment = VerticalAlignment.Center
            });

            var keyButton = new Button
            {
                MinWidth = 88,
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                CornerRadius = new CornerRadius(5),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(keyButton, $"{label}快捷键");
            ToolTipService.SetToolTip(keyButton, "点击后按下新按键修改快捷键");
            keyButton.Click += (_, _) => ToggleShortcutCapture(action);
            Grid.SetColumn(keyButton, 1);
            row.Children.Add(keyButton);
            drawerKeyButtons[action] = keyButton;
            shortcutsBody.Children.Add(row);
        }
        shortcutsBody.Children.Add(new TextBlock
        {
            Text = "点击右侧按键后按下新键即可改绑；输入冲突键会自动互换",
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = mixerSecondaryTextBrush,
            Margin = new Thickness(0, 2, 0, 0)
        });

        var settingsContainer = new StackPanel { Spacing = 10, Padding = new Thickness(0, 0, 6, 4) };
        settingsContainer.Children.Add(CreateDrawerCard("\uE713", "底栏快捷按钮", customizeBody));
        settingsContainer.Children.Add(CreateDrawerCard("\uE765", "演唱快捷键", shortcutsBody, headerRight: resetShortcutsButton));
        settingsTabScroll.Content = settingsContainer;
    }

    private void ToggleShortcutCapture(SingingShortcutAction action)
    {
        Interact();
        capturingShortcutAction = capturingShortcutAction == action ? null : action;
        SyncDrawerKeyBindings();
        if (capturingShortcutAction is not null)
            Focus(FocusState.Programmatic);
    }

    private void CancelShortcutCapture()
    {
        if (capturingShortcutAction is null) return;
        capturingShortcutAction = null;
        SyncDrawerKeyBindings();
    }

    private void CommitCapturedShortcutKey(SingingShortcutAction action, VirtualKey newKey)
    {
        capturingShortcutAction = null;
        SingingKeyBindings updated = currentKeyBindings.WithKey(action, newKey);
        ApplyKeyBindings(updated);
        KeyBindingsChanged?.Invoke(updated);
    }

    private void SyncDrawerKeyBindings()
    {
        Style? accentStyle = Application.Current?.Resources.TryGetValue("AccentButtonStyle", out object? aObj) == true ? aObj as Style : null;
        Style? subtleStyle = Application.Current?.Resources.TryGetValue("SubtleButtonStyle", out object? sObj) == true ? sObj as Style : null;

        foreach ((SingingShortcutAction action, Button button) in drawerKeyButtons)
        {
            bool recording = capturingShortcutAction == action;
            button.Content = recording ? "请按键…" : SingingKeyBindings.FormatDisplayName(currentKeyBindings.GetKey(action));
            button.Style = recording ? accentStyle : subtleStyle;
        }
    }

    private FrameworkElement GetTabPanel(SingingDrawerTab tab) => tab switch
    {
        SingingDrawerTab.Queue => queueTabHost,
        SingingDrawerTab.Tuning => tuningTabScroll,
        SingingDrawerTab.Lyrics => lyricsTabScroll,
        SingingDrawerTab.Settings => settingsTabScroll,
        _ => tuningTabScroll
    };

    private TranslateTransform GetTabTranslate(SingingDrawerTab tab) => tab switch
    {
        SingingDrawerTab.Queue => queueTabTranslate,
        SingingDrawerTab.Tuning => tuningTabTranslate,
        SingingDrawerTab.Lyrics => lyricsTabTranslate,
        SingingDrawerTab.Settings => settingsTabTranslate,
        _ => tuningTabTranslate
    };

    private void SyncDrawerBodyVisibility()
    {
        StopDrawerTabTransition();
        foreach (SingingDrawerTab tab in new[] { SingingDrawerTab.Queue, SingingDrawerTab.Tuning, SingingDrawerTab.Lyrics, SingingDrawerTab.Settings })
        {
            FrameworkElement panel = GetTabPanel(tab);
            TranslateTransform tx = GetTabTranslate(tab);
            panel.Visibility = activeDrawerTab == tab ? Visibility.Visible : Visibility.Collapsed;
            panel.Opacity = 1;
            panel.IsHitTestVisible = true;
            tx.X = 0;
        }
    }

    private static PivotTab CreatePivotTab(string label)
    {
        var button = new Button
        {
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 4, 6, 0),
            CornerRadius = new CornerRadius(6),
            MinHeight = 34
        };
        var normal = new SolidColorBrush(Colors.Transparent);
        var hover = new SolidColorBrush(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF));
        var pressed = new SolidColorBrush(Color.FromArgb(0x0E, 0xFF, 0xFF, 0xFF));
        ApplyFluentIconButtonResources(button, normal, hover, pressed, normal, normal);

        var grid = new Grid { RowSpacing = 5 };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var textBlock = new TextBlock
        {
            Text = label,
            FontSize = 14.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(2, 0, 2, 1)
        };

        Brush indicatorBrush = Application.Current?.Resources.TryGetValue("AccentFillColorDefaultBrush", out object? ab) == true && ab is Brush b
            ? b
            : new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0x7B, 0x72));
        var indicator = new Border
        {
            Height = 3,
            CornerRadius = new CornerRadius(1.5),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = indicatorBrush,
            Opacity = 0
        };
        Grid.SetRow(indicator, 1);
        grid.Children.Add(textBlock);
        grid.Children.Add(indicator);
        button.Content = grid;
        return new PivotTab(button, textBlock, indicator);
    }

    private Border CreateDrawerCard(string glyph, string title, UIElement body, FrameworkElement? headerRight = null)
    {
        var cardStack = new StackPanel { Spacing = 10 };
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new FontIcon { Glyph = glyph, FontSize = 14, Foreground = new SolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF)), VerticalAlignment = VerticalAlignment.Center });
        titleStack.Children.Add(new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Colors.White), VerticalAlignment = VerticalAlignment.Center });
        header.Children.Add(titleStack);
        if (headerRight is not null)
        {
            Grid.SetColumn(headerRight, 1);
            header.Children.Add(headerRight);
        }

        cardStack.Children.Add(header);
        cardStack.Children.Add(body);

        return new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 12, 14, 12),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF)),
            Background = new SolidColorBrush(Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF)),
            Child = cardStack
        };
    }

    private void BuildTuningTabContent()
    {
        bgmMuteButton.Content = bgmMuteIcon;
        vocalMuteButton.Content = vocalMuteIcon;
        AutomationProperties.SetName(monitoringToggle, "实时人声耳返");
        AutomationProperties.SetName(micLevelBar, "麦克风实时电平");
        tuningCardTitles.Clear();

        var content = new StackPanel { Spacing = 10, Padding = new Thickness(0, 0, 6, 4) };

        // 0. Compatibility fallback notice (collapsed unless playing via MediaPlayer fallback)
        var fallbackStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        fallbackStack.Children.Add(new FontIcon { Glyph = "\uE7BA", FontSize = 13.5, Foreground = mixerCautionTextBrush, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) });
        fallbackStack.Children.Add(fallbackReasonText);
        fallbackBanner.Child = fallbackStack;
        content.Children.Add(fallbackBanner);

        // 1. Original / Accompaniment card
        var accompBody = new StackPanel { Spacing = 8 };
        var accompSegmentHost = new Border
        {
            Padding = new Thickness(3),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF)),
            Background = new SolidColorBrush(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF))
        };
        var accompSegmentGrid = new Grid { ColumnSpacing = 4 };
        accompSegmentGrid.ColumnDefinitions.Add(new ColumnDefinition());
        accompSegmentGrid.ColumnDefinitions.Add(accompGuideCol);
        accompSegmentGrid.ColumnDefinitions.Add(new ColumnDefinition());
        AutomationProperties.SetName(accompOffButton, "切换为纯伴奏或伴唱");
        AutomationProperties.SetName(accompGuideButton, "切换为弱导唱 25%");
        AutomationProperties.SetName(accompOrigButton, "切换为原唱");
        accompOffButton.Click += (_, _) =>
        {
            if (syncingAudioControls) return;
            Interact();
            bool hasOption = currentAudioSnapshot.SupportsThreeTierGuide
                || currentAudioSnapshot.HasAiCache
                || currentAudioSnapshot.HasExternalInstrumental
                || currentAudioSnapshot.Tracks.Count >= 2
                || currentAudioSnapshot.ChannelMode != StereoChannelMode.Stereo;
            if (!hasOption)
            {
                accompHintText.Text = "暂无可用伴奏：可点击下方「一键生成伴奏」、切换左/右声道或关联本地伴奏。";
                accompHintText.Visibility = Visibility.Visible;
                return;
            }
            AccompanimentModeChanged?.Invoke(AccompanimentMode.Accompaniment);
        };
        accompGuideButton.Click += (_, _) => { if (!syncingAudioControls) { Interact(); AccompanimentModeChanged?.Invoke(AccompanimentMode.GuideVocal25); } };
        accompOrigButton.Click += (_, _) => { if (!syncingAudioControls) { Interact(); AccompanimentModeChanged?.Invoke(AccompanimentMode.Original); } };
        accompSegmentGrid.Children.Add(accompOffButton);
        Grid.SetColumn(accompGuideButton, 1);
        accompSegmentGrid.Children.Add(accompGuideButton);
        Grid.SetColumn(accompOrigButton, 2);
        accompSegmentGrid.Children.Add(accompOrigButton);
        accompSegmentHost.Child = accompSegmentGrid;
        accompBody.Children.Add(accompSegmentHost);

        // AI Accompaniment inline generation & status section
        Style? accentStyle = Application.Current?.Resources.TryGetValue("AccentButtonStyle", out object? aObj) == true ? aObj as Style : null;
        Style? subtleStyle = Application.Current?.Resources.TryGetValue("SubtleButtonStyle", out object? sObj) == true ? sObj as Style : null;
        if (accentStyle is not null) confirmDownloadAiButton.Style = accentStyle;
        if (subtleStyle is not null)
        {
            associateInstrumentalButton.Style = subtleStyle;
            clearInstrumentalButton.Style = subtleStyle;
            generateAiButton.Style = subtleStyle;
            manageModelsButton.Style = subtleStyle;
            switchToAiButton.Style = subtleStyle;
            regenerateAiButton.Style = subtleStyle;
            cancelDownloadConfirmButton.Style = subtleStyle;
            cancelAiButton.Style = subtleStyle;
        }

        void TriggerAiGeneration(bool forceRegen)
        {
            Interact();
            if (!currentAudioSnapshot.HasSong || currentAudioSnapshot.IsUsingCompatibilityFallback) return;
            if (!currentAudioSnapshot.IsSelectedModelDownloaded)
            {
                awaitingDownloadConfirm = true;
                awaitingConfirmForceRegenerate = forceRegen;
                UpdateAudioState(currentAudioSnapshot);
                return;
            }
            awaitingDownloadConfirm = false;
            GenerateAiAccompanimentRequested?.Invoke(forceRegen);
        }

        generateAiButton.Click += (_, _) => TriggerAiGeneration(forceRegen: false);
        manageModelsButton.Click += (_, _) => { Interact(); OpenModelManagerRequested?.Invoke(); };
        regenerateAiButton.Click += (_, _) => TriggerAiGeneration(forceRegen: true);
        switchToAiButton.Click += (_, _) => { Interact(); SwitchToAiAccompanimentRequested?.Invoke(); };
        confirmDownloadAiButton.Click += (_, _) =>
        {
            Interact();
            bool regen = awaitingConfirmForceRegenerate;
            awaitingDownloadConfirm = false;
            UpdateAudioState(currentAudioSnapshot);
            GenerateAiAccompanimentRequested?.Invoke(regen);
        };
        cancelDownloadConfirmButton.Click += (_, _) =>
        {
            Interact();
            awaitingDownloadConfirm = false;
            UpdateAudioState(currentAudioSnapshot);
        };
        cancelAiButton.Click += (_, _) => { Interact(); CancelAiAccompanimentRequested?.Invoke(); };

        var aiActionRow = new Grid { ColumnSpacing = 6 };
        aiActionRow.ColumnDefinitions.Add(new ColumnDefinition());
        aiActionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        aiActionRow.Children.Add(aiStatusText);
        var aiButtonsStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        aiButtonsStack.Children.Add(switchToAiButton);
        aiButtonsStack.Children.Add(regenerateAiButton);
        aiButtonsStack.Children.Add(generateAiButton);
        aiButtonsStack.Children.Add(manageModelsButton);
        Grid.SetColumn(aiButtonsStack, 1);
        aiActionRow.Children.Add(aiButtonsStack);
        accompBody.Children.Add(aiActionRow);

        var confirmBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        confirmBtns.Children.Add(cancelDownloadConfirmButton);
        confirmBtns.Children.Add(confirmDownloadAiButton);
        var confirmStack = new StackPanel { Spacing = 8 };
        confirmStack.Children.Add(inlineDownloadConfirmText);
        confirmStack.Children.Add(confirmBtns);
        inlineDownloadConfirmPanel.Child = confirmStack;
        accompBody.Children.Add(inlineDownloadConfirmPanel);

        var progressRow = new Grid { ColumnSpacing = 8 };
        progressRow.ColumnDefinitions.Add(new ColumnDefinition());
        progressRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        progressRow.Children.Add(aiProgressText);
        Grid.SetColumn(cancelAiButton, 1);
        progressRow.Children.Add(cancelAiButton);
        aiProgressPanel.Children.Add(progressRow);
        aiProgressPanel.Children.Add(aiProgressBar);
        accompBody.Children.Add(aiProgressPanel);

        trackSelectorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        trackSelectorRow.ColumnDefinitions.Add(new ColumnDefinition());
        trackSelectorRow.Children.Add(new TextBlock { Text = "音轨", FontSize = 12, Foreground = mixerSecondaryTextBrush, VerticalAlignment = VerticalAlignment.Center });
        audioTrackCombo.SelectionChanged += (_, _) =>
        {
            if (syncingAudioControls) return;
            if (audioTrackCombo.SelectedItem is FfmpegAudioTrackInfo track)
            {
                Interact();
                AudioTrackChanged?.Invoke(track.StreamIndex);
            }
        };
        Grid.SetColumn(audioTrackCombo, 1);
        trackSelectorRow.Children.Add(audioTrackCombo);
        accompBody.Children.Add(trackSelectorRow);

        var channelHost = new Border
        {
            Padding = new Thickness(3),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)),
            Background = new SolidColorBrush(Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF))
        };
        var channelGrid = new Grid { ColumnSpacing = 4 };
        (StereoChannelMode Mode, string Label)[] channels =
        [
            (StereoChannelMode.Stereo, "立体声"),
            (StereoChannelMode.LeftOnly, "左声道"),
            (StereoChannelMode.RightOnly, "右声道")
        ];
        for (int i = 0; i < channels.Length; i++)
        {
            channelGrid.ColumnDefinitions.Add(new ColumnDefinition());
            (StereoChannelMode chMode, string label) = channels[i];
            var btn = new Button
            {
                Content = label,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Height = 28,
                Padding = new Thickness(0),
                FontSize = 11.5,
                CornerRadius = new CornerRadius(4)
            };
            AutomationProperties.SetName(btn, label);
            btn.Click += (_, _) => { if (!syncingAudioControls) { Interact(); ChannelModeChanged?.Invoke(chMode); } };
            Grid.SetColumn(btn, i);
            channelGrid.Children.Add(btn);
            channelButtons[chMode] = btn;
        }
        channelHost.Child = channelGrid;
        accompBody.Children.Add(channelHost);

        associateInstrumentalButton.Click += (_, _) => { Interact(); AssociateInstrumentalRequested?.Invoke(); };
        clearInstrumentalButton.Click += (_, _) => { Interact(); ClearInstrumentalRequested?.Invoke(); };

        var localRow = new Grid { ColumnSpacing = 6 };
        localRow.ColumnDefinitions.Add(new ColumnDefinition());
        localRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        localRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        localRow.Children.Add(localInstrumentalNameText);
        Grid.SetColumn(associateInstrumentalButton, 1); localRow.Children.Add(associateInstrumentalButton);
        Grid.SetColumn(clearInstrumentalButton, 2); localRow.Children.Add(clearInstrumentalButton);
        accompBody.Children.Add(localRow);
        accompBody.Children.Add(accompHintText);
        tuningCardTitles.Add("原 / 伴唱");
        content.Children.Add(CreateDrawerCard("\uE8D6", "原 / 伴唱", accompBody, headerRight: accompSourceBadgeText));

        // 2. Key Shift card
        var keyShiftBody = new StackPanel { Spacing = 8 };
        var keyRow = new Grid { ColumnSpacing = 6 };
        keyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        keyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });
        keyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        keyShiftResetButton.Content = keyShiftReadoutText;
        ToolTipService.SetToolTip(keyShiftResetButton, "点击恢复原调 (0)");
        AutomationProperties.SetName(keyShiftMinusButton, "降一调");
        AutomationProperties.SetName(keyShiftResetButton, "恢复原调");
        AutomationProperties.SetName(keyShiftPlusButton, "升一调");
        keyShiftMinusButton.Click += (_, _) =>
        {
            if (syncingAudioControls) return;
            Interact();
            KeyShiftChanged?.Invoke(Math.Clamp(currentAudioSnapshot.KeyShiftSemitones - 1, PitchShiftProcessor.MinSemitones, PitchShiftProcessor.MaxSemitones));
        };
        keyShiftResetButton.Click += (_, _) =>
        {
            if (syncingAudioControls) return;
            Interact();
            KeyShiftChanged?.Invoke(0);
        };
        keyShiftPlusButton.Click += (_, _) =>
        {
            if (syncingAudioControls) return;
            Interact();
            KeyShiftChanged?.Invoke(Math.Clamp(currentAudioSnapshot.KeyShiftSemitones + 1, PitchShiftProcessor.MinSemitones, PitchShiftProcessor.MaxSemitones));
        };
        keyRow.Children.Add(keyShiftMinusButton);
        Grid.SetColumn(keyShiftResetButton, 1); keyRow.Children.Add(keyShiftResetButton);
        Grid.SetColumn(keyShiftPlusButton, 2); keyRow.Children.Add(keyShiftPlusButton);
        keyShiftBody.Children.Add(keyRow);

        var rememberRow = new Grid { ColumnSpacing = 12 };
        rememberRow.ColumnDefinitions.Add(new ColumnDefinition());
        rememberRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rememberRow.Children.Add(new TextBlock { Text = "记住本曲音调", FontSize = 12.5, Foreground = mixerSecondaryTextBrush, VerticalAlignment = VerticalAlignment.Center });
        AutomationProperties.SetName(rememberKeyShiftToggle, "记住本曲音调");
        rememberKeyShiftToggle.Toggled += (_, _) =>
        {
            if (syncingAudioControls) return;
            Interact();
            RememberKeyShiftChanged?.Invoke(rememberKeyShiftToggle.IsOn);
        };
        Grid.SetColumn(rememberKeyShiftToggle, 1);
        rememberRow.Children.Add(rememberKeyShiftToggle);
        keyShiftBody.Children.Add(rememberRow);
        tuningCardTitles.Add("伴奏升降调");
        content.Children.Add(CreateDrawerCard("\uEC4F", "伴奏升降调", keyShiftBody));

        // 3. Volume card
        var volumeBody = new StackPanel { Spacing = 10 };
        volumeBody.Children.Add(BuildVolumeRow("伴奏", bgmValueText, bgmMuteButton, bgmSlider));
        volumeBody.Children.Add(BuildVolumeRow("人声", vocalValueText, vocalMuteButton, vocalSlider));
        tuningCardTitles.Add("音量");
        content.Children.Add(CreateDrawerCard("\uE767", "音量", volumeBody));

        // 4. Ear-return & howling protection card
        var monitoringBody = new StackPanel { Spacing = 8 };
        var meterRow = new Grid { ColumnSpacing = 10, VerticalAlignment = VerticalAlignment.Center };
        meterRow.ColumnDefinitions.Add(new ColumnDefinition());
        meterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        meterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        meterRow.Children.Add(micLevelBar);
        Grid.SetColumn(micLevelPercentText, 1);
        meterRow.Children.Add(micLevelPercentText);
        Grid.SetColumn(micLevelStateText, 2);
        meterRow.Children.Add(micLevelStateText);
        monitoringBody.Children.Add(meterRow);
        monitoringBody.Children.Add(monitoringHintText);
        monitoringBody.Children.Add(new Border { Height = 1, Background = mixerDividerBrush, Margin = new Thickness(0, 2, 0, 2) });

        var howlingRow = new Grid { ColumnSpacing = 12 };
        howlingRow.ColumnDefinitions.Add(new ColumnDefinition());
        howlingRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var howlingTitle = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        howlingTitle.Children.Add(new FontIcon { Glyph = "\uEA18", FontSize = 13.5, Foreground = mixerSecondaryTextBrush, VerticalAlignment = VerticalAlignment.Center });
        howlingTitle.Children.Add(new TextBlock { Text = "防啸叫保护", FontSize = 12.5, Foreground = mixerSecondaryTextBrush, VerticalAlignment = VerticalAlignment.Center });
        howlingTitle.Children.Add(drawerHowlingActiveBadge);
        howlingRow.Children.Add(howlingTitle);
        ToolTipService.SetToolTip(drawerHowlingToggle, "外放时开启可抑制啸叫，戴耳机建议关闭");
        AutomationProperties.SetName(drawerHowlingToggle, "防啸叫保护");
        Grid.SetColumn(drawerHowlingToggle, 1);
        howlingRow.Children.Add(drawerHowlingToggle);
        monitoringBody.Children.Add(howlingRow);
        tuningCardTitles.Add("耳返与防护");
        content.Children.Add(CreateDrawerCard("\uE7F6", "耳返与防护", monitoringBody, headerRight: monitoringToggle));

        // 5. Reverb card
        var reverbBody = new StackPanel { Spacing = 10 };
        var presetHost = new Border
        {
            Padding = new Thickness(3),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF)),
            Background = new SolidColorBrush(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF))
        };
        var presetGrid = new Grid { ColumnSpacing = 4 };
        for (int i = 0; i < VocalReverbPresets.All.Length; i++)
        {
            presetGrid.ColumnDefinitions.Add(new ColumnDefinition());
            VocalReverbPreset preset = VocalReverbPresets.All[i];
            var btn = new Button
            {
                Content = VocalReverbPresets.GetDisplayName(preset),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Height = 30,
                Padding = new Thickness(0),
                FontSize = 12,
                CornerRadius = new CornerRadius(4)
            };
            AutomationProperties.SetName(btn, $"混响 {VocalReverbPresets.GetDisplayName(preset)}");
            btn.Click += (_, _) =>
            {
                Interact();
                boundMonitoring?.SelectReverbPreset(preset);
            };
            Grid.SetColumn(btn, i);
            presetGrid.Children.Add(btn);
            drawerReverbButtons[preset] = btn;
        }
        presetHost.Child = presetGrid;
        reverbBody.Children.Add(presetHost);

        var intensityRow = new Grid { ColumnSpacing = 10 };
        intensityRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        intensityRow.ColumnDefinitions.Add(new ColumnDefinition());
        intensityRow.Children.Add(new TextBlock { Text = "强度", FontSize = 12, Foreground = mixerSecondaryTextBrush, VerticalAlignment = VerticalAlignment.Center });
        drawerReverbSlider.IsEnabled = false;
        Grid.SetColumn(drawerReverbSlider, 1);
        intensityRow.Children.Add(drawerReverbSlider);
        reverbBody.Children.Add(intensityRow);
        tuningCardTitles.Add("人声混响");
        content.Children.Add(CreateDrawerCard("\uE93E", "人声混响", reverbBody, headerRight: drawerReverbValueText));

        tuningTabScroll.Content = content;

        bgmSlider.ValueChanged += OnMixerBgmSliderChanged;
        vocalSlider.ValueChanged += OnMixerVocalSliderChanged;
        bgmMuteButton.Click += OnMixerBgmMuteClicked;
        vocalMuteButton.Click += OnMixerVocalMuteClicked;
        monitoringToggle.Toggled += OnMixerMonitoringToggled;
        drawerHowlingToggle.Toggled += OnDrawerHowlingToggled;
        drawerReverbSlider.ValueChanged += OnDrawerReverbSliderChanged;
    }

    private void BuildLyricsTabContent()
    {
        var content = new StackPanel { Spacing = 10, Padding = new Thickness(0, 0, 6, 4) };

        // 1. Visual Stage card
        var stageBody = new StackPanel { Spacing = 8 };
        stageBody.Children.Add(foliaMvNoticeText);
        stageBody.Children.Add(foliaSyncingText);
        for (int c = 0; c < 3; c++)
        {
            foliaModeGrid.ColumnDefinitions.Add(new ColumnDefinition());
            foliaBgGrid.ColumnDefinitions.Add(new ColumnDefinition());
        }
        foliaStylesContainer.Children.Add(new TextBlock { Text = "歌词视觉样式", FontSize = 11.5, Foreground = mixerSecondaryTextBrush });
        foliaStylesContainer.Children.Add(foliaModeGrid);
        foliaStylesContainer.Children.Add(new TextBlock { Text = "背景氛围", FontSize = 11.5, Foreground = mixerSecondaryTextBrush, Margin = new Thickness(0, 4, 0, 0) });
        foliaStylesContainer.Children.Add(foliaBgGrid);
        stageBody.Children.Add(foliaStylesContainer);
        content.Children.Add(CreateDrawerCard("\uE790", "视觉舞台", stageBody));

        // 2. Symmetric Timeline Offset card (0 strictly centered, click to reset)
        offsetControlsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        offsetControlsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        offsetControlsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star) });
        offsetControlsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        offsetControlsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var minus500 = CreateOffsetButton("-0.5s", -500);
        var minus100 = CreateOffsetButton("-0.1s", -100);
        var plus100 = CreateOffsetButton("+0.1s", 100);
        var plus500 = CreateOffsetButton("+0.5s", 500);

        offsetResetButton.Content = offsetReadoutText;
        ToolTipService.SetToolTip(offsetResetButton, "点击归零");
        AutomationProperties.SetName(offsetResetButton, "当前时间轴偏移，点击归零");
        offsetResetButton.Click += async (_, _) => await ApplyDrawerOffsetAsync(0, reset: true);

        Grid.SetColumn(minus500, 0);
        Grid.SetColumn(minus100, 1);
        Grid.SetColumn(offsetResetButton, 2);
        Grid.SetColumn(plus100, 3);
        Grid.SetColumn(plus500, 4);
        offsetControlsGrid.Children.Add(minus500);
        offsetControlsGrid.Children.Add(minus100);
        offsetControlsGrid.Children.Add(offsetResetButton);
        offsetControlsGrid.Children.Add(plus100);
        offsetControlsGrid.Children.Add(plus500);
        content.Children.Add(CreateDrawerCard("\uE823", "时间轴偏移", offsetControlsGrid));

        // 3. Online Lyrics Search card (fixed-height results frame, zero layout shift, no manual edit clutter)
        var onlineBody = new StackPanel { Spacing = 8 };
        var searchRow = new Grid { ColumnSpacing = 8 };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition());
        searchRow.ColumnDefinitions.Add(new ColumnDefinition());
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        searchRow.Children.Add(lyricsTitleBox);
        Grid.SetColumn(lyricsArtistBox, 1); searchRow.Children.Add(lyricsArtistBox);
        Grid.SetColumn(lyricsSearchButton, 2); searchRow.Children.Add(lyricsSearchButton);
        onlineBody.Children.Add(searchRow);
        onlineBody.Children.Add(lyricsSearchStatusText);

        lyricsResultsList.ItemTemplate = (DataTemplate)XamlReader.Load("""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <StackPanel Spacing="2" Padding="6,6">
                <TextBlock Text="{Binding Headline}" FontWeight="SemiBold" TextWrapping="Wrap"/>
                <TextBlock Text="{Binding MetaLine}" FontSize="11.5" TextWrapping="Wrap" Opacity="0.82"/>
                <TextBlock Text="{Binding PreviewLine}" FontSize="11" MaxLines="1" TextTrimming="CharacterEllipsis" Opacity="0.65"/>
              </StackPanel>
            </DataTemplate>
            """);
        lyricsResultsList.SelectionChanged += (_, _) =>
        {
            if (lyricsResultsList.SelectedItem is not MainWindow.LyricsCandidateOption option) return;
            Interact();
            selectedDrawerCandidate = option.Candidate;
            applyCandidateButton.IsEnabled = !currentLyricsSnapshot.ReadOnly && currentLyricsSnapshot.SongId is not null;
        };
        lyricsResultsList.DoubleTapped += async (_, _) =>
        {
            if (selectedDrawerCandidate is not null && !currentLyricsSnapshot.ReadOnly && currentLyricsSnapshot.SongId is not null)
                await ApplySelectedCandidateAsync();
        };

        lyricsResultsEmptyOverlay.Children.Add(lyricsSearchProgress);
        lyricsResultsEmptyOverlay.Children.Add(lyricsResultsPlaceholderText);

        var resultsFrameGrid = new Grid();
        resultsFrameGrid.Children.Add(lyricsResultsList);
        resultsFrameGrid.Children.Add(lyricsResultsEmptyOverlay);
        var resultsFrame = new Border
        {
            Height = 168,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)),
            Background = new SolidColorBrush(Color.FromArgb(0x14, 0x00, 0x00, 0x00)),
            Child = resultsFrameGrid
        };
        onlineBody.Children.Add(resultsFrame);

        applyCandidateButton.HorizontalAlignment = HorizontalAlignment.Right;
        if (Application.Current?.Resources.TryGetValue("AccentButtonStyle", out object? accentObj) == true && accentObj is Style accentStyle)
            applyCandidateButton.Style = accentStyle;
        applyCandidateButton.Click += async (_, _) => await ApplySelectedCandidateAsync();
        onlineBody.Children.Add(applyCandidateButton);
        content.Children.Add(CreateDrawerCard("\uE721", "在线检索歌词", onlineBody));

        lyricsSearchButton.Click += async (_, _) => await RunDrawerLyricsSearchAsync();
        lyricsTabScroll.Content = content;
    }

    private Button CreateOffsetButton(string label, int deltaMs)
    {
        var btn = new Button
        {
            Content = label,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(4, 5, 4, 5),
            FontSize = 12,
            MinWidth = 0,
            CornerRadius = new CornerRadius(6)
        };
        btn.Click += async (_, _) => await ApplyDrawerOffsetAsync(deltaMs, reset: false);
        return btn;
    }

    private async Task ApplyDrawerOffsetAsync(int deltaMs, bool reset)
    {
        Interact();
        if (currentLyricsSnapshot.SongId is not { } songId || currentLyricsSnapshot.ReadOnly) return;
        drawerOffsetMs = reset ? 0 : Math.Clamp(drawerOffsetMs + deltaMs, -15000, 15000);
        RefreshDrawerOffsetText();
        if (LyricsOffsetChanged is not null)
            await LyricsOffsetChanged.Invoke(songId, drawerOffsetMs);
    }

    internal void ApplyToolbarShortcuts(SingingToolbarShortcuts shortcuts)
    {
        currentShortcuts = shortcuts;
        QueueShortcutButton.Visibility = shortcuts.ShowQueue ? Visibility.Visible : Visibility.Collapsed;
        AccompanimentShortcutButton.Visibility = shortcuts.ShowAccompaniment ? Visibility.Visible : Visibility.Collapsed;
        KeyShiftShortcutButton.Visibility = shortcuts.ShowKeyShift ? Visibility.Visible : Visibility.Collapsed;
        LyricsButton.Visibility = shortcuts.ShowLyrics ? Visibility.Visible : Visibility.Collapsed;
        MixerButton.Visibility = shortcuts.ShowMixer ? Visibility.Visible : Visibility.Collapsed;
        ReverbShortcutButton.Visibility = shortcuts.ShowReverb ? Visibility.Visible : Visibility.Collapsed;
        DrawerOverflowButton.Visibility = Visibility.Visible;

        syncingShortcuts = true;
        try
        {
            shortcutQueueCheck.IsChecked = shortcuts.ShowQueue;
            shortcutAccompanimentCheck.IsChecked = shortcuts.ShowAccompaniment;
            shortcutKeyShiftCheck.IsChecked = shortcuts.ShowKeyShift;
            shortcutLyricsCheck.IsChecked = shortcuts.ShowLyrics;
            shortcutMixerCheck.IsChecked = shortcuts.ShowMixer;
            shortcutReverbCheck.IsChecked = shortcuts.ShowReverb;
        }
        finally { syncingShortcuts = false; }

        SyncToolbarButtonStates();
        SyncReverbShortcutAppearance();
        SyncAudioShortcutAppearance();
    }

    private void OnShortcutCheckChanged(object sender, RoutedEventArgs e)
    {
        if (syncingShortcuts) return;
        Interact();
        var next = new SingingToolbarShortcuts(
            ShowQueue: shortcutQueueCheck.IsChecked == true,
            ShowAccompaniment: shortcutAccompanimentCheck.IsChecked == true,
            ShowKeyShift: shortcutKeyShiftCheck.IsChecked == true,
            ShowLyrics: shortcutLyricsCheck.IsChecked == true,
            ShowMixer: shortcutMixerCheck.IsChecked == true,
            ShowReverb: shortcutReverbCheck.IsChecked == true);
        ApplyToolbarShortcuts(next);
        ToolbarShortcutsChanged?.Invoke(next);
    }

    internal void UpdateAudioState(SingingAudioSnapshot snapshot)
    {
        if (!string.Equals(lastAudioSnapshotSongId, snapshot.SongId, StringComparison.Ordinal))
        {
            lastAudioSnapshotSongId = snapshot.SongId;
            awaitingDownloadConfirm = false;
        }
        if (snapshot.IsSelectedModelDownloaded || snapshot.ActiveSeparationJob?.IsActive == true)
            awaitingDownloadConfirm = false;

        currentAudioSnapshot = snapshot;
        syncingAudioControls = true;
        try
        {
            fallbackBanner.Visibility = snapshot.IsUsingCompatibilityFallback ? Visibility.Visible : Visibility.Collapsed;
            fallbackReasonText.Text = string.IsNullOrWhiteSpace(snapshot.FallbackReason)
                ? "当前文件使用系统兼容解码，暂不支持升降调与独占混音"
                : snapshot.FallbackReason;

            Style? accentStyle = Application.Current?.Resources.TryGetValue("AccentButtonStyle", out object? aObj) == true ? aObj as Style : null;
            Style? subtleStyle = Application.Current?.Resources.TryGetValue("SubtleButtonStyle", out object? sObj) == true ? sObj as Style : null;

            bool isAccomp = snapshot.AccompanimentMode != AccompanimentMode.Original;
            bool canControls = snapshot.HasSong && !snapshot.IsUsingCompatibilityFallback;
            bool hasAccompOption = snapshot.SupportsThreeTierGuide || snapshot.HasAiCache
                || snapshot.HasExternalInstrumental || snapshot.Tracks.Count >= 2 || snapshot.ChannelMode != StereoChannelMode.Stereo;

            if (snapshot.SupportsThreeTierGuide)
            {
                accompGuideCol.Width = new GridLength(1, GridUnitType.Star);
                accompGuideButton.Visibility = Visibility.Visible;
                accompOffButton.Content = "纯伴奏";
                accompGuideButton.Content = "弱导唱 25%";
                accompOrigButton.Content = "原唱";
                accompOffButton.IsEnabled = canControls;
                accompGuideButton.IsEnabled = canControls;
                accompOrigButton.IsEnabled = snapshot.HasSong;
                accompOffButton.Style = snapshot.AccompanimentMode == AccompanimentMode.Accompaniment ? accentStyle : subtleStyle;
                accompGuideButton.Style = snapshot.AccompanimentMode == AccompanimentMode.GuideVocal25 ? accentStyle : subtleStyle;
                accompOrigButton.Style = snapshot.AccompanimentMode == AccompanimentMode.Original ? accentStyle : subtleStyle;
            }
            else
            {
                accompGuideCol.Width = new GridLength(0);
                accompGuideButton.Visibility = Visibility.Collapsed;
                accompOffButton.Content = "伴唱";
                accompOrigButton.Content = "原唱";
                accompOffButton.IsEnabled = canControls;
                accompOrigButton.IsEnabled = snapshot.HasSong;
                accompOffButton.Style = isAccomp ? accentStyle : subtleStyle;
                accompOrigButton.Style = !isAccomp ? accentStyle : subtleStyle;
            }

            accompSourceBadgeText.Text = snapshot.IsUsingCompatibilityFallback ? "兼容模式"
                : !snapshot.HasSong ? "无歌曲"
                : snapshot.AccompanimentMode == AccompanimentMode.GuideVocal25 ? "弱导唱 25%"
                : !isAccomp ? "原唱"
                : snapshot.ActiveSourceKind switch
                {
                    AccompanimentSourceKind.ManualLocal => "手动伴奏",
                    AccompanimentSourceKind.AutoLocal => "自动匹配",
                    AccompanimentSourceKind.AudioTrack => "多音轨",
                    AccompanimentSourceKind.Channel => snapshot.ChannelMode == StereoChannelMode.LeftOnly ? "左声道" : "右声道",
                    AccompanimentSourceKind.AiCache => "AI 伴奏",
                    _ => "伴唱"
                };

            var job = snapshot.ActiveSeparationJob;
            bool jobActive = job is { IsActive: true };
            bool canRunAi = canControls && !snapshot.ReadOnly && !jobActive;

            if (jobActive && job is not null)
            {
                aiProgressPanel.Visibility = Visibility.Visible;
                aiProgressBar.Value = Math.Clamp(job.Progress01 * 100.0, 0, 100);
                aiProgressText.Text = job.StatusText;
                cancelAiButton.IsEnabled = true;
                generateAiButton.Visibility = Visibility.Collapsed;
                switchToAiButton.Visibility = Visibility.Collapsed;
                regenerateAiButton.Visibility = Visibility.Collapsed;
                aiStatusText.Text = $"模型：{SeparationModelCatalog.GetById(job.ModelId).ShortLabel}";
                aiStatusText.Foreground = mixerSecondaryTextBrush;
            }
            else
            {
                aiProgressPanel.Visibility = Visibility.Collapsed;
                if (job?.Stage == SeparationJobStage.Failed)
                {
                    aiStatusText.Text = string.IsNullOrWhiteSpace(job.ErrorMessage) ? job.StatusText : $"分离失败：{job.ErrorMessage}";
                    aiStatusText.Foreground = mixerCautionTextBrush;
                    generateAiButton.Content = "重试生成";
                    generateAiButton.Visibility = Visibility.Visible;
                    generateAiButton.IsEnabled = canRunAi;
                    switchToAiButton.Visibility = snapshot.HasAiCache && snapshot.ActiveSourceKind != AccompanimentSourceKind.AiCache ? Visibility.Visible : Visibility.Collapsed;
                    regenerateAiButton.Visibility = Visibility.Collapsed;
                }
                else if (snapshot.HasAiCache)
                {
                    var cachedModel = SeparationModelCatalog.GetById(snapshot.AiCachedModelId);
                    aiStatusText.Foreground = mixerSecondaryTextBrush;
                    if (snapshot.AiCacheMatchesSelectedModel)
                    {
                        aiStatusText.Text = $"AI 伴奏已就绪 · {cachedModel.ShortLabel}";
                        generateAiButton.Visibility = Visibility.Collapsed;
                        regenerateAiButton.Visibility = Visibility.Collapsed;
                    }
                    else
                    {
                        aiStatusText.Text = $"AI 伴奏已就绪（{cachedModel.ShortLabel} 缓存）";
                        generateAiButton.Visibility = Visibility.Collapsed;
                        regenerateAiButton.Visibility = Visibility.Visible;
                        regenerateAiButton.IsEnabled = canRunAi;
                    }
                    switchToAiButton.Visibility = snapshot.ActiveSourceKind != AccompanimentSourceKind.AiCache && !snapshot.SupportsThreeTierGuide
                        ? Visibility.Visible : Visibility.Collapsed;
                    switchToAiButton.IsEnabled = canControls;
                }
                else
                {
                    aiStatusText.Text = snapshot.HasSong ? "尚未生成 AI 伴奏" : "待播中未载入歌曲";
                    aiStatusText.Foreground = mixerSecondaryTextBrush;
                    generateAiButton.Content = "一键生成伴奏";
                    generateAiButton.Visibility = Visibility.Visible;
                    generateAiButton.IsEnabled = canRunAi;
                    switchToAiButton.Visibility = Visibility.Collapsed;
                    regenerateAiButton.Visibility = Visibility.Collapsed;
                }
            }

            if (awaitingDownloadConfirm && canRunAi)
            {
                inlineDownloadConfirmText.Text = $"需首次下载 {snapshot.SelectedModelShortLabel} 模型（约 {snapshot.SelectedModelSizeMb:F1} MB，固定存放在 C 盘应用缓存目录防误删），完成后自动开始分离。";
                inlineDownloadConfirmPanel.Visibility = Visibility.Visible;
            }
            else
            {
                inlineDownloadConfirmPanel.Visibility = Visibility.Collapsed;
            }

            bool showTracks = snapshot.Tracks.Count >= 2 && !snapshot.IsUsingCompatibilityFallback;
            trackSelectorRow.Visibility = showTracks ? Visibility.Visible : Visibility.Collapsed;
            if (showTracks)
            {
                audioTrackCombo.DisplayMemberPath = nameof(FfmpegAudioTrackInfo.DisplayName);
                audioTrackCombo.ItemsSource = snapshot.Tracks;
                audioTrackCombo.SelectedItem = snapshot.Tracks.FirstOrDefault(t => t.StreamIndex == snapshot.ActiveTrackIndex)
                    ?? snapshot.Tracks.FirstOrDefault();
                audioTrackCombo.IsEnabled = !snapshot.ReadOnly;
            }
            else
            {
                audioTrackCombo.ItemsSource = null;
            }

            foreach ((StereoChannelMode ch, Button btn) in channelButtons)
            {
                btn.IsEnabled = canControls;
                btn.Style = snapshot.ChannelMode == ch ? accentStyle : subtleStyle;
            }

            localInstrumentalNameText.Text = snapshot.HasExternalInstrumental && !string.IsNullOrWhiteSpace(snapshot.ExternalInstrumentalName)
                ? (snapshot.ExternalIsManual ? $"手动：{snapshot.ExternalInstrumentalName}" : $"自动：{snapshot.ExternalInstrumentalName}")
                : "未关联本地伴奏";
            associateInstrumentalButton.IsEnabled = snapshot.HasSong && !snapshot.ReadOnly && !snapshot.IsUsingCompatibilityFallback;
            clearInstrumentalButton.Visibility = snapshot.HasExternalInstrumental && !snapshot.ReadOnly ? Visibility.Visible : Visibility.Collapsed;

            if (snapshot.HasSong && !snapshot.IsUsingCompatibilityFallback && !hasAccompOption)
            {
                accompHintText.Text = "可一键生成离线 AI 伴奏（支持纯伴奏 / 弱导唱 25% / 原唱 0ms 切换），或选择左/右声道、关联本地伴奏。";
                accompHintText.Visibility = Visibility.Visible;
            }
            else
            {
                accompHintText.Visibility = Visibility.Collapsed;
            }

            bool keyEnabled = canControls;
            int semi = snapshot.KeyShiftSemitones;
            keyShiftReadoutText.Text = semi == 0 ? "原调 (0)" : semi > 0 ? $"+{semi} 半音" : $"{semi} 半音";
            keyShiftMinusButton.IsEnabled = keyEnabled && semi > PitchShiftProcessor.MinSemitones;
            keyShiftPlusButton.IsEnabled = keyEnabled && semi < PitchShiftProcessor.MaxSemitones;
            keyShiftResetButton.IsEnabled = keyEnabled && semi != 0;
            rememberKeyShiftToggle.IsEnabled = snapshot.HasSong && !snapshot.ReadOnly;
            if (rememberKeyShiftToggle.IsOn != snapshot.RememberKeyShift)
                rememberKeyShiftToggle.IsOn = snapshot.RememberKeyShift;

            SyncAudioShortcutAppearance();
        }
        finally
        {
            syncingAudioControls = false;
        }
    }

    private void SyncAudioShortcutAppearance()
    {
        bool hasSong = currentAudioSnapshot.HasSong;
        bool isAccomp = currentAudioSnapshot.AccompanimentMode != AccompanimentMode.Original;
        bool hasAccompOption = currentAudioSnapshot.SupportsThreeTierGuide || currentAudioSnapshot.HasAiCache
            || currentAudioSnapshot.HasExternalInstrumental || currentAudioSnapshot.Tracks.Count >= 2 || currentAudioSnapshot.ChannelMode != StereoChannelMode.Stereo;
        SetButtonActiveSurface(AccompanimentShortcutButton, hasSong && isAccomp);
        string accompTip = !hasSong ? "原/伴唱"
            : currentAudioSnapshot.IsUsingCompatibilityFallback ? "当前文件使用兼容解码，暂不支持切伴奏"
            : currentAudioSnapshot.AccompanimentMode == AccompanimentMode.GuideVocal25 ? "弱导唱 (25%) · 点击切回原唱"
            : isAccomp ? "纯伴奏中 · 点击切回原唱"
            : hasAccompOption ? "原唱中 · 点击切换伴唱"
            : "暂无可用伴奏 · 点击打开调音面板一键生成 AI 伴奏或选声道";
        ToolTipService.SetToolTip(AccompanimentShortcutButton, accompTip);
        AutomationProperties.SetName(AccompanimentShortcutButton, accompTip);

        int semi = currentAudioSnapshot.KeyShiftSemitones;
        SetButtonActiveSurface(KeyShiftShortcutButton, hasSong && semi != 0);
        if (semi == 0)
        {
            if (KeyShiftShortcutButton.Content is not PathIcon)
                KeyShiftShortcutButton.Content = FluentMediaIcons.Create("key-shift", 16);
        }
        else
        {
            KeyShiftShortcutButton.Content = new TextBlock
            {
                Text = semi > 0 ? $"+{semi}" : semi.ToString(),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        string keyTip = semi == 0 ? "伴奏升降调：原调" : $"伴奏升降调：{(semi > 0 ? $"+{semi}" : semi)} 半音";
        ToolTipService.SetToolTip(KeyShiftShortcutButton, keyTip);
        AutomationProperties.SetName(KeyShiftShortcutButton, keyTip);
    }

    internal void ToggleDrawer(SingingDrawerTab tab)
    {
        Interact();
        if (drawerOpen && activeDrawerTab == tab)
        {
            CloseDrawer();
            return;
        }
        OpenDrawer(tab);
    }

    internal void OpenDrawer(SingingDrawerTab tab)
    {
        Interact();
        if (drawerOpen)
        {
            SwitchDrawerTab(tab);
            return;
        }

        CancelShortcutCapture();
        activeDrawerTab = tab;
        drawerOpen = true;
        drawerDismissLayer.Visibility = Visibility.Visible;
        rightDrawer.Visibility = Visibility.Visible;

        SyncDrawerBodyVisibility();

        if (boundMonitoring is not null) _ = boundMonitoring.EnsureDevicesLoadedAsync();
        SyncMixerFromMonitoring();
        SyncMixerMeterTimer();
        SyncFoliaStyleSection();
        SyncDrawerKeyBindings();
        UpdateDrawerHeaderAppearance();
        SyncToolbarButtonStates();

        if (tab == SingingDrawerTab.Lyrics)
            MaybeAutoSearchLyrics();

        AnimateDrawer(opening: true);
    }

    internal void CloseDrawer(bool immediate = false)
    {
        bool wasOpen = drawerOpen;
        CancelShortcutCapture();
        drawerOpen = false;
        SyncDrawerBodyVisibility();
        drawerDismissLayer.Visibility = Visibility.Collapsed;
        StopMixerMeterTimer(resetMeter: true);
        SyncToolbarButtonStates();
        UpdateDrawerHeaderAppearance();

        if (!wasOpen && rightDrawer.Visibility == Visibility.Collapsed)
            return;

        if (immediate || !uiSettings.AnimationsEnabled)
        {
            drawerAnimationRevision++;
            drawerTransition?.Stop();
            drawerTransition = null;
            drawerTranslate.X = 0;
            rightDrawer.Opacity = 1;
            rightDrawer.Visibility = Visibility.Collapsed;
        }
        else
        {
            AnimateDrawer(opening: false);
        }

        if (active)
        {
            Interact();
            RefreshVisibility();
        }
    }

    internal void SwitchDrawerTab(SingingDrawerTab tab)
    {
        Interact();
        if (activeDrawerTab == tab && drawerOpen) return;
        CancelShortcutCapture();
        SingingDrawerTab previous = activeDrawerTab;
        activeDrawerTab = tab;

        if (drawerOpen && previous != tab)
            AnimateDrawerTabSwitch(previous, tab);
        else
            SyncDrawerBodyVisibility();

        UpdateDrawerHeaderAppearance();
        SyncToolbarButtonStates();
        if (tab == SingingDrawerTab.Lyrics)
        {
            SyncFoliaStyleSection();
            MaybeAutoSearchLyrics();
        }
        else if (tab == SingingDrawerTab.Settings)
        {
            SyncDrawerKeyBindings();
        }
    }

    private void StopDrawerTabTransition()
    {
        drawerTabAnimationRevision++;
        drawerTabTransition?.Stop();
        drawerTabTransition = null;
    }

    private void AnimateDrawerTabSwitch(SingingDrawerTab previous, SingingDrawerTab next)
    {
        int rev = ++drawerTabAnimationRevision;
        drawerTabTransition?.Stop();
        drawerTabTransition = null;

        if (!IsLoaded || !uiSettings.AnimationsEnabled)
        {
            SyncDrawerBodyVisibility();
            return;
        }

        foreach (SingingDrawerTab candidate in new[] { SingingDrawerTab.Queue, SingingDrawerTab.Tuning, SingingDrawerTab.Lyrics, SingingDrawerTab.Settings })
        {
            if (candidate != previous && candidate != next)
            {
                FrameworkElement other = GetTabPanel(candidate);
                TranslateTransform otherTx = GetTabTranslate(candidate);
                other.Visibility = Visibility.Collapsed;
                other.Opacity = 1;
                other.IsHitTestVisible = true;
                otherTx.X = 0;
            }
        }

        FrameworkElement outgoing = GetTabPanel(previous);
        TranslateTransform outTx = GetTabTranslate(previous);
        FrameworkElement incoming = GetTabPanel(next);
        TranslateTransform inTx = GetTabTranslate(next);

        int dir = (int)next > (int)previous ? 1 : -1;

        outgoing.Visibility = Visibility.Visible;
        outgoing.IsHitTestVisible = false;
        outgoing.Opacity = 1;
        outTx.X = 0;

        incoming.Visibility = Visibility.Visible;
        incoming.IsHitTestVisible = true;
        incoming.Opacity = 0;
        inTx.X = dir * 48;

        var storyboard = new Storyboard();
        drawerTabTransition = storyboard;

        var outSlide = new DoubleAnimation
        {
            From = 0,
            To = -dir * 36,
            Duration = TimeSpan.FromMilliseconds(140),
            EnableDependentAnimation = true,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        Storyboard.SetTarget(outSlide, outTx);
        Storyboard.SetTargetProperty(outSlide, nameof(TranslateTransform.X));
        storyboard.Children.Add(outSlide);

        var outFade = new DoubleAnimation
        {
            From = 1,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(120),
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(outFade, outgoing);
        Storyboard.SetTargetProperty(outFade, nameof(Opacity));
        storyboard.Children.Add(outFade);

        var inSlide = new DoubleAnimation
        {
            From = dir * 48,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(220),
            EnableDependentAnimation = true,
            EasingFunction = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 4.0 }
        };
        Storyboard.SetTarget(inSlide, inTx);
        Storyboard.SetTargetProperty(inSlide, nameof(TranslateTransform.X));
        storyboard.Children.Add(inSlide);

        var inFade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(160),
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(inFade, incoming);
        Storyboard.SetTargetProperty(inFade, nameof(Opacity));
        storyboard.Children.Add(inFade);

        storyboard.Completed += (_, _) =>
        {
            if (rev != drawerTabAnimationRevision) return;
            drawerTabTransition = null;
            incoming.Opacity = 1;
            inTx.X = 0;
            incoming.IsHitTestVisible = true;
            outgoing.Visibility = Visibility.Collapsed;
            outgoing.Opacity = 1;
            outTx.X = 0;
            outgoing.IsHitTestVisible = true;
            storyboard.Stop();
        };
        storyboard.Begin();
    }

    private void AnimateDrawer(bool opening)
    {
        int rev = ++drawerAnimationRevision;
        drawerTransition?.Stop();
        drawerTransition = null;

        if (!uiSettings.AnimationsEnabled)
        {
            drawerTranslate.X = 0;
            rightDrawer.Opacity = 1;
            rightDrawer.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        double fromX = opening ? DrawerWidth + 24 : drawerTranslate.X;
        double toX = opening ? 0 : DrawerWidth + 24;
        double toOpacity = opening ? 1 : 0;
        drawerTranslate.X = fromX;
        if (opening) rightDrawer.Opacity = 0;

        var storyboard = new Storyboard();
        drawerTransition = storyboard;

        var slide = new DoubleAnimation
        {
            From = fromX,
            To = toX,
            Duration = TimeSpan.FromMilliseconds(opening ? 200 : 160),
            EnableDependentAnimation = true,
            EasingFunction = new ExponentialEase { EasingMode = opening ? EasingMode.EaseOut : EasingMode.EaseIn, Exponent = 4.2 }
        };
        Storyboard.SetTarget(slide, drawerTranslate);
        Storyboard.SetTargetProperty(slide, nameof(TranslateTransform.X));
        storyboard.Children.Add(slide);

        var fade = new DoubleAnimation
        {
            To = toOpacity,
            Duration = TimeSpan.FromMilliseconds(opening ? 150 : 140),
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(fade, rightDrawer);
        Storyboard.SetTargetProperty(fade, nameof(Opacity));
        storyboard.Children.Add(fade);

        storyboard.Completed += (_, _) =>
        {
            if (rev != drawerAnimationRevision) return;
            drawerTransition = null;
            if (!drawerOpen)
                rightDrawer.Visibility = Visibility.Collapsed;
            drawerTranslate.X = 0;
            rightDrawer.Opacity = 1;
            storyboard.Stop();
        };
        storyboard.Begin();
    }

    private void EnsurePivotIndicatorTransitions()
    {
        foreach (PivotTab tab in new[] { queueTab, tuningTab, lyricsTab, settingsTab })
            tab.Indicator.OpacityTransition ??= new ScalarTransition { Duration = TimeSpan.FromMilliseconds(160) };
    }

    private void ClearPivotIndicatorTransitions()
    {
        foreach (PivotTab tab in new[] { queueTab, tuningTab, lyricsTab, settingsTab })
            tab.Indicator.OpacityTransition = null;
    }

    private void UpdateDrawerHeaderAppearance()
    {
        var activeBrush = new SolidColorBrush(Colors.White);
        var inactiveBrush = new SolidColorBrush(Color.FromArgb(0x9E, 0xFF, 0xFF, 0xFF));

        (PivotTab Tab, SingingDrawerTab Kind)[] tabs =
        [
            (queueTab, SingingDrawerTab.Queue),
            (tuningTab, SingingDrawerTab.Tuning),
            (lyricsTab, SingingDrawerTab.Lyrics),
            (settingsTab, SingingDrawerTab.Settings)
        ];
        foreach ((PivotTab tab, SingingDrawerTab kind) in tabs)
        {
            bool isActive = activeDrawerTab == kind;
            tab.Label.FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal;
            tab.Label.Foreground = isActive ? activeBrush : inactiveBrush;
            tab.Indicator.Opacity = isActive ? 1 : 0;
        }
    }

    private void SyncToolbarButtonStates()
    {
        SetButtonActiveSurface(BgmVolumeButton, bgmFlyoutOpen);
        SetButtonActiveSurface(VocalVolumeButton, vocalFlyoutOpen);
        SetButtonActiveSurface(QueueShortcutButton, drawerOpen && activeDrawerTab == SingingDrawerTab.Queue);
        SetButtonActiveSurface(MixerButton, drawerOpen && activeDrawerTab == SingingDrawerTab.Tuning);
        SetButtonActiveSurface(LyricsButton, drawerOpen && activeDrawerTab == SingingDrawerTab.Lyrics);
        bool overflowActive = drawerOpen && (activeDrawerTab == SingingDrawerTab.Settings
            || (activeDrawerTab == SingingDrawerTab.Queue && !currentShortcuts.ShowQueue)
            || (activeDrawerTab == SingingDrawerTab.Tuning && !currentShortcuts.ShowMixer)
            || (activeDrawerTab == SingingDrawerTab.Lyrics && !currentShortcuts.ShowLyrics));
        SetButtonActiveSurface(DrawerOverflowButton, overflowActive);
    }

    private void SetButtonActiveSurface(Button button, bool isActive)
    {
        Brush normal = isActive ? subtleActiveBrush : subtleNormalBrush;
        button.Background = normal;
        button.Resources["ButtonBackground"] = normal;
    }

    private void SyncReverbShortcutAppearance()
    {
        VocalReverbPreset preset = boundMonitoring?.ReverbPreset ?? VocalReverbPreset.Off;
        string display = VocalReverbPresets.GetDisplayName(preset);
        string label = $"混响：{display}";
        ToolTipService.SetToolTip(ReverbShortcutButton, label);
        AutomationProperties.SetName(ReverbShortcutButton, label);
        SetButtonActiveSurface(ReverbShortcutButton, preset != VocalReverbPreset.Off);
    }

    internal void UpdateLyricsDrawerSong(SingingLyricsSnapshot snapshot)
    {
        bool songChanged = !string.Equals(lastPopulatedDrawerSongId, snapshot.SongId, StringComparison.Ordinal);
        currentLyricsSnapshot = snapshot;
        drawerOffsetMs = snapshot.OffsetMs;
        RefreshDrawerOffsetText();

        bool hasSong = snapshot.SongId is not null;
        bool writable = hasSong && !snapshot.ReadOnly;
        lyricsTitleBox.IsEnabled = hasSong;
        lyricsArtistBox.IsEnabled = hasSong;
        lyricsSearchButton.IsEnabled = hasSong && !lyricsSearchBusy;
        applyCandidateButton.IsEnabled = writable && selectedDrawerCandidate is not null;
        foreach (UIElement child in offsetControlsGrid.Children)
        {
            if (child is Button btn) btn.IsEnabled = writable;
        }

        if (songChanged)
        {
            lastPopulatedDrawerSongId = snapshot.SongId;
            drawerSearchCancellation?.Cancel();
            selectedDrawerCandidate = null;
            lyricsResultsList.ItemsSource = null;
            applyCandidateButton.IsEnabled = false;
            lyricsTitleBox.Text = snapshot.Title;
            lyricsArtistBox.Text = string.Equals(snapshot.Artist, "未知艺人", StringComparison.Ordinal) ? "" : snapshot.Artist;
            lyricsSearchStatusText.Text = hasSong
                ? "可检索 QQ 音乐 / 网易云 / 酷狗 / LRCLIB 逐字或逐行歌词"
                : "当前暂无正在演唱的歌曲";
            lyricsResultsPlaceholderText.Text = hasSong
                ? "搜索并选中一条歌词后点击应用"
                : "当前暂无正在演唱的歌曲";
            lyricsResultsEmptyOverlay.Visibility = Visibility.Visible;
        }

        SyncFoliaStyleSection();
        if (drawerOpen && activeDrawerTab == SingingDrawerTab.Lyrics)
            MaybeAutoSearchLyrics();
    }

    private void SyncFoliaStyleSection()
    {
        bool isLyricsMode = currentLyricsSnapshot.IsLyricsStageMode;
        foliaMvNoticeText.Visibility = isLyricsMode ? Visibility.Collapsed : Visibility.Visible;

        if (!isLyricsMode)
        {
            foliaStylesContainer.Visibility = Visibility.Collapsed;
            foliaSyncingText.Visibility = Visibility.Collapsed;
            return;
        }

        var modes = lyricsStage.AvailableModes;
        var bgs = lyricsStage.AvailableBackgrounds;
        if (modes.Count == 0 && bgs.Count == 0)
        {
            foliaStylesContainer.Visibility = Visibility.Collapsed;
            foliaSyncingText.Visibility = Visibility.Visible;
            return;
        }

        foliaSyncingText.Visibility = Visibility.Collapsed;
        foliaStylesContainer.Visibility = Visibility.Visible;

        PopulateFoliaOptionGrid(foliaModeGrid, modes, lyricsStage.CurrentMode, id =>
        {
            Interact();
            lyricsStage.SetVisualMode(id);
        });
        PopulateFoliaOptionGrid(foliaBgGrid, bgs, lyricsStage.CurrentBackgroundMode, id =>
        {
            Interact();
            lyricsStage.SetBackgroundMode(id);
        });
    }

    private void PopulateFoliaOptionGrid(Grid targetGrid, IReadOnlyList<FoliaStyleOption> options, string selectedId, Action<string> onSelect)
    {
        targetGrid.Children.Clear();
        targetGrid.RowDefinitions.Clear();
        int rows = (options.Count + 2) / 3;
        for (int r = 0; r < rows; r++)
            targetGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        Style? accentStyle = Application.Current?.Resources.TryGetValue("AccentButtonStyle", out object? aObj) == true ? aObj as Style : null;
        Style? subtleStyle = Application.Current?.Resources.TryGetValue("SubtleButtonStyle", out object? sObj) == true ? sObj as Style : null;

        for (int i = 0; i < options.Count; i++)
        {
            FoliaStyleOption option = options[i];
            bool selected = string.Equals(option.Id, selectedId, StringComparison.Ordinal);
            var btn = new Button
            {
                Content = new TextBlock
                {
                    Text = option.Label,
                    FontSize = 11.5,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1
                },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Height = 30,
                Padding = new Thickness(6, 0, 6, 0),
                CornerRadius = new CornerRadius(6),
                Style = selected ? accentStyle : subtleStyle
            };
            ToolTipService.SetToolTip(btn, option.Label);
            btn.Click += (_, _) => onSelect(option.Id);
            Grid.SetRow(btn, i / 3);
            Grid.SetColumn(btn, i % 3);
            targetGrid.Children.Add(btn);
        }
    }

    private void RefreshDrawerOffsetText()
    {
        offsetReadoutText.Text = $"{(drawerOffsetMs >= 0 ? "+" : "")}{drawerOffsetMs / 1000.0:0.0}s";
        bool nonZero = drawerOffsetMs != 0;
        offsetReadoutText.Foreground = nonZero
            ? new SolidColorBrush(Colors.White)
            : mixerSecondaryTextBrush;
        Style? accentStyle = nonZero && Application.Current?.Resources.TryGetValue("AccentButtonStyle", out object? aObj) == true ? aObj as Style : null;
        Style? subtleStyle = !nonZero && Application.Current?.Resources.TryGetValue("SubtleButtonStyle", out object? sObj) == true ? sObj as Style : null;
        if (nonZero && accentStyle is not null)
            offsetResetButton.Style = accentStyle;
        else if (subtleStyle is not null)
            offsetResetButton.Style = subtleStyle;
    }

    private void MaybeAutoSearchLyrics()
    {
        if (lyricsSearchBusy || currentLyricsSnapshot.SongId is not { } songId) return;
        if (!string.IsNullOrWhiteSpace(currentLyricsSnapshot.RawLyrics)) return;
        if (string.Equals(lastAutoSearchedSongId, songId, StringComparison.Ordinal)) return;
        lastAutoSearchedSongId = songId;
        _ = RunDrawerLyricsSearchAsync();
    }

    private async Task RunDrawerLyricsSearchAsync()
    {
        if (lyricsSearchBusy || LyricsSearchRequested is null || currentLyricsSnapshot.SongId is null) return;
        string title = lyricsTitleBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(title)) return;

        drawerSearchCancellation?.Cancel();
        drawerSearchCancellation?.Dispose();
        var cts = new CancellationTokenSource();
        drawerSearchCancellation = cts;

        lyricsSearchBusy = true;
        lyricsSearchButton.IsEnabled = false;
        lyricsSearchProgress.Visibility = Visibility.Visible;
        lyricsSearchProgress.IsActive = true;
        lyricsResultsPlaceholderText.Text = "正在检索在线歌词…";
        lyricsResultsEmptyOverlay.Visibility = Visibility.Visible;
        lyricsSearchStatusText.Text = "正在检索 QQ 音乐 / 网易云 / 酷狗 / LRCLIB…";
        lyricsResultsList.ItemsSource = null;
        selectedDrawerCandidate = null;
        applyCandidateButton.IsEnabled = false;

        try
        {
            var results = await LyricsSearchRequested.Invoke(
                title,
                lyricsArtistBox.Text.Trim(),
                currentLyricsSnapshot.Album,
                currentLyricsSnapshot.DurationSeconds,
                cts.Token);
            if (cts.IsCancellationRequested) return;

            lyricsResultsList.ItemsSource = results;
            if (results.Count == 0)
            {
                lyricsSearchStatusText.Text = "未找到在线候选，可修改歌名或艺人重试";
                lyricsResultsPlaceholderText.Text = "未找到匹配歌词，可修改关键词重试";
                lyricsResultsEmptyOverlay.Visibility = Visibility.Visible;
            }
            else
            {
                lyricsSearchStatusText.Text = $"找到 {results.Count} 个候选（点击选中，双击或点下方应用）";
                lyricsResultsEmptyOverlay.Visibility = Visibility.Collapsed;
            }
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException ex) when (ex.Message == MainWindow.OfflineModeBlockedMessage)
        {
            if (!cts.IsCancellationRequested)
            {
                lyricsSearchStatusText.Text = MainWindow.OfflineModeBlockedMessage;
                lyricsResultsPlaceholderText.Text = MainWindow.OfflineModeBlockedMessage;
                lyricsResultsEmptyOverlay.Visibility = Visibility.Visible;
            }
        }
        catch
        {
            if (!cts.IsCancellationRequested)
            {
                lyricsSearchStatusText.Text = "在线检索暂不可用，请稍后重试或调整时间轴偏移";
                lyricsResultsPlaceholderText.Text = "检索暂不可用，请检查网络后重试";
                lyricsResultsEmptyOverlay.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            lyricsSearchBusy = false;
            lyricsSearchButton.IsEnabled = currentLyricsSnapshot.SongId is not null;
            lyricsSearchProgress.IsActive = false;
            lyricsSearchProgress.Visibility = Visibility.Collapsed;
        }
    }

    private async Task ApplySelectedCandidateAsync()
    {
        Interact();
        if (currentLyricsSnapshot.SongId is not { } songId || currentLyricsSnapshot.ReadOnly) return;
        if (selectedDrawerCandidate is not { } candidate || ApplyLyricsCandidateRequested is null) return;
        applyCandidateButton.IsEnabled = false;
        try
        {
            await ApplyLyricsCandidateRequested.Invoke(songId, candidate, drawerOffsetMs);
            lyricsSearchStatusText.Text = "已应用所选歌词";
        }
        finally
        {
            applyCandidateButton.IsEnabled = !currentLyricsSnapshot.ReadOnly
                && currentLyricsSnapshot.SongId is not null
                && selectedDrawerCandidate is not null;
        }
    }

    private StackPanel BuildVolumeRow(string title, TextBlock valueText, Button muteButton, Slider slider)
    {
        var section = new StackPanel { Spacing = 2 };
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeights.Medium, Foreground = mixerSecondaryTextBrush, VerticalAlignment = VerticalAlignment.Center });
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

    private static Button CreateDrawerHeaderIconButton(string glyph, string tooltip)
    {
        var button = new Button
        {
            Width = 30, Height = 30, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Content = new FontIcon { Glyph = glyph, FontSize = 13 }
        };
        if (Application.Current?.Resources.TryGetValue("SubtleButtonStyle", out object? styleObj) == true && styleObj is Style subtleStyle)
            button.Style = subtleStyle;
        AutomationProperties.SetName(button, tooltip);
        ToolTipService.SetToolTip(button, tooltip);
        return button;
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

    private static AcrylicBrush CreateDrawerMaterial() => new()
    {
        TintColor = Color.FromArgb(255, 24, 24, 28), TintOpacity = .78,
        TintLuminosityOpacity = .86, AlwaysUseFallback = false,
        FallbackColor = Color.FromArgb(255, 32, 32, 36)
    };

    private void SyncMixerFromMonitoring()
    {
        syncingMixer = true;
        try
        {
            if (boundMonitoring is null)
            {
                monitoringToggle.IsOn = false;
                monitoringToggle.IsEnabled = false;
                drawerHowlingToggle.IsOn = false;
                drawerHowlingToggle.IsEnabled = false;
                ResetDrawerHowlingSuppressingBadge();
                monitoringHintText.Visibility = Visibility.Collapsed;
                SyncDrawerReverb(VocalReverbPreset.Off, 0);
                SyncMixerMuteIcons();
                UpdateMixerMeterStateLabel();
                SyncReverbShortcutAppearance();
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

            if (drawerHowlingToggle.IsOn != boundMonitoring.HowlingProtectionEnabled)
                drawerHowlingToggle.IsOn = boundMonitoring.HowlingProtectionEnabled;
            drawerHowlingToggle.IsEnabled = true;
            UpdateDrawerHowlingSuppressingBadge();

            SyncDrawerReverb(boundMonitoring.ReverbPreset, boundMonitoring.ReverbIntensity);
            SyncMixerMuteIcons();
            SyncToolbarVolumeControls();
            UpdateMixerMeterStateLabel();
            SyncReverbShortcutAppearance();
        }
        finally
        {
            syncingMixer = false;
        }
    }

    private void SyncDrawerReverb(VocalReverbPreset preset, double intensity)
    {
        Style? accentStyle = Application.Current?.Resources.TryGetValue("AccentButtonStyle", out object? aObj) == true ? aObj as Style : null;
        Style? subtleStyle = Application.Current?.Resources.TryGetValue("SubtleButtonStyle", out object? sObj) == true ? sObj as Style : null;

        foreach ((VocalReverbPreset key, Button btn) in drawerReverbButtons)
            btn.Style = key == preset ? accentStyle : subtleStyle;

        bool enabled = preset != VocalReverbPreset.Off;
        drawerReverbSlider.IsEnabled = enabled;
        if (Math.Abs(drawerReverbSlider.Value - intensity) > 0.05)
            drawerReverbSlider.Value = intensity;
        drawerReverbValueText.Text = $"{Math.Round(intensity):0}%";
        drawerReverbValueText.Opacity = enabled ? 1.0 : 0.55;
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
        bool shouldRun = IsLoaded && drawerOpen && boundMonitoring is not null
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
            ResetDrawerHowlingSuppressingBadge();
        }
    }

    private void OnMixerMeterTick(object? sender, object e)
    {
        if (!drawerOpen || boundMonitoring is null)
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
        UpdateDrawerHowlingSuppressingBadge();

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

    private void OnDrawerReverbSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        drawerReverbValueText.Text = $"{Math.Round(e.NewValue):0}%";
        if (syncingMixer) return;
        Interact();
        boundMonitoring?.SetReverbIntensity(e.NewValue);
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
        if (boundMonitoring is not null && drawerOpen
            && monitoringToggle.IsOn != (boundMonitoring.IsMonitoringActive || boundMonitoring.IsStarting))
        {
            DispatcherQueue.TryEnqueue(() => { if (drawerOpen) SyncMixerFromMonitoring(); });
        }
    }

    private void OnDrawerHowlingToggled(object sender, RoutedEventArgs e)
    {
        if (syncingMixer || boundMonitoring is null) return;
        Interact();
        boundMonitoring.HowlingProtectionEnabled = drawerHowlingToggle.IsOn;
        UpdateDrawerHowlingSuppressingBadge();
    }

    private void UpdateDrawerHowlingSuppressingBadge()
    {
        bool suppressing = drawerOpen && boundMonitoring is { IsHowlingSuppressing: true };
        if (suppressing == lastDrawerHowlingSuppressing) return;
        lastDrawerHowlingSuppressing = suppressing;
        drawerHowlingActiveBadge.Visibility = suppressing ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ResetDrawerHowlingSuppressingBadge()
    {
        if (!lastDrawerHowlingSuppressing && drawerHowlingActiveBadge.Visibility == Visibility.Collapsed) return;
        lastDrawerHowlingSuppressing = false;
        drawerHowlingActiveBadge.Visibility = Visibility.Collapsed;
    }
}
