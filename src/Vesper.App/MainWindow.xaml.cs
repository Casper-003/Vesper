using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Vesper.App.Audio;
using Vesper.Core;
using Windows.Graphics;
using Windows.UI.ViewManagement;

namespace Vesper.App;

public sealed partial class MainWindow : Window
{
    private readonly string preferencesPath = AppStoragePaths.GetShellPreferencesPath();
    private readonly UISettings systemUi = new();
    private readonly Dictionary<string, FrameworkElement> pageContent = [];
    private readonly Dictionary<string, ShellPage> pageOwners = [];
    private bool ready;
    private bool changingSelection;
    private bool closed;
    private bool canSave = true;
    private MonitoringPanel monitoring = null!;
    private readonly UiResponsivenessTrace? responsivenessTrace;
    private bool themeApplied, appliedDark;
    private Windows.UI.Color appliedAccent;
    private int themeSignals, themeRepaints;
    private readonly DispatcherTimer audioPreferenceSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private (double Bgm, double Vocal, VocalReverbPreset ReverbPreset, double ReverbIntensity, bool HowlingProtection,
        string InputId, string OutputId, MonitoringMode Mode) savedAudioPrefs;
    private nint taskbarIconHandle;
    private nint titleBarIconHandle;
    private bool windowActive = true;
    private IVesperSystemBackdrop? activeThemedBackdrop;

