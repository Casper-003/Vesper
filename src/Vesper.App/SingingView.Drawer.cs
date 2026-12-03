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
using Vesper.Core;
using Windows.UI;
using Windows.UI.Text;

namespace Vesper.App;

internal enum SingingDrawerTab
{
    Tuning,
    Lyrics
}

internal sealed record SingingToolbarShortcuts(
    bool ShowLyrics = true,
    bool ShowMixer = true,
    bool ShowReverb = false);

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

    private readonly Button tuningTabButton = new() { Content = "调音", CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 6, 12, 6), FontSize = 13 };
    private readonly Button lyricsTabButton = new() { Content = "歌词与效果", CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 6, 12, 6), FontSize = 13 };
    private readonly Button customizeToolbarButton = CreateDrawerHeaderIconButton("\uE713", "自定义底栏快捷按钮");
    private readonly Button closeDrawerButton = CreateDrawerHeaderIconButton("\uE711", "关闭面板");

    private readonly Border toolbarCustomizePanel = new()
    {
        Visibility = Visibility.Collapsed,
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(12, 10, 12, 10),
        BorderThickness = new Thickness(1),
        BorderBrush = new SolidColorBrush(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF)),
        Background = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF))
    };
    private readonly CheckBox shortcutLyricsCheck = new() { Content = "歌词与效果", IsChecked = true };
    private readonly CheckBox shortcutMixerCheck = new() { Content = "调音", IsChecked = true };
    private readonly CheckBox shortcutReverbCheck = new() { Content = "混响（一键切换预设）", IsChecked = false };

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

    // Tuning tab controls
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
        MinWidth = 60,
        TextAlignment = TextAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly StackPanel offsetControlsPanel = new() { Orientation = Orientation.Horizontal, Spacing = 6 };

    private readonly TextBox lyricsTitleBox = new() { Header = "歌名", PlaceholderText = "歌名" };
    private readonly TextBox lyricsArtistBox = new() { Header = "艺人（可选）", PlaceholderText = "艺人" };
    private readonly Button lyricsSearchButton = new() { Content = "搜索", VerticalAlignment = VerticalAlignment.Bottom, MinWidth = 60 };
    private readonly ProgressRing lyricsSearchProgress = new() { Width = 18, Height = 18, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 7) };
    private readonly TextBlock lyricsSearchStatusText = new()
    {
        Text = "可检索 QQ 音乐 / 网易云 / 酷狗 / LRCLIB 逐字或逐行歌词",
        FontSize = 11.5,
        TextWrapping = TextWrapping.Wrap,
        Foreground = new SolidColorBrush(MixerSecondaryTextColor)
    };
    private readonly ListView lyricsResultsList = new()
    {
        MaxHeight = 160,
        SelectionMode = ListViewSelectionMode.Single,
        HorizontalContentAlignment = HorizontalAlignment.Stretch
    };
    private readonly Button applyCandidateButton = new() { Content = "应用选中歌词", IsEnabled = false };
    private readonly TextBox manualLyricsBox = new()
    {
        Header = "手动编辑或粘贴歌词（支持 LRC / 逐字标签 / 纯文本）",
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        Height = 104
    };
    private readonly Button saveManualLyricsButton = new() { Content = "保存手动歌词" };

    private bool drawerOpen, customizeOpen, syncingShortcuts, syncingDrawerLyrics, lyricsSearchBusy;
    private int drawerAnimationRevision;
    private Storyboard? drawerTransition;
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
    public event Func<string, string, int, Task>? SaveManualLyricsRequested;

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

        var rootGrid = new Grid { RowSpacing = 12, Padding = new Thickness(16, 14, 16, 14) };
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Header
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var tabStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        tuningTabButton.Click += (_, _) => SwitchDrawerTab(SingingDrawerTab.Tuning);
        lyricsTabButton.Click += (_, _) => SwitchDrawerTab(SingingDrawerTab.Lyrics);
        AutomationProperties.SetName(tuningTabButton, "调音分页");
        AutomationProperties.SetName(lyricsTabButton, "歌词与效果分页");
        tabStrip.Children.Add(tuningTabButton);
        tabStrip.Children.Add(lyricsTabButton);
        header.Children.Add(tabStrip);

        var headerActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        customizeToolbarButton.Click += (_, _) =>
        {
            Interact();
            customizeOpen = !customizeOpen;
            toolbarCustomizePanel.Visibility = customizeOpen ? Visibility.Visible : Visibility.Collapsed;
            UpdateDrawerHeaderAppearance();
        };
        closeDrawerButton.Click += (_, _) => CloseDrawer();
        headerActions.Children.Add(customizeToolbarButton);
        headerActions.Children.Add(closeDrawerButton);
        Grid.SetColumn(headerActions, 1);
        header.Children.Add(headerActions);
        rootGrid.Children.Add(header);

        // Inline toolbar customization panel
        var customizeStack = new StackPanel { Spacing = 4 };
        customizeStack.Children.Add(new TextBlock
        {
            Text = "底栏快捷按钮",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold
        });
        customizeStack.Children.Add(shortcutLyricsCheck);
        customizeStack.Children.Add(shortcutMixerCheck);
        customizeStack.Children.Add(shortcutReverbCheck);
        customizeStack.Children.Add(new TextBlock
        {
            Text = "全部隐藏时底栏会自动保留面板入口",
            FontSize = 11,
            Foreground = mixerSecondaryTextBrush
        });
        toolbarCustomizePanel.Child = customizeStack;
        Grid.SetRow(toolbarCustomizePanel, 1);
        rootGrid.Children.Add(toolbarCustomizePanel);

        shortcutLyricsCheck.Checked += OnShortcutCheckChanged;
        shortcutLyricsCheck.Unchecked += OnShortcutCheckChanged;
        shortcutMixerCheck.Checked += OnShortcutCheckChanged;
        shortcutMixerCheck.Unchecked += OnShortcutCheckChanged;
        shortcutReverbCheck.Checked += OnShortcutCheckChanged;
        shortcutReverbCheck.Unchecked += OnShortcutCheckChanged;

        // Tab content host
        BuildTuningTabContent();
        BuildLyricsTabContent();
        var bodyHost = new Grid();
        bodyHost.Children.Add(tuningTabScroll);
        bodyHost.Children.Add(lyricsTabScroll);
        Grid.SetRow(bodyHost, 2);
        rootGrid.Children.Add(bodyHost);

        rightDrawer.Child = rootGrid;
        layout.Children.Add(rightDrawer);

        UpdateDrawerHeaderAppearance();
        SyncMixerMuteIcons();
    }

    private void BuildTuningTabContent()
    {
        bgmMuteButton.Content = bgmMuteIcon;
        vocalMuteButton.Content = vocalMuteIcon;
        AutomationProperties.SetName(monitoringToggle, "实时人声耳返");
        AutomationProperties.SetName(micLevelBar, "麦克风实时电平");

        var content = new StackPanel { Spacing = 14, Padding = new Thickness(0, 0, 6, 4) };
        content.Children.Add(BuildVolumeRow("伴奏", bgmValueText, bgmMuteButton, bgmSlider));
        content.Children.Add(BuildVolumeRow("人声", vocalValueText, vocalMuteButton, vocalSlider));
        content.Children.Add(new Border { Height = 1, Background = mixerDividerBrush });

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

        content.Children.Add(new Border { Height = 1, Background = mixerDividerBrush });

        // Reverb section
        var reverbSection = new StackPanel { Spacing = 8 };
        var reverbHeader = new Grid { ColumnSpacing = 8 };
        reverbHeader.ColumnDefinitions.Add(new ColumnDefinition());
        reverbHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var reverbTitle = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        reverbTitle.Children.Add(new FontIcon { Glyph = "\uE93E", FontSize = 15, Foreground = mixerSecondaryTextBrush, VerticalAlignment = VerticalAlignment.Center });
        reverbTitle.Children.Add(new TextBlock { Text = "人声混响", FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        reverbHeader.Children.Add(reverbTitle);
        Grid.SetColumn(drawerReverbValueText, 1);
        reverbHeader.Children.Add(drawerReverbValueText);
        reverbSection.Children.Add(reverbHeader);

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
        reverbSection.Children.Add(presetHost);

        var intensityRow = new Grid { ColumnSpacing = 10 };
        intensityRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        intensityRow.ColumnDefinitions.Add(new ColumnDefinition());
        intensityRow.Children.Add(new TextBlock { Text = "强度", FontSize = 12, Foreground = mixerSecondaryTextBrush, VerticalAlignment = VerticalAlignment.Center });
        drawerReverbSlider.IsEnabled = false;
        Grid.SetColumn(drawerReverbSlider, 1);
        intensityRow.Children.Add(drawerReverbSlider);
        reverbSection.Children.Add(intensityRow);
        content.Children.Add(reverbSection);

        tuningTabScroll.Content = content;

        bgmSlider.ValueChanged += OnMixerBgmSliderChanged;
        vocalSlider.ValueChanged += OnMixerVocalSliderChanged;
        bgmMuteButton.Click += OnMixerBgmMuteClicked;
        vocalMuteButton.Click += OnMixerVocalMuteClicked;
        monitoringToggle.Toggled += OnMixerMonitoringToggled;
        drawerReverbSlider.ValueChanged += OnDrawerReverbSliderChanged;
    }

    private void BuildLyricsTabContent()
    {
        var content = new StackPanel { Spacing = 14, Padding = new Thickness(0, 0, 6, 4) };

        // 1. Folia visual stage style & background
        var styleHeader = new TextBlock { Text = "视觉舞台", FontSize = 13, FontWeight = FontWeights.SemiBold };
        content.Children.Add(styleHeader);
        content.Children.Add(foliaMvNoticeText);
        content.Children.Add(foliaSyncingText);

        for (int c = 0; c < 3; c++)
        {
            foliaModeGrid.ColumnDefinitions.Add(new ColumnDefinition());
            foliaBgGrid.ColumnDefinitions.Add(new ColumnDefinition());
        }
        foliaStylesContainer.Children.Add(new TextBlock { Text = "歌词视觉样式", FontSize = 12, Foreground = mixerSecondaryTextBrush });
        foliaStylesContainer.Children.Add(foliaModeGrid);
        foliaStylesContainer.Children.Add(new TextBlock { Text = "背景氛围", FontSize = 12, Foreground = mixerSecondaryTextBrush, Margin = new Thickness(0, 4, 0, 0) });
        foliaStylesContainer.Children.Add(foliaBgGrid);
        content.Children.Add(foliaStylesContainer);

        content.Children.Add(new Border { Height = 1, Background = mixerDividerBrush });

        // 2. Timeline offset
        var offsetSection = new StackPanel { Spacing = 8 };
        offsetSection.Children.Add(new TextBlock { Text = "时间轴偏移", FontSize = 13, FontWeight = FontWeights.SemiBold });
        offsetControlsPanel.Children.Add(CreateOffsetButton("-0.5s", -500));
        offsetControlsPanel.Children.Add(CreateOffsetButton("-0.1s", -100));
        offsetControlsPanel.Children.Add(offsetReadoutText);
        offsetControlsPanel.Children.Add(CreateOffsetButton("+0.1s", 100));
        offsetControlsPanel.Children.Add(CreateOffsetButton("+0.5s", 500));
        offsetControlsPanel.Children.Add(CreateOffsetButton("归零", 0, reset: true));
        offsetSection.Children.Add(offsetControlsPanel);
        content.Children.Add(offsetSection);

        content.Children.Add(new Border { Height = 1, Background = mixerDividerBrush });

        // 3. Online lyrics search & replace
        var onlineSection = new StackPanel { Spacing = 8 };
        onlineSection.Children.Add(new TextBlock { Text = "在线检索歌词", FontSize = 13, FontWeight = FontWeights.SemiBold });

        var searchRow = new Grid { ColumnSpacing = 8 };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition());
        searchRow.ColumnDefinitions.Add(new ColumnDefinition());
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        searchRow.Children.Add(lyricsTitleBox);
        Grid.SetColumn(lyricsArtistBox, 1); searchRow.Children.Add(lyricsArtistBox);
        Grid.SetColumn(lyricsSearchButton, 2); searchRow.Children.Add(lyricsSearchButton);
        Grid.SetColumn(lyricsSearchProgress, 3); searchRow.Children.Add(lyricsSearchProgress);
        onlineSection.Children.Add(searchRow);
        onlineSection.Children.Add(lyricsSearchStatusText);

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
            selectedDrawerCandidate = option.Candidate;
            syncingDrawerLyrics = true;
            try
            {
                manualLyricsBox.Text = option.Candidate.WordLyricsFile.Length > 0 ? option.Candidate.WordLyricsFile
                    : option.Candidate.SyncedLyrics.Length > 0 ? option.Candidate.SyncedLyrics
                    : option.Candidate.PlainText;
            }
            finally { syncingDrawerLyrics = false; }
            applyCandidateButton.IsEnabled = !currentLyricsSnapshot.ReadOnly && currentLyricsSnapshot.SongId is not null;
        };
        onlineSection.Children.Add(lyricsResultsList);

        applyCandidateButton.HorizontalAlignment = HorizontalAlignment.Right;
        if (Application.Current?.Resources.TryGetValue("AccentButtonStyle", out object? accentObj) == true && accentObj is Style accentStyle)
            applyCandidateButton.Style = accentStyle;
        applyCandidateButton.Click += async (_, _) => await ApplySelectedCandidateAsync();
        onlineSection.Children.Add(applyCandidateButton);
        content.Children.Add(onlineSection);

        content.Children.Add(new Border { Height = 1, Background = mixerDividerBrush });

        // 4. Manual lyrics edit
        var manualSection = new StackPanel { Spacing = 8 };
        ScrollViewer.SetVerticalScrollBarVisibility(manualLyricsBox, ScrollBarVisibility.Auto);
        manualLyricsBox.TextChanged += (_, _) =>
        {
            if (!syncingDrawerLyrics)
            {
                selectedDrawerCandidate = null;
                applyCandidateButton.IsEnabled = false;
            }
        };
        manualSection.Children.Add(manualLyricsBox);
        saveManualLyricsButton.HorizontalAlignment = HorizontalAlignment.Right;
        saveManualLyricsButton.Click += async (_, _) => await SaveManualLyricsAsync();
        manualSection.Children.Add(saveManualLyricsButton);
        content.Children.Add(manualSection);

        lyricsSearchButton.Click += async (_, _) => await RunDrawerLyricsSearchAsync();
        lyricsTabScroll.Content = content;
    }

    private Button CreateOffsetButton(string label, int deltaMs, bool reset = false)
    {
        var btn = new Button
        {
            Content = label,
            Padding = new Thickness(8, 4, 8, 4),
            FontSize = 12,
            MinWidth = 0
        };
        btn.Click += async (_, _) =>
        {
            Interact();
            if (currentLyricsSnapshot.SongId is not { } songId || currentLyricsSnapshot.ReadOnly) return;
            drawerOffsetMs = reset ? 0 : Math.Clamp(drawerOffsetMs + deltaMs, -15000, 15000);
            RefreshDrawerOffsetText();
            if (LyricsOffsetChanged is not null)
                await LyricsOffsetChanged.Invoke(songId, drawerOffsetMs);
        };
        return btn;
    }

    internal void ApplyToolbarShortcuts(SingingToolbarShortcuts shortcuts)
    {
        currentShortcuts = shortcuts;
        LyricsButton.Visibility = shortcuts.ShowLyrics ? Visibility.Visible : Visibility.Collapsed;
        MixerButton.Visibility = shortcuts.ShowMixer ? Visibility.Visible : Visibility.Collapsed;
        ReverbShortcutButton.Visibility = shortcuts.ShowReverb ? Visibility.Visible : Visibility.Collapsed;
        DrawerOverflowButton.Visibility = !shortcuts.ShowLyrics && !shortcuts.ShowMixer ? Visibility.Visible : Visibility.Collapsed;

        syncingShortcuts = true;
        try
        {
            shortcutLyricsCheck.IsChecked = shortcuts.ShowLyrics;
            shortcutMixerCheck.IsChecked = shortcuts.ShowMixer;
            shortcutReverbCheck.IsChecked = shortcuts.ShowReverb;
        }
        finally { syncingShortcuts = false; }

        SyncToolbarButtonStates();
        SyncReverbShortcutAppearance();
    }

    private void OnShortcutCheckChanged(object sender, RoutedEventArgs e)
    {
        if (syncingShortcuts) return;
        Interact();
        var next = new SingingToolbarShortcuts(
            ShowLyrics: shortcutLyricsCheck.IsChecked == true,
            ShowMixer: shortcutMixerCheck.IsChecked == true,
            ShowReverb: shortcutReverbCheck.IsChecked == true);
        ApplyToolbarShortcuts(next);
        ToolbarShortcutsChanged?.Invoke(next);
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
        bool wasOpen = drawerOpen;
        activeDrawerTab = tab;
        drawerOpen = true;
        drawerDismissLayer.Visibility = Visibility.Visible;
        rightDrawer.Visibility = Visibility.Visible;

        tuningTabScroll.Visibility = tab == SingingDrawerTab.Tuning ? Visibility.Visible : Visibility.Collapsed;
        lyricsTabScroll.Visibility = tab == SingingDrawerTab.Lyrics ? Visibility.Visible : Visibility.Collapsed;

        if (boundMonitoring is not null) _ = boundMonitoring.EnsureDevicesLoadedAsync();
        SyncMixerFromMonitoring();
        SyncMixerMeterTimer();
        SyncFoliaStyleSection();
        UpdateDrawerHeaderAppearance();
        SyncToolbarButtonStates();

        if (tab == SingingDrawerTab.Lyrics)
            MaybeAutoSearchLyrics();

        if (!wasOpen)
            AnimateDrawer(opening: true);
    }

    internal void CloseDrawer(bool immediate = false)
    {
        bool wasOpen = drawerOpen;
        drawerOpen = false;
        customizeOpen = false;
        toolbarCustomizePanel.Visibility = Visibility.Collapsed;
        drawerDismissLayer.Visibility = Visibility.Collapsed;
        StopMixerMeterTimer(resetMeter: true);
        SyncToolbarButtonStates();
        UpdateDrawerHeaderAppearance();

        if (!wasOpen && rightDrawer.Visibility == Visibility.Collapsed)
            return;

        if (immediate || !new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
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

    private void SwitchDrawerTab(SingingDrawerTab tab)
    {
        Interact();
        if (activeDrawerTab == tab && drawerOpen) return;
        activeDrawerTab = tab;
        tuningTabScroll.Visibility = tab == SingingDrawerTab.Tuning ? Visibility.Visible : Visibility.Collapsed;
        lyricsTabScroll.Visibility = tab == SingingDrawerTab.Lyrics ? Visibility.Visible : Visibility.Collapsed;
        UpdateDrawerHeaderAppearance();
        SyncToolbarButtonStates();
        if (tab == SingingDrawerTab.Lyrics)
        {
            SyncFoliaStyleSection();
            MaybeAutoSearchLyrics();
        }
    }

    private void AnimateDrawer(bool opening)
    {
        int rev = ++drawerAnimationRevision;
        drawerTransition?.Stop();
        drawerTransition = null;

        if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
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
        };
        storyboard.Begin();
    }

    private void UpdateDrawerHeaderAppearance()
    {
        Style? accentStyle = Application.Current?.Resources.TryGetValue("AccentButtonStyle", out object? aObj) == true ? aObj as Style : null;
        Style? subtleStyle = Application.Current?.Resources.TryGetValue("SubtleButtonStyle", out object? sObj) == true ? sObj as Style : null;

        tuningTabButton.Style = activeDrawerTab == SingingDrawerTab.Tuning ? accentStyle : subtleStyle;
        lyricsTabButton.Style = activeDrawerTab == SingingDrawerTab.Lyrics ? accentStyle : subtleStyle;
        customizeToolbarButton.Background = customizeOpen ? subtleActiveBrush : subtleNormalBrush;
    }

    private void SyncToolbarButtonStates()
    {
        SetButtonActiveSurface(MixerButton, drawerOpen && activeDrawerTab == SingingDrawerTab.Tuning);
        SetButtonActiveSurface(LyricsButton, drawerOpen && activeDrawerTab == SingingDrawerTab.Lyrics);
        SetButtonActiveSurface(DrawerOverflowButton, drawerOpen);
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
        manualLyricsBox.IsEnabled = writable;
        saveManualLyricsButton.IsEnabled = writable;
        applyCandidateButton.IsEnabled = writable && selectedDrawerCandidate is not null;
        foreach (UIElement child in offsetControlsPanel.Children)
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

            syncingDrawerLyrics = true;
            try { manualLyricsBox.Text = snapshot.RawLyrics; }
            finally { syncingDrawerLyrics = false; }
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
        => offsetReadoutText.Text = $"{(drawerOffsetMs >= 0 ? "+" : "")}{drawerOffsetMs / 1000.0:0.0}s";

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
            lyricsSearchStatusText.Text = results.Count == 0
                ? "未找到在线候选，可修改关键词重试，或在下方粘贴／编辑歌词。"
                : $"找到 {results.Count} 个候选（点击可选中并预览内容）。";
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!cts.IsCancellationRequested)
                lyricsSearchStatusText.Text = "在线检索暂不可用，可在下方手动粘贴或调整时间轴偏移。";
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
        await ApplyLyricsCandidateRequested.Invoke(songId, candidate, drawerOffsetMs);
    }

    private async Task SaveManualLyricsAsync()
    {
        Interact();
        if (currentLyricsSnapshot.SongId is not { } songId || currentLyricsSnapshot.ReadOnly) return;
        if (SaveManualLyricsRequested is null) return;
        await SaveManualLyricsRequested.Invoke(songId, manualLyricsBox.Text, drawerOffsetMs);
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

            SyncDrawerReverb(boundMonitoring.ReverbPreset, boundMonitoring.ReverbIntensity);
            SyncMixerMuteIcons();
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
}
