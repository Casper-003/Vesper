using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Windows.Foundation;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private sealed record CatalogHeaderMotion(ScrollViewer Viewer, CompositionPropertySet Scroll,
        CompositionPropertySet Metrics, InsetClip WashClip);

    private readonly Dictionary<ListView, CatalogHeaderMotion> catalogMotions = [];

    private void OnCatalogSizeChanged(object sender, SizeChangedEventArgs args) =>
        ConfigureOverview(ReferenceEquals(sender, LibraryPage) ? LibrarySongs : FavoriteSongs);

    private void ConfigureCatalogHeader(ListView list, ScrollViewer viewer)
    {
        bool library = list == LibrarySongs;
        var page = library ? LibraryPage : FavoritesPage;
        if (page.ActualHeight <= 0 || page.ActualWidth <= 0) return;
        var header = library ? LibraryHeader : FavoriteHeader;
        var wash = library ? LibraryAmbientWash : FavoriteAmbientWash;
        var space = library ? LibraryHeaderSpace : FavoriteHeaderSpace;
        var title = library ? LibraryTitleBold : FavoriteTitleBold;
        var motion = library ? LibraryTitleMotion : FavoriteTitleMotion;
        var fill = library ? LibraryCompactFill : FavoriteCompactFill;
        var columns = library ? LibraryColumns : FavoriteColumns;
        var empty = library ? LibraryEmptyState : FavoriteEmptyState;
        double height = Math.Max(100, Math.Round(page.ActualHeight * .26));
        double distance = Math.Max(1, height - 48);
        header.Height = height;
        space.Height = distance;
        empty.Margin = new Thickness(0, distance, 0, 0);
        title.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double fit = title.FontSize * (page.ActualWidth - 36) / Math.Max(1, title.DesiredSize.Width);
        double size = Math.Min(Math.Clamp(height * .4, 64, 72), Math.Max(22, Math.Floor(fit)));
        if (Math.Abs(title.FontSize - size) > .5) title.FontSize = size;
        title.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

        // The list reserves only the compact bar + column row. Its scrolling spacer
        // and the independent heading use the same travel distance, including on return.
        var scroll = ElementCompositionPreview.GetScrollViewerManipulationPropertySet(viewer);
        var washVisual = ElementCompositionPreview.GetElementVisual(wash);
        if (!catalogMotions.TryGetValue(list, out var catalogMotion) || !ReferenceEquals(catalogMotion.Viewer, viewer))
        {
            var metrics = catalogMotion?.Metrics ?? scroll.Compositor.CreatePropertySet();
            var clip = catalogMotion?.WashClip ?? scroll.Compositor.CreateInsetClip();
            catalogMotion = new(viewer, scroll, metrics, clip);
            catalogMotions[list] = catalogMotion;
        }
        catalogMotion.Metrics.InsertScalar("Height", (float)height);
        catalogMotion.WashClip.StopAnimation(nameof(InsetClip.BottomInset));
        catalogMotion.WashClip.BottomInset = (float)Math.Clamp(viewer.VerticalOffset, 0, Math.Max(0, height - 48));
        washVisual.Clip = catalogMotion.WashClip;
        var washBottom = scroll.Compositor.CreateExpressionAnimation("Clamp(-scroll.Translation.Y, 0, Max(0, metrics.Height - 48))");
        washBottom.SetReferenceParameter("scroll", scroll);
        washBottom.SetReferenceParameter("metrics", catalogMotion.Metrics);
        catalogMotion.WashClip.StartAnimation(nameof(InsetClip.BottomInset), washBottom);

        const string progress = "Clamp(-scroll.Translation.Y / distance, 0, 1)";
        void Bind(UIElement element, string target, string expression)
        {
            var animation = scroll.Compositor.CreateExpressionAnimation(expression);
            animation.SetReferenceParameter("scroll", scroll);
            animation.SetScalarParameter("distance", (float)distance);
            animation.SetScalarParameter("ratio", (float)(22 / title.FontSize));
            animation.SetScalarParameter("startY", (float)Math.Max(0, height - title.DesiredSize.Height - 8));
            animation.SetScalarParameter("endY", (float)((48 - title.DesiredSize.Height * 22 / title.FontSize) / 2));
            animation.Target = target;
            element.StartAnimation(animation);
        }
        string scale = $"Lerp(1, ratio, {progress})";
        Bind(motion, "Scale", $"Vector3({scale}, {scale}, 1)");
        Bind(motion, "Translation", $"Vector3(0, Lerp(startY, endY, {progress}), 0)");
        Bind(columns, "Translation", $"Vector3(0, distance * (1 - {progress}), 0)");
        Bind(fill, "Opacity", "Clamp(-scroll.Translation.Y - distance + 1, 0, 1)");
        SyncOverviewBackground(list);
    }
}
