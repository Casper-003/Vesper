using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Vesper.Core;
using Windows.Foundation;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private async Task<object> CheckNavigationInteractionsAsync(List<string> failures)
    {
        if (Environment.GetEnvironmentVariable("VESPER_NAVIGATION_CHECK_PATH") is not { Length: > 0 }
            || viewModel.Library.Songs.Count != 0)
            throw new InvalidOperationException("Navigation interactions require the fresh isolated navigation runner.");
        int checks = 0, captures = 0, observedDirections = 0;
        var motionSamples = new List<object>();
        var routeSamples = new List<object>();
        void Check(bool passed, string message)
        { checks++; if (!passed) failures.Add("Navigation interactions: " + message); }
        async Task Settle(int turns = 24)
        { for (int i = 0; i < turns; i++) { await Task.Delay(16); Root.UpdateLayout(); } }
        async Task CheckSettingsHeader(Grid page, string key)
        {
            var viewer = page.Children.OfType<ScrollViewer>().Single();
            var line = page.Children.OfType<Border>().Single();
            var rail = page.Children.OfType<Grid>().Single(grid => grid.Width == 16);
            var bar = rail.Children.OfType<Microsoft.UI.Xaml.Controls.Primitives.ScrollBar>().Single();
            var header = (FrameworkElement)page.Children[0];
            var title = header as TextBlock ?? header switch
            {
                StackPanel breadcrumb => breadcrumb.Children.OfType<TextBlock>().Single(),
                Grid toolbar => toolbar.Children.OfType<TextBlock>().Single(),
                _ => throw new InvalidOperationException("Missing compact settings title.")
            };
            var anchor = (header is StackPanel ? header : title).TransformToVisual(page).TransformPoint(default);
            Check(Math.Abs(anchor.X - 16) < .5 && title.FontSize == 21 && title.FontWeight.Weight == 700
                && Math.Abs(viewer.TransformToVisual(page).TransformPoint(default).Y - 48) < .5,
                key + " must keep the fixed 48px header and 16px left anchor.");
            Check(viewer.VerticalScrollBarVisibility == ScrollBarVisibility.Hidden
                && (viewer.ScrollableHeight > .5 ? rail.Visibility == Visibility.Visible
                    && Math.Abs(rail.TransformToVisual(page).TransformPoint(default).X + rail.ActualWidth - page.ActualWidth) < .5
                    : rail.Visibility == Visibility.Collapsed), key + " scrollbar is not an edge overlay.");
            viewer.ChangeView(null, 0, null, true);
            await Settle(10);
            Check(line.Opacity == 0, key + " divider must be hidden at the top.");
            if (viewer.ScrollableHeight <= 1) return;
            viewer.ChangeView(null, Math.Min(40, viewer.ScrollableHeight), null, true);
            // Let the 150ms opacity transition finish, still well inside the one-second indicator timeout.
            await Settle(20);
            routeSamples.Add(new { Label = key, viewer.VerticalOffset, viewer.ScrollableHeight,
                line.Opacity, bar.Value, Indicator = bar.IndicatorMode.ToString() });
            Check(viewer.VerticalOffset > .5 && line.Opacity == 1
                && bar.IndicatorMode == Microsoft.UI.Xaml.Controls.Primitives.ScrollingIndicatorMode.MouseIndicator
                && Math.Abs(bar.Value - viewer.VerticalOffset) < 1, $"{key} did not show the divider and synchronized scrollbar (offset={viewer.VerticalOffset}, max={viewer.ScrollableHeight}, opacity={line.Opacity}, bar={bar.Value}, indicator={bar.IndicatorMode}).");
            viewer.ChangeView(null, 0, null, true);
        }

        static Hyperlink[] Links(SongDetailsView view, string name) =>
            ((TextBlock)view.FindName(name)).Inlines.OfType<Hyperlink>().ToArray();
        static void Invoke(SongDetailsView view, string name, int index = 0)
        {
            InvokeTextLink((TextBlock)view.FindName(name), index);
        }
        static void InvokeTextLink(TextBlock cell, int index)
        {
            var peer = new TextBlockAutomationPeer(cell);
            var link = peer.GetChildren()?.Where(child => child.GetAutomationControlType() == AutomationControlType.Hyperlink).ElementAt(index)
                ?? throw new InvalidOperationException("Native text field has no hyperlink accessibility child.");
            var provider = link.GetPattern(PatternInterface.Invoke) as IInvokeProvider
                ?? throw new InvalidOperationException("Native entity hyperlink has no Invoke provider.");
            provider.Invoke();
        }
        string Current() => (ContentFrame.Content as ShellPage)?.PageKey ?? "";
        void SealLookup(string id)
        {
            var input = viewModel.GetLookupInput(id)!;
            viewModel.Library.Details[id] = input.Details with
            { Lookup = new(input.Key, DateTimeOffset.UtcNow, LookupOutcome.Matched, LookupOutcome.Matched) };
        }

        // No paths, remote URLs or media. Completed lookup records make loading
        // the real details control a cache hit instead of starting any provider.
        const string songId = "navigation-link-song";
        var state = new LibraryState();
        foreach (var (id, metadata) in new (string, SongMetadata)[]
        {
            (songId, new("Link Song", "Link Artist A / Link Artist B", "Shared Release", Year: "2026",
                Lyrics: string.Join('\n', Enumerable.Range(0, 48).Select(index => $"Synthetic lyric line {index:D2}")))
                { ArtistCredits = [new("Link Artist A"), new("Link Artist B"), new("Composer Only", "composer")] }),
            ("navigation-other-release", new("Other Song", "Other Artist", "Shared Release", Year: "2026")),
            ("navigation-empty", new("Empty Song")),
            ("navigation-unknown", new("Unknown Song", "未知艺人", "未知专辑"))
        })
        {
            state.Songs.Add(new(id, metadata.Title, []));
            var details = new SongDetails(Local: metadata);
            var input = new SongLookupInput(metadata.Title, details);
            state.Details[id] = details with
            { Lookup = new(input.Key, DateTimeOffset.UtcNow, LookupOutcome.Matched, LookupOutcome.Matched) };
        }
        await viewModel.Store.SaveAsync(state);
        await viewModel.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(15));
        viewModel.HideUnavailable = false;
        await viewModel.EnsureSearchIndexAsync().WaitAsync(TimeSpan.FromSeconds(15));
        foreach (var row in viewModel.Results) row.MetadataLoaded = true;
        Check(!viewModel.ReadOnly && viewModel.Library.Songs.Count == 4, "Synthetic details library did not initialize.");
        Check(state.Songs.All(song => viewModel.GetLookupInput(song.Id) is { } input && !input.ShouldLookup(DateTimeOffset.UtcNow)),
            "The synthetic details fixture would trigger a provider.");

        LibrarySongs.Width = 900; // Ensure every default link column is realized even on a narrow test desktop.
        NavigateShell(new ShellNavigationRequest("曲库", this));
        await Settle();
        var linkedSong = viewModel.FindSong(songId)!;
        var linkedContainer = (ListViewItem)LibrarySongs.ContainerFromItem(linkedSong);
        var linkedRow = (SongRowSurface)linkedContainer.ContentTemplateRoot;
        TextBlock Cell(int column) => linkedRow.Children.OfType<TextBlock>().Single(cell => Grid.GetColumn(cell) == column);
        Check(Cell(3).Inlines.OfType<Hyperlink>().Count() == 2 && Cell(4).Inlines.OfType<Hyperlink>().Count() == 1
            && Cell(5).Inlines.OfType<Hyperlink>().Count() == 1, "Each row credit must have its own native hyperlink.");
        var composer = viewModel.GetCatalogSnapshot().GetSongArtists(songId, "composer").Single();
        InvokeTextLink(Cell(5), 0);
        await Settle();
        Check(Current() == "艺人:" + composer.Id && pageContent[Current()] is EntityDetailsView person
            && person.SongList.Items.OfType<EntitySongRow>().Single().Song.Song.Id == songId,
            "Inline composer link must open the person with their composition.");
        LibrarySongs.ClearValue(FrameworkElement.WidthProperty);
        GoShellBack();
        await Settle();
        OpenEntitySong(songId); await Settle();
        string detailsKey = "歌曲详情:" + songId;
        var detailsView = (SongDetailsView)pageContent[detailsKey];
        var targets = GetSongEntityLinks(songId);
        Check(Current() == detailsKey && detailsView.IsLoaded, "Real song details did not mount.");
        Check(Links(detailsView, "ArtistValue").Length == 2 && targets.Artists.Count == 2
            && targets.Artists.All(artist => artist.Name != "Composer Only"), "Only actual performer credits should be linked.");
        Check(Links(detailsView, "AlbumValue").Length == 1 && targets.Album is not null
            && targets.Album.Id != GetSongEntityLinks("navigation-other-release").Album?.Id,
            "Album link must use the song's exact membership, not a same-name album.");
        var artistControl = (TextBlock)detailsView.FindName("ArtistValue");
        var albumControl = (TextBlock)detailsView.FindName("AlbumValue");
        Check(artistControl.FontSize == 16 && albumControl.FontSize == 16
            && artistControl.TextWrapping == TextWrapping.Wrap && albumControl.TextWrapping == TextWrapping.Wrap,
            "Interactive fields changed the existing size or wrapping.");
        Check(Links(detailsView, "ArtistValue").All(link => link.IsTabStop), "Performer links must support native keyboard focus.");
        var detailScroll = (ScrollViewer)detailsView.FindName("DetailsScroll");
        detailScroll.ChangeView(null, Math.Min(40, detailScroll.ScrollableHeight), null, true);
        await Settle(3);
        double detailsOffset = detailScroll.VerticalOffset;
        Check(detailsOffset > 1, "The details fixture did not exercise a nonzero scroll position.");
        for (int index = 0; index < targets.Artists.Count; index++)
        {
            Invoke(detailsView, "ArtistValue", index); await Settle();
            Check(Current() == "艺人:" + targets.Artists[index].Id, "Native performer link opened the wrong artist.");
            Check(GoShellBack(), "Artist link did not create a back route."); await Settle();
            Check(Current() == detailsKey && ReferenceEquals(detailsView, pageContent[detailsKey])
                && Math.Abs(detailScroll.VerticalOffset - detailsOffset) <= 1, "Returning from an artist lost the cached details view or scroll.");
        }
        Invoke(detailsView, "AlbumValue"); await Settle();
        Check(Current() == "专辑:" + targets.Album!.Id, "Native album link opened the wrong release.");
        Check(GoShellBack(), "Album link did not create a back route."); await Settle();
        Check(GoShellForward(), "Album link did not retain its forward route."); await Settle();
        Check(Current() == "专辑:" + targets.Album.Id, "Forward did not restore the exact album.");
        GoShellBack(); await Settle();
        string staleArtist = targets.Artists[0].Id, staleAlbum = targets.Album.Id;
        await viewModel.SaveCorrectionsAsync(songId, "Link Song", "Corrected Artist", "Corrected Release");
        SealLookup(songId); await Settle();
        int historyBeforeStaleClick = ContentFrame.BackStack.Count;
        OpenSongArtist(songId, staleArtist); OpenSongAlbum(songId, staleAlbum);
        Check(Current() == detailsKey && ContentFrame.BackStack.Count == historyBeforeStaleClick,
            "A stale entity target navigated after a song attribution correction.");
        var corrected = GetSongEntityLinks(songId);
        Check(corrected.Artists.Single().Name == "Corrected Artist" && corrected.Album?.Name == "Corrected Release"
            && Links(detailsView, "ArtistValue").Length == 1 && Links(detailsView, "AlbumValue").Length == 1,
            "Loaded links did not refresh after a correction.");
        Invoke(detailsView, "ArtistValue"); await Settle();
        Check(Current() == "艺人:" + corrected.Artists.Single().Id, "Corrected native artist link retained its old target.");
        GoShellBack(); await Settle();
        await viewModel.SaveCorrectionsAsync(songId, "Link Song", "", ""); SealLookup(songId); await Settle();
        Check(Links(detailsView, "ArtistValue").Length == 0 && Links(detailsView, "AlbumValue").Length == 0,
            "Explicitly cleared attribution remained clickable.");
        var unknown = new SongDetailsView(this, "navigation-unknown");
        Check(Links(unknown, "ArtistValue").Length == 0 && Links(unknown, "AlbumValue").Length == 0,
            "Unknown labels produced artificial entity links.");
        Check(automaticLookup is null && videoLookups.Count == 0, "The isolated checks started an online provider.");

        // Marker bodies isolate native horizontal detail transitions vs whole-card
        // bidirectional vertical root transitions.
        var markers = new Dictionary<string, Border>();
        foreach (var (key, channel, color) in new[]
        {
            ("__slide-a", 2, Windows.UI.Color.FromArgb(255, 230, 0, 0)),
            ("__slide-b", 1, Windows.UI.Color.FromArgb(255, 0, 210, 0)),
            ("__slide-c", 0, Windows.UI.Color.FromArgb(255, 0, 0, 230)),
            ("__slide-d", 0, Windows.UI.Color.FromArgb(255, 0, 0, 230))
        })
        {
            var marker = new Border { Width = 32, Height = 120, HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(280, 100, 0, 0),
                Background = new SolidColorBrush(color), Tag = channel };
            markers.Add(key, marker);
            var grid = new Grid(); grid.Children.Add(marker); pageContent.Add(key, grid);
        }
        ShellNavigationRequest RequestFor(string key) => key switch
        {
            "__slide-c" => new(key, this, SongId: songId),
            "__slide-d" => new(key, this, EntityId: GetSongEntityLinks("navigation-other-release").Artists.Single().Id),
            _ => new(key, this)
        };
        async Task<double?> MarkerPosition(Border marker, bool horizontal)
        {
            captures++;
            var capture = await CaptureQueueRootAsync();
            var point = marker.TransformToVisual(Root).TransformPoint(new Point(16, 60));
            int fixedX = (int)Math.Round(point.X * capture.Width / Root.ActualWidth);
            int fixedY = (int)Math.Round(point.Y * capture.Height / Root.ActualHeight);
            if (fixedX < 0 || fixedX >= capture.Width || fixedY < 0 || fixedY >= capture.Height) return null;
            for (int position = 0; position < (horizontal ? capture.Width : capture.Height); position++)
            {
                int x = horizontal ? position : fixedX, y = horizontal ? fixedY : position;
                int offset = (y * capture.Width + x) * 4;
                int channel = (int)marker.Tag;
                int lead = capture.Pixels[offset + channel];
                int other = Enumerable.Range(0, 3).Where(value => value != channel).Max(value => (int)capture.Pixels[offset + value]);
                if (lead > 70 && lead - other > 35) return horizontal
                    ? x * Root.ActualWidth / capture.Width : y * Root.ActualHeight / capture.Height;
            }
            return null;
        }
        async Task Probe(string target, string label, NavigationMode mode, bool horizontal,
            int expectedVerticalDirection, Func<bool> navigate, bool captureMotion = false)
        {
            NavigationEventArgs? navigation = null;
            SlideNavigationTransitionEffect? recordedEffect = null;
            void CaptureNavigation(object sender, NavigationEventArgs args)
            {
                navigation = args;
                recordedEffect = (args.NavigationTransitionInfo as SlideNavigationTransitionInfo)?.Effect;
            }
            int backCount = ContentFrame.BackStack.Count, forwardCount = ContentFrame.ForwardStack.Count;
            ContentFrame.Navigated += CaptureNavigation;
            try { Check(navigate(), label + ": navigation was rejected."); }
            finally { ContentFrame.Navigated -= CaptureNavigation; }
            Check(navigation is { } actual && actual.NavigationMode == mode
                && actual.Parameter is ShellNavigationRequest request && request.Key == target,
                label + ": native navigation mode/target was changed.");
            Check(mode switch
            {
                NavigationMode.New => ContentFrame.BackStack.Count == backCount + 1 && ContentFrame.ForwardStack.Count == 0,
                NavigationMode.Back => ContentFrame.BackStack.Count == backCount - 1 && ContentFrame.ForwardStack.Count == forwardCount + 1,
                NavigationMode.Forward => ContentFrame.BackStack.Count == backCount + 1 && ContentFrame.ForwardStack.Count == forwardCount - 1,
                _ => false
            }, label + ": native history was duplicated or rewritten.");
            if (horizontal)
            {
                Check(shellHorizontalTransition.Effect == SlideNavigationTransitionEffect.FromRight,
                    label + ": horizontal transition lost FromRight.");
                if (mode == NavigationMode.Back)
                    Check(ReferenceEquals(ContentFrame.ForwardStack.Last().NavigationTransitionInfo, shellHorizontalTransition),
                        label + ": Back did not install the shared horizontal Forward transition.");
                else
                    Check(ReferenceEquals(navigation?.NavigationTransitionInfo, shellHorizontalTransition)
                        && recordedEffect == SlideNavigationTransitionEffect.FromRight,
                        label + ": detail route did not receive horizontal SlideNavigationTransitionInfo.");
                Check(lastBrowserCardVerticalDirection == 0,
                    label + ": horizontal detail route should not leave a vertical whole-card direction.");
            }
            else
            {
                if (mode == NavigationMode.Back)
                    Check(ContentFrame.ForwardStack.Last().NavigationTransitionInfo is SuppressNavigationTransitionInfo,
                        label + ": vertical Back did not preserve Frame transition suppression for Forward.");
                else
                    Check(navigation?.NavigationTransitionInfo is SuppressNavigationTransitionInfo,
                        label + ": vertical root route did not suppress conflicting Frame transition.");
                Check(lastBrowserCardVerticalDirection == expectedVerticalDirection,
                    $"{label}: expected whole-card vertical direction {expectedVerticalDirection}, got {lastBrowserCardVerticalDirection}.");
            }
            routeSamples.Add(new { Label = label, Target = target, Mode = mode.ToString(),
                Axis = horizontal ? "Horizontal" : "Vertical", ExpectedVerticalDirection = expectedVerticalDirection,
                ActualVerticalDirection = lastBrowserCardVerticalDirection, RecordedEffect = recordedEffect?.ToString(),
                RecordedTransition = navigation?.NavigationTransitionInfo?.GetType().Name });
            if (!captureMotion)
            {
                await Settle();
                Check(Current() == target, label + ": wrong target page.");
                if (!horizontal && browserCardTranslationEnabled)
                {
                    var visual = ElementCompositionPreview.GetElementVisual(BrowserCard);
                    visual.Properties.TryGetVector3("Translation", out Vector3 settledTranslation);
                    Check(Math.Abs(settledTranslation.Y) < 0.5f && Math.Abs(visual.Opacity - 1f) < 0.02f,
                        label + ": BrowserCard whole-card vertical transition did not settle back to identity.");
                }
                return;
            }
            int direction = horizontal ? (mode == NavigationMode.Back ? -1 : 1) : expectedVerticalDirection;
            var positions = new List<double>();
            var transforms = new List<double>();
            for (int i = 0; i < 5; i++)
            {
                if (markers.TryGetValue(target, out var marker))
                {
                    var transform = marker.TransformToVisual(Root).TransformPoint(default);
                    transforms.Add(horizontal ? transform.X : transform.Y);
                    if (await MarkerPosition(marker, horizontal) is { } position) positions.Add(position);
                }
                await Task.Delay(16);
            }
            await Settle();
            if (markers.TryGetValue(target, out var settledMarker))
            {
                double final = await MarkerPosition(settledMarker, horizontal) ?? throw new InvalidOperationException("Settled slide marker is missing.");
                bool intermediateFrame = positions.Any(x => Math.Abs(x - final) > 2);
                if (intermediateFrame)
                {
                    observedDirections++;
                    Check(positions.Any(x => direction * (x - final) > 2)
                        && positions.All(x => direction * (x - final) >= -2), label + ": observed incoming motion used the wrong side.");
                }
                motionSamples.Add(new { Label = label, Axis = horizontal ? "Horizontal" : "Vertical", Direction = direction, IntermediateFrame = intermediateFrame,
                    RecordedTransition = navigation?.NavigationTransitionInfo?.GetType().Name,
                    Positions = positions, Transforms = transforms, Final = final });
            }
            Check(Current() == target, label + ": wrong target page.");
            if (!horizontal && browserCardTranslationEnabled)
            {
                var visual = ElementCompositionPreview.GetElementVisual(BrowserCard);
                visual.Properties.TryGetVector3("Translation", out Vector3 settledTranslation);
                Check(Math.Abs(settledTranslation.Y) < 0.5f && Math.Abs(visual.Opacity - 1f) < 0.02f,
                    label + ": BrowserCard whole-card vertical transition did not settle back to identity.");
            }
        }
        try
        {
            NavigateShell(RequestFor("__slide-a")); await Settle();
            await Probe("__slide-b", "main-new-down", NavigationMode.New, horizontal: false, 1, () => NavigateShell(RequestFor("__slide-b")), true);
            await Probe("__slide-c", "detail-new", NavigationMode.New, horizontal: true, 0, () => NavigateShell(RequestFor("__slide-c")), true);
            await Probe("__slide-a", "detail-to-sidebar", NavigationMode.New, horizontal: false, 1, () => NavigateShell(RequestFor("__slide-a"), fromSidebar: true));
            await Probe("__slide-c", "back-sidebar-to-detail", NavigationMode.Back, horizontal: false, -1, GoShellBack, true);
            await Probe("__slide-b", "back-detail-to-main", NavigationMode.Back, horizontal: true, 0, GoShellBack);
            await Probe("__slide-c", "forward-detail", NavigationMode.Forward, horizontal: true, 0, GoShellForward, true);
            await Probe("__slide-a", "forward-main", NavigationMode.Forward, horizontal: false, 1, GoShellForward, true);

            // Bidirectional vertical sidebar order: 搜索(0) → 首页(1) → 收藏(2) → 曲库(3) → 设置(5).
            var originalHomeSize = AppWindow.Size;
            try
            {
                double scale = Root.XamlRoot.RasterizationScale;
                AppWindow.Resize(new Windows.Graphics.SizeInt32((int)Math.Ceiling(1320 * scale), (int)Math.Ceiling(800 * scale)));
                NavigateShell(RequestFor("首页")); await Settle();
                // On some desktops the resize is delivered after the navigation animation.
                for (int turn = 0; turn < 150 && HomeSections.ActualWidth < 780; turn++) await Settle(1);
                Check(HomeSections.ActualWidth >= 780, $"Home docking requires a two-column viewport, got {HomeSections.ActualWidth:F1}.");
                Check(Math.Abs(AppTitleBar.ActualHeight - 32) <= 0.5, $"Expected 32px standard title bar height, got {AppTitleBar.ActualHeight:F2}.");
                if (HomeSections.GetStageScreenBounds(Root) is { Height: > 0 } stageBounds)
                {
                    var homeBounds = HomeSections.TransformToVisual(Root).TransformBounds(new Rect(0, 0, HomeSections.ActualWidth, HomeSections.ActualHeight));
                    Check(Math.Abs(stageBounds.Width / stageBounds.Height - 16.0 / 9.0) < 0.02
                        && stageBounds.Left > homeBounds.Left + homeBounds.Width * 0.45,
                        $"Expected 16:9 Home stage on Hero right, got {stageBounds.Width:F1}x{stageBounds.Height:F1} at X={stageBounds.Left:F1}.");

                    // Scroll Home to collapse Hero and verify stage smoothly docks above PendingQueueBorder with 16:9 preserved.
                    HomeSections.ScrollHost.ChangeView(null, HomeSections.HeroCollapseDistance, null, true);
                    await Settle(8);
                    if (HomeSections.GetStageScreenBounds(Root) is { Height: > 0 } dockedStage)
                    {
                        var queueBounds = HomeSections.PendingQueueFrame.TransformToVisual(Root)
                            .TransformBounds(new Rect(0, 0, HomeSections.PendingQueueFrame.ActualWidth, HomeSections.PendingQueueFrame.ActualHeight));
                        Check(HomeSections.ScrollHost.VerticalOffset > 1
                            && Math.Abs(dockedStage.Width / dockedStage.Height - 16.0 / 9.0) < 0.02
                            && dockedStage.Width < stageBounds.Width - 4
                            && Math.Abs(dockedStage.Right - stageBounds.Right) <= 4
                            && dockedStage.Bottom <= queueBounds.Top + 2,
                            $"Home scroll-docked stage did not settle cleanly above queue card (offset={HomeSections.ScrollHost.VerticalOffset:F1}, stage={dockedStage.Width:F1}x{dockedStage.Height:F1}, stageBottom={dockedStage.Bottom:F1}, queueTop={queueBounds.Top:F1}).");
                    }
                    else Check(false, "Home stage bounds disappeared after Hero scroll collapse.");

                    // Zero horizontal shift regression guard when status/monitoring state or empty-library banner updates.
                    Check(viewModel.HasNoDirectories && HomeSections.EmptyLibraryGuideVisible,
                        "Home empty-library first-run guide banner must be visible when library has no directories.");
                    double deckLeftBefore = HomeSections.ControlsDeck.TransformToVisual(Root).TransformPoint(default).X;
                    monitoring.SelectedMode = MonitoringMode.Exclusive;
                    await Settle(2);
                    double deckLeftAfter = HomeSections.ControlsDeck.TransformToVisual(Root).TransformPoint(default).X;
                    monitoring.SelectedMode = MonitoringMode.LowLatency;
                    HomeSections.SetEmptyLibraryGuide(false, true);
                    await Settle(2);
                    double deckLeftWithoutGuide = HomeSections.ControlsDeck.TransformToVisual(Root).TransformPoint(default).X;
                    Check(!HomeSections.EmptyLibraryGuideVisible && Math.Abs(deckLeftWithoutGuide - deckLeftBefore) <= 0.5,
                        $"Hiding Home empty-library guide shifted controls deck horizontally ({deckLeftBefore:F2} -> {deckLeftWithoutGuide:F2}).");
                    UpdateHomeEmptyLibraryGuide();
                    Check(Math.Abs(deckLeftAfter - deckLeftBefore) <= 0.5,
                        $"Home controls deck shifted horizontally ({deckLeftBefore:F2} -> {deckLeftAfter:F2}) on status update.");

                    HomeSections.ScrollHost.ChangeView(null, 0, null, true);
                    await Settle(4);
                }
                else Check(false, "Home 16:9 stage bounds did not lay out.");
            }
            finally { AppWindow.Resize(originalHomeSize); }
            await Settle();
            await Probe("曲库", "sidebar-down-home-to-library", NavigationMode.New, horizontal: false, 1, () => NavigateShell(RequestFor("曲库"), fromSidebar: true));
            await Probe("首页", "sidebar-up-library-to-home", NavigationMode.New, horizontal: false, -1, () => NavigateShell(RequestFor("首页"), fromSidebar: true));
            await Probe("曲库", "back-reverses-up-to-down", NavigationMode.Back, horizontal: false, 1, GoShellBack);
            await Probe("首页", "back-reverses-down-to-up", NavigationMode.Back, horizontal: false, -1, GoShellBack);
            await Probe("曲库", "forward-restores-down", NavigationMode.Forward, horizontal: false, 1, GoShellForward);
            await Probe("搜索", "sidebar-up-library-to-search", NavigationMode.New, horizontal: false, -1, () => NavigateShell(RequestFor("搜索"), fromSidebar: true));
            await Probe("设置", "sidebar-down-search-to-settings", NavigationMode.New, horizontal: false, 1, () => NavigateShell(RequestFor("设置"), fromSidebar: true));
            await Probe("搜索", "back-settings-to-search", NavigationMode.Back, horizontal: false, -1, GoShellBack);
            await Probe("曲库", "back-search-to-library", NavigationMode.Back, horizontal: false, 1, GoShellBack);

            // Revisit the same song key twice with a main page between visits.
            NavigateShell(RequestFor("__slide-a")); await Settle();
            NavigateShell(RequestFor("__slide-c")); await Settle();
            NavigateShell(RequestFor("__slide-b"), fromSidebar: true); await Settle();
            NavigateShell(RequestFor("__slide-c")); await Settle();
            NavigateShell(RequestFor("__slide-d")); await Settle();
            NavigateShell(RequestFor("设置"), fromSidebar: true); await Settle();
            foreach (var (target, horizontal, dir) in new[]
            {
                ("__slide-d", false, -1), ("__slide-c", true, 0), ("__slide-b", true, 0), ("__slide-c", false, -1), ("__slide-a", true, 0)
            })
                await Probe(target, "mixed-back-" + routeSamples.Count, NavigationMode.Back, horizontal, dir, GoShellBack);
            foreach (var (target, horizontal, dir) in new[]
            {
                ("__slide-c", true, 0), ("__slide-b", false, 1), ("__slide-c", true, 0), ("__slide-d", true, 0), ("设置", false, 1)
            })
                await Probe(target, "mixed-forward-" + routeSamples.Count, NavigationMode.Forward, horizontal, dir, GoShellForward);

            NavigateShell(RequestFor("__slide-c")); await Settle();
            await Probe("搜索", "detail-to-search", NavigationMode.New, horizontal: false, 1, () => NavigateShell(RequestFor("搜索")));
            await Probe("__slide-c", "back-search-to-detail", NavigationMode.Back, horizontal: false, -1, GoShellBack);
            int historyCount = ContentFrame.BackStack.Count;
            Check(!NavigateShell(RequestFor("__slide-c")) && ContentFrame.BackStack.Count == historyCount,
                "Reselecting a cached detail created another history entry.");
            await Probe("创作", "sidebar-create", NavigationMode.New, horizontal: false, 1, () => NavigateShell(RequestFor("创作"), fromSidebar: true));
            Check(!ContentFrame.CanGoForward, "A new sidebar route retained stale Forward history.");
            await Probe("__slide-d", "create-to-detail", NavigationMode.New, horizontal: true, 0, () => NavigateShell(RequestFor("__slide-d")));
            await Probe("创作", "back-detail-to-create", NavigationMode.Back, horizontal: true, 0, GoShellBack);
            await Probe("__slide-c", "back-create-to-detail", NavigationMode.Back, horizontal: false, -1, GoShellBack);
            await Probe("创作", "forward-create", NavigationMode.Forward, horizontal: false, 1, GoShellForward);
            await Probe("__slide-d", "forward-detail-across-create", NavigationMode.Forward, horizontal: true, 0, GoShellForward);

            // Verify Home audio status click drills directly into Settings -> AudioAi subpage.
            OnHomeAudioDiagnosticsRequested(); await Settle();
            Check(Current() == SettingsAudioAiPageKey
                && ReferenceEquals(Navigation.SelectedItem, Navigation.SettingsItem)
                && AudioDiagnosticsCard.IsLoaded && AudioDiagnosticsCard.ActualHeight > 60,
                "Home audio diagnostics shortcut did not drill into Settings AudioAi subpage.");

            // Return to Settings root and verify Win11 drill-in & Back across all 6 subpages.
            ReturnToSettingsRoot(); await Settle();
            Check(Current() == "设置" && ReferenceEquals(Navigation.SelectedItem, Navigation.SettingsItem),
                "Returning to Settings root did not activate Settings overview page.");

            // Verify responsive proportional centered width curve, large-window scale curve, and live container alignment.
            double w600 = ComputeSettingsContentWidth(600);
            double w900 = ComputeSettingsContentWidth(900);
            double w1656 = ComputeSettingsContentWidth(1656);
            double w2460 = ComputeSettingsContentWidth(2460);
            double w3840 = ComputeSettingsContentWidth(3840);
            double sBase = ComputeSettingsScaleFactor(1120, 720);
            double sMid = ComputeSettingsScaleFactor(1680, 1000);
            double sLarge = ComputeSettingsScaleFactor(2460, 1360);
            Check(Math.Abs(w600 - 544) < 0.01 && Math.Abs(w900 - 844) < 0.01
                && w1656 > 1400 && w2460 > 2000 && Math.Abs(w3840 - 2200) < 0.01
                && w600 < w900 && w900 < w1656 && w1656 < w2460 && w2460 < w3840
                && Math.Abs(sBase) < 0.001 && sMid > 0.3 && sLarge > 0.95 && sBase < sMid && sMid < sLarge,
                $"Unexpected settings responsive curve: widths=({w600},{w900},{w1656},{w2460},{w3840}) scales=({sBase:F2},{sMid:F2},{sLarge:F2})");
            Check(AppearanceContentHost.HorizontalAlignment == HorizontalAlignment.Center
                && AppearanceContentHost.Width > 0
                && Math.Abs(AppearanceContentHost.Width - ComputeSettingsContentWidth(AppearancePanel.ActualWidth)) < 2.0,
                $"AppearanceContentHost layout mismatch: align={AppearanceContentHost.HorizontalAlignment}, width={AppearanceContentHost.Width}, viewport={AppearancePanel.ActualWidth}");

            await CheckSettingsHeader(AppearancePanelHost, "设置");
            foreach (string subKey in new[]
            {
                SettingsGeneralPageKey,
                SettingsLibraryPageKey,
                SettingsSingingPageKey,
                SettingsAudioAiPageKey,
                SettingsStoragePageKey,
                SettingsAboutPageKey
            })
            {
                OpenSettingsSubpage(subKey); await Settle();
                Check(Current() == subKey && ReferenceEquals(Navigation.SelectedItem, Navigation.SettingsItem),
                    $"Opening Settings subpage '{subKey}' failed or dropped Settings nav selection.");
                await CheckSettingsHeader((Grid)pageContent[subKey], subKey);
                if (subKey == SettingsAudioAiPageKey)
                {
                    NavigateToModelManager();
                    await Settle();
                    await CheckSettingsHeader((Grid)GetOrCreateModelManagerView().Content, ModelManagerPageKey);
                    Check(GoShellBack(), "Model manager must return to audio settings.");
                    await Settle();
                }
                Check(GoShellBack(), $"Going back from Settings subpage '{subKey}' was rejected.");
                await Settle();
                Check(Current() == "设置", $"Going back from '{subKey}' did not return to Settings root.");
            }
        }
        finally
        {
            NavigateShell(new("首页", this)); await Settle();
            foreach (string key in markers.Keys)
            {
                if (pageOwners.Remove(key, out var owner)) owner.Content = null;
                pageContent.Remove(key);
            }
        }
        return new { CheckCount = checks, RootCaptures = captures, ObservedDirectionSamples = observedDirections,
            DirectionCaptureStatus = observedDirections == 5 ? "Observed" : "Inconclusive: some or all captures contain only the settled endpoint.",
            AnimationsEnabled = systemUi.AnimationsEnabled, RouteSamples = routeSamples, MotionSamples = motionSamples,
            Limitations = "Synthetic isolated library and native Hyperlink Invoke / Frame history. Whole-card bidirectional vertical directions, settled transforms and horizontal detail axes are checked; endpoint-only captures do not prove motion direction. Physical keyboard/pointer behavior, actual horizontal/vertical animation and real-library visual acceptance remain manual." };
    }
}
