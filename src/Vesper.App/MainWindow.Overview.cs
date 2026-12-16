using System.Collections.Specialized;
using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;

namespace Vesper.App;

public sealed partial class MainWindow
{
    // 保持滚动属性集的强引用；滚动动画全部由合成线程求值。
    private sealed record OverviewMotion(ScrollViewer Viewer, CompositionPropertySet Scroll, CompositionPropertySet Metrics,
        double TitleWidthPerFontUnit, double TitleHeightPerFontUnit, double TitleLineHeightPerFontUnit)
    {
        internal float HeaderHeight = float.NaN;
        internal double NativeTitleFontSize = double.NaN;
        internal double BoundScaleFontSize = double.NaN;
        internal ExpressionAnimation? TitleScaleAnimation;
        internal string TitleText = "";
        internal InsetClip? HeroClip;
    }
    private readonly Dictionary<ListView, OverviewMotion> overviewMotions = [];
    private bool stripeRefreshQueued;
    private bool overviewScrolling;
    private bool overviewFastScrolling;
    private bool viewportSweepQueued;
    private int viewportSweepCount;
    private SongRowSurface? preparingOverviewSurface;
    private readonly DispatcherTimer overviewScrollSettleTimer = new() { Interval = TimeSpan.FromMilliseconds(140) };
    private readonly DispatcherTimer overviewSweepTimer = new() { Interval = TimeSpan.FromMilliseconds(64) };
    private long lastOverviewScroll;
    private double lastOverviewScrollOffset = double.NaN;
    private const int ScrollingMaxActiveListCoverLoads = 12;
    private string[] lastPrioritizedViewportIds = [];
    private readonly SongRowHoverGroup songHoverGroup = new();
    private object GetOverviewDiagnostics()
    {
        bool favorite = (ContentFrame.Content as ShellPage)?.PageKey == "收藏";
        var list = favorite ? FavoriteSongs : LibrarySongs;
        var panel = list.ItemsPanelRoot as ItemsStackPanel;
        return new
        {
            Page = favorite ? "Favorites" : "Library", TotalRows = list.Items.Count,
            RealizedRows = panel?.Children.Count ?? 0, FirstVisibleIndex = panel?.FirstVisibleIndex, LastVisibleIndex = panel?.LastVisibleIndex,
            Scrolling = overviewScrolling, ActiveThumbnailLoads = listCoverLoads.Count,
            ActiveMetadataReads = metadataTasks.Values.Count(task => !task.IsCompleted),
            viewModel.LastFilterMilliseconds, viewModel.LastCollectionMoves,
            ThemeSignals = themeSignals, ThemeRepaints = themeRepaints
        };
    }

    private static bool SkipAutoRowArtworkChecks() =>
        Environment.GetEnvironmentVariable("VESPER_RUNTIME_CHECK_PATH") is { Length: > 0 }
        || Environment.GetEnvironmentVariable("VESPER_SEARCH_CHECK_PATH") is { Length: > 0 };

    private ListView? ActiveOverviewSongList()
    {
        var key = (ContentFrame.Content as ShellPage)?.PageKey;
        return key == "曲库" ? LibrarySongs
            : key == "收藏" ? FavoriteSongs
            : key == "搜索" ? searchResults?.SongsList
            : key is not null && pageContent.GetValueOrDefault(key) is EntityDetailsView entity ? entity.SongList : null;
    }

    private void OnOverviewViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (closed) return;
        UpdateOverviewScrollbarView(sender, e);
        long now = Stopwatch.GetTimestamp();
        var scrollState = OverviewScrollbarFor(sender);
        double currentOffset = (sender as ScrollViewer)?.VerticalOffset ?? scrollState?.Viewer.VerticalOffset ?? 0;
        double elapsedMs = lastOverviewScroll != 0 ? Stopwatch.GetElapsedTime(lastOverviewScroll, now).TotalMilliseconds : 1000.0;
        double deltaOffset = double.IsNaN(lastOverviewScrollOffset) ? 0 : Math.Abs(currentOffset - lastOverviewScrollOffset);
        lastOverviewScroll = now;
        lastOverviewScrollOffset = currentOffset;

        bool dragging = scrollState?.Dragging ?? false;
        // Rapid consecutive non-intermediate scroll jumps (e.g. held PgDn or non-animated wheel)
        // also represent continuous scrolling; an isolated programmatic ChangeView settles immediately.
        bool rapidDiscreteScroll = !e.IsIntermediate && !dragging && elapsedMs < 70.0 && deltaOffset > 48.0;
        bool activelyScrolling = e.IsIntermediate || dragging || rapidDiscreteScroll;

