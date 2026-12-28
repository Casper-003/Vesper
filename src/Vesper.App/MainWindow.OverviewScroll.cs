using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private readonly Dictionary<ListView, EdgeScrollBinding> overviewScrollbars = [];

    private void ConfigureOverviewScrollbar(ListView list, ScrollViewer viewer)
    {
        if (overviewScrollbars.TryGetValue(list, out var state))
        {
            if (ReferenceEquals(state.Viewer, viewer)) { state.Sync(); return; }
            DetachOverviewScrollbar(list);
        }
        var (rail, bar) = list == LibrarySongs ? (LibraryScrollRail, LibraryScrollBar)
            : list == FavoriteSongs ? (FavoriteScrollRail, FavoriteScrollBar)
            : (entityOverviews[list].ScrollRail, entityOverviews[list].ScrollBarPart);
        overviewScrollbars[list] = new(viewer, rail, bar, dragEnded: () => SettleOverviewScrolling(list));
        viewer.ViewChanged += OnOverviewViewChanged;
        list.Unloaded += OnOverviewUnloaded;
    }

    private void OnOverviewUnloaded(object sender, RoutedEventArgs args)
    {
        var list = (ListView)sender;
        if (list.IsLoaded) return;
        DetachOverviewScrollbar(list);
    }

    private void DetachOverviewScrollbar(ListView list)
    {
        if (!overviewScrollbars.Remove(list, out var state)) return;
        list.Unloaded -= OnOverviewUnloaded;
        state.Viewer.ViewChanged -= OnOverviewViewChanged;
        state.Dispose();
    }

    private bool IsAnyOverviewScrollbarDragging() => overviewScrollbars.Values.Any(state => state.Dragging);

    private void OnOverviewScrollbarIdle()
    {
        foreach (var state in overviewScrollbars.Values) state.Settle();
    }

    private void CloseOverviewScrollbars()
    {
        foreach (var list in overviewScrollbars.Keys.ToArray()) DetachOverviewScrollbar(list);
    }
}
