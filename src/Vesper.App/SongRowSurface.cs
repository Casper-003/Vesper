using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;

namespace Vesper.App;

// Native ListViewItemPresenter owns hover and press. Only queue rows need composition overlays.
public sealed partial class SongRowSurface : Grid
{
    private Grid? overlayHost;
    private ContainerVisual? layerRoot;
    private ContainerVisual? accompanimentClipVisual;
    private CompositionRoundedRectangleGeometry? accompanimentClipGeometry;
    private SpriteVisual? progressVisual;
    private CompositionColorBrush? progressColor;
    private ShapeVisual? readyBarVisual;
    private CompositionRoundedRectangleGeometry? readyBarGeometry;
    private CompositionColorBrush? readyBarColor;

    private bool accompanimentReady;
    private bool accompanimentSeparating;
    private double accompanimentFillFraction;
    private Windows.UI.Color accompanimentAccent = Windows.UI.Color.FromArgb(255, 0x39, 0xC5, 0xBB);
    private bool accompanimentDark = true;

    internal Image? CoverImageCache { get; set; }
    internal bool HasReadyAccompanimentBar => readyBarVisual?.Opacity > 0.5f;
    internal bool HasSeparatingProgressFill => progressVisual?.Opacity > 0.5f;
    internal double AccompanimentFillFraction => accompanimentFillFraction;

    public SongRowSurface()
    {
        Loaded += SongColumns.AttachRow;
        Unloaded += (_, _) => Detach();
        DataContextChanged += (_, _) => BindSong();
    }

    internal void SetAccompanimentVisual(bool isReady, bool isSeparating, double fillFraction, Windows.UI.Color accentColor, bool isDark)
    {
        double clamped = isSeparating ? Math.Clamp(fillFraction, 0.0, 1.0) : 0.0;
        accompanimentReady = isReady && !isSeparating;
        accompanimentSeparating = isSeparating;
        accompanimentFillFraction = clamped;
        accompanimentAccent = accentColor;
        accompanimentDark = isDark;
        ApplyAccompanimentVisualState();
    }

    internal void ClearAccompanimentVisual()
    {
        accompanimentReady = false;
        accompanimentSeparating = false;
        accompanimentFillFraction = 0.0;
        if (progressVisual is not null) progressVisual.Opacity = 0f;
        if (readyBarVisual is not null) readyBarVisual.Opacity = 0f;
    }

    internal void RefreshAccompanimentPalette(Windows.UI.Color accentColor, bool isDark)
    {
        accompanimentAccent = accentColor;
        accompanimentDark = isDark;
        UpdateAccompanimentBrushes();
    }

    private void EnsureAccompanimentVisuals()
    {
        if (accompanimentClipVisual is not null) return;
        overlayHost = new Grid { IsHitTestVisible = false, Margin = new Thickness(-8) };
        Children.Insert(0, overlayHost);
        overlayHost.SizeChanged += (_, e) => ResizeAccompanimentVisuals((float)e.NewSize.Width, (float)e.NewSize.Height);
        var compositor = ElementCompositionPreview.GetElementVisual(overlayHost).Compositor;
        layerRoot = compositor.CreateContainerVisual();
        ElementCompositionPreview.SetElementChildVisual(overlayHost, layerRoot);

        accompanimentClipGeometry = compositor.CreateRoundedRectangleGeometry();
        accompanimentClipGeometry.CornerRadius = new Vector2(8);
        accompanimentClipVisual = compositor.CreateContainerVisual();
        accompanimentClipVisual.Clip = compositor.CreateGeometricClip(accompanimentClipGeometry);

        progressColor = compositor.CreateColorBrush();
        progressVisual = compositor.CreateSpriteVisual();
        progressVisual.Brush = progressColor;
        progressVisual.Opacity = 0f;

        readyBarGeometry = compositor.CreateRoundedRectangleGeometry();
        readyBarGeometry.CornerRadius = new Vector2(1.5f);
        readyBarColor = compositor.CreateColorBrush();
        var barShape = compositor.CreateSpriteShape(readyBarGeometry);
        barShape.FillBrush = readyBarColor;
        readyBarVisual = compositor.CreateShapeVisual();
        readyBarVisual.Shapes.Add(barShape);
        readyBarVisual.Opacity = 0f;

        accompanimentClipVisual.Children.InsertAtBottom(progressVisual);
        accompanimentClipVisual.Children.InsertAtTop(readyBarVisual);
        layerRoot.Children.InsertAtTop(accompanimentClipVisual);

        UpdateAccompanimentBrushes();
        ResizeAccompanimentVisuals((float)overlayHost!.ActualWidth, (float)overlayHost!.ActualHeight);
    }

    private void ApplyAccompanimentVisualState()
    {
        if (!accompanimentReady && !accompanimentSeparating)
        {
            if (progressVisual is not null) progressVisual.Opacity = 0f;
            if (readyBarVisual is not null) readyBarVisual.Opacity = 0f;
            return;
        }

        EnsureAccompanimentVisuals();
        UpdateAccompanimentBrushes();
        ResizeAccompanimentVisuals((float)overlayHost!.ActualWidth, (float)overlayHost!.ActualHeight);

        if (progressVisual is not null)
            progressVisual.Opacity = accompanimentSeparating ? 1f : 0f;
        if (readyBarVisual is not null)
            readyBarVisual.Opacity = accompanimentReady ? 1f : 0f;
    }

    private void UpdateAccompanimentBrushes()
    {
        if (progressColor is not null)
        {
            byte fillAlpha = accompanimentDark ? (byte)0x26 : (byte)0x20;
            var fillCol = Windows.UI.Color.FromArgb(fillAlpha, accompanimentAccent.R, accompanimentAccent.G, accompanimentAccent.B);
            if (progressColor.Color != fillCol) progressColor.Color = fillCol;
        }
        if (readyBarColor is not null)
        {
            var barCol = Windows.UI.Color.FromArgb(0xD8, accompanimentAccent.R, accompanimentAccent.G, accompanimentAccent.B);
            if (readyBarColor.Color != barCol) readyBarColor.Color = barCol;
        }
    }

    private void ResizeAccompanimentVisuals(float w, float h)
    {
        if (accompanimentClipVisual is null || accompanimentClipGeometry is null) return;
        var fullSize = new Vector2(w, h);
        layerRoot!.Size = fullSize;
        if (accompanimentClipVisual.Size != fullSize)
        {
            accompanimentClipVisual.Size = fullSize;
            accompanimentClipGeometry.Size = fullSize;
        }
        if (progressVisual is not null)
        {
            float fillW = (float)(w * accompanimentFillFraction);
            progressVisual.Size = new Vector2(fillW, h);
        }
        if (readyBarVisual is not null && readyBarGeometry is not null)
        {
            const float barW = 3f;
            float insetY = h >= 36f ? 10f : Math.Max(4f, h * 0.2f);
            float barH = Math.Max(10f, h - insetY * 2f);
            readyBarVisual.Size = new Vector2(barW, barH);
            readyBarGeometry.Size = new Vector2(barW, barH);
            readyBarVisual.Offset = new Vector3(0f, insetY, 0f);
        }
    }
}
