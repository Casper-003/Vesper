using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Hosting;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private ListView? overviewBackdropList;
    private InsetClip? overviewBackdropClip;
    private object? overviewBackdropMotion;

    private FrameworkElement GetOverviewHeroLayer(ListView list) =>
        list == LibrarySongs ? LibraryHeader
        : list == FavoriteSongs ? FavoriteHeader
        : entityOverviews[list].HeroLayer;

    private void PrepareOverviewBackground(string key, string? songId)
    {
        overviewBackdropList = songId is not null ? null
            : key == "曲库" ? LibrarySongs
            : key == "收藏" ? FavoriteSongs
            : pageContent.GetValueOrDefault(key) is EntityDetailsView entity ? entity.SongList : null;
        OverviewBackdrop.Visibility = overviewBackdropList is null ? Visibility.Collapsed : Visibility.Visible;
        if (overviewBackdropList is { } list)
        {
            OverviewBackdrop.Background = GetOverviewHeroBrush(list);
            // The existing page still moves in Frame. This separate color layer
            // only fills the gap it uncovers, using the same height and scroll clip.
            OverviewBackdrop.SetBinding(FrameworkElement.HeightProperty, new Binding
            {
                Source = GetOverviewHeroLayer(list),
                Path = new PropertyPath(nameof(FrameworkElement.Height)),
                Mode = BindingMode.OneWay
            });
            SyncOverviewBackground(list);
        }
        else
        {
            OverviewBackdrop.ClearValue(FrameworkElement.HeightProperty);
            overviewBackdropClip?.StopAnimation(nameof(InsetClip.BottomInset));
            overviewBackdropMotion = null;
        }
    }

    private void SyncOverviewBackground(ListView list)
    {
        if (closed || !ReferenceEquals(list, overviewBackdropList)) return;
        OverviewBackdrop.Background = GetOverviewHeroBrush(list);
        var visual = ElementCompositionPreview.GetElementVisual(OverviewBackdrop);
        var clip = overviewBackdropClip ??= visual.Compositor.CreateInsetClip();
        bool reattached = !ReferenceEquals(visual.Clip, clip);
        if (reattached) visual.Clip = clip;
        ScrollViewer viewer;
        CompositionPropertySet scroll;
        CompositionPropertySet metrics;
        object motionKey;
        if (overviewMotions.TryGetValue(list, out var entityMotion))
        {
            viewer = entityMotion.Viewer;
            scroll = entityMotion.Scroll;
            metrics = entityMotion.Metrics;
            motionKey = entityMotion;
        }
        else if (catalogMotions.TryGetValue(list, out var catalogMotion))
        {
            viewer = catalogMotion.Viewer;
            scroll = catalogMotion.Scroll;
            metrics = catalogMotion.Metrics;
            motionKey = catalogMotion;
        }
        else
        {
            clip.StopAnimation(nameof(InsetClip.BottomInset));
            clip.BottomInset = 0;
            overviewBackdropMotion = null;
            return;
        }
        if (!reattached && ReferenceEquals(motionKey, overviewBackdropMotion)) return;
        clip.StopAnimation(nameof(InsetClip.BottomInset));
        overviewBackdropMotion = motionKey;
        clip.BottomInset = (float)Math.Clamp(viewer.VerticalOffset, 0,
            Math.Max(0, GetOverviewHeroLayer(list).Height - 48));
        // Both layers read the current scroll source directly. Chaining an
        // animated Visual.Clip through another expression can retain a stale
        // clip value when a cached page leaves and re-enters the Frame.
        var bottom = visual.Compositor.CreateExpressionAnimation("Clamp(-scroll.Translation.Y, 0, Max(0, metrics.Height - 48))");
        bottom.SetReferenceParameter("scroll", scroll);
        bottom.SetReferenceParameter("metrics", metrics);
        clip.StartAnimation(nameof(InsetClip.BottomInset), bottom);
    }
}