    public MainWindow()
    {
        ShellPreferences preferences = new();
        try
        {
            if (IsIsolatedUiCheck() || Program.HasEnv("VESPER_PAGE_CHECK_PATH")) canSave = false;
            else if (File.Exists(preferencesPath))
                preferences = JsonSerializer.Deserialize<ShellPreferences>(File.ReadAllText(preferencesPath)) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { canSave = false; }
        InitializeComponent();
        EdgeScrollBinding.Bind(AppearancePanel, AppearancePanelDivider);
        EdgeScrollBinding.Bind(SettingsGeneralPage, SettingsGeneralPageDivider);
        EdgeScrollBinding.Bind(SettingsLibraryPage, SettingsLibraryPageDivider);
        EdgeScrollBinding.Bind(SettingsSingingPage, SettingsSingingPageDivider);
        EdgeScrollBinding.Bind(SettingsAudioAiPage, SettingsAudioAiPageDivider);
        EdgeScrollBinding.Bind(SettingsStoragePage, SettingsStoragePageDivider);
        EdgeScrollBinding.Bind(SettingsAboutPage, SettingsAboutPageDivider);
        EdgeScrollBinding.Bind(CreationEmptyState, CreationDivider);
        EdgeScrollBinding.Bind(LibraryEmptyState);
        EdgeScrollBinding.Bind(FavoriteEmptyState);
        EdgeScrollBinding.Bind(QueueSongs);
        EdgeScrollBinding.Bind(QueueEmpty);
        EdgeScrollBinding.Bind(HomeSections.QueueList);
        AppVersionText.Text = $"当前版本：{GetAppDisplayVersion()}";
        ReportBugLink.NavigateUri = BuildBugReportUri();
        if (Program.GetNonEmptyEnv("VESPER_PERF_TRACE_PATH") is { } tracePath)
            responsivenessTrace = new(DispatcherQueue, tracePath, GetOverviewDiagnostics);
        PageArea.DataContext = viewModel;
        InitializeColumns(preferences);
        InitializeLibraryPresentation();
        viewModel.Results.CollectionChanged += OnCatalogCollectionChangedForAmbient;
        viewModel.FavoriteResults.CollectionChanged += OnCatalogCollectionChangedForAmbient;
        InitializeQueuePresentation(preferences);
        InitializeSearchPresentation();
        viewModel.HideUnavailable = preferences.HideUnavailable;
        InitializeB1Preferences(preferences);
        string appThemeMode = NormalizeAppThemeMode(preferences.AppTheme);
        ThemeSystem.IsChecked = appThemeMode == "System";
        ThemeLight.IsChecked = appThemeMode == "Light";
        ThemeDark.IsChecked = appThemeMode == "Dark";
        bool initialDark = ResolveTargetDarkTheme();
        Root.RequestedTheme = initialDark ? ElementTheme.Dark : ElementTheme.Light;
        string backdropMode = NormalizeBackdropMode(preferences.WindowBackdrop);
        BackdropAuto.IsChecked = backdropMode == "Auto";
        BackdropAcrylic.IsChecked = backdropMode == "Acrylic";
        BackdropSolid.IsChecked = backdropMode == "Solid";
        ApplyWindowBackdrop(backdropMode, initialDark);
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
        SetTitleBar(AppTitleBar);
        ApplyWindowImmersiveDarkMode(initialDark);
        ApplyTitleBarButtonColors(initialDark);
        InitializeWindowChromeBridge();
        InitializeBrowserCardTransition();
        ApplyWindowIcons();
        monitoring = new MonitoringPanel(preferences, () => viewModel.Queue.Current is not null || preview?.SongId is not null
            || singingEntryRequested || previewEntryRequested);
        InitializePreview();
        InitializeSinging(preferences);
        InitializeSeparation(preferences);
        InitializeUpdates(preferences);
        savedAudioPrefs = (monitoring.BgmVolume, monitoring.VocalVolume, monitoring.ReverbPreset, monitoring.ReverbIntensity,
            monitoring.HowlingProtectionEnabled, monitoring.PreferredInputId, monitoring.PreferredOutputId, monitoring.SelectedMode);
        SyncPlaybackVolumes(force: true);
        UpdateSettingsAudioDiagnostics();
        audioPreferenceSaveTimer.Tick += (_, _) =>
        {
            audioPreferenceSaveTimer.Stop();
            if (!closed && ready) SavePreferences();
        };
        monitoring.StateChanged += OnMonitoringStateChanged;
        Closed += (_, _) =>
        {
            if (audioPreferenceSaveTimer.IsEnabled)
            {
                audioPreferenceSaveTimer.Stop();
                if (ready) SavePreferences();
            }
            monitoring.StateChanged -= OnMonitoringStateChanged;
            monitoring.Dispose();
        };
        InitializeHome(preferences);
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        AppWindow.Resize(new SizeInt32(1200, 800));
        ApplyWindowMinimumSize(1);
        Navigation.IsPaneOpen = preferences.PaneOpen;
        Navigation.Loaded += OnSearchNavigationLoaded;
        activityDisplay.IsPaneOpen = Navigation.IsPaneOpen;
        Navigation.SelectedItem = HomeItem;
        if (Navigation.SettingsItem is NavigationViewItem settingsItem) settingsItem.Content = "设置";
        CloseToTraySwitch.IsOn = preferences.CloseToTray;
        ready = true;
        InitializeTrayIcon();
        Navigation.RegisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, (_, _) =>
        {
            if (!ready) return;
            activityDisplay.IsPaneOpen = Navigation.IsPaneOpen;
            BeginSearchGlyphTransition();
            SavePreferences();
        });
        systemUi.ColorValuesChanged += OnSystemColorsChanged;
        Closed += (_, _) => { closed = true; activeThemedBackdrop = null; viewModel.Results.CollectionChanged -= OnCatalogCollectionChangedForAmbient; viewModel.FavoriteResults.CollectionChanged -= OnCatalogCollectionChangedForAmbient; CloseCatalogAmbientPresentation(); DisposeWindowChromeBridge(); DisposeTrayIcon(); DisposeWindowIcons(); ResetBrowserCardTransition(); responsivenessTrace?.Dispose(); systemUi.ColorValuesChanged -= OnSystemColorsChanged; CloseSearchPresentation(); CloseQueuePresentation(); CloseOverviewScrollbars(); CloseLibraryPresentation(); };
        Activated += (_, args) =>
        {
            if (closed) return;
            windowActive = args.WindowActivationState != WindowActivationState.Deactivated;
            activeThemedBackdrop?.SetInputActive(windowActive);
            if (windowActive) ApplyTheme();
            UpdateHomeConsoleActiveState();
            UpdateSingingPreviewFluidActive();
        };
        NavigateShell(new ShellNavigationRequest("首页", this));
    }

