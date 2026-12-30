using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Vesper.Core;
using Windows.Foundation;
using Windows.System;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private SingingSession singing = null!;
    private SingingView singingView = null!;
    private readonly DispatcherTimer singingClock = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private bool singingVisible, singingEntryRequested, singingExitPrompt, syncingSingingShortcuts;
    private SingingKeyBindings singingKeyBindings = SingingKeyBindings.Defaults;
    private SingingShortcutAction? capturingSettingsShortcutAction;
    private int singingPresentationRevision, singingPreviewRevision;
    private AppWindowPresenter? browserPresenter;
    private Rect singingEntryBounds;
    private Size singingEntryHostSize;
    private CompositionRoundedRectangleGeometry? singingPreviewClipGeometry;
    private string? singingPreviewFramePath;
    private BitmapImage? singingPreviewFrame;
    private uint? singingPreviewFrameColor;
    private CancellationTokenSource? singingPreviewCancellation;
    private string? stageCoverLoadingId;
    private bool sessionPreferAccompaniment;
    private Song? appliedAudioPolicySong;
    private string? forceAccompanimentSongId;
    private string? autoFadeInAfterOriginalWaitSongId;
    private string? separationReadyBannerSongId;
    private bool separationReadyBannerDismissed;
    private readonly FoliaFluidBackground previewFluid = new();
    private string? cachedLyricsSongId;
    private SongLyrics? cachedLyricsOnline;
    private string? cachedLyricsLocal;
    private bool cachedLyricsManual;
    private string? cachedLyricsMediaPath;
    private ParsedLyrics cachedParsedLyrics = new([], false, false, "None");

    private void InitializeSinging(ShellPreferences preferences)
    {
        singingView = new() { Visibility = Visibility.Collapsed };
        Grid.SetRowSpan(singingView, 2); Root.Children.Add(singingView);
        singing = new(
            DispatcherQueue,
            viewModel.Queue,
            () => viewModel.Library.Songs.ToArray(),
            PresentPreparedSingingAsync,
            EnsurePlaybackLyricsAsync,
            monitoring,
            shouldWaitForSeparation: ShouldWaitForSongSeparation,
            promoteSeparationPriority: PromoteSongSeparationForWaiting,
            presentWaiting: PresentWaitingSingingAsync);
        singing.Playback.Attach(singingView.Video);
        singing.Playback.StateChanged += () => DispatcherQueue.TryEnqueue(UpdateSingingAudioDrawer);
        SeekDuringSingingSwitch.IsOn = preferences.SingingSeekEnabled;
        var initialShortcuts = new SingingToolbarShortcuts(
            ShowQueue: preferences.ShowSingingQueueShortcut,
            ShowAccompaniment: preferences.ShowSingingAccompanimentShortcut,
            ShowKeyShift: preferences.ShowSingingKeyShiftShortcut,
            ShowLyrics: preferences.ShowSingingLyricsShortcut,
            ShowMixer: preferences.ShowSingingMixerShortcut,
            ShowReverb: preferences.ShowSingingReverbShortcut);
        ApplySingingShortcutsToSettings(initialShortcuts);
        singingView.ApplyToolbarShortcuts(initialShortcuts);
        singingKeyBindings = SingingKeyBindings.FromPreferences(preferences);
        ApplySingingKeyBindingsToSettings(singingKeyBindings);
        singingView.ApplyKeyBindings(singingKeyBindings);
        ConfigureSingingStageButton();
        singing.Changed += RefreshSinging;
        viewModel.Queue.PropertyChanged += OnSingingQueueChanged;
        viewModel.Queue.Pending.CollectionChanged += OnSingingPendingChanged;
        viewModel.PropertyChanged += OnSingingLibraryChanged;
        singingView.StartRequested += OnEnterSinging;
        singingView.ReturnRequested += () => { if (!singingExitPrompt) ReturnToBrowsing(); };
        singingView.PauseRequested += singing.TogglePause;
        singingView.PreviousRequested += OnPreviousSinging;
        singingView.NextRequested += OnSkipSinging;
        singingView.ExitRequested += OnExitSinging;
        singingView.SeekRequested += value => { if (SeekDuringSingingSwitch.IsOn) singing.Seek(value); };
        singingView.ToolbarShortcutsChanged += OnDrawerToolbarShortcutsChanged;
        singingView.KeyBindingsChanged += OnDrawerKeyBindingsChanged;
        singingView.LyricsSearchRequested += SearchSingingLyricsCandidatesAsync;
        singingView.LyricsOffsetChanged += SaveSingingLyricsOffsetAsync;
        singingView.ApplyLyricsCandidateRequested += ApplySingingLyricsCandidateAsync;
        singingView.AccompanimentShortcutClicked += OnAccompanimentShortcutClicked;
        singingView.AccompanimentModeChanged += OnDrawerAccompanimentModeChanged;
        singingView.AudioTrackChanged += OnDrawerAudioTrackChanged;
        singingView.ChannelModeChanged += OnDrawerChannelModeChanged;
        singingView.KeyShiftChanged += OnDrawerKeyShiftChanged;
        singingView.RememberKeyShiftChanged += OnDrawerRememberKeyShiftChanged;
        singingView.AssociateInstrumentalRequested += OnDrawerAssociateInstrumentalRequested;
        singingView.ClearInstrumentalRequested += OnDrawerClearInstrumentalRequested;
        singingView.GenerateAiAccompanimentRequested += OnDrawerGenerateAiAccompanimentRequested;
        singingView.CancelAiAccompanimentRequested += OnDrawerCancelAiAccompanimentRequested;
        singingView.SwitchToAiAccompanimentRequested += OnDrawerSwitchToAiAccompanimentRequested;
        singingView.OpenModelManagerRequested += () =>
        {
            if (closed || singingExitPrompt) return;
            ReturnToBrowsing();
            NavigateToModelManager();
        };
        singingView.QueuePlayEntryRequested += OnDrawerQueuePlayEntryRequested;
        singingView.QueueInsertNextRequested += OnDrawerQueueInsertNextRequested;
        singingView.QueueReorderRequested += OnDrawerQueueReorderRequested;
        singingView.QueueRemoveRequested += OnDrawerQueueRemoveRequested;
        singingView.QueueUndoRequested += OnDrawerQueueUndoRequested;
        singingView.QueuePreSeparateAllRequested += OnDrawerQueuePreSeparateAllRequested;
        singingView.QueuePreSeparateSongRequested += OnDrawerQueuePreSeparateSongRequested;
        singingView.QueueCancelSeparationRequested += OnDrawerQueueCancelSeparationRequested;
        singingView.SingOriginalNowRequested += OnSingOriginalNowFromWait;
        singingView.RetrySeparationRequested += OnRetrySeparationFromWait;
        singingClock.Tick += (_, _) =>
        {
            if (singingVisible) singingView.UpdateTime(singing.Playback.Position, singing.Playback.Duration);
        };
        singingClock.Start();
        Closed += (_, _) =>
        {
            singingPresentationRevision++; singingPreviewRevision++;
            singingPreviewCancellation?.Cancel(); singingPreviewCancellation = null;
            singingClock.Stop(); singing.Dispose(); singingView.Dispose();
            viewModel.Queue.PropertyChanged -= OnSingingQueueChanged;
            viewModel.Queue.Pending.CollectionChanged -= OnSingingPendingChanged;
            viewModel.PropertyChanged -= OnSingingLibraryChanged;
        };
        RefreshSinging();
    }

    private Brush? defaultSingingPreviewBackground;

    private void ConfigureSingingStageButton()
    {
        defaultSingingPreviewBackground = SingingPreviewStage.Background;
        previewFluid.StageCornerRadius = 6;
        SingingPreviewColorWash.Children.Add(previewFluid);
        SingingPreviewColorWash.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(240) };
        foreach (Button button in new[] { SingingStagePlayButton, SingingStagePauseButton, SingingCollapseButton, SingingPinButton })
        {
            button.Background = SingingView.CreateGlassMaterial();
            foreach (string state in new[] { "ButtonBackground", "ButtonBackgroundPointerOver", "ButtonBackgroundPressed", "ButtonBackgroundDisabled" })
                button.Resources[state] = SingingView.CreateGlassMaterial();
            foreach (string state in new[] { "ButtonBorderBrush", "ButtonBorderBrushPointerOver", "ButtonBorderBrushPressed", "ButtonBorderBrushDisabled" })
                button.Resources[state] = new SolidColorBrush(Colors.Transparent);
        }
        foreach (Button stageBtn in new[] { SingingStagePlayButton, SingingStagePauseButton })
        {
            stageBtn.PointerEntered += (_, _) => AnimateSingingStageButton(stageBtn, 1.06f);
            stageBtn.PointerExited += (_, _) => AnimateSingingStageButton(stageBtn, 1f);
            stageBtn.PointerPressed += (_, _) => AnimateSingingStageButton(stageBtn, .94f);
            stageBtn.PointerReleased += (_, _) => AnimateSingingStageButton(stageBtn, 1.06f);
            stageBtn.PointerCanceled += (_, _) => AnimateSingingStageButton(stageBtn, 1f);
            stageBtn.PointerCaptureLost += (_, _) => AnimateSingingStageButton(stageBtn, 1f);
        }
    }

    private void AnimateSingingStageButton(Button button, float scale)
    {
        if (closed) return;
        button.CenterPoint = new Vector3(28, 28, 0);
        var compositor = ElementCompositionPreview.GetElementVisual(Root).Compositor;
        var animation = compositor.CreateVector3KeyFrameAnimation();
        animation.Target = "Scale";
        animation.InsertExpressionKeyFrame(0, "this.StartingValue");
        animation.InsertKeyFrame(1, new Vector3(scale));
        animation.Duration = TimeSpan.FromMilliseconds(120);
        button.StartAnimation(animation);
    }

    private void OnSingingPreviewStageSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (closed) return;
        var visual = ElementCompositionPreview.GetElementVisual(SingingPreviewClip);
        if (singingPreviewClipGeometry is null)
        {
            singingPreviewClipGeometry = visual.Compositor.CreateRoundedRectangleGeometry();
            singingPreviewClipGeometry.CornerRadius = new Vector2(6);
            visual.Clip = visual.Compositor.CreateGeometricClip(singingPreviewClipGeometry);
        }
        singingPreviewClipGeometry.Size = new Vector2((float)Math.Max(0, args.NewSize.Width), (float)Math.Max(0, args.NewSize.Height));
    }

    private void OnSingingStagePlayClick(object sender, RoutedEventArgs args) => OnEnterSinging();

    private void OnSingingStagePauseClick(object sender, RoutedEventArgs args) => OnSingingStagePauseTriggered();

    private void OnSingingStagePauseTriggered()
    {
        if (closed || singing is null || singing.Loading || viewModel.Queue.Current is null) return;
        singing.TogglePause();
    }

    private Rect GetSingingEntryBounds(Size? targetHostSize = null, Size? referenceHostSize = null)
    {
        Size currentHost = referenceHostSize ?? new Size(Math.Max(1, Root.ActualWidth), Math.Max(1, Root.ActualHeight));
        Size host = targetHostSize ?? new Size(Math.Max(1, Root.ActualWidth), Math.Max(1, Root.ActualHeight));
        if ((ContentFrame.Content as ShellPage)?.PageKey == "首页" && HomeSections.GetStageScreenBounds(Root) is { } stageBounds)
        {
            double rightMargin = Math.Max(0, currentHost.Width - stageBounds.Right);
            double x = Math.Max(0, host.Width - rightMargin - stageBounds.Width);
            return new Rect(x, stageBounds.Y, stageBounds.Width, stageBounds.Height);
        }
        FrameworkElement anchor = singingPanelOpen && SingingPreviewStage.ActualWidth > 8 && SingingPreviewStage.ActualHeight > 8
            ? SingingPreviewStage
            : SingingShell.ActualWidth > 8 && SingingShell.ActualHeight > 8 ? SingingShell : QueueSidebarSlot;
        if (anchor.ActualWidth > 8 && anchor.ActualHeight > 8)
        {
            Rect bounds = anchor.TransformToVisual(Root).TransformBounds(new Rect(0, 0, anchor.ActualWidth, anchor.ActualHeight));
            double rightMargin = Math.Max(0, currentHost.Width - bounds.Right);
            double x = Math.Max(0, host.Width - rightMargin - bounds.Width);
            return new Rect(x, bounds.Y, bounds.Width, bounds.Height);
        }
        return new Rect(Math.Max(0, host.Width - 40), 48, 36, Math.Max(120, Math.Round((QueueCardWidth - 24) * 9.0 / 16.0) + 26));
    }

    private async void OnEnterSinging()
    {
        if (closed || singingExitPrompt || singingEntryRequested) return;
        singingEntryHostSize = new Size(Math.Max(1, Root.ActualWidth), Math.Max(1, Root.ActualHeight));
        singingEntryBounds = GetSingingEntryBounds(singingEntryHostSize, singingEntryHostSize);
        singingEntryRequested = true;
        await monitoring.ReleaseForPlaybackAsync();
        if (closed) return;
        if (singing.WaitingForSeparation)
        {
            if (singing.SeparationWaitStatus == SeparationWaitStatus.ReadyWhileBrowsing)
            {
                singingEntryRequested = false;
                await StartReadySeparationSongAsync();
                return;
            }
            ShowSinging(); singingEntryRequested = false;
            await ExpandActiveSingingViewAsync();
        }
        else if (singing.Ready && !singing.Loading)
        {
            ShowSinging(); singingEntryRequested = false;
            singingView.UpdateTime(singing.Playback.Position, singing.Playback.Duration);
            await ExpandActiveSingingViewAsync();
        }
        else if (!singing.Loading)
        {
            if (VisiblePendingCount == 0)
            {
                ShowSinging(); singingEntryRequested = false;
                await ExpandActiveSingingViewAsync();
            }
            else await singing.NextAsync();
        }
    }

    private async Task ExpandActiveSingingViewAsync()
    {
        if (closed || !singingVisible) return;
        int request = singingPresentationRevision;
        Size hostSize = new(Math.Max(1, Root.ActualWidth), Math.Max(1, Root.ActualHeight));
        Rect origin = GetSingingEntryBounds(hostSize, singingEntryHostSize);
        singingView.PrepareExpansion(origin, hostSize);
        try
        {
            await singingView.ExpandAsync(origin, hostSize);
        }
        finally
        {
            if (request == singingPresentationRevision) singingView.ResetTransition();
        }
    }

    private bool ShouldWaitForSongSeparation(Song song)
    {
        if (closed || separationCoordinator is null) return false;
        var job = GetSongSeparationJob(song.Id);
        if (job is null || !job.IsActive) return false;

        SongAudioPreferences audio = viewModel.GetSongDetails(song.Id).Audio ?? new();
        bool hasManual = !string.IsNullOrWhiteSpace(audio.ManualInstrumentalPath) && File.Exists(audio.ManualInstrumentalPath);
        bool hasAuto = !audio.AutoInstrumentalDismissed && song.AvailableAutoInstrumentalPath is not null;
        bool hasMultiTrack = false;
        if (!hasManual && !hasAuto && !string.IsNullOrWhiteSpace(song.AvailablePath))
            TryGetCachedMultiTrack(song.AvailablePath, out hasMultiTrack);

        return SingingSeparationWaitPolicy.ShouldWaitForSeparation(hasManual || hasAuto, hasMultiTrack, job);
    }

    private void PromoteSongSeparationForWaiting(Song song)
    {
        if (closed || separationCoordinator is null) return;
        SyncSeparationPlaybackPacing();
        PrioritizeSongAiSeparationForWait(song);
    }

    private async Task PresentWaitingSingingAsync()
    {
        if (closed) return;
        bool expanding = singingEntryRequested && !singingVisible;
        if (singingEntryRequested) ShowSinging();
        singingEntryRequested = false;
        if (!singingVisible) return;
        if (expanding) await ExpandActiveSingingViewAsync();
    }

    private async Task StartReadySeparationSongAsync()
    {
        if (closed || singingExitPrompt || singing is null || !singing.WaitingForSeparation || singing.CurrentSong is not { } song)
            return;

        separationReadyBannerDismissed = true;
        UpdateSeparationReadyBanner();
        forceAccompanimentSongId = song.Id;
        sessionPreferAccompaniment = true;

        if (!singingVisible)
        {
            singingEntryHostSize = new Size(Math.Max(1, Root.ActualWidth), Math.Max(1, Root.ActualHeight));
            singingEntryBounds = GetSingingEntryBounds(singingEntryHostSize, singingEntryHostSize);
            await monitoring.ReleaseForPlaybackAsync();
            if (closed || singing.CurrentSong?.Id != song.Id) return;
            ShowSinging();
            _ = ExpandActiveSingingViewAsync();
        }

        await singing.ResumeFromSeparationWaitAsync(keepStartingOverlay: true);
    }

    private async void OnSingOriginalNowFromWait()
    {
        if (closed || singingExitPrompt || singing is null || !singing.WaitingForSeparation || singing.CurrentSong is not { } song)
            return;

        forceAccompanimentSongId = null;
        autoFadeInAfterOriginalWaitSongId = song.Id;
        separationReadyBannerDismissed = true;
        UpdateSeparationReadyBanner();
        await singing.ResumeFromSeparationWaitAsync(keepStartingOverlay: false);
        SyncSeparationPlaybackPacing();
    }

    private void OnRetrySeparationFromWait()
    {
        if (closed || viewModel.ReadOnly || singing is null || singing.CurrentSong is not { } song)
            return;

        if (!singing.RetrySeparationWait(song.Id))
            return;

        SyncSeparationPlaybackPacing();
        RequestSongAiSeparation(song, forceRegenerate: false);
        RefreshSinging();
    }

    private async void OnSeparationReadyStartClicked(object sender, RoutedEventArgs e)
    {
        await StartReadySeparationSongAsync();
    }

    private void OnSeparationReadyDismissClicked(object sender, RoutedEventArgs e)
    {
        separationReadyBannerDismissed = true;
        UpdateSeparationReadyBanner();
    }

    private void UpdateSeparationReadyBanner()
    {
        if (closed || SeparationReadyBanner is null || singing is null) return;
        bool shouldShow = !singingVisible
            && singing.SeparationWaitStatus == SeparationWaitStatus.ReadyWhileBrowsing
            && singing.CurrentSong is not null
            && !separationReadyBannerDismissed;

        if (shouldShow && singing.CurrentSong is { } song)
        {
            string title = viewModel.FindSong(song.Id)?.Title ?? song.Title;
            SeparationReadyMessage.Text = $"《{title}》伴奏已分离完成，可以开始演唱";
            SeparationReadyBanner.Visibility = Visibility.Visible;
        }
        else
        {
            SeparationReadyBanner.Visibility = Visibility.Collapsed;
        }
    }

    private async Task PresentPreparedSingingAsync()
    {
        if (closed) return;
        bool expanding = singingEntryRequested && !singingVisible;
        if (singingEntryRequested) ShowSinging();
        singingEntryRequested = false;
        if (!singingVisible) return;
        int request = singingPresentationRevision;
        Size hostSize = new(Math.Max(1, Root.ActualWidth), Math.Max(1, Root.ActualHeight));
        Rect origin = GetSingingEntryBounds(hostSize, singingEntryHostSize);
        if (expanding) singingView.PrepareExpansion(origin, hostSize);
        try
        {
            await singingView.PresentFrameAsync(singing.FirstFrame);
            if (closed || !singingVisible || request != singingPresentationRevision) return;
            hostSize = new(Math.Max(1, Root.ActualWidth), Math.Max(1, Root.ActualHeight));
            origin = GetSingingEntryBounds(hostSize, singingEntryHostSize);
            if (expanding) await singingView.ExpandAsync(origin, hostSize);
        }
        finally { if (request == singingPresentationRevision) singingView.ResetTransition(); }
    }

    private void ShowSinging()
    {
        if (singingVisible || closed) return;
        ResetBrowserCardTransition();
        singingVisible = true; singingPresentationRevision++;
        UpdateHomeConsoleActiveState();
        browserPresenter = AppWindow.Presenter;
        AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        AppWindow.TitleBar.SetDragRectangles([]);
        SyncWindowChromeBridgeBounds();
        DispatcherQueue.TryEnqueue(SyncWindowChromeBridgeBounds);
        Navigation.IsEnabled = false; BackButton.IsEnabled = ForwardButton.IsEnabled = false;
        singingView.Visibility = Visibility.Visible;
        if (monitoring is not null) singingView.BindMonitoring(monitoring);
        Root.UpdateLayout(); singingView.SetActive(true);
        singingView.SetSeparationWaitWindowActive(windowActive && !IsWindowMinimizedOrHidden);
        UpdateSeparationReadyBanner();
        OnFullscreenSingingVisibilityChangedForUpdates();
        RefreshSinging();
    }

    private async void ReturnToBrowsing()
    {
        singingEntryRequested = false;
        int request = ++singingPresentationRevision;
        if (!singingVisible || closed) return;
        singingVisible = false;
        UpdateHomeConsoleActiveState();
        singingView.SetActive(false);
        if (browserPresenter is not null) AppWindow.SetPresenter(browserPresenter);
        browserPresenter = null;
        SyncWindowChromeBridgeBounds();
        DispatcherQueue.TryEnqueue(SyncWindowChromeBridgeBounds);
        Navigation.IsEnabled = true; BackButton.IsEnabled = ContentFrame.CanGoBack; ForwardButton.IsEnabled = ContentFrame.CanGoForward;
        Root.UpdateLayout();
        Size hostSize = new(Math.Max(1, Root.ActualWidth), Math.Max(1, Root.ActualHeight));
        Rect target = GetSingingEntryBounds(hostSize, hostSize);
        try
        {
            await singingView.CollapseAsync(target, hostSize);
        }
        finally
        {
            if (request == singingPresentationRevision && !singingVisible && !closed)
            {
                singingView.ResetTransition();
                singingView.Visibility = Visibility.Collapsed;
                UpdateSeparationReadyBanner();
                OnFullscreenSingingVisibilityChangedForUpdates();
                RefreshSinging();
                if ((ContentFrame.Content as ShellPage)?.PageKey == "首页") HomeSections.Focus(FocusState.Programmatic);
                else if (singingPanelOpen) SingingStagePlayButton.Focus(FocusState.Programmatic);
                else SingingOpenButton.Focus(FocusState.Programmatic);
                DispatcherQueue.TryEnqueue(UpdateTitleLayout);
            }
        }
    }

    private async void OnPreviousSinging()
    {
        if (!singing.Loading && !singingExitPrompt) await singing.PreviousAsync();
    }

    private async void OnSkipSinging()
    {
        if (!singing.Loading && !singingExitPrompt) await singing.NextAsync();
    }

    private async void OnExitSinging()
    {
        if (singingExitPrompt || closed) return;
        singingView.CloseDrawer(immediate: true);
        singingExitPrompt = true;
        singingView.SetDialogOpen(true);
        try
        {
            if (viewModel.Queue.Current is not null && singing.Ready)
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = Root.XamlRoot, RequestedTheme = ElementTheme.Dark,
                    Title = "退出本场？", Content = "将停止当前歌曲，下次从头播放；待播队列保留。",
                    PrimaryButtonText = "退出本场", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            }
            forceAccompanimentSongId = null;
            autoFadeInAfterOriginalWaitSongId = null;
            separationReadyBannerSongId = null;
            separationReadyBannerDismissed = false;
            singing.Exit(); ReturnToBrowsing();
        }
        finally
        {
            singingView.SetDialogOpen(false);
            singingExitPrompt = false;
            singingView.Interact();
            if (singingVisible && !closed)
                singingView.Focus(FocusState.Programmatic);
        }
    }

    private void OnSingingQueueChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => RefreshSinging();
    private void OnSingingPendingChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => RefreshSinging();
    private void OnSingingLibraryChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.LibraryHero)) RefreshSinging();
    }

    private void ApplySingingShortcutsToSettings(SingingToolbarShortcuts shortcuts)
    {
        syncingSingingShortcuts = true;
        try
        {
            SingingShortcutQueueCheck.IsChecked = shortcuts.ShowQueue;
            SingingShortcutAccompanimentCheck.IsChecked = shortcuts.ShowAccompaniment;
            SingingShortcutKeyShiftCheck.IsChecked = shortcuts.ShowKeyShift;
            SingingShortcutLyricsCheck.IsChecked = shortcuts.ShowLyrics;
            SingingShortcutMixerCheck.IsChecked = shortcuts.ShowMixer;
            SingingShortcutReverbCheck.IsChecked = shortcuts.ShowReverb;
        }
        finally { syncingSingingShortcuts = false; }
    }

    private void OnSingingShortcutsChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || syncingSingingShortcuts || singingView is null) return;
        var next = new SingingToolbarShortcuts(
            ShowQueue: SingingShortcutQueueCheck.IsChecked == true,
            ShowAccompaniment: SingingShortcutAccompanimentCheck.IsChecked == true,
            ShowKeyShift: SingingShortcutKeyShiftCheck.IsChecked == true,
            ShowLyrics: SingingShortcutLyricsCheck.IsChecked == true,
            ShowMixer: SingingShortcutMixerCheck.IsChecked == true,
            ShowReverb: SingingShortcutReverbCheck.IsChecked == true);
        singingView.ApplyToolbarShortcuts(next);
        SavePreferences();
    }

    private void OnDrawerToolbarShortcutsChanged(SingingToolbarShortcuts next)
    {
        if (closed) return;
        ApplySingingShortcutsToSettings(next);
        if (ready) SavePreferences();
    }

    private void OnDrawerKeyBindingsChanged(SingingKeyBindings next)
    {
        if (closed) return;
        singingKeyBindings = next;
        capturingSettingsShortcutAction = null;
        ApplySingingKeyBindingsToSettings(next);
        if (ready) SavePreferences();
    }

    private void ApplySingingKeyBindingsToSettings(SingingKeyBindings bindings)
    {
        Style? accentStyle = Application.Current?.Resources.TryGetValue("AccentButtonStyle", out object? aObj) == true ? aObj as Style : null;
        Style? defaultStyle = Application.Current?.Resources.TryGetValue("DefaultButtonStyle", out object? dObj) == true ? dObj as Style : null;

        (Button Button, SingingShortcutAction Action)[] rows =
        [
            (SettingsKeyPauseButton, SingingShortcutAction.TogglePause),
            (SettingsKeyPreviousButton, SingingShortcutAction.PreviousSong),
            (SettingsKeyNextButton, SingingShortcutAction.NextSong),
            (SettingsKeyReturnButton, SingingShortcutAction.ReturnToBrowse),
            (SettingsKeyExitButton, SingingShortcutAction.ExitSinging)
        ];
        foreach ((Button button, SingingShortcutAction action) in rows)
        {
            bool recording = capturingSettingsShortcutAction == action;
            button.Content = recording ? "请按键…" : SingingKeyBindings.FormatDisplayName(bindings.GetKey(action));
            button.Style = recording ? accentStyle : defaultStyle;
        }
    }

    private void CancelSettingsShortcutCapture()
    {
        if (capturingSettingsShortcutAction is null) return;
        capturingSettingsShortcutAction = null;
        ApplySingingKeyBindingsToSettings(singingKeyBindings);
    }

    private void OnSettingsShortcutKeyClicked(object sender, RoutedEventArgs e)
    {
        if (closed || sender is not Button { Tag: string tag }
            || !Enum.TryParse<SingingShortcutAction>(tag, out SingingShortcutAction action))
            return;
        capturingSettingsShortcutAction = capturingSettingsShortcutAction == action ? null : action;
        ApplySingingKeyBindingsToSettings(singingKeyBindings);
    }

    private void OnSettingsShortcutPreviewKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (capturingSettingsShortcutAction is not { } target) return;
        if (e.KeyStatus.WasKeyDown)
        {
            e.Handled = true;
            return;
        }
        if (SingingKeyBindings.IsBindable(e.Key))
        {
            capturingSettingsShortcutAction = null;
            singingKeyBindings = singingKeyBindings.WithKey(target, e.Key);
            ApplySingingKeyBindingsToSettings(singingKeyBindings);
            singingView?.ApplyKeyBindings(singingKeyBindings);
            if (ready) SavePreferences();
        }
        e.Handled = true;
    }

    private void OnSettingsResetShortcutsClicked(object sender, RoutedEventArgs e)
    {
        if (closed) return;
        capturingSettingsShortcutAction = null;
        singingKeyBindings = SingingKeyBindings.Defaults;
        ApplySingingKeyBindingsToSettings(singingKeyBindings);
        singingView?.ApplyKeyBindings(singingKeyBindings);
        if (ready) SavePreferences();
    }

    private async Task<IReadOnlyList<LyricsCandidateOption>> SearchSingingLyricsCandidatesAsync(
        string title, string artist, string album, double durationSeconds, CancellationToken token)
    {
        if (IsOfflineMode) throw new InvalidOperationException(OfflineModeBlockedMessage);
        viewModel.BeginMetadataRead();
        using var onlineLink = CreateOnlineLinkedCancellation(token);
        using var fg = foregroundPriorityGate.EnterForeground();
        try
        {
            var found = await LyricifyService.SearchCandidatesAsync(title, artist, album, durationSeconds, Sources, onlineLink.Token);
            return found.Select(c => new LyricsCandidateOption(c)).ToArray();
        }
        finally { viewModel.EndMetadataRead(); }
    }

    private async Task SaveSingingLyricsOffsetAsync(string songId, int offsetMs)
    {
        if (closed || viewModel.ReadOnly) return;
        await viewModel.SaveLyricsOffsetAsync(songId, offsetMs);
        if (!closed)
        {
            cachedLyricsSongId = null;
            RefreshSinging();
        }
    }

    private async Task ApplySingingLyricsCandidateAsync(string songId, LyricsCandidate candidate, int offsetMs)
    {
        if (closed || viewModel.ReadOnly) return;
        var song = viewModel.FindSong(songId);
        if (song is null) return;
        SongDetails details = viewModel.GetSongDetails(songId);
        SongMetadata meta = details.Effective(song.Title);
        string fileName = Path.GetFileNameWithoutExtension(song.Song.Sources.Concat(song.Song.KnownSources).FirstOrDefault() ?? song.Song.Title);
        var lyrics = LrcLibClient.ToLyrics(candidate, meta.DurationSeconds, fileName);
        await viewModel.SaveManualLyricsAsync(songId, lyrics, offsetMs);
        if (!closed)
        {
            cachedLyricsSongId = null;
            RefreshSinging();
        }
    }

    private void UpdateSingingClockCadence()
    {
        TimeSpan desired = singingVisible && singing.IsLyricsMode
            ? TimeSpan.FromMilliseconds(33)
            : TimeSpan.FromMilliseconds(200);
        if (singingClock.Interval != desired) singingClock.Interval = desired;
    }

    private void RefreshSinging()
    {
        if (singing is null || closed) return;
        if (!DispatcherQueue.HasThreadAccess) { DispatcherQueue.TryEnqueue(RefreshSinging); return; }
        var entry = viewModel.Queue.Current;
        var visiblePending = GetVisiblePendingEntries();
        var nextEntry = entry ?? visiblePending.FirstOrDefault();
        var previewSong = nextEntry is null ? null : viewModel.FindSong(nextEntry.SongId);
        bool hasSong = nextEntry is not null;
        SeparationWaitStatus waitStatus = singing.SeparationWaitStatus;
        bool isSepWaiting = singing.WaitingForSeparation;
        bool isSepReady = waitStatus is SeparationWaitStatus.ReadyWhileBrowsing or SeparationWaitStatus.Starting;
        var currentWaitJob = isSepWaiting && singing.CurrentSong is { } waitSong ? GetSongSeparationJob(waitSong.Id) : null;

        if (waitStatus == SeparationWaitStatus.ReadyWhileBrowsing && singing.CurrentSong is { } readyWaitSong)
        {
            if (!string.Equals(separationReadyBannerSongId, readyWaitSong.Id, StringComparison.Ordinal))
            {
                separationReadyBannerSongId = readyWaitSong.Id;
                separationReadyBannerDismissed = false;
            }
        }
        else if (!isSepWaiting)
        {
            separationReadyBannerSongId = null;
            separationReadyBannerDismissed = false;
        }

        string baseTitle = previewSong?.Title ?? nextEntry?.Title ?? "";
        string caption = singing.Message.Length > 0
            ? singing.Message
            : isSepWaiting
                ? SingingSeparationWaitPolicy.BuildStageCaption(waitStatus, baseTitle, currentWaitJob)
                : baseTitle;

        bool hasActiveSession = entry is not null;
        bool isPaused = viewModel.Queue.State == PlaybackState.Paused;
        bool showStageLoading = singing.Loading && !isSepWaiting;

        SingingStageLoadingRing.IsActive = showStageLoading;
        SingingStageLoadingRing.Visibility = showStageLoading ? Visibility.Visible : Visibility.Collapsed;
        SingingStagePlayButton.IsEnabled = !showStageLoading;

        if (showStageLoading)
        {
            SingingStagePauseButton.Visibility = Visibility.Collapsed;
            SingingStagePlayVectorHost.Visibility = Visibility.Collapsed;
            SingingStageReturnVectorHost.Visibility = Visibility.Collapsed;
        }
        else if (isSepWaiting)
        {
            SingingStagePauseButton.Visibility = Visibility.Collapsed;
            SingingStagePlayVectorHost.Visibility = isSepReady ? Visibility.Visible : Visibility.Collapsed;
            SingingStageReturnVectorHost.Visibility = isSepReady ? Visibility.Collapsed : Visibility.Visible;
        }
        else if (hasActiveSession)
        {
            SingingStagePauseButton.Visibility = Visibility.Visible;
            SingingStagePauseButton.IsEnabled = true;
            SingingStagePauseVector.Visibility = isPaused ? Visibility.Collapsed : Visibility.Visible;
            SingingStageResumeVector.Visibility = isPaused ? Visibility.Visible : Visibility.Collapsed;
            ToolTipService.SetToolTip(SingingStagePauseButton, isPaused ? "继续" : "暂停");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SingingStagePauseButton, isPaused ? "继续当前演唱" : "暂停当前演唱");

            SingingStagePlayVectorHost.Visibility = Visibility.Collapsed;
            SingingStageReturnVectorHost.Visibility = Visibility.Visible;
        }
        else
        {
            SingingStagePauseButton.Visibility = Visibility.Collapsed;
            SingingStagePlayVectorHost.Visibility = Visibility.Visible;
            SingingStageReturnVectorHost.Visibility = Visibility.Collapsed;
        }

        string playTip = isSepWaiting
            ? (isSepReady ? "伴奏已就绪 · 开始演唱" : "回到分离等待")
            : hasActiveSession ? "回到演唱" : "演唱";
        string playLabel = isSepWaiting
            ? (isSepReady ? "伴奏已就绪，开始演唱" : "回到分离等待界面")
            : hasActiveSession ? "回到演唱界面" : "开始演唱";
        ToolTipService.SetToolTip(SingingStagePlayButton, playTip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SingingStagePlayButton, playLabel);
        SingingPreviewCaption.Text = caption;
        SingingPreviewCaptionBar.Visibility = caption.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        uint? swatchColor = UpdateStageArtwork(entry, previewSong, hasSong, caption, isPaused, isSepWaiting, isSepReady);
        if (!singing.Ready || singing.CurrentSong is null)
            appliedAudioPolicySong = null;
        else if (!ReferenceEquals(appliedAudioPolicySong, singing.CurrentSong))
        {
            appliedAudioPolicySong = singing.CurrentSong;
            ApplySongAudioPolicy(singing.CurrentSong);
        }
        UpdateSingingLyricsStage(entry, previewSong, swatchColor);
        UpdateSingingLyricsDrawer(entry, previewSong);
        UpdateSingingAudioDrawer();
        UpdateSingingQueueDrawer();
        UpdateSingingClockCadence();

        var (_, modelShortLabel, _, _, _) = GetSeparationModelSnapshot();
        var waitPresentation = SingingSeparationWaitPolicy.BuildPresentation(
            status: waitStatus,
            songId: singing.CurrentSong?.Id ?? "",
            title: baseTitle,
            artist: previewSong?.ArtistDetail ?? "",
            modelShortLabel: modelShortLabel,
            job: currentWaitJob,
            errorMessage: singing.SeparationWaitError);
        ImageSource? waitCover = (previewSong?.Cover ?? previewSong?.ListCover) as ImageSource;
        singingView.UpdateSeparationWaitPresentation(
            waitPresentation,
            waitCover,
            swatchColor,
            viewModel.ReadOnly,
            windowActive && !IsWindowMinimizedOrHidden);

        singingView.UpdateSongInfo(baseTitle.Length > 0 ? baseTitle : caption, previewSong?.ArtistDetail ?? "");
        singingView.UpdateState(entry is not null, singing.Loading, singing.Ready,
            viewModel.Queue.State == PlaybackState.Paused, visiblePending.Count, singing.Message,
            SeekDuringSingingSwitch.IsOn, canGoPrevious: viewModel.Queue.HasPrevious);
        singingView.UpdateTime(singing.Playback.Position, singing.Playback.Duration);
        if (!singing.Loading && !singing.Ready && !isSepWaiting && singing.Message.Length > 0) singingEntryRequested = false;
        UpdateSeparationReadyBanner();
        RefreshQueueCurrentStateText();
        SyncSeparationPlaybackPacing();
        UpdateTrayIconState();
    }

    private void UpdateSingingLyricsStage(QueueEntry? entry, LibrarySongItem? song, uint? swatchColor)
    {
        bool showLyrics = entry is not null && singing.IsLyricsMode;
        if (!showLyrics || song is null)
        {
            singingView.UpdateLyricsPresentation(false, "", "", "", "", null, null, null, null, null, new([], false, false, "None"), 0, false, 0);
            return;
        }

        SongDetails details = viewModel.GetSongDetails(song.Song.Id);
        string? mediaPath = song.Song.AvailablePath;
        if (!string.Equals(cachedLyricsSongId, song.Song.Id, StringComparison.Ordinal)
            || !ReferenceEquals(cachedLyricsOnline, details.OnlineLyrics)
            || !string.Equals(cachedLyricsLocal, details.Local?.Lyrics, StringComparison.Ordinal)
            || cachedLyricsManual != details.LyricsManualOverride
            || !string.Equals(cachedLyricsMediaPath, mediaPath, StringComparison.Ordinal))
        {
            cachedLyricsSongId = song.Song.Id;
            cachedLyricsOnline = details.OnlineLyrics;
            cachedLyricsLocal = details.Local?.Lyrics;
            cachedLyricsManual = details.LyricsManualOverride;
            cachedLyricsMediaPath = mediaPath;
            cachedParsedLyrics = LyricifyService.Parse(details, mediaPath);
        }

        string? rawLyrics = null;
        string? rawFormat = null;
        string? translationLyrics = details.OnlineLyrics?.TranslationLyrics;
        if (details.OnlineLyrics is { } online)
        {
            if (!string.IsNullOrWhiteSpace(online.WordLyricsFile))
            {
                rawLyrics = online.WordLyricsFile;
                rawFormat = online.RawFormat;
            }
            else if (!string.IsNullOrWhiteSpace(online.SyncedLyrics))
            {
                rawLyrics = online.SyncedLyrics;
            }
            else if (!string.IsNullOrWhiteSpace(online.PlainText))
            {
                rawLyrics = online.PlainText;
            }
        }
        if (string.IsNullOrWhiteSpace(rawLyrics) && !string.IsNullOrWhiteSpace(details.Local?.Lyrics))
        {
            rawLyrics = details.Local.Lyrics;
        }
        rawFormat ??= cachedParsedLyrics.SourceFormat;

        double durationSeconds = singing.Playback.Duration.TotalSeconds > 0
            ? singing.Playback.Duration.TotalSeconds
            : song.DurationSeconds;
        string songKey = $"{song.Song.Id}|{cachedParsedLyrics.SourceFormat}|{cachedParsedLyrics.Lines.Count}|{details.LyricsOffsetMs}|{details.LyricsManualOverride}";

        singingView.UpdateLyricsPresentation(
            showLyricsStage: true,
            songKey: songKey,
            title: song.Title,
            artist: song.ArtistDetail,
            album: song.Album,
            coverUrl: song.CoverUrl,
            dominantArgb: swatchColor,
            rawLyrics: rawLyrics,
            translationLyrics: translationLyrics,
            rawFormat: rawFormat,
            lyrics: cachedParsedLyrics,
            offsetMs: details.LyricsOffsetMs,
            loadingLyrics: singing.Loading && cachedParsedLyrics.Lines.Count == 0,
            durationSeconds: durationSeconds);
    }

    private void UpdateSingingLyricsDrawer(QueueEntry? entry, LibrarySongItem? song)
    {
        if (entry is null || song is null)
        {
            singingView.UpdateLyricsDrawerSong(new SingingLyricsSnapshot(
                SongId: null, Title: "", Artist: "", Album: "", DurationSeconds: 0,
                OffsetMs: 0, RawLyrics: "", IsLyricsStageMode: false, ReadOnly: viewModel.ReadOnly));
            return;
        }

        SongDetails details = viewModel.GetSongDetails(song.Song.Id);
        string rawLyrics = details.OnlineLyrics?.WordLyricsFile is { Length: > 0 } w ? w
            : details.OnlineLyrics?.SyncedLyrics is { Length: > 0 } s ? s
            : details.OnlineLyrics?.PlainText is { Length: > 0 } p ? p
            : details.Local?.Lyrics ?? "";
        double durationSeconds = singing.Playback.Duration.TotalSeconds > 0
            ? singing.Playback.Duration.TotalSeconds
            : song.DurationSeconds;
        singingView.UpdateLyricsDrawerSong(new SingingLyricsSnapshot(
            SongId: song.Song.Id,
            Title: song.Title,
            Artist: song.ArtistDetail,
            Album: song.Album,
            DurationSeconds: durationSeconds,
            OffsetMs: details.LyricsOffsetMs,
            RawLyrics: rawLyrics,
            IsLyricsStageMode: singing.IsLyricsMode,
            ReadOnly: viewModel.ReadOnly));
    }

    private uint? UpdateStageArtwork(
        QueueEntry? currentEntry,
        LibrarySongItem? previewSong,
        bool hasSong,
        string caption,
        bool isPaused,
        bool isSeparationWaiting,
        bool isSeparationReady)
    {
        if (!hasSong)
        {
            singingPreviewCancellation?.Cancel();
            singingPreviewCancellation = null;
            SetSingingPreviewSource(null, hasSong: false);
            ApplySingingPreviewStageColor(null, hasSong: false, hasVideoFrame: false);
            HomeSections.SetStagePresentation(null, false, "", null, hasSong: false, singing.Loading && !isSeparationWaiting, false, false, false, false);
            return null;
        }

        if (previewSong is not null && previewSong.Cover is null && stageCoverLoadingId != previewSong.Song.Id)
            _ = EnsureStageSongCoverAsync(previewSong);
        if (previewSong is not null && !string.Equals(lastPrefetchedStageSongId, previewSong.Song.Id, StringComparison.Ordinal))
        {
            lastPrefetchedStageSongId = previewSong.Song.Id;
            _ = PrefetchQueuedSongForegroundAsync(previewSong, preloadFullCover: true);
        }

        ImageSource? displayImage = null;
        bool isVideo = false;
        string? videoPath = previewSong is null ? null : SingingSession.FindVideoPath(previewSong.Song);

        if (currentEntry is not null && singing.FirstFrame is not null)
        {
            displayImage = singing.FirstFrame;
            isVideo = true;
        }
        else if (videoPath is not null && string.Equals(singingPreviewFramePath, videoPath, StringComparison.Ordinal) && singingPreviewFrame is not null)
        {
            displayImage = singingPreviewFrame;
            isVideo = true;
        }
        else
        {
            // 无 MV 视频帧时不直接贴静态专辑封面图，改由专辑取色版呈现流光舞台背景。
            displayImage = null;
            isVideo = false;
            if (videoPath is null)
            {
                singingPreviewCancellation?.Cancel();
                singingPreviewCancellation = null;
            }
            else
            {
                _ = LoadSingingPreviewFrameAsync(videoPath);
            }
        }

        uint? swatchColor = null;
        if (previewSong?.Cover is BitmapImage coverBitmap && artworkSwatches.TryGetValue(coverBitmap, out var coverSwatch))
            swatchColor = coverSwatch.Color;
        else if (previewSong is not null && previewSong.CoverColor != 0xFF48545C)
            swatchColor = previewSong.CoverColor;
        else if (videoPath is not null && string.Equals(singingPreviewFramePath, videoPath, StringComparison.Ordinal) && singingPreviewFrameColor is { } frameColor)
            swatchColor = frameColor;
        else if (previewSong is not null)
            swatchColor = previewSong.CoverColor;

        SetSingingPreviewSource(displayImage, hasSong: true);
        ApplySingingPreviewStageColor(swatchColor, hasSong: true, hasVideoFrame: isVideo && displayImage is not null);
        HomeSections.SetStagePresentation(displayImage, isVideo, caption, swatchColor, hasSong: true, singing.Loading && !isSeparationWaiting, currentEntry is not null, isPaused, isSeparationWaiting, isSeparationReady);
        return swatchColor;
    }

    private void SetSingingPreviewSource(ImageSource? source, bool hasSong)
    {
        SingingPreviewImage.Source = source;
        SingingPreviewImage.Visibility = source is null ? Visibility.Collapsed : Visibility.Visible;
        SingingPreviewPlaceholder.Visibility = !hasSong && source is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplySingingPreviewStageColor(uint? swatchColor, bool hasSong, bool hasVideoFrame)
    {
        previewFluid.SetPresentation(hasSong ? swatchColor : null, hasSong && !hasVideoFrame && !singingVisible && singingPanelOpen);
        if (!hasSong || swatchColor is not { } argb)
        {
            SingingPreviewColorWash.Opacity = 0;
            SingingPreviewStage.Background = defaultSingingPreviewBackground;
            return;
        }

        byte r = (byte)(argb >> 16);
        byte g = (byte)(argb >> 8);
        byte b = (byte)argb;
        static byte Blend(byte baseVal, byte target, double factor) =>
            (byte)Math.Clamp((int)Math.Round(baseVal + (target - baseVal) * factor), 0, 255);

        var top = Windows.UI.Color.FromArgb(255, Blend(0x16, r, 0.36), Blend(0x18, g, 0.36), Blend(0x1E, b, 0.36));
        var bottom = Windows.UI.Color.FromArgb(255, Blend(0x0E, r, 0.22), Blend(0x10, g, 0.22), Blend(0x15, b, 0.22));
        var baseGrad = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        baseGrad.GradientStops.Add(new GradientStop { Color = top, Offset = 0 });
        baseGrad.GradientStops.Add(new GradientStop { Color = bottom, Offset = 1 });
        SingingPreviewStage.Background = baseGrad;

        SingingPreviewColorWash.Opacity = hasVideoFrame ? 0.22 : 1;
        lastPreviewSwatchColor = swatchColor;
        lastPreviewHasSong = hasSong;
        lastPreviewHasVideoFrame = hasVideoFrame;
    }

    private uint? lastPreviewSwatchColor;
    private bool lastPreviewHasSong, lastPreviewHasVideoFrame;

    private void UpdateSingingPreviewFluidActive()
    {
        if (singing is null || closed) return;
        bool visibleWindow = windowActive && !IsWindowMinimizedOrHidden;
        previewFluid.SetPresentation(lastPreviewHasSong ? lastPreviewSwatchColor : null,
            lastPreviewHasSong && !lastPreviewHasVideoFrame && !singingVisible && singingPanelOpen
            && visibleWindow);
        singingView?.SetSeparationWaitWindowActive(visibleWindow);
    }

    private async Task EnsureStageSongCoverAsync(LibrarySongItem song)
    {
        string songId = song.Song.Id;
        stageCoverLoadingId = songId;
        try
        {
            await LoadCoverAsync(song);
            if (!closed) RefreshSinging();
        }
        catch { /* Fallback to video frame or neutral tint. */ }
        finally
        {
            if (stageCoverLoadingId == songId) stageCoverLoadingId = null;
        }
    }

    private async Task LoadSingingPreviewFrameAsync(string videoPath)
    {
        int request = ++singingPreviewRevision;
        singingPreviewCancellation?.Cancel();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        singingPreviewCancellation = cancellation;
        try
        {
            var (frame, color) = await SingingSession.ReadFirstFrameWithColorAsync(videoPath, cancellation.Token);
            if (closed || request != singingPreviewRevision) return;
            singingPreviewFramePath = videoPath;
            singingPreviewFrame = frame;
            singingPreviewFrameColor = color;
            RefreshSinging();
        }
        catch
        {
            // Keep cover or stage placeholder if video thumbnail decoding fails.
        }
        finally
        {
            if (ReferenceEquals(singingPreviewCancellation, cancellation)) singingPreviewCancellation = null;
        }
    }

    private void OnSingingSeekPreferenceChanged(object sender, RoutedEventArgs args)
    {
        if (!ready) return;
        RefreshSinging(); SavePreferences();
    }

    private (string? ManualPath, string? AutoPath, SeparatedCacheHit? AiHit, int OrigTrack, int AccompTrack, bool HasMultiTrack) ResolveSongAudioResources(Song song, SongAudioPreferences audio)
    {
        string? manualPath = !string.IsNullOrWhiteSpace(audio.ManualInstrumentalPath) && File.Exists(audio.ManualInstrumentalPath)
            ? audio.ManualInstrumentalPath : null;
        string? autoPath = !audio.AutoInstrumentalDismissed ? song.AvailableAutoInstrumentalPath : null;
        SeparatedCacheHit? aiHit = LookupSongAiCache(song);
        var tracks = singing.Playback.Tracks;
        bool hasMultiTrack = tracks.Count >= 2;
        int origTrack = audio.PreferredOriginalTrackIndex is { } savedOrig && tracks.Any(t => t.StreamIndex == savedOrig)
            ? savedOrig
            : (tracks.FirstOrDefault(t => t.IsDefault) ?? tracks.FirstOrDefault())?.StreamIndex ?? -1;
        int accompTrack = audio.PreferredAccompanimentTrackIndex is { } savedAcc && tracks.Any(t => t.StreamIndex == savedAcc)
            ? savedAcc
            : hasMultiTrack
                ? (tracks.FirstOrDefault(t => t.StreamIndex != origTrack) ?? tracks[0]).StreamIndex
                : origTrack;
        return (manualPath, autoPath, aiHit, origTrack, accompTrack, hasMultiTrack);
    }

    private void ApplySongAudioPolicy(Song song)
    {
        if (singing.Playback.IsUsingCompatibilityFallback) return;
        SongDetails details = viewModel.GetSongDetails(song.Id);
        SongAudioPreferences audio = details.Audio ?? new();
        var (manualPath, autoPath, aiHit, origTrack, accompTrack, hasMultiTrack) = ResolveSongAudioResources(song, audio);
        RecordSongMultiTrackCapability(song.AvailablePath, hasMultiTrack);
        RefreshQueueAccompanimentStates(song.Id);
        string? externalPath = manualPath ?? autoPath;

        bool forcedAccompFromWait = string.Equals(forceAccompanimentSongId, song.Id, StringComparison.Ordinal);
        forceAccompanimentSongId = null;

        bool wantAccomp = forcedAccompFromWait && aiHit is not null
            ? true
            : audio.RememberedAccompanimentOn is { } remembered
                ? remembered
                : sessionPreferAccompaniment && (externalPath is not null || aiHit is not null || hasMultiTrack);

        int targetTrack = origTrack;
        StereoChannelMode targetChannel = StereoChannelMode.Stereo;
        AccompanimentMode targetMode = AccompanimentMode.Original;
        bool useAiSyncedBlend = false;

        bool preferAiBlend = aiHit is not null
            && (forcedAccompFromWait
                || (audio.PreferredSource is AccompanimentSourceKind.AiCache or AccompanimentSourceKind.Auto
                    && !(audio.PreferredSource == AccompanimentSourceKind.Auto && (manualPath is not null || autoPath is not null))));

        if (preferAiBlend && aiHit is not null)
        {
            // Keep AI dual-stem pipeline mounted even when starting in Original so 0 ms 3-tier switch is instant.
            useAiSyncedBlend = true;
            externalPath = aiHit.FilePath;
            if (wantAccomp)
            {
                sessionPreferAccompaniment = true;
                targetMode = audio.PreferredAccompanimentTier is AccompanimentMode.GuideVocal25
                    ? AccompanimentMode.GuideVocal25
                    : AccompanimentMode.Accompaniment;
                if (forcedAccompFromWait && !viewModel.ReadOnly)
                {
                    _ = viewModel.SaveSongAudioPreferencesAsync(song.Id, prev => prev with
                    {
                        PreferredSource = AccompanimentSourceKind.AiCache,
                        RememberedAccompanimentOn = true,
                        PreferredAccompanimentTier = targetMode
                    });
                }
            }
        }
        else if (wantAccomp)
        {
            StereoChannelMode savedChannel = audio.RememberedAccompanimentOn is not null ? audio.PreferredChannelMode : StereoChannelMode.Stereo;
            if ((audio.PreferredSource == AccompanimentSourceKind.ManualLocal || (audio.PreferredSource == AccompanimentSourceKind.Auto && manualPath is not null)) && manualPath is not null)
            {
                externalPath = manualPath;
                targetMode = AccompanimentMode.Accompaniment;
            }
            else if ((audio.PreferredSource == AccompanimentSourceKind.AutoLocal || (audio.PreferredSource == AccompanimentSourceKind.Auto && autoPath is not null)) && autoPath is not null)
            {
                externalPath = autoPath;
                targetMode = AccompanimentMode.Accompaniment;
            }
            else if (aiHit is not null && audio.PreferredSource == AccompanimentSourceKind.AiCache)
            {
                useAiSyncedBlend = true;
                externalPath = aiHit.FilePath;
                targetMode = audio.PreferredAccompanimentTier is AccompanimentMode.GuideVocal25
                    ? AccompanimentMode.GuideVocal25
                    : AccompanimentMode.Accompaniment;
            }
            else if ((audio.PreferredSource == AccompanimentSourceKind.AudioTrack || (audio.PreferredSource == AccompanimentSourceKind.Auto && hasMultiTrack)) && hasMultiTrack)
            {
                targetTrack = accompTrack;
                targetMode = AccompanimentMode.Accompaniment;
            }
            else if (savedChannel != StereoChannelMode.Stereo)
            {
                targetChannel = savedChannel;
                targetMode = AccompanimentMode.Accompaniment;
            }
        }

        if (targetTrack >= 0)
        {
            singing.Playback.SetAudioConfiguration(
                trackIndex: targetTrack,
                channelMode: targetChannel,
                accompanimentMode: targetMode,
                externalInstrumentalPath: externalPath,
                updateExternalPath: true,
                isAiSyncedBlend: useAiSyncedBlend);
        }

        int targetSemitones = audio.RememberKeyShift ? Math.Clamp(audio.SavedSemitones, PitchShiftProcessor.MinSemitones, PitchShiftProcessor.MaxSemitones) : 0;
        singing.Playback.SetKeyShift(targetSemitones);
        MaybeScheduleQueuePreSeparation();
    }

    private async void OnDrawerQueuePlayEntryRequested(Guid entryId)
    {
        if (closed || singing is null) return;
        await singing.PlayPendingEntryAsync(entryId);
    }

    private void OnDrawerQueueInsertNextRequested(Guid entryId)
    {
        if (closed) return;
        viewModel.Queue.InsertNext(entryId);
        MaybeScheduleQueuePreSeparation();
    }

    private void OnDrawerQueueReorderRequested(Guid entryId, int targetIndex)
    {
        if (closed) return;
        var visibleWithoutEntry = GetVisiblePendingEntries()
            .Where(entry => entry.Id != entryId)
            .Select(entry => entry.Id)
            .ToArray();
        viewModel.Queue.MovePendingVisible(entryId, visibleWithoutEntry, targetIndex);
        MaybeScheduleQueuePreSeparation();
    }

    private void OnDrawerQueueRemoveRequested(Guid entryId)
    {
        if (closed) return;
        RemovePendingEntry(entryId);
    }

    private void OnDrawerQueueUndoRequested()
    {
        if (closed) return;
        UndoQueueRemoval();
    }

    private void OnDrawerQueuePreSeparateAllRequested()
    {
        if (closed) return;
        _ = PreSeparateAllPendingAsync();
    }

    private void OnDrawerQueuePreSeparateSongRequested(string songId, bool forceRegenerate)
    {
        if (closed) return;
        if (viewModel.FindSong(songId)?.Song is { } song)
            RequestQueueSongPreSeparation(song, forceRegenerate);
    }

    private void OnDrawerQueueCancelSeparationRequested(string songId)
    {
        if (closed) return;
        CancelSongAiSeparation(songId);
    }

    private void UpdateSingingQueueDrawer()
    {
        if (closed || singingView is null || viewModel is null) return;

        SingingQueueRowSnapshot? currentSnap = null;
        if (viewModel.Queue.Current is { } currentEntry)
        {
            var songItem = viewModel.FindSong(currentEntry.SongId);
            bool curAvail = IsQueueEntryAvailable(currentEntry, songItem);
            currentSnap = new SingingQueueRowSnapshot(
                currentEntry.Id,
                currentEntry.SongId,
                0,
                songItem?.Title ?? currentEntry.Title,
                songItem?.Artist ?? "未知艺人",
                songItem?.ListCover as ImageSource ?? songItem?.Cover as ImageSource,
                curAvail,
                ResolveQueueSongAccompanimentState(songItem?.Song, curAvail));
        }

        string statusLabel = singing.WaitingForSeparation
            ? SingingSeparationWaitPolicy.BuildQueueCurrentStateLabel(viewModel.Queue.State, singing.SeparationWaitStatus)
            : viewModel.Queue.State switch
            {
                PlaybackState.Loading => "加载中",
                PlaybackState.Paused => "已暂停",
                PlaybackState.Playing => "演唱中",
                _ => "等待中"
            };

        var visiblePending = GetVisiblePendingEntries();
        var pendingSnaps = new List<SingingQueueRowSnapshot>(visiblePending.Count);
        var headerCandidates = new List<QueueBatchCandidate>(visiblePending.Count);
        for (int i = 0; i < visiblePending.Count; i++)
        {
            var entry = visiblePending[i];
            var songItem = viewModel.FindSong(entry.SongId);
            bool avail = IsQueueEntryAvailable(entry, songItem);
            var accompState = ResolveQueueSongAccompanimentState(songItem?.Song, avail);
            headerCandidates.Add(new QueueBatchCandidate(entry.SongId, avail, accompState));
            pendingSnaps.Add(new SingingQueueRowSnapshot(
                entry.Id,
                entry.SongId,
                i + 1,
                songItem?.Title ?? entry.Title,
                songItem?.Artist ?? "未知艺人",
                songItem?.ListCover as ImageSource ?? songItem?.Cover as ImageSource,
                avail,
                accompState));
        }

        singingView.UpdateQueueDrawer(new SingingQueueSnapshot(
            currentSnap,
            statusLabel,
            pendingSnaps,
            queueUndo.Count > 0,
            QueueAccompanimentPlanner.BuildHeaderState(headerCandidates),
            !viewModel.ReadOnly,
            EffectiveQueueAccentColor));
    }

    private void UpdateSingingAudioDrawer()
    {
        if (closed || singing is null || singingView is null) return;
        var (selectedModelId, selectedModelShortLabel, selectedModelSizeMb, isModelDownloaded, _) = GetSeparationModelSnapshot();

        Song? song = singing.CurrentSong;
        if (song is null || !singing.Ready)
        {
            singingView.UpdateAudioState(new SingingAudioSnapshot(
                SongId: null, HasSong: false, ReadOnly: viewModel.ReadOnly,
                AccompanimentMode: AccompanimentMode.Original, ActiveSourceKind: AccompanimentSourceKind.Auto,
                HasExternalInstrumental: false, ExternalInstrumentalName: null, ExternalIsManual: false,
                Tracks: [], ActiveTrackIndex: -1, ChannelMode: StereoChannelMode.Stereo,
                KeyShiftSemitones: 0, RememberKeyShift: false,
                IsUsingCompatibilityFallback: false, FallbackReason: "",
                SupportsThreeTierGuide: false, HasAiCache: false, AiCachedModelId: null, AiCacheMatchesSelectedModel: false,
                SelectedModelId: selectedModelId, SelectedModelShortLabel: selectedModelShortLabel,
                SelectedModelSizeMb: selectedModelSizeMb, IsSelectedModelDownloaded: isModelDownloaded,
                ActiveSeparationJob: null));
            return;
        }

        SongDetails details = viewModel.GetSongDetails(song.Id);
        SongAudioPreferences audio = details.Audio ?? new();
        var (manualPath, autoPath, aiHit, _, _, hasMultiTrack) = ResolveSongAudioResources(song, audio);
        string? externalPath = manualPath ?? autoPath;

        AccompanimentMode mode = singing.Playback.AccompanimentMode;
        bool isAiBlend = singing.Playback.IsAiBlendActive;
        AccompanimentSourceKind sourceKind = AccompanimentSourceKind.Auto;
        if (isAiBlend)
        {
            sourceKind = AccompanimentSourceKind.AiCache;
        }
        else if (mode != AccompanimentMode.Original)
        {
            if (singing.Playback.ExternalInstrumentalPath is { Length: > 0 })
                sourceKind = manualPath is not null ? AccompanimentSourceKind.ManualLocal : AccompanimentSourceKind.AutoLocal;
            else if (hasMultiTrack && singing.Playback.ChannelMode == StereoChannelMode.Stereo)
                sourceKind = AccompanimentSourceKind.AudioTrack;
            else if (singing.Playback.ChannelMode != StereoChannelMode.Stereo)
                sourceKind = AccompanimentSourceKind.Channel;
        }

        singingView.UpdateAudioState(new SingingAudioSnapshot(
            SongId: song.Id,
            HasSong: true,
            ReadOnly: viewModel.ReadOnly,
            AccompanimentMode: mode,
            ActiveSourceKind: sourceKind,
            HasExternalInstrumental: externalPath is not null,
            ExternalInstrumentalName: externalPath is null ? null : Path.GetFileName(externalPath),
            ExternalIsManual: manualPath is not null,
            Tracks: singing.Playback.Tracks,
            ActiveTrackIndex: singing.Playback.ActiveTrackIndex,
            ChannelMode: singing.Playback.ChannelMode,
            KeyShiftSemitones: singing.Playback.KeyShiftSemitones,
            RememberKeyShift: audio.RememberKeyShift,
            IsUsingCompatibilityFallback: singing.Playback.IsUsingCompatibilityFallback,
            FallbackReason: singing.Playback.CompatibilityFallbackReason,
            SupportsThreeTierGuide: isAiBlend || aiHit is not null,
            HasAiCache: aiHit is not null,
            AiCachedModelId: aiHit?.ModelId,
            AiCacheMatchesSelectedModel: aiHit?.MatchesPreferredModel ?? false,
            SelectedModelId: selectedModelId,
            SelectedModelShortLabel: selectedModelShortLabel,
            SelectedModelSizeMb: selectedModelSizeMb,
            IsSelectedModelDownloaded: isModelDownloaded,
            ActiveSeparationJob: GetSongSeparationJob(song.Id)));
    }

    private async void OnAccompanimentShortcutClicked()
    {
        if (closed || singing.CurrentSong is not { } song || !singing.Ready) return;
        if (singing.Playback.IsUsingCompatibilityFallback)
        {
            singingView.OpenDrawer(SingingDrawerTab.Tuning);
            return;
        }

        SongAudioPreferences audio = viewModel.GetSongDetails(song.Id).Audio ?? new();
        var (manualPath, autoPath, aiHit, _, _, hasMultiTrack) = ResolveSongAudioResources(song, audio);
        bool hasExternal = (manualPath ?? autoPath) is not null || aiHit is not null;
        bool hasChannel = singing.Playback.ChannelMode != StereoChannelMode.Stereo || audio.PreferredChannelMode != StereoChannelMode.Stereo;

        if (singing.Playback.AccompanimentMode == AccompanimentMode.Original && !hasExternal && !hasMultiTrack && !hasChannel)
        {
            singingView.OpenDrawer(SingingDrawerTab.Tuning);
            return;
        }

        AccompanimentMode nextMode;
        if (singing.Playback.AccompanimentMode == AccompanimentMode.Original)
        {
            nextMode = (singing.Playback.IsAiBlendActive || aiHit is not null) && audio.PreferredAccompanimentTier is AccompanimentMode.GuideVocal25
                ? AccompanimentMode.GuideVocal25
                : AccompanimentMode.Accompaniment;
        }
        else
        {
            nextMode = AccompanimentMode.Original;
        }
        await ApplyDrawerAccompanimentModeAsync(nextMode);
    }

    private async void OnDrawerAccompanimentModeChanged(AccompanimentMode mode) =>
        await ApplyDrawerAccompanimentModeAsync(mode);

    private async Task ApplyDrawerAccompanimentModeAsync(AccompanimentMode mode)
    {
        if (closed || singing.CurrentSong is not { } song || !singing.Ready || singing.Playback.IsUsingCompatibilityFallback) return;

        SongAudioPreferences audio = viewModel.GetSongDetails(song.Id).Audio ?? new();
        var (manualPath, autoPath, aiHit, origTrack, accompTrack, hasMultiTrack) = ResolveSongAudioResources(song, audio);
        string? externalPath = manualPath ?? autoPath;

        bool wantAccomp = mode != AccompanimentMode.Original;
        sessionPreferAccompaniment = wantAccomp;

        int targetTrack = origTrack;
        StereoChannelMode targetChannel = StereoChannelMode.Stereo;
        AccompanimentSourceKind sourceKind = audio.PreferredSource;
        bool useAiSyncedBlend = singing.Playback.IsAiBlendActive;

        if (mode == AccompanimentMode.GuideVocal25 && aiHit is not null)
        {
            useAiSyncedBlend = true;
            externalPath = aiHit.FilePath;
            sourceKind = AccompanimentSourceKind.AiCache;
        }
        else if (useAiSyncedBlend && aiHit is not null && sourceKind == AccompanimentSourceKind.AiCache)
        {
            externalPath = aiHit.FilePath;
        }
        else if (wantAccomp)
        {
            useAiSyncedBlend = false;
            if (manualPath is not null && (audio.PreferredSource == AccompanimentSourceKind.ManualLocal || audio.PreferredSource == AccompanimentSourceKind.Auto))
            {
                externalPath = manualPath;
                sourceKind = AccompanimentSourceKind.ManualLocal;
            }
            else if (autoPath is not null && (audio.PreferredSource == AccompanimentSourceKind.AutoLocal || audio.PreferredSource == AccompanimentSourceKind.Auto))
            {
                externalPath = autoPath;
                sourceKind = AccompanimentSourceKind.AutoLocal;
            }
            else if (aiHit is not null && (audio.PreferredSource == AccompanimentSourceKind.AiCache || audio.PreferredSource == AccompanimentSourceKind.Auto))
            {
                useAiSyncedBlend = true;
                externalPath = aiHit.FilePath;
                sourceKind = AccompanimentSourceKind.AiCache;
            }
            else if (hasMultiTrack && (audio.PreferredSource == AccompanimentSourceKind.AudioTrack || audio.PreferredSource == AccompanimentSourceKind.Auto))
            {
                targetTrack = accompTrack;
                sourceKind = AccompanimentSourceKind.AudioTrack;
            }
            else if (singing.Playback.ChannelMode != StereoChannelMode.Stereo)
            {
                targetChannel = singing.Playback.ChannelMode;
                sourceKind = AccompanimentSourceKind.Channel;
            }
            else if (audio.PreferredChannelMode != StereoChannelMode.Stereo)
            {
                targetChannel = audio.PreferredChannelMode;
                sourceKind = AccompanimentSourceKind.Channel;
            }
        }
        else if (aiHit is not null && audio.PreferredSource is AccompanimentSourceKind.AiCache or AccompanimentSourceKind.Auto && manualPath is null && autoPath is null)
        {
            // Keep AI dual-stem pipeline mounted on Original so 0 ms switching back stays instant.
            useAiSyncedBlend = true;
            externalPath = aiHit.FilePath;
        }
        else
        {
            useAiSyncedBlend = false;
        }

        if (targetTrack >= 0)
        {
            singing.Playback.SetAudioConfiguration(
                trackIndex: targetTrack,
                channelMode: targetChannel,
                accompanimentMode: mode,
                externalInstrumentalPath: externalPath,
                updateExternalPath: true,
                isAiSyncedBlend: useAiSyncedBlend);
        }

        if (!viewModel.ReadOnly)
        {
            await viewModel.SaveSongAudioPreferencesAsync(song.Id, prev => prev with
            {
                PreferredSource = sourceKind,
                RememberedAccompanimentOn = wantAccomp,
                PreferredAccompanimentTier = wantAccomp ? mode : prev.PreferredAccompanimentTier
            });
        }
        UpdateSingingAudioDrawer();
    }

    private void OnDrawerGenerateAiAccompanimentRequested(bool forceRegenerate)
    {
        if (closed || singing.CurrentSong is not { } song) return;
        RequestSongAiSeparation(song, forceRegenerate);
        UpdateSingingAudioDrawer();
    }

    private void OnDrawerCancelAiAccompanimentRequested()
    {
        if (closed || singing.CurrentSong is not { } song) return;
        CancelSongAiSeparation(song.Id);
        UpdateSingingAudioDrawer();
    }

    private async void OnDrawerSwitchToAiAccompanimentRequested()
    {
        if (closed || singing.CurrentSong is not { } song || !singing.Ready || singing.Playback.IsUsingCompatibilityFallback) return;
        var aiHit = LookupSongAiCache(song);
        if (aiHit is null) return;

        SongAudioPreferences audio = viewModel.GetSongDetails(song.Id).Audio ?? new();
        var (_, _, _, origTrack, _, _) = ResolveSongAudioResources(song, audio);
        AccompanimentMode tier = audio.PreferredAccompanimentTier is AccompanimentMode.GuideVocal25
            ? AccompanimentMode.GuideVocal25
            : AccompanimentMode.Accompaniment;
        sessionPreferAccompaniment = true;

        singing.Playback.SetAudioConfiguration(
            trackIndex: origTrack >= 0 ? origTrack : null,
            channelMode: StereoChannelMode.Stereo,
            accompanimentMode: tier,
            externalInstrumentalPath: aiHit.FilePath,
            updateExternalPath: true,
            isAiSyncedBlend: true);

        if (!viewModel.ReadOnly)
        {
            await viewModel.SaveSongAudioPreferencesAsync(song.Id, prev => prev with
            {
                PreferredSource = AccompanimentSourceKind.AiCache,
                RememberedAccompanimentOn = true,
                PreferredAccompanimentTier = tier
            });
        }
        UpdateSingingAudioDrawer();
    }

    private async void OnDrawerAudioTrackChanged(int streamIndex)
    {
        if (closed || singing.CurrentSong is not { } song || !singing.Ready || singing.Playback.IsUsingCompatibilityFallback) return;

        bool isAccomp = singing.Playback.AccompanimentMode != AccompanimentMode.Original;
        singing.Playback.SetAudioConfiguration(
            trackIndex: streamIndex,
            channelMode: StereoChannelMode.Stereo,
            accompanimentMode: isAccomp ? AccompanimentMode.Accompaniment : AccompanimentMode.Original,
            externalInstrumentalPath: null,
            updateExternalPath: true);

        if (!viewModel.ReadOnly)
        {
            await viewModel.SaveSongAudioPreferencesAsync(song.Id, prev => isAccomp
                ? prev with { PreferredAccompanimentTrackIndex = streamIndex, PreferredSource = AccompanimentSourceKind.AudioTrack, RememberedAccompanimentOn = true }
                : prev with { PreferredOriginalTrackIndex = streamIndex });
        }
        UpdateSingingAudioDrawer();
    }

    private async void OnDrawerChannelModeChanged(StereoChannelMode chMode)
    {
        if (closed || singing.CurrentSong is not { } song || !singing.Ready || singing.Playback.IsUsingCompatibilityFallback) return;

        bool isAccomp = chMode != StereoChannelMode.Stereo;
        sessionPreferAccompaniment = isAccomp;
        singing.Playback.SetAudioConfiguration(
            channelMode: chMode,
            accompanimentMode: isAccomp ? AccompanimentMode.Accompaniment : AccompanimentMode.Original,
            externalInstrumentalPath: null,
            updateExternalPath: true);

        if (!viewModel.ReadOnly)
        {
            await viewModel.SaveSongAudioPreferencesAsync(song.Id, prev => prev with
            {
                PreferredChannelMode = chMode,
                PreferredSource = isAccomp ? AccompanimentSourceKind.Channel : AccompanimentSourceKind.Auto,
                RememberedAccompanimentOn = isAccomp
            });
        }
        UpdateSingingAudioDrawer();
    }

    private async void OnDrawerKeyShiftChanged(int semitones)
    {
        if (closed || singing.CurrentSong is not { } song || !singing.Ready || singing.Playback.IsUsingCompatibilityFallback) return;
        int clamped = Math.Clamp(semitones, PitchShiftProcessor.MinSemitones, PitchShiftProcessor.MaxSemitones);
        singing.Playback.SetKeyShift(clamped);

        if (!viewModel.ReadOnly)
        {
            SongAudioPreferences audio = viewModel.GetSongDetails(song.Id).Audio ?? new();
            if (audio.RememberKeyShift)
                await viewModel.SaveSongAudioPreferencesAsync(song.Id, prev => prev with { SavedSemitones = clamped });
        }
        UpdateSingingAudioDrawer();
    }

    private async void OnDrawerRememberKeyShiftChanged(bool remember)
    {
        if (closed || singing.CurrentSong is not { } song || !singing.Ready || viewModel.ReadOnly) return;
        int currentSemitones = singing.Playback.KeyShiftSemitones;
        await viewModel.SaveSongAudioPreferencesAsync(song.Id, prev => prev with
        {
            RememberKeyShift = remember,
            SavedSemitones = remember ? currentSemitones : 0
        });
        UpdateSingingAudioDrawer();
    }

    private async void OnDrawerAssociateInstrumentalRequested()
    {
        if (closed || singing.CurrentSong is not { } song) return;
        await AssociateLocalInstrumentalAsync(song.Id);
    }

    private async void OnDrawerClearInstrumentalRequested()
    {
        if (closed || singing.CurrentSong is not { } song) return;
        await ClearLocalInstrumentalAsync(song.Id);
    }

    private void OnSongAudioPreferencesMutated(string songId, bool enableAccompaniment, string? externalPath)
    {
        if (closed) return;
        RefreshQueueAccompanimentStates(songId);
        if (singing is null || !singing.Ready || singing.CurrentSong is not { } active) return;
        var targetSong = viewModel.FindSong(songId)?.Song;
        var activeSong = viewModel.FindSong(active.Id)?.Song;
        if (targetSong is null || activeSong is null || !string.Equals(targetSong.Id, activeSong.Id, StringComparison.Ordinal))
            return;

        if (!singing.Playback.IsUsingCompatibilityFallback)
        {
            if (enableAccompaniment) sessionPreferAccompaniment = true;
            singing.Playback.SetAudioConfiguration(
                channelMode: StereoChannelMode.Stereo,
                accompanimentMode: enableAccompaniment ? AccompanimentMode.Accompaniment : AccompanimentMode.Original,
                externalInstrumentalPath: externalPath,
                updateExternalPath: true);
        }
        UpdateSingingAudioDrawer();
    }
}
