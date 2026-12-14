using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Windowing;
using Vesper.Core;
using Windows.Foundation;
using Windows.System;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private readonly ObservableCollection<QueueSongItem> queueRows = [];
    private readonly Dictionary<string, bool> queueSongLiveAvailability = new(StringComparer.Ordinal);
    private QueueSongItem? currentQueueRow;
    private readonly Stack<QueueRemoval> queueUndo = [];
    private readonly DispatcherTimer queueUndoTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer queueAdditionTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly DispatcherTimer queueAvailabilityTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private bool singingPanelOpen, queuePanelOpen, singingPanelPinned, queueAvailabilityBusy, queueCloseApproved, queueClosing;
    private int queueAvailabilityRevision;
    private double queueScrollOffset;
    private readonly HashSet<TextBlock> queueScrollingTitles = [];

    private void InitializeQueuePresentation(ShellPreferences preferences)
    {
        LinkRightPanelsSwitch.IsOn = preferences.RightPanelsLinked;
        singingPanelPinned = preferences.PinSingingCard;
        UpdateRightSidebarFixedHeights();
        InitializeQueueRailPeek();
        InitializeRightPanelFades();
        QueueSongs.ItemsSource = queueRows;
        QueueSongs.ContainerContentChanging += OnQueueContainerChanging;
        HomeSections.ConfigureQueue(queueRows, (DataTemplate)Root.Resources["QueueRowTemplate"], (Style)Root.Resources["SongRowStyle"]);
        HomeSections.QueueList.ContainerContentChanging += OnQueueContainerChanging;
        HomeSections.QueueList.PointerMoved += OnQueueDragPointerMoved;
        HomeSections.QueueList.PointerReleased += OnQueueDragPointerReleased;
        HomeSections.QueueList.PointerCanceled += OnQueueDragPointerCanceled;
        HomeSections.QueueList.PointerCaptureLost += OnQueueDragPointerCaptureLost;
        viewModel.Queue.Pending.CollectionChanged += OnQueueCollectionChanged;
        viewModel.Queue.PropertyChanged += OnQueueStateChanged;
        viewModel.PropertyChanged += OnQueueLibraryChanged;
        SeparationStateChanged += OnQueueSeparationStateChanged;
        queueUndoTimer.Tick += (_, _) =>
        {
            queueUndoTimer.Stop();
            queueUndo.Clear();
            QueueUndoToast.Visibility = Visibility.Collapsed;
            UpdateSingingQueueDrawer();
        };
        queueAdditionTimer.Tick += (_, _) => { queueAdditionTimer.Stop(); QueueAdditionToast.Visibility = Visibility.Collapsed; };
        queueAvailabilityTimer.Tick += async (_, _) => await CheckQueueAvailabilityAsync();
        InitializeQueueDrag();
        Root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnQueueRootKeyDown), true);
        AppWindow.Closing += OnQueueWindowClosing;
        RefreshQueuePresentation();
    }

    private void OnQueueContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer.ContentTemplateRoot is FrameworkElement row)
        {
            if (row.FindName("QueueTitleViewport") is Grid titleHost) ResetQueueTitle(titleHost);
            ResetRowCoverAnimation(row);
            if (args.InRecycleQueue && row.DataContext is QueueSongItem recycled)
            {
                recycled.ShowActions(false); recycled.SetFocused(false);
                if (row is SongRowSurface surface)
                {
                    surface.SetHovered(false);
                    surface.ClearAccompanimentVisual();
                }
            }
            else
            {
                row.DataContext = args.Item;
                if (args.Item is QueueSongItem item)
                {
                    PrepareQueueRowSurface(row, item);
                    if (item.Song is { } qSong) LoadQueueRowThumbnail(qSong);
                }
            }
        }
        else if (!args.InRecycleQueue && args.Phase == 0) args.RegisterUpdateCallback(1, OnQueueContainerChanging);
        if (args.ItemContainer is ListViewItem container) SyncQueueDragContainer(container);
    }

    private async void OnQueueWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        ResetQueueRailHint();
        if (queueCloseApproved) return;
        if (!trayExitRequested && trayInitialized && CloseToTraySwitch.IsOn && !IsIsolatedUiCheck())
        {
            args.Cancel = true;
            HideToTray();
            return;
        }
        args.Cancel = true;
        if (queueClosing) return;
        queueClosing = true;
        Root.IsHitTestVisible = false;
        CloseLibraryEnrichment();
        await viewModel.FlushBackgroundMetadataAsync();
        bool saved = await viewModel.FlushQueueAsync();
        Root.IsHitTestVisible = true;
        queueClosing = false;
        if (saved) { queueCloseApproved = true; Close(); }
        else StartLibraryEnrichment();
    }

    private void CloseQueuePresentation()
    {
        CancelQueueDrag(false);
        StopQueueSidebarTransition();
        StopQueueLayoutTransition();
        ResetRailPreviews();
        CloseQueueRailPeek();
        queueUndoTimer.Stop(); queueAdditionTimer.Stop(); queueAvailabilityTimer.Stop(); queueDragTimer.Stop();
        viewModel.Queue.Pending.CollectionChanged -= OnQueueCollectionChanged;
        viewModel.Queue.PropertyChanged -= OnQueueStateChanged;
        viewModel.PropertyChanged -= OnQueueLibraryChanged;
        SeparationStateChanged -= OnQueueSeparationStateChanged;
        HomeSections.QueueList.ContainerContentChanging -= OnQueueContainerChanging;
        HomeSections.QueueList.PointerMoved -= OnQueueDragPointerMoved;
        HomeSections.QueueList.PointerReleased -= OnQueueDragPointerReleased;
        HomeSections.QueueList.PointerCanceled -= OnQueueDragPointerCanceled;
        HomeSections.QueueList.PointerCaptureLost -= OnQueueDragPointerCaptureLost;
        AppWindow.Closing -= OnQueueWindowClosing;
        foreach (var row in queueRows) row.Dispose();
        currentQueueRow?.Dispose();
        queueScrollingTitles.Clear();
    }

    private void OnQueueSeparationStateChanged(string? songId)
    {
        if (!closed) RefreshQueueAccompanimentStates(songId);
    }

    private void OnQueuePreSeparateAllClicked(object sender, RoutedEventArgs args)
    {
        if (!closed) _ = PreSeparateAllPendingAsync();
    }

    private void OnQueueCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    { CancelQueueDrag(false); RefreshQueuePresentation(); }
    private void OnQueueStateChanged(object? sender, PropertyChangedEventArgs args)
    { CancelQueueDrag(false); RefreshQueuePresentation(); }
    private void OnQueueLibraryChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MainViewModel.LibraryHero))
        {
            queueSongLiveAvailability.Clear();
            RefreshQueuePresentation();
            RefreshSinging();
        }
        else if (args.PropertyName == nameof(MainViewModel.HideUnavailable))
        {
            RefreshQueuePresentation(triggerAvailabilityCheck: false);
            RefreshSinging();
        }
        if (args.PropertyName == nameof(MainViewModel.Problem))
        {
            QueueSaveWarning.IsOpen = viewModel.Problem.StartsWith("待播队列保存失败", StringComparison.Ordinal);
            QueueSaveWarning.Message = viewModel.Problem;
        }
    }

    private bool IsQueueEntryAvailable(QueueEntry entry, LibrarySongItem? song)
    {
        if (song is null) return false;
        if (queueSongLiveAvailability.TryGetValue(entry.SongId, out bool live)) return live;
        return song.IsAvailable;
    }

    private List<QueueEntry> GetVisiblePendingEntries()
    {
        var pending = viewModel.Queue.Pending;
        if (!viewModel.HideUnavailable) return [.. pending];
        var visible = new List<QueueEntry>(pending.Count);
        foreach (var entry in pending)
        {
            if (IsQueueEntryAvailable(entry, viewModel.FindSong(entry.SongId)))
                visible.Add(entry);
        }
        return visible;
    }

    private int VisiblePendingCount => queueRows.Count;
    private int HiddenUnavailablePendingCount => Math.Max(0, viewModel.Queue.Pending.Count - queueRows.Count);

    private bool IsHomePageActive =>
        !closed
        && !singingVisible
        && HomePage.IsLoaded
        && (ContentFrame.Content as ShellPage)?.PageKey == "首页";

    internal void SyncQueueAvailabilityTimer()
    {
        bool shouldRun = !closed
            && !IsIsolatedUiCheck()
            && windowActive
            && !IsWindowMinimizedOrHidden
            && viewModel.Queue.Pending.Count + (viewModel.Queue.Current is not null ? 1 : 0) > 0
            && (queuePanelOpen || IsHomePageActive || singingVisible);
        if (shouldRun && !queueAvailabilityTimer.IsEnabled)
        {
            queueAvailabilityTimer.Start();
            _ = CheckQueueAvailabilityAsync();
        }
        else if (!shouldRun && queueAvailabilityTimer.IsEnabled)
        {
            queueAvailabilityTimer.Stop();
        }
    }

    private void RefreshQueuePresentation(bool triggerAvailabilityCheck = true)
    {
        if (closed) return;
        if (queueDragActive) CancelQueueDrag(false);
        queueAvailabilityRevision++;
        var allPending = viewModel.Queue.Pending;
        var visiblePending = GetVisiblePendingEntries();
        int hiddenCount = Math.Max(0, allPending.Count - visiblePending.Count);
        var ids = visiblePending.Select(entry => entry.Id).ToHashSet();
        for (int i = queueRows.Count - 1; i >= 0; i--)
            if (!ids.Contains(queueRows[i].Entry.Id)) { queueRows[i].Dispose(); queueRows.RemoveAt(i); }
        for (int i = 0; i < visiblePending.Count; i++)
        {
            var entry = visiblePending[i];
            var songItem = viewModel.FindSong(entry.SongId);
            var item = queueRows.FirstOrDefault(row => row.Entry.Id == entry.Id);
            if (item is null) { item = new(entry); queueRows.Insert(i, item); }
            else if (queueRows.IndexOf(item) != i) queueRows.Move(queueRows.IndexOf(item), i);
            item.Update(entry, songItem, i + 1);
            bool available = IsQueueEntryAvailable(entry, songItem);
            item.SetAvailable(available);
            item.SetAccompanimentState(ResolveQueueSongAccompanimentState(songItem?.Song, available));
        }
        if (viewModel.Queue.Current is { } current)
        {
            var currentSongItem = viewModel.FindSong(current.SongId);
            if (currentQueueRow?.Entry.Id != current.Id) { currentQueueRow?.Dispose(); currentQueueRow = new(current); QueueCurrentContent.Content = currentQueueRow; }
            currentQueueRow.Update(current, currentSongItem, 0);
            bool currentAvailable = IsQueueEntryAvailable(current, currentSongItem);
            currentQueueRow.SetAvailable(currentAvailable);
            currentQueueRow.SetAccompanimentState(ResolveQueueSongAccompanimentState(currentSongItem?.Song, currentAvailable));
            if (currentQueueRow.Song is { } currentSong) LoadQueueRowThumbnail(currentSong);
        }
        else { currentQueueRow?.Dispose(); currentQueueRow = null; QueueCurrentContent.Content = null; }
        QueueCurrentArea.Visibility = currentQueueRow is null ? Visibility.Collapsed : Visibility.Visible;
        QueueCurrentState.Text = SingingSeparationWaitPolicy.BuildQueueCurrentStateLabel(
            viewModel.Queue.State,
            singing?.SeparationWaitStatus ?? SeparationWaitStatus.None);
        QueueHeadingCount.Text = visiblePending.Count.ToString();
        UpdateQueueToggle();
        QueueEmpty.Visibility = visiblePending.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (visiblePending.Count == 0 && hiddenCount > 0)
        {
            QueueEmptyTitle.Text = currentQueueRow is null ? "暂无可用待播" : "暂无后续可用歌曲";
            QueueEmptyHint.Text = $"已隐藏 {hiddenCount} 首不可用歌曲，重连磁盘后自动恢复";
        }
        else
        {
            QueueEmptyTitle.Text = currentQueueRow is null ? "暂无待播" : "暂无后续歌曲";
            QueueEmptyHint.Text = "点击歌曲旁的 ＋ 点歌";
        }
        HomeSections.UpdateQueueChrome(currentQueueRow, QueueCurrentState.Text, visiblePending.Count, hiddenCount);
        UpdateQueuePreSeparationHeaderUi();
        SyncQueueAvailabilityTimer();
        if (triggerAvailabilityCheck && (queuePanelOpen || IsHomePageActive || singingVisible))
            _ = CheckQueueAvailabilityAsync();
        ScheduleQueueRowSurfaceRefresh();
    }

    private void RefreshQueueCurrentStateText()
    {
        if (closed || QueueCurrentState is null) return;
        string stateText = SingingSeparationWaitPolicy.BuildQueueCurrentStateLabel(
            viewModel.Queue.State,
            singing?.SeparationWaitStatus ?? SeparationWaitStatus.None);
        if (!string.Equals(QueueCurrentState.Text, stateText, StringComparison.Ordinal))
        {
            QueueCurrentState.Text = stateText;
            var visiblePending = GetVisiblePendingEntries();
            int hiddenCount = Math.Max(0, viewModel.Queue.Pending.Count - visiblePending.Count);
            HomeSections.UpdateQueueChrome(currentQueueRow, stateText, visiblePending.Count, hiddenCount);
        }
    }

    private async Task CheckQueueAvailabilityAsync()
    {
        if (closed || queueAvailabilityBusy) return;
        queueAvailabilityBusy = true;
        int revision = queueAvailabilityRevision;

        var uniqueSongSources = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var entry in viewModel.Queue.Pending)
        {
            if (uniqueSongSources.ContainsKey(entry.SongId)) continue;
            uniqueSongSources[entry.SongId] = viewModel.FindSong(entry.SongId)?.Song.Sources.ToArray() ?? [];
        }
        if (viewModel.Queue.Current is { } currentEntry && !uniqueSongSources.ContainsKey(currentEntry.SongId))
            uniqueSongSources[currentEntry.SongId] = viewModel.FindSong(currentEntry.SongId)?.Song.Sources.ToArray() ?? [];

        if (uniqueSongSources.Count == 0)
        {
            queueAvailabilityBusy = false;
            return;
        }

        var snapshot = uniqueSongSources.Select(kvp => (SongId: kvp.Key, Sources: kvp.Value)).ToArray();
        try
        {
            bool[] available = await Task.Run(() => snapshot.Select(item => item.Sources.Any(File.Exists)).ToArray());
            if (closed || revision != queueAvailabilityRevision) return;

            bool anyChanged = false;
            for (int i = 0; i < snapshot.Length; i++)
            {
                string songId = snapshot[i].SongId;
                bool isAvail = available[i];
                bool prev = queueSongLiveAvailability.TryGetValue(songId, out bool cached)
                    ? cached
                    : (viewModel.FindSong(songId)?.IsAvailable ?? false);
                queueSongLiveAvailability[songId] = isAvail;
                if (prev != isAvail) anyChanged = true;
            }

            if (anyChanged)
            {
                if (viewModel.HideUnavailable)
                {
                    RefreshQueuePresentation(triggerAvailabilityCheck: false);
                }
                else
                {
                    foreach (var row in queueRows)
                    {
                        bool avail = IsQueueEntryAvailable(row.Entry, row.Song);
                        row.SetAvailable(avail);
                        row.SetAccompanimentState(ResolveQueueSongAccompanimentState(row.Song?.Song, avail));
                    }
                    if (currentQueueRow is not null)
                    {
                        bool curAvail = IsQueueEntryAvailable(currentQueueRow.Entry, currentQueueRow.Song);
                        currentQueueRow.SetAvailable(curAvail);
                        currentQueueRow.SetAccompanimentState(ResolveQueueSongAccompanimentState(currentQueueRow.Song?.Song, curAvail));
                    }
                    RefreshQueueAccompanimentStates(null);
                }
                RefreshSinging();
            }
            else
            {
                foreach (var row in queueRows)
                    row.SetAvailable(IsQueueEntryAvailable(row.Entry, row.Song));
                if (currentQueueRow is not null)
                    currentQueueRow.SetAvailable(IsQueueEntryAvailable(currentQueueRow.Entry, currentQueueRow.Song));
            }
        }
        finally { queueAvailabilityBusy = false; }
    }

    private void OnRightPanelModeChanged(object sender, RoutedEventArgs args)
    {
        if (ready) SavePreferences();
    }

    private void OnSingingPinToggle(object sender, RoutedEventArgs args)
    {
        singingPanelPinned = !singingPanelPinned;
        RefreshRightPanelCollapseButtons();
        SavePreferences();
    }

    private void OnSingingRailToggle(object sender, RoutedEventArgs args)
    {
        bool open = !singingPanelOpen;
        if (!open && singingPanelPinned)
        {
            singingPanelPinned = false;
            SavePreferences();
        }
        SetRightPanelsOpen(open, LinkRightPanelsSwitch.IsOn ? open : queuePanelOpen);
    }
    private void OnQueueToggle(object sender, RoutedEventArgs args)
    {
        bool open = !queuePanelOpen;
        bool nextSinging = LinkRightPanelsSwitch.IsOn ? (open || singingPanelPinned) : singingPanelOpen;
        SetRightPanelsOpen(nextSinging, open);
    }
    private void OnQueueRootKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || singingExitPrompt) return;
        if (singingVisible)
        {
            singingView.TryHandleWindowKeyDown(args);
            return;
        }
        if (capturingSettingsShortcutAction is not null) return;
        if (args.Key != VirtualKey.Escape) return;
        if (CancelQueueDrag()) { args.Handled = true; return; }
        if (queuePanelOpen || (singingPanelOpen && !singingPanelPinned)) { CloseRightPanels(); args.Handled = true; }
    }
    private double QueueCardGutter => QueueShell.Margin.Left + QueueShell.Margin.Right;
    private double QueueSidebarWidth => QueueRailHost.Width + QueueShellChrome.BorderThickness.Left + QueueShellChrome.BorderThickness.Right;
    private double QueueCardWidth => Math.Clamp(BrowserCards.ActualWidth - 320 - QueueCardGutter - QueueShellChrome.BorderThickness.Left - QueueShellChrome.BorderThickness.Right, 230, 400);

    private void UpdateQueueToggle()
    {
        SingingRailHost.Visibility = singingPanelOpen ? Visibility.Collapsed : Visibility.Visible;
        QueueRailHost.Visibility = queuePanelOpen ? Visibility.Collapsed : Visibility.Visible;
        if (singingPanelOpen) singingRailPreview = false;
        if (queuePanelOpen) queueRailPreview = false;
        UpdateQueueRailIdleHints();
        RefreshRightPanelCollapseButtons();
        UpdateSingingPreviewFluidActive();
        ToolTipService.SetToolTip(QueueOpenButton, HiddenUnavailablePendingCount > 0
            ? $"待播 · {VisiblePendingCount}（已隐藏 {HiddenUnavailablePendingCount} 首不可用）"
            : $"待播 · {VisiblePendingCount}");
    }

    private void OnQueueRowLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: QueueSongItem row } element) return;
        PrepareQueueRowSurface(element, row);
        if (row.Song is { } song) LoadQueueRowThumbnail(song);
    }
    private void OnQueueRowEntered(object sender, PointerRoutedEventArgs args) { if (sender is FrameworkElement { DataContext: QueueSongItem row }) row.ShowActions(true); }
    private void OnQueueRowExited(object sender, PointerRoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: QueueSongItem row } element) return;
        var point = args.GetCurrentPoint(element).Position;
        if (point.X < 0 || point.Y < 0 || point.X > element.ActualWidth || point.Y > element.ActualHeight) row.ShowActions(false);
    }
    private void OnQueueRowFocused(object sender, RoutedEventArgs args) { if (sender is FrameworkElement { DataContext: QueueSongItem row }) row.SetFocused(true); }
    private void OnQueueRowUnfocused(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: QueueSongItem row } element) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closed) return;
            bool inside = false;
            for (DependencyObject? focus = FocusManager.GetFocusedElement(Root.XamlRoot) as DependencyObject; focus is not null; focus = VisualTreeHelper.GetParent(focus))
                if (ReferenceEquals(focus, element)) { inside = true; break; }
            row.SetFocused(inside);
        });
    }
    private void OnQueueOpenDetails(object sender, RoutedEventArgs args) { if (sender is FrameworkElement { DataContext: QueueSongItem row }) OpenQueuedDetails(row); }
    private void OnQueueTitleTapped(object sender, TappedRoutedEventArgs args) { if (sender is FrameworkElement { DataContext: QueueSongItem row }) OpenQueuedDetails(row); args.Handled = true; }
    private void OpenQueuedDetails(QueueSongItem row)
    {
        if (row.Song is null) return;
        CloseRightPanels();
        NavigateShell(new ShellNavigationRequest("歌曲详情:" + row.Song.Song.Id, this, row.Song.Song.Id));
    }
    private void OnQueueRemove(object sender, RoutedEventArgs args) { if (sender is FrameworkElement { DataContext: QueueSongItem row }) RemoveQueued(row); }
    private void RemoveQueued(QueueSongItem row) => RemovePendingEntry(row.Entry.Id);

    internal void RemovePendingEntry(Guid entryId)
    {
        if (viewModel.Queue.RemovePending(entryId) is not { } removal) return;
        queueUndo.Push(removal); QueueUndoToast.Visibility = Visibility.Visible;
        queueUndoTimer.Stop(); queueUndoTimer.Start();
        UpdateSingingQueueDrawer();
    }
    private void OnQueueUndo(object sender, RoutedEventArgs args) => UndoQueueRemoval();

    internal void UndoQueueRemoval()
    {
        if (queueUndo.TryPop(out var removal))
        {
            string songId = viewModel.FindSong(removal.Entry.SongId)?.Song.Id ?? removal.Entry.SongId;
            viewModel.Queue.RestorePending(removal with { Entry = removal.Entry with { SongId = songId } });
        }
        queueUndoTimer.Stop();
        if (queueUndo.Count == 0) QueueUndoToast.Visibility = Visibility.Collapsed; else queueUndoTimer.Start();
        UpdateSingingQueueDrawer();
    }
    private void OnQueueContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: QueueSongItem { IsPending: true } row } element) return;
        var menu = new MenuFlyout();
        var insert = new MenuFlyoutItem { Text = "插播", Icon = new FontIcon { Glyph = "\uE74A" }, IsEnabled = row.IsAvailable && row.Position > 1 };
        insert.Click += (_, _) => viewModel.Queue.InsertNext(row.Entry.Id);
        menu.Items.Add(insert);

        var sepState = row.AccompanimentState;
        if (sepState.IsSeparating)
        {
            var cancelSep = new MenuFlyoutItem { Text = "取消分离", Icon = new FontIcon { Glyph = "\uE711" } };
            cancelSep.Click += (_, _) => CancelSongAiSeparation(row.Entry.SongId);
            menu.Items.Add(cancelSep);
        }
        else if (sepState.CanRegenerateWithCurrentModel)
        {
            var regen = new MenuFlyoutItem
            {
                Text = "用当前模型重新分离",
                Icon = new FontIcon { Glyph = "\uE945" },
                IsEnabled = row.IsAvailable && !viewModel.ReadOnly && row.Song is not null
            };
            regen.Click += (_, _) => { if (row.Song is { } s) RequestQueueSongPreSeparation(s.Song, forceRegenerate: true); };
            menu.Items.Add(regen);
        }
        else if (sepState.IsReady)
        {
            var readyItem = new MenuFlyoutItem
            {
                Text = sepState.TooltipText ?? "伴奏已就绪",
                Icon = new FontIcon { Glyph = "\uE73E" },
                IsEnabled = false
            };
            menu.Items.Add(readyItem);
        }
        else
        {
            var preSep = new MenuFlyoutItem
            {
                Text = "预分离伴奏",
                Icon = new FontIcon { Glyph = "\uE945" },
                IsEnabled = row.IsAvailable && !viewModel.ReadOnly && row.Song is not null
            };
            preSep.Click += (_, _) => { if (row.Song is { } s) RequestQueueSongPreSeparation(s.Song, forceRegenerate: false); };
            menu.Items.Add(preSep);
        }

        menu.Items.Add(new MenuFlyoutSeparator());
        var remove = new MenuFlyoutItem { Text = "移除", Icon = new FontIcon { Glyph = "\uE738" } };
        remove.Click += (_, _) => RemoveQueued(row);
        menu.Items.Add(remove);
        if (args.TryGetPosition(element, out var point)) menu.ShowAt(element, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = point });
        else menu.ShowAt(element);
        args.Handled = true;
    }

    private void OnQueueTitleEntered(object sender, PointerRoutedEventArgs args)
    {
        if (sender is Grid host) StartQueueTitleMarquee(host);
    }
    private void StartQueueTitleMarquee(Grid host)
    {
        if (host.Children.OfType<TextBlock>().FirstOrDefault() is not { } title) return;
        var measure = new TextBlock { Text = title.Text, FontFamily = title.FontFamily, FontSize = title.FontSize, FontWeight = title.FontWeight };
        measure.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double overflow = measure.DesiredSize.Width - host.ActualWidth;
        if (overflow <= 1) return;
        host.Clip = new RectangleGeometry { Rect = new Rect(0, 0, host.ActualWidth, host.ActualHeight) };
        title.Width = measure.DesiredSize.Width; title.TextTrimming = TextTrimming.None;
        ElementCompositionPreview.SetIsTranslationEnabled(title, true);
        var visual = ElementCompositionPreview.GetElementVisual(title);
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        var animation = visual.Compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(0, 0); animation.InsertKeyFrame(.15f, 0); animation.InsertKeyFrame(.85f, (float)-overflow); animation.InsertKeyFrame(1, (float)-overflow);
        animation.Duration = TimeSpan.FromSeconds(Math.Max(3, overflow / 30 + 1.5)); animation.IterationBehavior = AnimationIterationBehavior.Forever;
        visual.StartAnimation("Translation.X", animation);
        queueScrollingTitles.Add(title);
    }
    private void OnQueueTitleExited(object sender, PointerRoutedEventArgs args)
    {
        if (sender is Grid host) ResetQueueTitle(host);
    }
    private void ResetQueueTitle(Grid host)
    {
        if (host.Children.OfType<TextBlock>().FirstOrDefault() is not { } title) return;
        // Translation is an opt-in property, not a native Visual property. A newly
        // realized row has no title animation to stop; stopping that path can fail fast.
        if (queueScrollingTitles.Remove(title) && !closed)
        {
            var visual = ElementCompositionPreview.GetElementVisual(title);
            visual.StopAnimation("Translation.X"); visual.Properties.InsertVector3("Translation", Vector3.Zero);
        }
        title.ClearValue(FrameworkElement.WidthProperty); title.TextTrimming = TextTrimming.CharacterEllipsis; host.Clip = null;
    }

    private void OnQueueRowUnloaded(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement row)
        {
            ResetRowCoverAnimation(row);
            if (row.FindName("QueueTitleViewport") is Grid host) ResetQueueTitle(host);
        }
    }

    private void ShowQueueAdded(LibrarySongItem song, FrameworkElement? origin)
    {
        int displayPos = Math.Max(1, VisiblePendingCount);
        QueueAdditionMessage.Text = $"已加入待播 · 第 {displayPos} 位 · {song.Title}";
        QueueAdditionToast.Visibility = Visibility.Visible; queueAdditionTimer.Stop(); queueAdditionTimer.Start();
        if (!queueSidebarVisible || queueSidebarAnimating || Root.XamlRoot is null || QueueShell.ActualWidth <= 0) return;
        FrameworkElement targetElement = queuePanelOpen && QueueHeadingCount.ActualWidth > 0 ? QueueHeadingCount : QueueShell;
        Point start = (origin ?? PageArea).TransformToVisual(Root).TransformPoint(new Point((origin ?? PageArea).ActualWidth / 2, (origin ?? PageArea).ActualHeight / 2));
        Point end = targetElement.TransformToVisual(Root).TransformPoint(new Point(targetElement.ActualWidth / 2, targetElement.ActualHeight / 2));
        var note = new TextBlock { Text = "♪", FontSize = 24, Foreground = (Brush)Navigation.Resources["NavigationViewSelectionIndicatorForeground"] };
        Canvas.SetLeft(note, start.X); Canvas.SetTop(note, start.Y); QueueFlightLayer.Children.Add(note);
        ElementCompositionPreview.SetIsTranslationEnabled(note, true);
        var visual = ElementCompositionPreview.GetElementVisual(note); var compositor = visual.Compositor;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        var flight = compositor.CreateVector3KeyFrameAnimation();
        flight.InsertKeyFrame(0, Vector3.Zero); flight.InsertKeyFrame(.5f, new((float)(end.X - start.X) / 2, (float)(end.Y - start.Y) / 2 - 32, 0)); flight.InsertKeyFrame(1, new((float)(end.X - start.X), (float)(end.Y - start.Y), 0)); flight.Duration = TimeSpan.FromMilliseconds(360);
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        visual.StartAnimation("Translation", flight);
        batch.Completed += (_, _) =>
        {
            QueueFlightLayer.Children.Remove(note);
            if (closed) return;
            var receive = compositor.CreateVector3KeyFrameAnimation(); receive.Target = "Scale";
            receive.InsertKeyFrame(0, Vector3.One); receive.InsertKeyFrame(.5f, new(1.15f, 1.15f, 1)); receive.InsertKeyFrame(1, Vector3.One); receive.Duration = TimeSpan.FromMilliseconds(180);
            if (!queuePanelOpen) QueueToggleContent.StartAnimation(receive);
        };
        batch.End();
    }

    internal void TryFlushStateOnCrash()
    {
        if (!closed && canSave)
            viewModel.TryFlushOnCrash(TimeSpan.FromSeconds(2));
    }
}