    private void OnCatalogCollectionChangedForAmbient(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        ScheduleCatalogAmbientRefresh();

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Navigation.SettingsItem is NavigationViewItem settingsItem) settingsItem.Content = "设置";
        var root = Root.XamlRoot;
        root.Changed += OnShellRootChanged;
        Closed += (_, _) => root.Changed -= OnShellRootChanged;
        RefreshShellSeam(root);
        ApplyTheme(); UpdateTitleLayout(); SyncWindowChromeBridgeBounds();
        if (IsIsolatedUiCheck()) PageLoading.Visibility = Visibility.Collapsed;
        else if (!canSave && !Program.HasEnv("VESPER_PAGE_CHECK_PATH")) PreferenceNotice.IsOpen = true;
        if (Program.GetNonEmptyEnv("VESPER_CHROME_CHECK_PATH") is { } chromeCheckPath)
        {
            if (!libraryInitialized) { libraryInitialized = true; await RunWindowChromeChecksAsync(chromeCheckPath); }
            return;
        }
        if (Program.GetNonEmptyEnv("VESPER_COLOR_CHECK_PATH") is { } colorCheckPath)
        {
            if (!libraryInitialized) { libraryInitialized = true; await RunColorChecksAsync(colorCheckPath); }
            return;
        }
        if (Program.GetNonEmptyEnv("VESPER_PAGE_CHECK_PATH") is { } pageCheckPath)
        {
            PageLoading.Visibility = Visibility.Collapsed;
            if (!libraryInitialized) { libraryInitialized = true; await RunPagePreparationChecksAsync(pageCheckPath); }
            return;
        }
        if (Program.GetNonEmptyEnv("VESPER_ARTWORK_CHECK_PATH") is { } artworkCheckPath)
        {
            if (!libraryInitialized) { libraryInitialized = true; await RunArtworkChecksAsync(artworkCheckPath); }
            return;
        }
        if (Program.GetNonEmptyEnv("VESPER_NAVIGATION_CHECK_PATH") is { } navigationCheckPath)
        {
            if (!libraryInitialized) { libraryInitialized = true; await RunOverviewNavigationChecksAsync(navigationCheckPath); }
            return;
        }
        if (Program.GetNonEmptyEnv("VESPER_SEARCH_CHECK_PATH") is { } searchCheckPath)
        {
            if (!libraryInitialized) { libraryInitialized = true; await RunSearchRuntimeChecksAsync(searchCheckPath); }
            return;
        }
        if (Program.GetNonEmptyEnv("VESPER_QUEUE_CHECK_PATH") is { } queueCheckPath)
        {
            if (!libraryInitialized) { libraryInitialized = true; await RunQueueRuntimeChecksAsync(queueCheckPath); }
            return;
        }
        if (Program.HasEnv("VESPER_RUNTIME_CHECK_PATH"))
        {
            if (!libraryInitialized) { libraryInitialized = true; await RunOverviewRuntimeChecksAsync(); }
            return;
        }
        if (!libraryInitialized)
        {
            libraryInitialized = true;
            BeginStartupLoadingHint();
            try
            {
                await viewModel.InitializeAsync(deferBackgroundScan: true);
            }
            finally
            {
                EndStartupLoadingHint();
                libraryPrepared.TrySetResult();
            }
            if (!closed)
            {
                StartLibraryEnrichment();
                StartStartupArtworkWarmup();
                StartUpdateChecksAfterLoad();
            }
            if (!closed && Program.GetNonEmptyEnv("VESPER_PREVIEW_PAGE") is ("曲库" or "收藏") and var previewPage &&
                Navigation.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(item =>
                    (string)item.Tag == previewPage) is { } previewItem)
                Navigation.SelectedItem = previewItem;
            if (!closed && Program.GetNonEmptyEnv("VESPER_PREVIEW_QUEUE") == "1") SetQueueOpen(true);
        }
    }

    private void OnSystemColorsChanged(UISettings sender, object args) => DispatcherQueue.TryEnqueue(() =>
    { if (!closed) ApplyTheme(); });

    private string CurrentAppThemeMode => ThemeLight.IsChecked == true ? "Light"
        : ThemeDark.IsChecked == true ? "Dark" : "System";

    private static string NormalizeAppThemeMode(string? mode) => mode switch
    {
        "Light" => "Light",
        "Dark" => "Dark",
        _ => "System"
    };

    private static bool IsSystemDarkTheme()
    {
        object? light = Microsoft.Win32.Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
        return light is int value && value == 0;
    }

    private bool ResolveTargetDarkTheme() => CurrentAppThemeMode switch
    {
        "Dark" => true,
        "Light" => false,
        _ => IsSystemDarkTheme()
    };

    private void ApplyTheme()
    {
        if (!ready || closed) return;
        themeSignals++;
        bool dark = ResolveTargetDarkTheme();
        Windows.UI.Color accent = systemUi.GetColorValue(UIColorType.Accent);
        if (themeApplied && dark == appliedDark && accent.Equals(appliedAccent)) return;
        themeRepaints++;
        if (!themeApplied || dark != appliedDark)
        {
            activeThemedBackdrop?.SetTheme(dark);
            Root.RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
            ApplyWindowImmersiveDarkMode(dark);
            ApplyTitleBarButtonColors(dark);
            ApplyOverviewTheme(dark);
            RefreshRightPanelChrome(themeOverride: dark ? ElementTheme.Dark : ElementTheme.Light);
        }
        if (Navigation.Resources["NavigationViewSelectionIndicatorForeground"] is SolidColorBrush accentBrush)
            accentBrush.Color = accent;
        else Navigation.Resources["NavigationViewSelectionIndicatorForeground"] = new SolidColorBrush(accent);
        if (Application.Current?.Resources["AccentBrush"] is SolidColorBrush appAccentBrush)
            appAccentBrush.Color = accent;
        themeApplied = true; appliedDark = dark; appliedAccent = accent;
        RefreshSingingPinVisual();
        RefreshQueueRowPalette();
    }

    private void ApplyTitleBarButtonColors(bool dark)
    {
        AppWindowTitleBar titleBar = AppWindow.TitleBar;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        if (dark)
        {
            titleBar.ButtonForegroundColor = Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
            titleBar.ButtonHoverForegroundColor = Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
            titleBar.ButtonPressedForegroundColor = Windows.UI.Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF);
            titleBar.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF);
            titleBar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF);
            titleBar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF);
        }
        else
        {
            titleBar.ButtonForegroundColor = Windows.UI.Color.FromArgb(0xE4, 0x00, 0x00, 0x00);
            titleBar.ButtonHoverForegroundColor = Windows.UI.Color.FromArgb(0xFF, 0x00, 0x00, 0x00);
            titleBar.ButtonPressedForegroundColor = Windows.UI.Color.FromArgb(0x9E, 0x00, 0x00, 0x00);
            titleBar.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(0x70, 0x00, 0x00, 0x00);
            titleBar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(0x1A, 0x00, 0x00, 0x00);
            titleBar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(0x28, 0x00, 0x00, 0x00);
        }
    }

    private void ApplyWindowImmersiveDarkMode(bool dark)
    {
        const int DwmwaUseImmersiveDarkMode = 20;
        const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
        nint hwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        if (hwnd == 0) return;
        int enabled = dark ? 1 : 0;
        if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int)) != 0)
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref enabled, sizeof(int));
    }

    private void OnAppThemeChanged(object sender, RoutedEventArgs e)
    { if (ready) { ApplyTheme(); SavePreferences(); } }

    private string CurrentBackdropMode => BackdropAcrylic.IsChecked == true ? "Acrylic"
        : BackdropSolid.IsChecked == true ? "Solid" : "Auto";

    private static string NormalizeBackdropMode(string? mode) => mode switch
    {
        "Acrylic" => "Acrylic",
        "Solid" => "Solid",
        _ => "Auto"
    };

    private void ApplyWindowBackdrop(string? mode, bool? darkOverride = null)
    {
        bool dark = darkOverride ?? (themeApplied ? appliedDark : ResolveTargetDarkTheme());
        SystemBackdrop? backdrop = NormalizeBackdropMode(mode) switch
        {
            "Auto" => MicaController.IsSupported()
                ? new VesperMicaBackdrop(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621) ? MicaKind.BaseAlt : MicaKind.Base, dark)
                : DesktopAcrylicController.IsSupported()
                    ? new VesperAcrylicBackdrop(dark)
                    : null,
            "Acrylic" => DesktopAcrylicController.IsSupported() ? new VesperAcrylicBackdrop(dark) : null,
            _ => null
        };
        activeThemedBackdrop = backdrop as IVesperSystemBackdrop;
        SystemBackdrop = backdrop;
        SolidBackdropLayer.Visibility = backdrop is null ? Visibility.Visible : Visibility.Collapsed;
        RefreshRightPanelChrome(themeOverride: dark ? ElementTheme.Dark : ElementTheme.Light);
    }

    private void OnBackdropChanged(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        ApplyWindowBackdrop(CurrentBackdropMode);
        SavePreferences();
    }

    private double appliedBgmVolume = double.NaN;

    private void SyncPlaybackVolumes(bool force = false)
    {
        double currentBgm = monitoring.BgmVolume;
        if (!force && !double.IsNaN(appliedBgmVolume) && Math.Abs(currentBgm - appliedBgmVolume) <= 0.05)
            return;
        appliedBgmVolume = currentBgm;
        double bgm = Math.Clamp(currentBgm / 100.0, 0, 1);
        singing.Playback.Volume = bgm;
        preview.Playback.Volume = bgm;
    }

    private void OnMonitoringStateChanged()
    {
        if (closed) return;
        SyncPlaybackVolumes();
        UpdateSettingsAudioDiagnostics();
        UpdateTrayIconState();
        var current = (monitoring.BgmVolume, monitoring.VocalVolume, monitoring.ReverbPreset, monitoring.ReverbIntensity,
            monitoring.HowlingProtectionEnabled, monitoring.PreferredInputId, monitoring.PreferredOutputId, monitoring.SelectedMode);
        if (ready && current != savedAudioPrefs)
        {
            savedAudioPrefs = current;
            audioPreferenceSaveTimer.Stop();
            audioPreferenceSaveTimer.Start();
        }
    }

    private void UpdateSettingsAudioDiagnostics()
    {
        if (closed || monitoring is null) return;
        bool isActive = monitoring.IsMonitoringActive;
        bool isCaution = !isActive && (monitoring.IsEnumerating
            || monitoring.IsStarting
            || monitoring.SelectedInput is null
            || monitoring.SelectedOutput is null
            || monitoring.StatusText.Contains("无法", StringComparison.Ordinal)
            || monitoring.StatusText.Contains("占用", StringComparison.Ordinal)
            || monitoring.StatusText.Contains("请先", StringComparison.Ordinal)
            || monitoring.StatusText.Contains("失败", StringComparison.Ordinal)
            || monitoring.StatusText.Contains("已停止（", StringComparison.Ordinal)
            || monitoring.StatusText.Contains("独占返听已关闭", StringComparison.Ordinal));

        SettingsAudioActiveIcon.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
        SettingsAudioCautionIcon.Visibility = isCaution ? Visibility.Visible : Visibility.Collapsed;
        SettingsAudioIdleIcon.Visibility = !isActive && !isCaution ? Visibility.Visible : Visibility.Collapsed;
        SettingsAudioStatusText.Text = string.IsNullOrWhiteSpace(monitoring.StatusText) ? "返听已关闭" : monitoring.StatusText;

        SettingsAudioInputText.Text = monitoring.IsEnumerating ? "正在扫描…"
            : monitoring.SelectedInput is { } input ? $"{input.Name}（共 {monitoring.InputDevices.Count} 台）" : "未检测到麦克风";
        SettingsAudioOutputText.Text = monitoring.IsEnumerating ? "正在扫描…"
            : monitoring.SelectedOutput is { } output ? $"{output.Name}（共 {monitoring.OutputDevices.Count} 台）" : "未检测到输出设备";
        SettingsAudioModeText.Text = monitoring.SelectedMode == MonitoringMode.Exclusive
            ? "WASAPI 独占混音" : "WASAPI 共享低延迟";
        if (monitoring.RunningInfo is { } info)
        {
            double outMs = info.OutputPeriod * 1000d / Math.Max(1, info.OutputRate);
            string rawTag = info.Exclusive ? " · 独占" : info.Raw ? " · RAW" : "";
            if (info.InputPeriod > 0)
            {
                double inMs = info.InputPeriod * 1000d / Math.Max(1, info.InputRate);
                SettingsAudioEngineText.Text = $"输入 {info.InputRate} Hz / {info.InputPeriod} 帧（{inMs:F1} ms） · 输出 {info.OutputRate} Hz / {info.OutputPeriod} 帧（{outMs:F1} ms）{rawTag} · 采集中断 {monitoring.CaptureDiscontinuities} / 输出缺帧 {monitoring.OutputShortages}";
            }
            else
            {
                SettingsAudioEngineText.Text = $"音频输出运行中 · 输出 {info.OutputRate} Hz / {info.OutputPeriod} 帧（{outMs:F1} ms）{rawTag}";
            }
        }
        else
        {
            SettingsAudioEngineText.Text = "未运行（开启耳返或播放音频后显示实际采样率与硬件周期）";
        }

        SettingsAudioModeNote.Text = monitoring.UsageText;
        SettingsAudioRefreshButton.IsEnabled = monitoring.CanRefreshDevices;
        SettingsAudioToggleButton.IsEnabled = monitoring.CanToggleMonitoring;
        SettingsAudioToggleButton.Content = monitoring.IsMonitoringActive ? "关闭耳返" : "开启耳返";
        RefreshSettingsHeroSummary();
    }

    private async void OnSettingsAudioRefresh(object sender, RoutedEventArgs e) => await monitoring.RefreshDevicesAsync();

    private async void OnSettingsAudioToggle(object sender, RoutedEventArgs e) => await monitoring.ToggleMonitoringAsync();

    private void SavePreferences()
    {
        if (!canSave) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(preferencesPath)!);
            string temporary = preferencesPath + ".tmp";
            savedAudioPrefs = (monitoring.BgmVolume, monitoring.VocalVolume, monitoring.ReverbPreset, monitoring.ReverbIntensity,
                monitoring.HowlingProtectionEnabled, monitoring.PreferredInputId, monitoring.PreferredOutputId, monitoring.SelectedMode);
            File.WriteAllText(temporary, JsonSerializer.Serialize(new ShellPreferences(Navigation.IsPaneOpen,
                SystemAccent: true, viewModel.HideUnavailable, SeekDuringSingingSwitch.IsOn,
                LinkRightPanels: LinkRightPanelsSwitch.IsOn, 0.382,
                monitoring.BgmVolume, monitoring.VocalVolume, HomeBentoOrder: null, CloseToTraySwitch.IsOn,
                WindowBackdrop: CurrentBackdropMode, RightPanelsLinked: LinkRightPanelsSwitch.IsOn, PinSingingCard: singingPanelPinned,
                ReverbPreset: VocalReverbPresets.ToStorageName(monitoring.ReverbPreset), ReverbIntensity: monitoring.ReverbIntensity,
                ShowSingingLyricsShortcut: SingingShortcutLyricsCheck.IsChecked == true,
                ShowSingingMixerShortcut: SingingShortcutMixerCheck.IsChecked == true,
                ShowSingingReverbShortcut: SingingShortcutReverbCheck.IsChecked == true,
                HowlingProtectionEnabled: monitoring.HowlingProtectionEnabled,
                SingingExitKey: SingingKeyBindings.ToStorageName(singingKeyBindings.ExitKey),
                SingingReturnKey: SingingKeyBindings.ToStorageName(singingKeyBindings.ReturnKey),
                SingingPreviousKey: SingingKeyBindings.ToStorageName(singingKeyBindings.PreviousKey),
                SingingNextKey: SingingKeyBindings.ToStorageName(singingKeyBindings.NextKey),
                SingingPauseKey: SingingKeyBindings.ToStorageName(singingKeyBindings.PauseKey),
                ShowSingingAccompanimentShortcut: SingingShortcutAccompanimentCheck.IsChecked == true,
                ShowSingingKeyShiftShortcut: SingingShortcutKeyShiftCheck.IsChecked == true,
                SelectedInputDeviceId: monitoring.PreferredInputId,
                SelectedOutputDeviceId: monitoring.PreferredOutputId,
                AudioMode: monitoring.SelectedMode == MonitoringMode.Exclusive ? "Exclusive" : "LowLatency",
                SeparationModelId: separationCoordinator?.SelectedModelId ?? SeparationModelCatalog.Default.Id,
                AutoPreSeparateNextSong: separationCoordinator?.AutoPreSeparateNextSong ?? false,
                SeparatedCacheLimitGb: separationCoordinator?.CacheLimitGb ?? SeparationCacheLimits.DefaultCacheLimitGb,
                SeparatedCacheDirectory: customSeparatedCacheDirectory,
                ArtworkCacheLimitMb: artworkCacheLimitMb,
                SeparationPlaybackPolicy: SeparationPlaybackPolicies.ToStorageName(separationCoordinator?.PlaybackPolicy ?? SeparationPlaybackPolicies.Default),
                ShowSingingQueueShortcut: SingingShortcutQueueCheck.IsChecked == true,
                OfflineMode: offlineMode,
                PreferOnlineArtworkOverLocal: preferOnlineArtworkOverLocal,
                AutoCheckUpdates: autoCheckUpdates,
                IgnoredUpdateVersion: ignoredUpdateVersion,
                AppTheme: CurrentAppThemeMode, SongColumns: ColumnPreferences)));
            File.Move(temporary, preferencesPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { PreferenceNotice.IsOpen = true; }
    }

    private void OnSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (!ready || changingSelection) return;
        string? page = args.IsSettingsSelected ? "设置" : (args.SelectedItem as NavigationViewItem)?.Tag as string;
        if (page is null) return;
        NavigateShell(new ShellNavigationRequest(page, this), fromSidebar: true);
    }

    private void OnBack(object sender, RoutedEventArgs e)
    { GoShellBack(); }

    private void OnForward(object sender, RoutedEventArgs e)
    { GoShellForward(); }

    private void OnFrameNavigated(object sender, NavigationEventArgs e)
    {
        if (e.Parameter is not ShellNavigationRequest request) return;
        string page = request.Key;
        bool isSettingsRoute = page == "设置" || IsSettingsSubpageKey(page);
        bool showQueue = request.SongId is not null || (page != "创作" && page != "首页");
        SetQueueSidebarVisible(showQueue);
        if (showQueue) CloseRightPanels();
        changingSelection = true;
        try
        {
            Navigation.SelectedItem = isSettingsRoute ? Navigation.SettingsItem
                : Navigation.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(item => (string)item.Tag == page);
        }
        finally { changingSelection = false; }
        LibraryActions.Visibility = page == "曲库" ? Visibility.Visible : Visibility.Collapsed;
        SongFeedbackPanel.Visibility = page is "曲库" or "收藏" or "搜索" or ModelManagerPageKey || isSettingsRoute || request.SongId is not null || request.EntityId is not null ? Visibility.Visible : Visibility.Collapsed;
        BackButton.IsEnabled = ContentFrame.CanGoBack;
        ForwardButton.IsEnabled = ContentFrame.CanGoForward;
        OnSearchPageNavigated(page);
        UpdateHomeConsoleActiveState();
        if (page != SettingsSingingPageKey)
            CancelSettingsShortcutCapture();
        if (isSettingsRoute)
        {
            _ = monitoring.EnsureDevicesLoadedAsync();
            UpdateSettingsAudioDiagnostics();
            RefreshSettingsCacheAndModelUi();
            RefreshUpdateSettingsUi();
            RefreshSettingsHeroSummary();
        }
        else if (page == ModelManagerPageKey)
        {
            RefreshModelManagerUi();
        }
        ApplyPendingBrowserCardTransition();
        DispatcherQueue.TryEnqueue(UpdateTitleLayout);
    }

    internal void AttachPageContent(ShellPage page, string key, string? songId, string? entityId = null, bool isAlbum = false)
    {
        if (!pageContent.TryGetValue(key, out FrameworkElement? content))
        {
            content = songId is not null ? new SongDetailsView(this, songId)
                : entityId is not null ? CreateEntityDetails(key, entityId, isAlbum)
                : ResolveSettingsSubpageContent(key)
                ?? (key switch { "首页" => HomePage, "曲库" => LibraryPage, "收藏" => FavoritesPage, "创作" => CreationPage, "设置" => AppearancePanelHost, "搜索" => SearchResults, ModelManagerPageKey => GetOrCreateModelManagerView(), _ => new Grid() });
            PageStorage.Children.Remove(content);
            pageContent[key] = content;
        }
        if (pageOwners.TryGetValue(key, out ShellPage? previous)) previous.Content = null;
        if (content is EntityDetailsView entity && entityId is not null) RefreshEntityDetails(entity, entityId, isAlbum);
        PrepareOverviewBackground(key, songId);
        content.Visibility = Visibility.Visible;
        if ((key == "设置" || IsSettingsSubpageKey(key)) && content is Grid host && host.Children.OfType<ScrollViewer>().FirstOrDefault() is { } settingsScroller)
            UpdateSettingsPageWidth(settingsScroller, PageArea.ActualWidth, PageArea.ActualHeight);
        else if (content is ModelManagerView modelManager)
            modelManager.UpdateResponsiveWidth(PageArea.ActualWidth, PageArea.ActualHeight);
        if (songId is null) content.DataContext = viewModel;
        page.Content = content;
        pageOwners[key] = page;
    }

    private void OnLayoutChanged(object sender, SizeChangedEventArgs e)
    {
        if (!ready) return;
        if (DirectoryFlyout.IsOpen) DirectoryFlyout.Hide();
        UpdateTitleLayout();
    }

    private void UpdateTitleLayout()
    {
        if (Root.XamlRoot is null || Root.ActualWidth <= 0) return;
        Root.UpdateLayout();
        double scale = Root.XamlRoot.RasterizationScale;
        ApplyWindowMinimumSize(scale);
        if (singingVisible)
        {
            AppWindow.TitleBar.SetDragRectangles([]);
            return;
        }
        double left = HistoryArea.TransformToVisual(Root).TransformPoint(default).X + HistoryArea.ActualWidth;
        double right = Root.ActualWidth - AppWindow.TitleBar.RightInset / scale;
        var regions = new List<RectInt32>();
        if (right > left)
            regions.Add(new RectInt32((int)Math.Ceiling(left * scale), 0,
                (int)Math.Floor((right - left) * scale), (int)Math.Round(AppTitleBar.ActualHeight * scale)));
        AppWindow.TitleBar.SetDragRectangles(regions.ToArray());
    }

    private void ApplyWindowMinimumSize(double scale)
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
        int width = (int)Math.Round(900 * scale);
        int height = (int)Math.Round(600 * scale);
        if (presenter.PreferredMinimumWidth != width) presenter.PreferredMinimumWidth = width;
        if (presenter.PreferredMinimumHeight != height) presenter.PreferredMinimumHeight = height;
        if (presenter.State == OverlappedPresenterState.Restored
            && (AppWindow.Size.Width < width || AppWindow.Size.Height < height))
            AppWindow.Resize(new SizeInt32(Math.Max(AppWindow.Size.Width, width), Math.Max(AppWindow.Size.Height, height)));
    }

    private void ApplyWindowIcons()
    {
        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Vesper.ico");
        if (!File.Exists(iconPath)) return;

        const uint ImageIcon = 1u;
        const uint LrLoadFromFile = 0x0010u;
        const int SmCxSmIcon = 49;

        nint hwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        uint dpi = hwnd != 0 ? GetDpiForWindow(hwnd) : 96u;
        if (dpi == 0) dpi = 96u;
        int smallSize = Math.Max(16, GetSystemMetricsForDpi(SmCxSmIcon, dpi));

        DisposeWindowIcons();
        taskbarIconHandle = LoadImageW(0, iconPath, ImageIcon, 256, 256, LrLoadFromFile);
        if (taskbarIconHandle != 0)
            AppWindow.SetTaskbarIcon(Win32Interop.GetIconIdFromIcon(taskbarIconHandle));

        titleBarIconHandle = LoadImageW(0, iconPath, ImageIcon, smallSize, smallSize, LrLoadFromFile);
        if (titleBarIconHandle != 0)
            AppWindow.SetTitleBarIcon(Win32Interop.GetIconIdFromIcon(titleBarIconHandle));

        if (taskbarIconHandle == 0 && titleBarIconHandle == 0)
            AppWindow.SetIcon(iconPath);
    }

    private void DisposeWindowIcons()
    {
        if (taskbarIconHandle != 0)
        {
            DestroyIcon(taskbarIconHandle);
            taskbarIconHandle = 0;
        }
        if (titleBarIconHandle != 0)
        {
            DestroyIcon(titleBarIconHandle);
            titleBarIconHandle = 0;
        }
    }

    private static string GetAppDisplayVersion()
    {
        Assembly assembly = typeof(MainWindow).Assembly;
        string? raw = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            int plus = raw.IndexOf('+');
            if (plus > 0) raw = raw[..plus];
        }
        else
        {
            raw = assembly.GetName().Version?.ToString(3) ?? "0.1.0";
        }
        return raw.StartsWith('v') || raw.StartsWith('V') ? raw : "v" + raw;
    }

    private static Uri BuildBugReportUri()
    {
        string version = GetAppDisplayVersion();
        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "ARM64",
            _ => "不确定"
        };
        string os = RuntimeInformation.OSDescription.Trim();
        return new Uri(
            $"https://github.com/Casper-003/Vesper/issues/new?template=bug_report.yml"
            + $"&version={Uri.EscapeDataString(version)}"
            + $"&arch={Uri.EscapeDataString(arch)}"
            + $"&os={Uri.EscapeDataString(os)}");
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadImageW(nint hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);
}
