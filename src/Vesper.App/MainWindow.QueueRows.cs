using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Vesper.Core;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private readonly SongRowHoverGroup queueHoverGroup = new();
    private bool queueRowSurfaceRefreshQueued;

    private Windows.UI.Color EffectiveQueueAccentColor =>
        appliedAccent.A > 0 ? appliedAccent : Windows.UI.Color.FromArgb(255, 0x39, 0xC5, 0xBB);

    private void PrepareQueueRowSurface(FrameworkElement element, QueueSongItem row)
    {
        if (element is not SongRowSurface surface) return;
        int index = Math.Max(0, row.Position - 1);
        bool prepare = surface.RowIndex != index || !ReferenceEquals(surface.HoverGroup, queueHoverGroup);
        surface.HoverGroup = queueHoverGroup;
        if (prepare)
        {
            var normal = (Brush)Root.Resources[index % 2 == 0 ? "OverviewEvenBrush" : "OverviewOddBrush"];
            var hover = (Brush)Root.Resources[index % 2 == 0 ? "OverviewEvenHoverBrush" : "OverviewOddHoverBrush"];
            surface.Prepare(index, normal, hover);
        }
        surface.SetAccompanimentVisual(
            row.IsAccompanimentReady,
            row.IsSeparating,
            row.SeparationFillFraction,
            EffectiveQueueAccentColor,
            appliedDark);
    }

    // Collection moves can keep the same realized container while changing its stripe index.
    // Coalesce repaints until the collection and its reused containers have settled.
    private void ScheduleQueueRowSurfaceRefresh()
    {
        if (closed || queueRowSurfaceRefreshQueued) return;
        queueRowSurfaceRefreshQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            queueRowSurfaceRefreshQueued = false;
            if (closed) return;
            foreach (var surface in RealizedQueueRowSurfaces())
                if (surface.DataContext is QueueSongItem row) PrepareQueueRowSurface(surface, row);
        });
    }

    private void RefreshQueueRowPalette()
    {
        var accent = EffectiveQueueAccentColor;
        foreach (var surface in RealizedQueueRowSurfaces())
        {
            surface.RefreshHoverPalette();
            surface.RefreshAccompanimentPalette(accent, appliedDark);
        }
        UpdateSingingQueueDrawer();
    }

    internal void RefreshQueueAccompanimentStates(string? songId = null)
    {
        if (closed) return;

        foreach (var row in queueRows)
        {
            if (songId is not null && !string.Equals(row.Entry.SongId, songId, StringComparison.Ordinal))
                continue;
            var state = ResolveQueueSongAccompanimentState(row.Song?.Song, row.IsAvailable);
            row.SetAccompanimentState(state);
        }

        if (currentQueueRow is not null
            && (songId is null || string.Equals(currentQueueRow.Entry.SongId, songId, StringComparison.Ordinal)))
        {
            var currentState = ResolveQueueSongAccompanimentState(currentQueueRow.Song?.Song, currentQueueRow.IsAvailable);
            currentQueueRow.SetAccompanimentState(currentState);
        }

        var accent = EffectiveQueueAccentColor;
        foreach (var surface in RealizedQueueRowSurfaces())
        {
            if (surface.DataContext is QueueSongItem row
                && (songId is null || string.Equals(row.Entry.SongId, songId, StringComparison.Ordinal)))
            {
                surface.SetAccompanimentVisual(
                    row.IsAccompanimentReady,
                    row.IsSeparating,
                    row.SeparationFillFraction,
                    accent,
                    appliedDark);
            }
        }

        UpdateQueuePreSeparationHeaderUi();
        UpdateSingingQueueDrawer();
    }

    private QueuePreSeparationHeaderState BuildCurrentQueuePreSeparationHeaderState()
    {
        var candidates = new List<QueueBatchCandidate>(queueRows.Count);
        foreach (var row in queueRows)
            candidates.Add(new QueueBatchCandidate(row.Entry.SongId, row.IsAvailable, row.AccompanimentState));
        return QueueAccompanimentPlanner.BuildHeaderState(candidates);
    }

    private void UpdateQueuePreSeparationHeaderUi()
    {
        if (closed) return;
        var header = BuildCurrentQueuePreSeparationHeaderState();
        bool hasPending = queueRows.Count > 0;
        bool canManage = !viewModel.ReadOnly;

        QueuePreSeparateAllButton.Visibility = hasPending ? Visibility.Visible : Visibility.Collapsed;
        QueuePreSeparateAllButton.IsEnabled = hasPending && canManage && header.CanTriggerPreSeparateAll;
        ToolTipService.SetToolTip(QueuePreSeparateAllButton, header.TooltipText);
        AutomationProperties.SetName(QueuePreSeparateAllButton, header.TooltipText);

        HomeSections.UpdateQueuePreSeparationState(header, visible: hasPending, canManage: canManage);
    }

    private IEnumerable<SongRowSurface> RealizedQueueRowSurfaces()
    {
        foreach (var list in new[] { QueueSongs, HomeSections.QueueList })
            if (list.ItemsPanelRoot is Panel panel)
                foreach (var item in panel.Children.OfType<ListViewItem>())
                    if (item.ContentTemplateRoot is SongRowSurface surface) yield return surface;
        if (FindChild<SongRowSurface>(QueueCurrentContent) is { } current) yield return current;
        if (FindChild<SongRowSurface>(HomeSections.CurrentQueueHost) is { } homeCurrent) yield return homeCurrent;
        if (queueDragFloating is not null && FindChild<SongRowSurface>(queueDragFloating) is { } dragged) yield return dragged;
    }
}
