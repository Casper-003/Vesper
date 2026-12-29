using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Storage.Streams;
using Vesper.Core;

namespace Vesper.App;

public sealed partial class MainWindow
{
    // Isolated control regression mode. It never initializes the user's library or opens media.
    private async Task RunOverviewRuntimeChecksAsync()
    {
        string? outputPath = Environment.GetEnvironmentVariable("VESPER_RUNTIME_CHECK_PATH");
        if (string.IsNullOrWhiteSpace(outputPath)) return;
        bool previousCanSave = canSave;
        canSave = false;
        var clock = Stopwatch.StartNew();
        var failures = new List<string>();
        var samples = new List<OverviewRuntimeSample>();
        int paintedPixelChecks = 0, maximumContainers = 0, hoverChecks = 0;
        double hoverLoopMilliseconds = 0;
        object? layoutFeedback = null, overviewBackground = null, searchEntry = null;
        try
        {
            viewModel.Results.Clear();
            for (int i = 0; i < 1007; i++)
                viewModel.Results.Add(new(new Song($"runtime-{i:D4}", $"Runtime track {i:D4}", [$"synthetic-{i:D4}.mp4"]))
                { MetadataLoaded = true });
            ContentFrame.Navigate(typeof(ShellPage), new ShellNavigationRequest("曲库", this));
            LibrarySongs.IsHitTestVisible = false;
            await Task.Delay(350);
            Root.UpdateLayout();
            if (!overviewScrollbars.ContainsKey(LibrarySongs))
                failures.Add("Initial Library route must keep its overview scrollbar attached without manual ConfigureOverview.");
            await Task.Delay(80);
            var scroll = FindChild<ScrollViewer>(LibrarySongs) ?? throw new InvalidOperationException("List ScrollViewer was not created.");
            if (scroll.ViewportHeight <= 0 || LibrarySongs.ActualHeight <= 0)
                throw new InvalidOperationException("List has no finite viewport.");

            if (FavoriteNavigationIcon.FontSize != 20 || FavoriteNavigationIcon.Glyph != "\uE734")
                failures.Add("Navigation must use the standard 20px Fluent favorite star.");
            double[] fractions = [0, .01, .15, .95, .4, .8, .25, .65, .05, 1, .3, .9, .1, .7, .55, .2, .97, .38, .05, .88, .02, .78, .33, .99];
            for (int step = 0; step < fractions.Length; step++)
            {
                if (clock.Elapsed.TotalSeconds > 20) throw new TimeoutException("Control regression exceeded its 20 second budget.");
                double target = scroll.ScrollableHeight * fractions[step];
                var stepClock = Stopwatch.StartNew();
                scroll.ChangeView(null, target, null, true);
                LibrarySongs.UpdateLayout();
                double synchronousMilliseconds = stepClock.Elapsed.TotalMilliseconds;
                await Task.Delay(40);
                LibrarySongs.UpdateLayout();
                if (LibrarySongs.ItemsPanelRoot is not ItemsStackPanel panel)
                    throw new InvalidOperationException("List no longer uses a virtualizing ItemsStackPanel.");
                var containers = panel.Children.OfType<ListViewItem>()
                    .Where(item => LibrarySongs.IndexFromContainer(item) >= 0).ToArray();
                maximumContainers = Math.Max(maximumContainers, containers.Length);
                var visible = new List<(int Index, SongRowSurface Surface, Point Position)>();
                foreach (var container in containers)
                {
                    int index = LibrarySongs.IndexFromContainer(container);
                    if (container.ContentTemplateRoot is not SongRowSurface surface)
                    { failures.Add($"step {step}: missing row content at index {index}"); continue; }
                    var position = surface.TransformToVisual(LibrarySongs).TransformPoint(default);
                    if (position.Y < 1 || position.Y + surface.ActualHeight >= LibrarySongs.ActualHeight - 1) continue;
                    visible.Add((index, surface, position));
                    if (surface.ActualHeight != 56 || Math.Abs(surface.ActualWidth - LibrarySongs.ActualWidth) > 1
                        || surface.ColumnDefinitions.Count != 9 || surface.ColumnDefinitions[4].Width.IsStar != (LibrarySongs.ActualWidth >= 626)
                        || surface.FindName("RowNumber") is not TextBlock number || number.Text != (index + 1).ToString()
                        || Math.Abs(surface.ColumnDefinitions[2].ActualWidth - LibraryColumns.ColumnDefinitions[2].ActualWidth) > 1)
                        failures.Add($"step {step}: recycled row {index} no longer matches the full-width sticky columns.");
                    if (!ReferenceEquals(surface.DataContext, viewModel.Results[index]))
                        failures.Add($"step {step}: stale row context at {index}");
                    if (surface.Background is not null || surface.FindName("SongDivider") is not Border
                            { Height: 1, Background: SolidColorBrush { Color.A: > 0 } } divider
                        || Math.Abs(divider.ActualWidth - surface.ActualWidth + 90) > 1
                        || container.Background is not SolidColorBrush { Color.A: 0 })
                        failures.Add($"step {step}: wrong row fill or divider at {index}");
                }
                var indices = visible.Select(row => row.Index).Order().ToArray();
                if (indices.Length == 0) failures.Add($"step {step}: no fully visible rows");
                for (int i = 1; i < indices.Length; i++)
                    if (indices[i] != indices[i - 1] + 1) failures.Add($"step {step}: non-contiguous visible indices");
                // Capture both ends and intermediate recycled viewports, before any pointer sweep can repair them.
                if (step % 4 == 0 || step == fractions.Length - 1)
                {
                    var bitmap = new RenderTargetBitmap();
                    await bitmap.RenderAsync(LibrarySongs);
                    var buffer = await bitmap.GetPixelsAsync();
                    byte[] pixels = new byte[checked((int)buffer.Length)];
                    using (var reader = DataReader.FromBuffer(buffer)) reader.ReadBytes(pixels);
                    if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0 || pixels.Length == 0)
                        throw new InvalidOperationException("RenderTargetBitmap returned no rendered pixels.");
                    double sx = bitmap.PixelWidth / LibrarySongs.ActualWidth;
                    double sy = bitmap.PixelHeight / LibrarySongs.ActualHeight;
                    foreach (var row in visible)
                    {
                        int x = (int)((row.Position.X + row.Surface.ActualWidth * .7) * sx);
                        int y = (int)Math.Round((row.Position.Y + row.Surface.ActualHeight) * sy);
                        if (x < 0 || x >= bitmap.PixelWidth || y < 6 || y >= bitmap.PixelHeight - 1) continue;
                        int Alpha(int line) => pixels[(line * bitmap.PixelWidth + x) * 4 + 3];
                        int fill = Alpha(y - 5);
                        // Round both edges of the one-DIP stroke into the captured pixel grid.
                        int first = Math.Max(0, (int)Math.Floor((row.Position.Y + row.Surface.ActualHeight - 1) * sy));
                        int divider = Enumerable.Range(first, y - first + 1).Max(Alpha);
                        paintedPixelChecks++;
                        if (fill > 3 || divider <= fill)
                            failures.Add($"step {step}: row {row.Index} should paint only a divider at the lower edge, alpha {fill}/{divider}.");
                    }
                }
                samples.Add(new(step, Math.Round(scroll.VerticalOffset, 1), containers.Length, indices.Length,
                    indices.FirstOrDefault(-1), indices.LastOrDefault(-1), Math.Round(synchronousMilliseconds, 3),
                    Math.Round(stepClock.Elapsed.TotalMilliseconds, 3)));
            }
            if (maximumContainers >= 200) failures.Add($"Too many native containers realized: {maximumContainers}/1007.");
            if (paintedPixelChecks == 0) failures.Add("No actual painted row pixels were checked.");

            if (LibrarySongs.ItemsPanelRoot is ItemsStackPanel lastPanel)
            {
                var pair = lastPanel.Children.OfType<ListViewItem>()
                    .Where(item => LibrarySongs.IndexFromContainer(item) >= 0)
                    .Take(2).ToArray();
                if (pair.Length != 2) failures.Add("Not enough realized row surfaces for hover/recycle regression.");
                else
                {
                    if (pair[0].ContentTemplateRoot is SongRowSurface row && row.DataContext is LibrarySongItem model
                        && row.FindName("StarButton") is SongActionButton star)
                    {
                        if (star.Opacity != 0 || model.FavoriteGlyph != "\uE734") failures.Add("An idle unstarred row must hide its empty star.");
                        model.IsFavorite = true;
                        if (star.Opacity <= 0 || model.FavoriteGlyph != "\uE735") failures.Add("A favorite must keep its filled star.");
                        model.IsFavorite = false;
                        foreach (var button in row.Children.OfType<SongActionButton>())
                        {
                            button.SetPressed(true);
                            if (button.Scale.X >= 1 || button.Width != 26 || button.Height != 26 || button.Content is not FontIcon { FontSize: 12 })
                                failures.Add("Mini actions must shrink on press and have equal dimensions.");
                            button.SetPressed(false);
                            if (button.Scale.X != 1) failures.Add("Mini action did not return to its normal size.");
                        }
                    }
                    else failures.Add("Missing native star button.");
                    var savedTheme = Root.RequestedTheme;
                    Windows.UI.Color? previousHover = null;
                    foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
                    {
                        Root.RequestedTheme = theme;
                        await Task.Delay(100);
                        Windows.UI.Color? hover = null;
                        foreach (var item in pair)
                        {
                            var presenter = FindChild<ListViewItemPresenter>(item);
                            if (presenter?.PointerOverBackground is not SolidColorBrush over
                                || presenter.PressedBackground is not SolidColorBrush pressed
                                || presenter.CornerRadius.TopLeft != 8 || over.Color.A == 0 || pressed.Color.A == 0
                                || pressed.Color == over.Color || hover is not null && hover != over.Color
                                || item.ContentTemplateRoot is not SongRowSurface { Background: null })
                                failures.Add($"{theme}: native hover and press must be distinct and identical across adjacent rows.");
                            else hover = over.Color;
                            hoverChecks += 2;
                        }
                        if (hover == previousHover) failures.Add("Native hover did not follow the theme change.");
                        previousHover = hover;
                    }
                    Root.RequestedTheme = savedTheme;
                    var hoverClock = Stopwatch.StartNew();
                    for (int i = 0; i < 1000; i++)
                    {
                        VisualStateManager.GoToState(pair[i % 2], "PointerOver", false);
                        VisualStateManager.GoToState(pair[(i + 1) % 2], "Normal", false);
                    }
                    hoverLoopMilliseconds = hoverClock.Elapsed.TotalMilliseconds;
                    foreach (var item in pair) VisualStateManager.GoToState(item, "Normal", false);
                }
            }
            layoutFeedback = await CheckOverviewFeedbackAsync(failures);
            overviewBackground = await CheckOverviewBackgroundAsync(failures);
            searchEntry = await CheckSearchEntryAsync(failures);
        }
        catch (Exception ex) { failures.Add(ex.ToString()); }
        finally
        {
            try
            {
                var report = new
                {
                    Passed = failures.Count == 0, SongCount = 1007, ViewportJumps = samples.Count,
                    MaximumRealizedContainers = maximumContainers, PaintedPixelChecks = paintedPixelChecks,
                    HoverAndRecycleChecks = hoverChecks, ThousandHoverStateChangesMilliseconds = Math.Round(hoverLoopMilliseconds, 3),
                    LayoutFeedback = layoutFeedback, OverviewBackground = overviewBackground, SearchEntry = searchEntry,
                    ElapsedMilliseconds = Math.Round(clock.Elapsed.TotalMilliseconds, 1), Samples = samples, Failures = failures,
                    Limitations = "Isolated synthetic controls; programmatic ChangeView/layout and direct hover-state calls, not physical pointer timing, media IO, display capture or visual acceptance. RenderTargetBitmap checks transparent rows, divider pixels and compact headers using a test-only opaque Mica substitute; native presenter checks verify hover/press brushes, not rendered hover pixels."
                };
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
                await File.WriteAllTextAsync(outputPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            }
            finally
            {
                try { Close(); }
                finally { canSave = previousCanSave; }
            }
        }
    }
    private sealed record OverviewRuntimeSample(int Step, double Offset, int RealizedContainers, int VisibleRows,
        int FirstIndex, int LastIndex, double SynchronousLayoutMilliseconds, double TotalStepMilliseconds);
}
