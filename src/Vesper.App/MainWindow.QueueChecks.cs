using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Vesper.Core;
using Windows.Foundation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Vesper.App;

public sealed partial class MainWindow
{
    // Opt-in regression for a native fail-fast. It never initializes or writes the user's library.
    private async Task RunQueueRuntimeChecksAsync(string outputPath)
    {
        var failures = new List<string>();
        int transitions = 0, idleTitleResets = 0, marqueeResets = 0, dragPreviewChecks = 0;
        int browserLayouts = 0, maxLayoutsPerTransition = 0;
        var contentChecks = new List<object>();
        BrowserCard.SizeChanged += (_, _) => browserLayouts++;
        string probe = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outputPath))!, $"queue-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            viewModel.HideUnavailable = false;
            ContentFrame.Navigate(typeof(ShellPage), new ShellNavigationRequest("曲库", this));
            await Task.Delay(320);
            for (int wait = 0; wait < 20 && queueSidebarAnimating; wait++) await Task.Delay(25);
            Root.UpdateLayout();
            if (!queueSidebarVisible || QueueSidebarSlot.Visibility != Visibility.Visible)
                failures.Add("Queue sidebar must settle visible on Library before queue checks.");
            Directory.CreateDirectory(Path.GetDirectoryName(probe)!);
            await File.WriteAllTextAsync(probe, "isolated queue source");
            for (int i = 0; i < 9; i++)
                viewModel.Queue.Add(new($"queue-check-{i}", i % 2 == 0 ? "普通标题" : string.Concat(Enumerable.Repeat("需要滚动展示的超长队列标题 ", 12)), [probe]));
            await Task.Delay(150);
            Grid? publicContent = null;
            for (DependencyObject? parent = VisualTreeHelper.GetParent(BrowserCards); parent is not null; parent = VisualTreeHelper.GetParent(parent))
                if (parent is Grid { Name: "ContentGrid" } grid) { publicContent = grid; break; }
            if (publicContent is null || !publicContent.BorderThickness.Equals(new Thickness(0))
                || publicContent.BorderBrush is SolidColorBrush { Color.A: > 0 } || publicContent.Background is SolidColorBrush { Color.A: > 0 })
                failures.Add("The navigation content parent must not draw a shared outline across both cards.");

            // Exercise default independent pull-out and upper-right singing card pinning before linked cycles.
            if (LinkRightPanelsSwitch.IsOn)
                failures.Add("Right panels must default to independent open mode.");
            double browserInitialWidth = BrowserCardHost.ActualWidth;
            OnSingingRailToggle(SingingOpenButton, new RoutedEventArgs());
            await Task.Delay(300); Root.UpdateLayout();
            if (!singingPanelOpen || queuePanelOpen || Grid.GetColumnSpan(BrowserCardHost) != 2
                || SingingShellChrome.Background is not AcrylicBrush
                || Math.Abs(BrowserCardHost.ActualWidth - browserInitialWidth) > .5)
                failures.Add("Independent singing open must float with frosted chrome over the browser edge without squeezing.");
            OnSingingPinToggle(SingingPinButton, new RoutedEventArgs());
            Root.UpdateLayout();
            if (!singingPanelPinned || SingingPinButton.Opacity < 0.8)
                failures.Add("Pinning the singing card must keep its pin indicator visible.");
            CloseRightPanels();
            await Task.Delay(300); Root.UpdateLayout();
            if (!singingPanelOpen || queuePanelOpen)
                failures.Add("Pinned singing card must remain open when page navigation or Escape closes right panels.");
            OnQueueToggle(QueueOpenButton, new RoutedEventArgs());
            await Task.Delay(300); Root.UpdateLayout();
            if (!singingPanelOpen || !queuePanelOpen || Grid.GetColumnSpan(BrowserCardHost) != 1
                || BrowserCardHost.ActualWidth >= browserInitialWidth - 100)
                failures.Add("Opening queue while singing card is pinned must switch cleanly to side-by-side squeeze mode.");
            OnQueueToggle(QueueCollapseButton, new RoutedEventArgs());
            await Task.Delay(300); Root.UpdateLayout();
            if (!singingPanelOpen || queuePanelOpen || !singingPanelPinned)
                failures.Add("Closing queue in independent mode must leave the pinned singing card open.");
            OnSingingRailToggle(SingingCollapseButton, new RoutedEventArgs());
            await Task.Delay(300); Root.UpdateLayout();
            if (singingPanelOpen || singingPanelPinned || queuePanelOpen)
                failures.Add("Collapsing the singing card explicitly must unpin and close it.");

            LinkRightPanelsSwitch.IsOn = true;
            for (int cycle = 0; cycle < 8; cycle++)
            {
                if (cycle == 0)
                {
                    if (SingingToggleChevron.Opacity != 0 || QueueToggleChevron.Opacity != 0
                        || SingingCardHost.Visibility != Visibility.Collapsed || QueueCardHost.Visibility != Visibility.Collapsed
                        || SingingIdleHint.Opacity < 0.35 || SingingIdleHint.Opacity > 0.75
                        || QueueIdleHint.Opacity < 0.35 || QueueIdleHint.Opacity > 0.85
                        || QueueIdleBadge.Visibility != Visibility.Visible || QueueIdleCount.Text != "9")
                        failures.Add($"Collapsed strips must show calm weak idle hints (singing={SingingIdleHint.Opacity:F2}, queue={QueueIdleHint.Opacity:F2}, badge={QueueIdleBadge.Visibility}/{QueueIdleCount.Text}) and keep chevrons hidden when idle.");
                    OnQueueRailEntered(QueueOpenButton, null!);
                    AnimateQueueRailContent(.92f);
                    await Task.Delay(240);
                    for (int wait = 0; wait < 15 && queuePreviewStoryboard is not null; wait++) await Task.Delay(20);
                    Root.UpdateLayout();
                    Point collapsedArrow = QueueToggleChevron.TransformToVisual(QueueShell).TransformPoint(new Point(QueueToggleChevron.ActualWidth / 2, QueueToggleChevron.ActualHeight / 2));
                    if (!QueueRailPreviewShown || QueueToggleChevron.Opacity != 1 || QueueIdleHint.Opacity != 0
                        || QueueCardHost.Visibility != Visibility.Visible || Math.Abs(QueueCardHost.ActualWidth - QueueRailHost.Width) > .5
                        || Math.Abs(QueueCardHost.Opacity - .5) > .05
                        || Math.Abs(collapsedArrow.Y - QueueShell.ActualHeight / 2) > 1 / Root.XamlRoot.RasterizationScale + .01)
                        failures.Add($"Hovering a collapsed strip must fade out idle hints, fade in the behind content and vertically centered '<' chevron (preview={QueueRailPreviewShown}, chevron={QueueToggleChevron.Opacity:F2}, idle={QueueIdleHint.Opacity:F2}, hostVis={QueueCardHost.Visibility}, hostW={QueueCardHost.ActualWidth:F2}/{QueueRailHost.Width:F2}, hostOp={QueueCardHost.Opacity:F2}, arrowY={collapsedArrow.Y:F2}/{QueueShell.ActualHeight / 2:F2}).");
                    OnQueueRailExited(QueueOpenButton, null!);
                }
                browserLayouts = 0;
                OnQueueToggle(QueueOpenButton, new RoutedEventArgs()); transitions++;
                if (cycle == 0)
                {
                    await Task.Delay(80);
                    if (QueueCardHost.ActualWidth <= QueueRailHost.Width || QueueCardHost.ActualWidth >= QueueCard.Width)
                        failures.Add("Queue reveal must pass through animated intermediate widths.");
                    await Task.Delay(220);
                }
                else await Task.Delay(300);
                Root.UpdateLayout();
                maxLayoutsPerTransition = Math.Max(maxLayoutsPerTransition, browserLayouts);
                if (!singingPanelOpen || !queuePanelOpen || SingingCardHost.ActualWidth < 100 || QueueCardHost.ActualWidth < 100)
                    failures.Add($"cycle {cycle}: right panels did not open together in linked mode.");
                contentChecks.Add(await CheckQueueVisibleContentAsync(failures, cycle, cycle is 0 or 4,
                    cycle == 0 ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outputPath))!, "queue-visible-content.png") : null));
                double seam = Core.ShellMetrics.Seam(Root.XamlRoot.RasterizationScale);
                if (Math.Abs(SingingShell.Margin.Left - seam) > .01 || Math.Abs(QueueShell.Margin.Left - seam) > .01 || QueueShell.Margin.Right != 0 || QueueShell.Margin.Top != 0 || QueueShell.Margin.Bottom != 0)
                    failures.Add("Right sidebar card spacing differs from the DPI-adjusted shell seam.");
                Point singingOrigin = SingingShell.TransformToVisual(BrowserCards).TransformPoint(default);
                Point queueOrigin = QueueShell.TransformToVisual(BrowserCards).TransformPoint(default);
                Point browserOrigin = BrowserCardHost.TransformToVisual(BrowserCards).TransformPoint(default);
                double verticalGap = queueOrigin.Y - (singingOrigin.Y + SingingShell.ActualHeight);
                double singingRootRight = SingingShell.TransformToVisual(Root)
                    .TransformBounds(new Rect(0, 0, SingingShell.ActualWidth, SingingShell.ActualHeight)).Right;
                if (Math.Abs(singingOrigin.Y - browserOrigin.Y) > .5
                    || Math.Abs(verticalGap - seam) > .6
                    || Math.Abs(SingingShell.ActualHeight + seam + QueueShell.ActualHeight - BrowserCardHost.ActualHeight) > .6
                    || Math.Abs(singingOrigin.X - browserOrigin.X - BrowserCardHost.ActualWidth - seam) > .5
                    || Math.Abs(queueOrigin.X - browserOrigin.X - BrowserCardHost.ActualWidth - seam) > .5
                    || Math.Abs(BrowserCards.ActualWidth - (singingOrigin.X + SingingShell.ActualWidth)) > .6
                    || Math.Abs(Root.ActualWidth - singingRootRight) > .6)
                    failures.Add($"The visible singing, queue and browser edges are not aligned: sy={singingOrigin.Y:F2}, by={browserOrigin.Y:F2}, vgap={verticalGap:F2}, sx={singingOrigin.X:F2}, bx={browserOrigin.X:F2}, bw={BrowserCardHost.ActualWidth:F2}, sw={SingingShell.ActualWidth:F2}, cardsW={BrowserCards.ActualWidth:F2}, right={singingRootRight:F2}/{Root.ActualWidth:F2}.");
                if (BrowserCardChrome.Visibility != Visibility.Visible
                    || !BrowserCardChrome.CornerRadius.Equals(new CornerRadius(8))
                    || !BrowserCardChrome.BorderThickness.Equals(new Thickness(1))
                    || !ReferenceEquals(SingingShellChrome.Style, QueueShellChrome.Style)
                    || SingingShellChrome.Shadow is not null || QueueShellChrome.Shadow is not null || QueueCard.Shadow is not null
                    || !SingingShellChrome.BorderThickness.Equals(new Thickness(1, 1, 0, 1))
                    || !QueueShellChrome.BorderThickness.Equals(new Thickness(1, 1, 0, 1))
                    || !SingingShellChrome.CornerRadius.Equals(new CornerRadius(8, 0, 0, 8)))
                    failures.Add("Right dock cards must use the open-right '[' border alongside the 8px rounded browser canvas chrome.");
                if (SingingRailHost.Visibility != Visibility.Collapsed || QueueRailHost.Visibility != Visibility.Collapsed
                    || SingingCollapseButton.Opacity != 0 || QueueCollapseButton.Opacity != 0)
                    failures.Add("Expanded panels must remove the left rail reserve and hide top-left collapse buttons when not hovered.");
                OnSingingShellEntered(SingingShell, null!);
                OnQueueShellEntered(QueueShell, null!);
                if (SingingCollapseButton.Opacity != 1 || QueueCollapseButton.Opacity != 1)
                    failures.Add("Hovering an expanded card must fade in its top-left collapse button.");
                OnSingingShellExited(SingingShell, null!);
                OnQueueShellExited(QueueShell, null!);
                var headingTitle = QueueHeading.Children.OfType<TextBlock>().First(tb => tb.Text == "List");
                Point titleCenter = headingTitle.TransformToVisual(QueueHeading).TransformPoint(new Point(headingTitle.ActualWidth / 2, headingTitle.ActualHeight / 2));
                if (Math.Abs(titleCenter.X - QueueHeading.ActualWidth / 2) > 1
                    || SingingPreviewStage.ActualWidth <= 100 || SingingStagePlayButton.ActualWidth != 56
                    || QueueSongs.Padding.Right != 12 || QueueHeading.Margin.Right != 12
                    || LibraryScrollRail.Width != 16 || FavoriteScrollRail.Width != 16)
                    failures.Add("Expanded cards must have centered queue heading, normal 12-unit side padding, singing preview stage and separate scrollbar space.");
                if (QueueSongs.ItemsPanelRoot is not ItemsStackPanel panel) throw new InvalidOperationException("Queue list did not realize its virtualizing panel.");
                int activeRows = 0;
                foreach (var container in panel.Children.OfType<ListViewItem>())
                {
                    int index = QueueSongs.IndexFromContainer(container);
                    if (index < 0)
                    {
                        // Recycle pools can retain a template and an unset value. They must
                        // never be returned as the active container for a pending item.
                        if (container.Content is QueueSongItem stale && ReferenceEquals(QueueSongs.ContainerFromItem(stale), container))
                            failures.Add("A recycled queue container is still mapped to an active item.");
                        continue;
                    }
                    activeRows++;
                    if (container.ContentTemplateRoot is not FrameworkElement row || row.FindName("QueueTitleViewport") is not Grid host
                        || host.Children.OfType<TextBlock>().FirstOrDefault() is not { } title)
                    {
                        failures.Add($"Active queue container {index} has no native title.");
                        continue;
                    }
                    if (row.FindName("QueueDragHandle") is not ContentControl { IsTabStop: true }) failures.Add("Drag handle must remain focusable.");
                    if (row is not SongRowSurface surface || row.DataContext is not QueueSongItem model
                        || !ReferenceEquals(model, container.Content) || !ReferenceEquals(model, queueRows[index])
                        || model.Position != index + 1 || surface.BorderThickness.Bottom != 1
                        || FindChild<Microsoft.UI.Xaml.Controls.Primitives.ListViewItemPresenter>(container) is not { CornerRadius.TopLeft: 8 })
                        failures.Add($"Queue row {QueueSongs.IndexFromContainer(container)}: data={(row.DataContext as QueueSongItem)?.Position}, content={(container.Content as QueueSongItem)?.Position}, divider={(row as SongRowSurface)?.BorderThickness.Bottom}, presenter={FindChild<Microsoft.UI.Xaml.Controls.Primitives.ListViewItemPresenter>(container)?.CornerRadius.TopLeft}.");
                    ResetQueueTitle(host); ResetQueueTitle(host); idleTitleResets += 2;
                    title.Text = string.Concat(Enumerable.Repeat("超长队列标题复现 ", 14));
                    title.UpdateLayout();
                    StartQueueTitleMarquee(host);
                    if (!queueScrollingTitles.Contains(title)) failures.Add($"cycle {cycle}: long title animation was not started.");
                    ResetQueueTitle(host); ResetQueueTitle(host); marqueeResets++;
                }
                if (activeRows == 0) failures.Add("No active queue row was checked.");
                if (cycle == 0)
                {
                    var queueParent = (Grid)VisualTreeHelper.GetParent(QueueSongs);
                    var queueRail = queueParent.Children.OfType<Grid>().FirstOrDefault(grid => ReferenceEquals(grid.Tag, QueueSongs) && Math.Abs(grid.Width - 16) < .1);
                    var queueBar = queueRail?.Children.OfType<Microsoft.UI.Xaml.Controls.Primitives.ScrollBar>().FirstOrDefault();
                    var queueViewer = FindChild<ScrollViewer>(QueueSongs);
                    if (queueViewer is null || queueRail is null || queueBar is null)
                    {
                        failures.Add($"QueueSongs must bind a 16px EdgeScrollBinding rail after expanding (viewer={queueViewer is not null}, rail={queueRail is not null}, bar={queueBar is not null}).");
                    }
                    else
                    {
                        var addedIds = new List<string>();
                        for (int extra = 0; queueViewer.ScrollableHeight <= 1 && extra < 16; extra++)
                        {
                            string extraId = $"queue-scroll-probe-{extra}";
                            viewModel.Queue.Add(new(extraId, $"滚动检查 {extra}", [probe]));
                            addedIds.Add(extraId);
                            Root.UpdateLayout();
                        }
                        await Task.Delay(60); Root.UpdateLayout();
                        double railRight = queueRail.TransformToVisual(queueParent).TransformPoint(new Point(queueRail.ActualWidth, 0)).X;
                        if (queueViewer.ScrollableHeight <= 1 || queueRail.Visibility != Visibility.Visible
                            || Math.Abs(railRight - queueParent.ActualWidth) > .5)
                            failures.Add($"QueueSongs overflow rail must be visible and right-aligned (scrollable={queueViewer.ScrollableHeight:F1}, vis={queueRail.Visibility}, railRight={railRight:F1}/{queueParent.ActualWidth:F1}).");
                        else
                        {
                            double scrollTarget = Math.Min(120, queueViewer.ScrollableHeight);
                            queueViewer.ChangeView(null, scrollTarget, null, true);
                            await Task.Delay(160); Root.UpdateLayout();
                            if (Math.Abs(queueBar.Value - queueViewer.VerticalOffset) >= 1
                                || queueBar.IndicatorMode != Microsoft.UI.Xaml.Controls.Primitives.ScrollingIndicatorMode.MouseIndicator)
                                failures.Add($"QueueSongs edge scrollbar did not sync on scroll (offset={queueViewer.VerticalOffset:F1}, bar={queueBar.Value:F1}, indicator={queueBar.IndicatorMode}).");
                            queueViewer.ChangeView(null, 0, null, true);
                            await Task.Delay(40); Root.UpdateLayout();
                        }
                        foreach (string extraId in addedIds)
                        {
                            var match = viewModel.Queue.Pending.FirstOrDefault(item => item.SongId == extraId);
                            if (match is not null) viewModel.Queue.RemovePending(match.Id);
                        }
                        await Task.Delay(40); Root.UpdateLayout();
                    }
                }
                if (cycle < 3) dragPreviewChecks += await CheckQueueDragPreviewAsync(failures, cycle);
                browserLayouts = 0;
                OnQueueToggle(QueueOpenButton, new RoutedEventArgs()); transitions++;
                await Task.Delay(280);
                OnSingingRailExited(SingingOpenButton, null!);
                OnQueueRailExited(QueueOpenButton, null!);
                await Task.Delay(220);
                Root.UpdateLayout();
                maxLayoutsPerTransition = Math.Max(maxLayoutsPerTransition, browserLayouts);
                if (singingPanelOpen || queuePanelOpen || SingingCardHost.Visibility != Visibility.Collapsed || QueueCardHost.Visibility != Visibility.Collapsed
                    || SingingRailHost.Visibility != Visibility.Visible || QueueRailHost.Visibility != Visibility.Visible
                    || SingingToggleChevron.Opacity != 0 || QueueToggleChevron.Opacity != 0
                    || SingingIdleHint.Opacity < 0.35 || QueueIdleHint.Opacity < 0.35
                    || Math.Abs(SingingShell.ActualWidth - QueueSidebarWidth) > .5 || Math.Abs(QueueShell.ActualWidth - QueueSidebarWidth) > .5)
                    failures.Add($"cycle {cycle}: queue close state open={queuePanelOpen}, host={QueueCardHost.Visibility}/{QueueCardHost.ActualWidth:F2}, chevronOpacity={QueueToggleChevron.Opacity:F2}, idle={SingingIdleHint.Opacity:F2}/{QueueIdleHint.Opacity:F2}, shell={QueueShell.ActualWidth:F2}/{QueueSidebarWidth:F2}, animating={queueLayoutAnimating}.");
                if (cycle == 3)
                {
                    viewModel.Queue.StartNext([new("queue-check-0", "当前歌曲", [probe])], out _);
                    viewModel.Queue.MarkPaused();
                }
            }
            // Interrupt both animation directions, then settle on a fully closed card.
            SetQueueOpen(true); transitions++; await Task.Delay(35);
            SetQueueOpen(false); transitions++; await Task.Delay(35);
            SetQueueOpen(true); transitions++; await Task.Delay(280);
            SetQueueOpen(false); transitions++; await Task.Delay(280);
            if (queuePanelOpen || QueueCardHost.Visibility != Visibility.Collapsed) failures.Add("Interrupted transitions did not settle closed.");
            SetQueueOpen(true); transitions++; await Task.Delay(280);
            int pendingBeforeAdd = viewModel.Queue.Pending.Count;
            viewModel.Queue.Add(new("added-while-open", "展开队列时继续加入", [probe]));
            if (!queuePanelOpen || viewModel.Queue.Pending.Count != pendingBeforeAdd + 1
                || QueueHeadingCount.Text != viewModel.Queue.Pending.Count.ToString() || !BrowserCard.IsHitTestVisible || BrowserCards.Children.Count != 2)
                failures.Add("Adding a song must keep the queue open and the browser accessible.");
            await CheckQueueRemoveClickAsync(failures);
            SetQueueOpen(false); transitions++; await Task.Delay(280);
            double browserClosedWidth = BrowserCardHost.ActualWidth;
            OnSingingRailToggle(SingingOpenButton, new RoutedEventArgs()); await Task.Delay(280); Root.UpdateLayout();
            double stageRatio = SingingPreviewStage.ActualHeight > 0
                ? SingingPreviewStage.ActualWidth / SingingPreviewStage.ActualHeight : 0;
            if (Math.Abs(stageRatio - 16.0 / 9.0) > 0.08)
                failures.Add($"Fixed singing preview stage must keep 16:9 ratio, got {SingingPreviewStage.ActualWidth:F1}x{SingingPreviewStage.ActualHeight:F1} ({stageRatio:F3}).");
            if (browserCardHostClipGeometry is null || browserCardHostClipGeometry.CornerRadius != new System.Numerics.Vector2(8)
                || browserContentClipGeometry is null || browserContentClipGeometry.CornerRadius != new System.Numerics.Vector2(7))
                failures.Add("Browser host clip must maintain 8px corner radius and inner clip 7px.");
            if (!singingPanelOpen || !queuePanelOpen || BrowserCardHost.ActualWidth >= browserClosedWidth - 100
                || SingingCollapseButton.CornerRadius.TopLeft > 6)
                failures.Add("Linked right panels must open together, squeeze the browser host, and use a square collapse button.");
            OnSingingRailToggle(SingingCollapseButton, new RoutedEventArgs()); await Task.Delay(280); Root.UpdateLayout();
            if (singingPanelOpen || queuePanelOpen || Math.Abs(BrowserCardHost.ActualWidth - browserClosedWidth) > .5)
                failures.Add("Collapsing via the upper singing panel must close both linked panels together.");
            OnQueueToggle(QueueOpenButton, new RoutedEventArgs()); await Task.Delay(280); Root.UpdateLayout();
            if (!singingPanelOpen || !queuePanelOpen || BrowserCardHost.ActualWidth >= browserClosedWidth - 100)
                failures.Add("Opening via the lower queue panel must open both linked panels together.");

            // Verify A2 queue header pre-separate button and row accompaniment visual layers.
            if (QueuePreSeparateAllButton.Visibility != Visibility.Visible || QueuePreSeparateAllButton.ActualWidth <= 0)
                failures.Add("QueuePreSeparateAllButton must be visible in List header when pending items exist.");
            var firstSurface = RealizedQueueRowSurfaces().FirstOrDefault(s => s.DataContext is QueueSongItem { IsPending: true });
            if (firstSurface?.DataContext is QueueSongItem firstRow)
            {
                var origState = firstRow.AccompanimentState;
                firstRow.SetAccompanimentState(new QueueAccompanimentState(QueueAccompanimentKind.Separating, 0.55, "AI 分离中 55%"));
                PrepareQueueRowSurface(firstSurface, firstRow);
                Root.UpdateLayout();
                if (!firstSurface.HasSeparatingProgressFill || firstSurface.HasReadyAccompanimentBar || Math.Abs(firstSurface.AccompanimentFillFraction - 0.55) > 0.01)
                    failures.Add("Separating queue row must show left-to-right progress fill without static ready bar.");

                firstRow.SetAccompanimentState(new QueueAccompanimentState(QueueAccompanimentKind.ReadyAi, 0.0, "AI 伴奏已就绪"));
                PrepareQueueRowSurface(firstSurface, firstRow);
                Root.UpdateLayout();
                if (!firstSurface.HasReadyAccompanimentBar || firstSurface.HasSeparatingProgressFill)
                    failures.Add("Ready queue row must show left-edge ready bar without progress fill.");

                firstRow.SetAccompanimentState(origState);
                PrepareQueueRowSurface(firstSurface, firstRow);
                Root.UpdateLayout();
            }
            else
            {
                failures.Add("No realized pending SongRowSurface found to verify A2 accompaniment visuals.");
            }

            CloseRightPanels(); await Task.Delay(280); Root.UpdateLayout();
            if (idleTitleResets == 0 || marqueeResets == 0) failures.Add("No realized titles exercised the crash path.");
            if (viewModel.Queue.State != PlaybackState.Paused || viewModel.Queue.Current is null) failures.Add("Queue toggling changed the current song or paused state.");
        }
        catch (Exception error) { failures.Add(error.ToString()); }
        finally
        {
            try
            {
                await File.WriteAllTextAsync(outputPath, JsonSerializer.Serialize(new
                {
                    Passed = failures.Count == 0, Transitions = transitions, IdleTitleResets = idleTitleResets,
                    MarqueeResets = marqueeResets, DragPreviewChecks = dragPreviewChecks, MaxBrowserLayoutsPerTransition = maxLayoutsPerTransition,
                    ContentChecks = contentChecks, Failures = failures,
                    Limitations = "Isolated synthetic controls, actual layout/hit testing and rendered heading/row pixel differences; no user library, physical pointer gesture, measured FPS or visual acceptance."
                }, new JsonSerializerOptions { WriteIndented = true }));
            }
            finally { if (File.Exists(probe)) File.Delete(probe); Close(); }
        }
    }

    private async Task CheckQueueRemoveClickAsync(List<string> failures)
    {
        QueueSongs.UpdateLayout();
        if (QueueSongs.ItemsPanelRoot is not ItemsStackPanel panel) return;
        var container = panel.Children.OfType<ListViewItem>().FirstOrDefault(item => item.Content is QueueSongItem);
        if (container?.ContentTemplateRoot is not FrameworkElement { DataContext: QueueSongItem row } element
            || element.FindName("QueueDragHandle") is not FrameworkElement handle
            || VisualTreeHelper.GetParent(handle) is not StackPanel actions
            || actions.Children.OfType<Button>().FirstOrDefault() is not { } remove)
        { failures.Add("No real remove button found for click regression."); return; }
        row.ShowActions(true); Root.UpdateLayout();
        if (remove.Width != 26 || remove.Height != 26 || remove.Content is not FontIcon { FontSize: 12 })
            failures.Add("The queue minus and song plus must share 26px buttons and 12px icons.");
        int before = viewModel.Queue.Pending.Count;
        var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(remove);
        var provider = peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)
            as Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider;
        if (provider is null) { failures.Add("Remove button has no native Invoke pattern."); return; }
        provider.Invoke(); await Task.Delay(40);
        if (viewModel.Queue.Pending.Count != before - 1 || viewModel.Queue.Pending.Any(entry => entry.Id == row.Entry.Id))
            failures.Add("The real remove button Click must change the pending queue.");
        else OnQueueUndo(QueueUndoToast, new RoutedEventArgs());
    }

    private async Task<object> CheckQueueVisibleContentAsync(List<string> failures, int cycle, bool capturePixels, string? pngPath)
    {
        double hostHeight = QueueCardHost.ActualHeight, cardHeight = QueueCard.ActualHeight;
        double headingHeight = QueueHeading.ActualHeight, listHeight = QueueSongs.ActualHeight;
        if (hostHeight < 100 || Math.Abs(QueueCard.Height - hostHeight) > .5 || Math.Abs(cardHeight - hostHeight) > .5 || headingHeight <= 0 || listHeight <= 72)
            failures.Add($"cycle {cycle}: visible card geometry host={hostHeight:F2}, card={cardHeight:F2}, heading={headingHeight:F2}, list={listHeight:F2}.");

        var panel = QueueSongs.ItemsPanelRoot as ItemsStackPanel;
        ListViewItem? first = null;
        if (panel is not null)
        {
            for (int index = Math.Max(0, panel.FirstVisibleIndex); index <= panel.LastVisibleIndex; index++)
                if (QueueSongs.ContainerFromIndex(index) is ListViewItem candidate
                    && candidate.ContentTemplateRoot is FrameworkElement candidateRow
                    && candidateRow.FindName("QueueDragHandle") is FrameworkElement candidateHandle
                    && candidateHandle.ActualHeight > 0)
                {
                    Point inList = candidateHandle.TransformToVisual(QueueSongs).TransformPoint(new Point(candidateHandle.ActualWidth / 2, candidateHandle.ActualHeight / 2));
                    if (inList.Y >= 4 && inList.Y <= QueueSongs.ActualHeight - 4) { first = candidate; break; }
                }
            first ??= QueueSongs.ContainerFromIndex(Math.Max(0, panel.FirstVisibleIndex)) as ListViewItem;
        }
        var row = first?.ContentTemplateRoot as FrameworkElement;
        var handle = row?.FindName("QueueDragHandle") as FrameworkElement;
        bool inClip = false, hit = false;
        string? topHitName = null;
        if (handle is not null && handle.ActualWidth > 0 && handle.ActualHeight > 0)
        {
            var center = new Point(handle.ActualWidth / 2, handle.ActualHeight / 2);
            Point hostPoint = handle.TransformToVisual(QueueCardHost).TransformPoint(center);
            Point windowPoint = handle.TransformToVisual(null).TransformPoint(center);
            inClip = QueueCardHost.Clip?.Rect.Contains(hostPoint) == true;
            var topHit = VisualTreeHelper.FindElementsInHostCoordinates(windowPoint, Root).FirstOrDefault();
            topHitName = (topHit as FrameworkElement)?.Name ?? topHit?.GetType().Name;
            for (DependencyObject? element = topHit; element is not null; element = VisualTreeHelper.GetParent(element))
                if (ReferenceEquals(element, handle)) { hit = true; break; }
        }
        if (!inClip || !hit) failures.Add($"cycle {cycle}: visible row handle must be inside the host clip and topmost hit-testable (clip={inClip}, hit={hit}, top={topHitName}).");

        int headingPixels = -1, rowPixels = -1;
        if (capturePixels && row is not null)
        {
            var visible = await CaptureQueueRootAsync();
            if (pngPath is not null) await WriteQueueCheckPngAsync(pngPath, visible.Width, visible.Height, visible.Pixels);
            // A transparent card reveals the same chrome underneath. Comparing captures
            // verifies real painted heading and row content after all ancestor clips.
            QueueCard.Opacity = 0;
            (int Width, int Height, byte[] Pixels) hidden;
            try { hidden = await CaptureQueueRootAsync(); }
            finally { QueueCard.Opacity = 1; }
            if (visible.Width == hidden.Width && visible.Height == hidden.Height)
            {
                headingPixels = CountQueueChangedPixels(visible, hidden.Pixels, QueueHeading);
                rowPixels = CountQueueChangedPixels(visible, hidden.Pixels, row);
            }
            if (headingPixels < 8 || rowPixels < 8)
                failures.Add($"cycle {cycle}: heading/row produced no visible content through the host clip (pixels={headingPixels}/{rowPixels}).");
        }
        return new { Cycle = cycle, HostHeight = hostHeight, CardHeight = cardHeight, HeadingHeight = headingHeight,
            ListHeight = listHeight, HandleInsideClip = inClip, HandleHit = hit, TopHit = topHitName, HeadingChangedPixels = headingPixels, RowChangedPixels = rowPixels };
    }

    private async Task<(int Width, int Height, byte[] Pixels)> CaptureQueueRootAsync()
    {
        var bitmap = new RenderTargetBitmap();
        // RenderTargetBitmap omits the native Mica backdrop. Supply an opaque
        // test-only base so translucent cards and white text remain readable in PNGs.
        var previousBackground = Root.Background;
        Root.Background = new SolidColorBrush(Root.ActualTheme == ElementTheme.Dark
            ? Windows.UI.Color.FromArgb(255, 32, 32, 32) : Windows.UI.Color.FromArgb(255, 250, 250, 250));
        try { await bitmap.RenderAsync(Root); }
        finally { Root.Background = previousBackground; }
        var buffer = await bitmap.GetPixelsAsync();
        var pixels = new byte[checked((int)buffer.Length)];
        using (var reader = DataReader.FromBuffer(buffer)) reader.ReadBytes(pixels);
        if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0 || pixels.Length == 0)
            throw new InvalidOperationException("Queue content capture returned no pixels.");
        return (bitmap.PixelWidth, bitmap.PixelHeight, pixels);
    }

    private int CountQueueChangedPixels((int Width, int Height, byte[] Pixels) visible, byte[] hidden, FrameworkElement region)
    {
        Rect bounds = region.TransformToVisual(Root).TransformBounds(new Rect(0, 0, region.ActualWidth, region.ActualHeight));
        double sx = visible.Width / Root.ActualWidth, sy = visible.Height / Root.ActualHeight;
        int left = Math.Clamp((int)Math.Floor(bounds.Left * sx), 0, visible.Width);
        int right = Math.Clamp((int)Math.Ceiling(bounds.Right * sx), 0, visible.Width);
        int top = Math.Clamp((int)Math.Floor(bounds.Top * sy), 0, visible.Height);
        int bottom = Math.Clamp((int)Math.Ceiling(bounds.Bottom * sy), 0, visible.Height);
        int changed = 0;
        for (int y = top; y < bottom; y++)
            for (int x = left; x < right; x++)
            {
                int offset = (y * visible.Width + x) * 4;
                if (Math.Abs(visible.Pixels[offset] - hidden[offset]) > 8
                    || Math.Abs(visible.Pixels[offset + 1] - hidden[offset + 1]) > 8
                    || Math.Abs(visible.Pixels[offset + 2] - hidden[offset + 2]) > 8) changed++;
            }
        return changed;
    }

    private static async Task WriteQueueCheckPngAsync(string path, int width, int height, byte[] pixels)
    {
        await File.WriteAllBytesAsync(path, []);
        var file = await StorageFile.GetFileFromPathAsync(path);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
    }

    private async Task<int> CheckQueueDragPreviewAsync(List<string> failures, int cycle)
    {
        var original = viewModel.Queue.Pending.Select(entry => entry.Id).ToArray();
        QueueSongItem item = queueRows[0];
        if (QueueSongs.ContainerFromItem(item) is not ListViewItem container) throw new InvalidOperationException("No realized source row.");
        Point point = container.TransformToVisual(Root).TransformPoint(new Point(container.ActualWidth - 12, container.ActualHeight / 2));
        if (!StartQueueDragPreview(item, point)) throw new InvalidOperationException("Whole-row preview could not start.");
        Root.UpdateLayout();
        if (queueDragFloating is null || Math.Abs(queueDragFloating.ActualWidth - container.ActualWidth) > 1 || container.Opacity != 0)
            failures.Add("Drag must float the whole row and leave a hidden source placeholder.");
        int lastRealized = Math.Max(2, (QueueSongs.ItemsPanelRoot as ItemsStackPanel)?.LastVisibleIndex ?? (queueRows.Count - 1));
        MoveQueueDragPreview(Math.Min(queueRows.Count - 1, lastRealized)); await Task.Delay(30);
        MoveQueueDragPreview(1); Root.UpdateLayout();
        if (!viewModel.Queue.Pending.Select(entry => entry.Id).SequenceEqual(original) || queueRows[1].Entry.Id != item.Entry.Id
            || queueRows.Where((row, index) => row.Position != index + 1).Any())
            failures.Add("Preview must move projected rows and numbers without changing the saved queue.");
        if (cycle == 0)
        {
            CancelQueueDrag();
            if (!queueRows.Select(row => row.Entry.Id).SequenceEqual(original) || queueDragFloating is not null)
                failures.Add("Cancel must restore the original order and remove the floating row.");
        }
        else if (cycle == 1)
        {
            int changes = 0;
            System.Collections.Specialized.NotifyCollectionChangedEventHandler changed = (_, _) => changes++;
            viewModel.Queue.Pending.CollectionChanged += changed;
            try { FinishQueueDrag(true); }
            finally { viewModel.Queue.Pending.CollectionChanged -= changed; }
            if (changes != 1 || viewModel.Queue.Pending[1].Id != item.Entry.Id || queueDragFloating is not null)
                failures.Add("Release must commit one final move for the selected entry.");
        }
        else
        {
            // A concurrent queue mutation must cancel preview without losing the new entry.
            viewModel.Queue.Add(new("queue-concurrent", "拖动时新增", []));
            if (queueDragActive || queueDragFloating is not null || viewModel.Queue.Pending[^1].SongId != "queue-concurrent"
                || !queueRows.Select(row => row.Entry.Id).SequenceEqual(viewModel.Queue.Pending.Select(entry => entry.Id)))
                failures.Add("Concurrent changes must cancel safely and retain the actual queue.");
        }
        await Task.Delay(30); Root.UpdateLayout();
        if (RealizedQueueDragContainers().Any(row => row.Opacity != 1)) failures.Add("Recycled rows retained a hidden drag placeholder.");
        return 1;
    }
}