        if (!activelyScrolling)
        {
            SettleOverviewScrolling(scrollState?.List);
            return;
        }

        double velocityPxPerSec = elapsedMs > 0.5 ? (deltaOffset * 1000.0 / elapsedMs) : 0;
        overviewFastScrolling = dragging || velocityPxPerSec > 2400.0;

        if (!overviewScrolling)
        {
            overviewScrolling = true;
            viewModel.SetPresentationScrolling(true);
        }
        overviewScrollSettleTimer.Start();
        if (!overviewSweepTimer.IsEnabled)
            overviewSweepTimer.Start();
    }

    private void SettleOverviewScrolling(ListView? explicitList = null)
    {
        overviewScrollSettleTimer.Stop();
        overviewSweepTimer.Stop();
        overviewScrolling = false;
        overviewFastScrolling = false;
        if (closed) return;
        OnOverviewScrollbarIdle();
        viewModel.SetPresentationScrolling(false);
        SweepViewportArtwork(explicitList);
    }

    private void OnOverviewScrollSettled(object? sender, object e)
    {
        if (Stopwatch.GetElapsedTime(lastOverviewScroll).TotalMilliseconds < 120) return;
        overviewScrollSettleTimer.Stop();
        overviewSweepTimer.Stop();
        overviewScrolling = false;
        overviewFastScrolling = false;
        if (closed) return;
        if (!IsAnyOverviewScrollbarDragging()) OnOverviewScrollbarIdle();
        viewModel.SetPresentationScrolling(false);
        SweepViewportArtwork();
    }

    private void OnOverviewSweepTick(object? sender, object e)
    {
        overviewSweepTimer.Stop();
        if (closed) return;
        if (!IsAnyOverviewScrollbarDragging() && Stopwatch.GetElapsedTime(lastOverviewScroll).TotalMilliseconds >= 55)
            overviewFastScrolling = false;
        SweepViewportArtwork();
        if (overviewScrolling) overviewSweepTimer.Start();
    }

    private void QueueVisibleRowMetadata(FrameworkElement row)
    {
        if (closed || SkipAutoRowArtworkChecks()) return;
        var song = row.DataContext as LibrarySongItem ?? (row.DataContext as SearchResultRow)?.Song;
        if (song is null) return;
        if (song.ListCover is not null) ResetRowCoverAnimation(row);
        if (!overviewScrolling && song.IsAvailable && !song.MetadataLoaded && song.MetadataRetryAfter <= DateTimeOffset.UtcNow)
            _ = LoadSongMetadataAsync(song, visibleOnly: true);
        if (song.ListCover is null && !TryAssignCachedThumbnail(song)
            && (!overviewScrolling || (!overviewSweepTimer.IsEnabled && !overviewScrollSettleTimer.IsEnabled)))
            ScheduleViewportArtworkSweep();
    }

    private void ScheduleViewportArtworkSweep()
    {
        if (closed || viewportSweepQueued || SkipAutoRowArtworkChecks()) return;
        viewportSweepQueued = true;
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            viewportSweepQueued = false;
            if (!closed) SweepViewportArtwork();
        }))
        {
            viewportSweepQueued = false;
        }
    }

    private void SweepViewportArtwork(ListView? explicitList = null)
    {
        if (closed || SkipAutoRowArtworkChecks()) return;
        viewportSweepCount++;
        EnsureArtworkCatalogCacheNonBlocking();
        var list = explicitList ?? ActiveOverviewSongList();
        if (list is null || !list.IsLoaded || list.Items.Count == 0)
        {
            TrimListCoverCache();
            return;
        }
        if (!TryGetViewportBounds(list, out int first, out int last, out int windowStart, out int windowEnd))
        {
            TrimListCoverCache();
            return;
        }

        bool scrolling = overviewScrolling;
        bool fastScroll = scrolling && overviewFastScrolling;
        var visibleSongs = new List<(LibrarySongItem Song, string ThumbKey, Uri? RemoteUri, string? LocalAudioPath)>(Math.Max(8, last - first + 1));
        var prefetchSongs = fastScroll
            ? null
            : new List<(LibrarySongItem Song, string ThumbKey, Uri? RemoteUri, string? LocalAudioPath)>(Math.Max(8, (windowEnd - windowStart + 1) - (last - first + 1)));
        var activeWindowSongs = new HashSet<LibrarySongItem>();
        HashSet<string>? graceKeys = listCoverLoads.Count > 0 ? new HashSet<string>(StringComparer.Ordinal) : null;
        List<string>? priorityIds = scrolling ? null : new List<string>();

        static LibrarySongItem? SongAt(ListView target, int index) => target.Items[index] switch
        {
            LibrarySongItem s => s,
            EntitySongRow row => row.Song,
            SearchResultRow searchRow => searchRow.Song,
            _ => null
        };

        void CollectIndex(int index, bool visible)
        {
            if (SongAt(list, index) is not { } song) return;
            activeWindowSongs.Add(song);
            bool hasKey = TryGetNormalizedThumbnailKey(song, out string thumbKey, out Uri? remoteUri, out string? localAudioPath);
            if (visible) visibleSongs.Add((song, thumbKey, remoteUri, localAudioPath));
            else prefetchSongs?.Add((song, thumbKey, remoteUri, localAudioPath));
            if (hasKey) graceKeys?.Add(thumbKey);
            if (priorityIds is not null
                && (!song.MetadataLoaded || (!IsOfflineMode && song.ListCover is null && (song.CoverUrl.Length == 0 || !HasKnownDiskThumbnailKey(thumbKey)))))
            {
                priorityIds.Add(song.Song.Id);
            }
        }

        for (int index = first; index <= last; index++) CollectIndex(index, visible: true);
        if (!fastScroll || graceKeys is not null)
        {
            for (int index = last + 1; index <= windowEnd; index++) CollectIndex(index, visible: false);
            for (int index = first - 1; index >= windowStart; index--) CollectIndex(index, visible: false);
        }

        if (graceKeys is not null)
        {
            // Keep a wider grace hysteresis band around the prefetch window so slight scrolling
            // does not prematurely abort nearly-finished cover downloads or local reads.
            int visibleSpan = Math.Max(8, last - first + 1);
            int graceStart = Math.Max(0, windowStart - Math.Clamp(visibleSpan, 8, 20));
            int graceEnd = Math.Min(list.Items.Count - 1, windowEnd + Math.Clamp(visibleSpan * 2, 12, 28));
            for (int index = graceStart; index < windowStart; index++)
            {
                if (SongAt(list, index) is { } song && TryGetNormalizedThumbnailKey(song, out string thumbKey, out _, out _))
                    graceKeys.Add(thumbKey);
            }
            for (int index = windowEnd + 1; index <= graceEnd; index++)
            {
                if (SongAt(list, index) is { } song && TryGetNormalizedThumbnailKey(song, out string thumbKey, out _, out _))
                    graceKeys.Add(thumbKey);
            }

            CancelOffscreenListCoverLoads(graceKeys);
        }

        if (priorityIds is { Count: > 0 } && !priorityIds.SequenceEqual(lastPrioritizedViewportIds))
        {
            lastPrioritizedViewportIds = priorityIds.ToArray();
            libraryEnrichment?.PrioritizeSongs(lastPrioritizedViewportIds);
        }

        foreach (var (song, thumbKey, remoteUri, localAudioPath) in visibleSongs)
        {
            if (!scrolling && song.IsAvailable && !song.MetadataLoaded && song.MetadataRetryAfter <= DateTimeOffset.UtcNow)
                _ = LoadSongMetadataAsync(song, visibleOnly: true);
            if (song.ListCover is null)
            {
                if (!TryAssignCachedThumbnailByKey(song, thumbKey))
                {
                    if (!fastScroll && thumbKey.Length > 0)
                    {
                        if (!scrolling || listCoverLoads.Count < ScrollingMaxActiveListCoverLoads)
                            _ = LoadListCoverResolvedAsync(song, thumbKey, remoteUri, localAudioPath, allowOffscreenPrefetch: false, allowQueue: false);
                    }
                    else if (!scrolling && thumbKey.Length == 0 && song.MetadataLoaded)
                    {
                        QueueViewportForegroundLookup(song);
                    }
                }
            }
            else TouchCachedThumbnailByKey(song, thumbKey);
        }

        if (prefetchSongs is not null)
        {
            foreach (var (song, thumbKey, remoteUri, localAudioPath) in prefetchSongs)
            {
                if (song.ListCover is null)
                {
                    if (!TryAssignCachedThumbnailByKey(song, thumbKey) && thumbKey.Length > 0)
                    {
                        if (!scrolling || listCoverLoads.Count < ScrollingMaxActiveListCoverLoads / 2)
                            _ = LoadListCoverResolvedAsync(song, thumbKey, remoteUri, localAudioPath, allowOffscreenPrefetch: true, allowQueue: false);
                    }
                }
                else TouchCachedThumbnailByKey(song, thumbKey);
            }
        }

        TrimListCoverCache(activeWindowSongs);
    }

    private static bool TryGetViewportBounds(ListView list, out int first, out int last, out int windowStart, out int windowEnd)
    {
        int count = list.Items.Count;
        if (count == 0 || list.ItemsPanelRoot is not ItemsStackPanel panel)
        {
            first = last = windowStart = windowEnd = -1;
            return false;
        }
        first = panel.FirstVisibleIndex;
        last = panel.LastVisibleIndex;
        if (first < 0 || last < first)
        {
            first = 0;
            last = Math.Min(count - 1, 15);
        }
        else
        {
            first = Math.Clamp(first, 0, count - 1);
            last = Math.Clamp(last, first, count - 1);
        }
        int visibleCount = Math.Max(8, last - first + 1);
        int aboveCount = Math.Clamp(visibleCount, 6, 16);
        int belowCount = Math.Clamp((int)Math.Ceiling(visibleCount * 1.5), 8, 20);
        windowStart = Math.Max(0, first - aboveCount);
        windowEnd = Math.Min(count - 1, last + belowCount);
        return true;
    }

    private bool IsSongInActiveWindow(LibrarySongItem song)
    {
        var list = ActiveOverviewSongList();
        if (list is null || !TryGetViewportBounds(list, out _, out _, out int windowStart, out int windowEnd))
            return false;
        for (int index = windowStart; index <= windowEnd; index++)
        {
            var item = list.Items[index] switch
            {
                LibrarySongItem s => s,
                EntitySongRow row => row.Song,
                SearchResultRow searchRow => searchRow.Song,
                _ => null
            };
            if (ReferenceEquals(item, song)) return true;
        }
        return false;
    }

    private bool IsSongVisible(LibrarySongItem song)
    {
        var list = ActiveOverviewSongList();
        if (list?.ItemsPanelRoot is not ItemsStackPanel panel) return false;
        int first = Math.Max(0, panel.FirstVisibleIndex);
        int last = Math.Min(list.Items.Count - 1, panel.LastVisibleIndex);
        for (int index = first; index <= last; index++)
        {
            var item = list.Items[index] switch
            {
                LibrarySongItem s => s,
                EntitySongRow row => row.Song,
                SearchResultRow searchRow => searchRow.Song,
                _ => null
            };
            if (ReferenceEquals(item, song) && list.ContainerFromIndex(index) is ListViewItem)
                return true;
        }
        return false;
    }

    private static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T target) return target;
            if (FindChild<T>(child) is { } nested) return nested;
        }
        return null;
    }
    private (Grid Page, Grid Hero, Canvas TitleMotion, TextBlock Title, TextBlock TitleExpanded, TextBlock TitleCompact,
        Grid Spacer, Grid ScrollRail, ScrollBar ScrollBar)
        GetOverviewParts(ListView list)
    {
        if (entityOverviews.TryGetValue(list, out var entity))
            return (entity.PageGrid, entity.HeroLayer, entity.TitleMotionHost, entity.HeroTitle,
                entity.HeroTitleExpanded, entity.HeroTitleCompact,
                entity.HeaderSpace, entity.ScrollRail, entity.ScrollBarPart);
        if (ReferenceEquals(list, CreationOverview))
            return (CreationPage, CreationHeroLayer, CreationTitleMotion, CreationTitleBold,
                CreationTitleExpanded, CreationTitleCompact,
                CreationHeaderSpace, CreationScrollRail, CreationScrollBar);
        if (ReferenceEquals(list, FavoriteSongs))
            return (FavoritesPage, FavoriteHeroLayer, FavoriteTitleMotion, FavoriteTitleBold,
                FavoriteTitleExpanded, FavoriteTitleCompact,
                FavoriteHeaderSpace, FavoriteScrollRail, FavoriteScrollBar);
        return (LibraryPage, LibraryHeroLayer, LibraryTitleMotion, LibraryTitleBold,
            LibraryTitleExpanded, LibraryTitleCompact,
            LibraryHeaderSpace, LibraryScrollRail, LibraryScrollBar);
    }

    private void OnOverviewLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ListView list) return;
        ConfigureOverview(list, rebind: true);
        SweepViewportArtwork(list);
    }
    private void OnOverviewSizeChanged(object sender, SizeChangedEventArgs e) =>
        ConfigureOverview(ReferenceEquals(sender, CreationPage) ? CreationOverview
            : ReferenceEquals(sender, FavoritesPage) ? FavoriteSongs : LibrarySongs);

    private void ConfigureOverview(ListView list, bool rebind = false)
    {
        var parts = GetOverviewParts(list);
        Grid page = parts.Page;
        overviewMotions.TryGetValue(list, out var existing);
        var scroll = FindChild<ScrollViewer>(list);
        if (page.ActualHeight <= 0 || page.ActualWidth <= 0 || scroll is null) return;
        ConfigureOverviewScrollbar(list, scroll);
        Grid hero = parts.Hero;
        Canvas titleMotion = parts.TitleMotion;
        TextBlock title = parts.Title;
        TextBlock titleExpanded = parts.TitleExpanded;
        TextBlock titleCompact = parts.TitleCompact;
        Grid spacer = parts.Spacer;
        float height = (float)Math.Max(64, Math.Round(page.ActualHeight * .382));
        hero.Height = height;
        entityOverviews.TryGetValue(list, out var entity);
        entity?.RefreshHeaderMetrics(height);
        bool library = ReferenceEquals(list, LibrarySongs);
        spacer.Height = height - 48 + (library ? 52 : 16);
        // Vertically center left-aligned empty states below the hero, leaving the library toolbar clear.
        ScrollViewer? emptyState = library ? LibraryEmptyState
            : ReferenceEquals(list, FavoriteSongs) ? FavoriteEmptyState
            : ReferenceEquals(list, CreationOverview) ? CreationEmptyState : null;
        if (emptyState is not null)
            emptyState.Margin = new Thickness(24, height + (library ? 52 : 0) + 24, 24, 24);
        if ((library || ReferenceEquals(list, FavoriteSongs)) && list.Footer is FrameworkElement footer)
            footer.Height = 0;
        bool refreshBindings = rebind || existing is not null && !ReferenceEquals(existing.Viewer, scroll);
        if (existing is not null)
        {
            existing.Metrics.InsertScalar("TitleLeftShift", (float)Math.Max(0, titleMotion.Margin.Left - 16));
            if (existing.TitleText != title.Text)
            {
                if (entity is null)
                {
                    title.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                    existing = existing with
                    {
                        TitleWidthPerFontUnit = title.DesiredSize.Width / title.FontSize,
                        TitleHeightPerFontUnit = title.DesiredSize.Height / title.FontSize,
                        TitleLineHeightPerFontUnit = title.LineHeight / title.FontSize
                    };
                }
                existing.TitleText = title.Text;
                overviewMotions[list] = existing;
            }
            if (!refreshBindings)
            {
                UpdateOverviewTitleLayout(existing, list, titleMotion, title, titleExpanded, titleCompact,
                    page.ActualWidth - titleMotion.Margin.Left - 32, height, entity);
                var currentVisual = ElementCompositionPreview.GetElementVisual(hero);
                if (existing.HeroClip is not null && !ReferenceEquals(currentVisual.Clip, existing.HeroClip))
                    currentVisual.Clip = existing.HeroClip;
                SyncOverviewBackground(list);
                return;
            }
            existing.Viewer.ViewChanged -= OnOverviewViewChanged;
        }
        var visual = ElementCompositionPreview.GetElementVisual(hero);
        var compositor = visual.Compositor;
        var properties = ElementCompositionPreview.GetScrollViewerManipulationPropertySet(scroll);
        var metrics = existing?.Metrics ?? compositor.CreatePropertySet();
        metrics.InsertScalar("TitleLeftShift", (float)Math.Max(0, titleMotion.Margin.Left - 16));
        // Measure the typeface proportions once. Background changes set the native
        // text size; only scrolling scales that correctly sized text down.
        OverviewMotion motion;
        if (existing is null)
        {
            title.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            motion = new(scroll, properties, metrics,
                title.DesiredSize.Width / title.FontSize, title.DesiredSize.Height / title.FontSize,
                title.LineHeight / title.FontSize);
        }
        else motion = existing with { Viewer = scroll, Scroll = properties };
        motion.TitleText = title.Text;
        overviewMotions[list] = motion;
        UpdateOverviewTitleLayout(motion, list, titleMotion, title, titleExpanded, titleCompact,
            page.ActualWidth - titleMotion.Margin.Left - 32, height, entity);
        scroll.ViewChanged += OnOverviewViewChanged;
        const string progress = "Clamp(-scroll.Translation.Y / Max(1, metrics.Height - 48), 0, 1)";
        ExpressionAnimation Expression(string formula)
        {
            var animation = compositor.CreateExpressionAnimation(formula);
            animation.SetReferenceParameter("scroll", properties);
            animation.SetReferenceParameter("metrics", metrics);
            return animation;
        }
        var clip = motion.HeroClip ??= compositor.CreateInsetClip();
        clip.StopAnimation("BottomInset");
        clip.BottomInset = (float)Math.Clamp(scroll.VerticalOffset, 0, Math.Max(0, height - 48));
        visual.Clip = clip;
        clip.StartAnimation("BottomInset", Expression($"({progress}) * (metrics.Height - 48)"));
        // Animate the shared title host through XAML facade properties, avoiding layout-owned offsets/scales.
        var translation = Expression($"Vector3(-metrics.TitleLeftShift * ({progress}), metrics.ExpandedTitleY * (1 - ({progress})) + 11 * ({progress}), 0)");
        translation.Target = "Translation";
        titleMotion.StartAnimation(translation);
        string visibleScale = $"metrics.ExpandedTitleScale * (1 - ({progress})) + metrics.CompactTitleScale * ({progress})";
        var scale = Expression($"Vector3({visibleScale}, {visibleScale}, 1)");
        scale.Target = "Scale";
        titleMotion.StartAnimation(scale);
        motion.TitleScaleAnimation = scale;
        motion.BoundScaleFontSize = title.FontSize;

        const string expandedGate = $"1 - Clamp((({progress}) - 0.001) * 1000, 0, 1)";
        const string compactGate = $"Clamp((({progress}) - 0.995) * 1000, 0, 1)";
        var expandedOpacity = Expression(expandedGate);
        expandedOpacity.Target = "Opacity";
        titleExpanded.StartAnimation(expandedOpacity);

        var motionOpacity = Expression($"(1 - ({expandedGate})) * (1 - ({compactGate}))");
        motionOpacity.Target = "Opacity";
        titleMotion.StartAnimation(motionOpacity);

        var compactOpacity = Expression(compactGate);
        compactOpacity.Target = "Opacity";
        titleCompact.StartAnimation(compactOpacity);
        if (entity is not null)
        {
            // This is the same title throughout the transition. Crop only its
            // extra lines as it collapses; never crossfade two layers of text.
            var titleVisual = ElementCompositionPreview.GetElementVisual(title);
            var titleClip = compositor.CreateInsetClip();
            titleVisual.Clip = titleClip;
            titleClip.StartAnimation("BottomInset", Expression($"Max(0, metrics.TitleHeight - metrics.TitleLineHeight) * ({progress})"));
            void Animate(UIElement target, string property, string formula)
            {
                var animation = Expression(formula);
                animation.Target = property;
                target.StartAnimation(animation);
            }
            // Shrink around the artwork's center and keep it inside the same
            // shrinking header as the title, rather than clipping off a full-size image.
            Animate(entity.HeroArtwork, "Scale", $"Vector3(1 - ({progress}), 1 - ({progress}), 1)");
            Animate(entity.HeroArtwork, "Translation", $"Vector3(metrics.ArtworkShiftX * ({progress}), metrics.ArtworkShiftY * ({progress}), 0)");
            Animate(entity.HeroArtwork, "Opacity", $"1 - Clamp((({progress}) - 0.35) / 0.65, 0, 1)");
            Animate(entity.HeroSubtitle, "Translation", $"Vector3(-metrics.TitleLeftShift * ({progress}), metrics.SubtitleShiftY * ({progress}), 0)");
            Animate(entity.HeroSubtitle, "Opacity", $"1 - ({progress})");
            Animate(entity.BannerHeroHost, "Opacity", $"1 - Clamp(({progress}) / 0.85, 0, 1)");
            Animate(entity.RefreshBackdrop, "Opacity", $"1 - Clamp(({progress}) / 0.85, 0, 1)");
            Animate(entity.RefreshBannerGlyph, "Opacity", $"1 - Clamp(({progress}) / 0.85, 0, 1)");
            Animate(entity.RefreshThemeGlyph, "Opacity", $"1 - metrics.HasBannerPhoto * (1 - Clamp(({progress}) / 0.85, 0, 1))");
        }
        if (library)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(LibraryActions, true);
            ElementCompositionPreview.GetElementVisual(LibraryActions).StartAnimation("Translation.Y",
                Expression($"metrics.Height * (1 - ({progress}))"));
        }
        SyncOverviewBackground(list);
    }

    private void UpdateOverviewTitleLayout(OverviewMotion motion, ListView list, Canvas titleMotion,
        TextBlock title, TextBlock titleExpanded, TextBlock titleCompact,
        double availableWidth, float height, EntityDetailsView? entity = null)
    {
        // Render native glyphs at the fitted size instead of enlarging a small cached
        // glyph layout. An unchanged fit does not invalidate text layout again.
        double fitFontSize = Math.Max(1, Math.Min(height * .46 / Math.Max(.01, motion.TitleHeightPerFontUnit),
            Math.Max(1, availableWidth - 2) / Math.Max(.01, motion.TitleWidthPerFontUnit)));
        if (entity is not null)
        {
            // Width constrains layout, not the font size: long names wrap into
            // the text column instead of becoming an ever-smaller single line.
            fitFontSize = entity.IsBannerHero
                ? Math.Clamp(height * .15, 28, 72)
                : Math.Clamp(height * .14, 26, 72);
            double widthLimit = entity.IsBannerHero
                ? Math.Max(1, availableWidth - Math.Max(0, titleMotion.Margin.Left - 32))
                : Math.Max(1, availableWidth);
            title.Width = widthLimit;
            title.MaxWidth = widthLimit;
            titleExpanded.Width = title.Width;
            titleExpanded.MaxWidth = title.MaxWidth;
            ToolTipService.SetToolTip(title, title.Text);
        }
        if (Math.Abs(title.FontSize - fitFontSize) > .01)
        {
            title.FontSize = fitFontSize;
            title.LineHeight = fitFontSize * motion.TitleLineHeightPerFontUnit;
        }
        if (Math.Abs(titleExpanded.FontSize - title.FontSize) > .01)
        {
            titleExpanded.FontSize = title.FontSize;
            titleExpanded.LineHeight = title.LineHeight;
        }
        double compactFont = Math.Min(24.0, title.FontSize);
        if (Math.Abs(titleCompact.FontSize - compactFont) > .01)
        {
            titleCompact.FontSize = compactFont;
            titleCompact.LineHeight = compactFont * motion.TitleLineHeightPerFontUnit;
        }
        if (motion.HeaderHeight != height)
        {
            motion.HeaderHeight = height;
            motion.Metrics.InsertScalar("Height", height);
        }
        if (motion.NativeTitleFontSize != title.FontSize)
        {
            motion.NativeTitleFontSize = title.FontSize;
            motion.Metrics.InsertScalar("TitleHeight", (float)(title.FontSize * motion.TitleHeightPerFontUnit));
            motion.Metrics.InsertScalar("ExpandedTitleScale", 1);
            motion.Metrics.InsertScalar("CompactTitleScale", (float)Math.Min(1, 24 / title.FontSize));
        }
        double titleHeight = title.FontSize * motion.TitleHeightPerFontUnit;
        double lineHeight = Math.Max(title.LineHeight, titleHeight);
        if (entity is not null)
        {
            double heightBudget = Math.Max(lineHeight, height - (entity.HasSubtitle ? 52 : 24));
            title.MaxLines = Math.Clamp((int)Math.Floor(heightBudget / lineHeight), 1, 3);
            titleExpanded.MaxLines = title.MaxLines;
            title.Measure(new Windows.Foundation.Size(title.Width, double.PositiveInfinity));
            titleHeight = Math.Max(lineHeight, title.DesiredSize.Height);
            motion.Metrics.InsertScalar("TitleHeight", (float)titleHeight);
            motion.Metrics.InsertScalar("TitleLineHeight", (float)lineHeight);
        }
        double expandedY = Math.Round(entity?.RefreshTextMetrics(height, titleHeight) ?? height - titleHeight - 16);
        titleExpanded.Margin = new Thickness(titleMotion.Margin.Left, expandedY, 0, 0);
        motion.Metrics.InsertScalar("ExpandedTitleY", (float)expandedY);
        if (entity is not null)
        {
            motion.Metrics.InsertScalar("HasBannerPhoto", entity.HasBannerPhoto ? 1f : 0f);
            var artwork = entity.HeroArtwork;
            motion.Metrics.InsertScalar("ArtworkShiftX", (float)(16 - artwork.Margin.Left - artwork.Width / 2));
            motion.Metrics.InsertScalar("ArtworkShiftY", (float)(24 - artwork.Margin.Top - artwork.Height / 2));
            double compactTitleHeight = lineHeight * Math.Min(1, 24 / title.FontSize);
            motion.Metrics.InsertScalar("SubtitleShiftY", (float)(11 + compactTitleHeight - entity.HeroSubtitle.Margin.Top));
        }
        if (motion.TitleScaleAnimation is { } scaleAnim && Math.Abs(title.FontSize - motion.BoundScaleFontSize) > 1.0)
        {
            motion.BoundScaleFontSize = title.FontSize;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!closed && ReferenceEquals(overviewMotions.GetValueOrDefault(list)?.TitleScaleAnimation, scaleAnim))
                {
                    titleMotion.StopAnimation(scaleAnim);
                    titleMotion.Scale = System.Numerics.Vector3.One;
                    titleMotion.StartAnimation(scaleAnim);
                }
            });
        }
    }

    private void OnOverviewContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        var surface = args.ItemContainer.ContentTemplateRoot as SongRowSurface
            ?? (args.ItemContainer.ContentTemplateRoot is { } root ? FindChild<SongRowSurface>(root) : null);
        if (surface is not null)
        {
            if (args.InRecycleQueue) { surface.SetHovered(false); ForgetSongRowArtwork(surface); }
            else
            {
                // Compiled templates may reuse their binding root without updating inherited DataContext.
                // Keep command handlers and the cover Image's binding on the current song as well.
                object item = args.Item is EntitySongRow row ? row.Song : args.Item;
                if (!ReferenceEquals(surface.DataContext, item))
                {
                    preparingOverviewSurface = surface;
                    try { surface.DataContext = item; }
                    finally { preparingOverviewSurface = null; }
                }
                ObserveSongRowArtwork(surface);
                QueueVisibleRowMetadata(surface);
                PaintSongRow(surface, args.ItemIndex);
            }
        }
        else if (!args.InRecycleQueue && args.Phase == 0)
            args.RegisterUpdateCallback(1, OnOverviewContainerChanging);
    }
    private void SetRowBrush(ListViewItem item, int index)
    {
        var surface = item.ContentTemplateRoot as SongRowSurface
            ?? (item.ContentTemplateRoot is { } root ? FindChild<SongRowSurface>(root) : null);
        if (surface is not null) PaintSongRow(surface, index);
    }
    private void PaintSongRow(SongRowSurface surface, int index)
    {
        if (index < 0) return;
        var normal = (Brush)Root.Resources[index % 2 == 0 ? "OverviewEvenBrush" : "OverviewOddBrush"];
        var hover = (Brush)Root.Resources[index % 2 == 0 ? "OverviewEvenHoverBrush" : "OverviewOddHoverBrush"];
        surface.HoverGroup = songHoverGroup;
        surface.Prepare(index, normal, hover);
    }
    private void PrepareLoadedSongRow(FrameworkElement row)
    {
        if (row is not SongRowSurface surface) return;
        for (DependencyObject? parent = row; parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is ListViewItem container)
            {
                int index = LibrarySongs.IndexFromContainer(container);
                if (index < 0) index = FavoriteSongs.IndexFromContainer(container);
                if (index < 0)
                    foreach (var list in entityOverviews.Keys)
                    { index = list.IndexFromContainer(container); if (index >= 0) break; }
                PaintSongRow(surface, index);
                return;
            }
    }

    private void OnOverviewRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (stripeRefreshQueued || closed) return;
        stripeRefreshQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            stripeRefreshQueued = false;
            if (closed) return;
            foreach (var list in new[] { LibrarySongs, FavoriteSongs, CreationOverview }.Concat(entityOverviews.Keys))
            {
                if (list.ItemsPanelRoot is Panel panel)
                    foreach (var container in panel.Children.OfType<ListViewItem>()) SetRowBrush(container, list.IndexFromContainer(container));
                ConfigureOverview(list);
            }
        });
    }
    private void ApplyOverviewTheme(bool dark)
    {
        ApplyHeroColors(dark);
        ((SolidColorBrush)Root.Resources["OverviewEvenBrush"]).Color = dark ? Windows.UI.Color.FromArgb(255, 43, 43, 43) : Windows.UI.Color.FromArgb(255, 250, 250, 250);
        ((SolidColorBrush)Root.Resources["OverviewOddBrush"]).Color = dark ? Windows.UI.Color.FromArgb(255, 34, 34, 34) : Windows.UI.Color.FromArgb(255, 239, 239, 239);
        ((SolidColorBrush)Root.Resources["OverviewEvenHoverBrush"]).Color = dark ? Windows.UI.Color.FromArgb(255, 56, 56, 56) : Windows.UI.Color.FromArgb(255, 255, 255, 255);
        ((SolidColorBrush)Root.Resources["OverviewOddHoverBrush"]).Color = dark ? Windows.UI.Color.FromArgb(255, 22, 22, 22) : Windows.UI.Color.FromArgb(255, 224, 224, 224);
        foreach (var list in new[] { LibrarySongs, FavoriteSongs }.Concat(entityOverviews.Keys))
            if (list.ItemsPanelRoot is Panel panel)
                foreach (var item in panel.Children.OfType<ListViewItem>())
                {
                    var surface = item.ContentTemplateRoot as SongRowSurface
                        ?? (item.ContentTemplateRoot is { } root ? FindChild<SongRowSurface>(root) : null);
                    surface?.RefreshHoverPalette();
                }
        RefreshQueueRowPalette();
    }
}
