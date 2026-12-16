using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Vesper.App;

internal sealed class SongRowHoverGroup
{
    private SongRowSurface? current;
    internal void Enter(SongRowSurface row)
    {
        if (!ReferenceEquals(current, row))
        {
            current?.ApplyHoverState(false);
            current = row;
        }
        row.ApplyHoverState(true);
    }
    internal void Leave(SongRowSurface row)
    {
        if (ReferenceEquals(current, row)) current = null;
        row.ApplyHoverState(false);
    }
}

// Stable XAML stripe; pointer feedback and queue accompaniment overlays use cached composition layers below row content.
public sealed class SongRowSurface : Grid
{
    private Brush? normalBrush, hoverBrush;
    private readonly Grid hoverHost = new() { IsHitTestVisible = false, Margin = new Thickness(-8) };
    private ContainerVisual? layerRoot;
    private ShapeVisual? hoverVisual;
    private CompositionRoundedRectangleGeometry? hoverGeometry;
    private CompositionColorBrush? hoverColor;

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

    internal SongRowHoverGroup? HoverGroup { get; set; }
    internal Image? CoverImageCache { get; set; }
    public int RowIndex { get; private set; } = -1;
    public bool IsHovered { get; private set; }
    internal Brush? ActiveBrush => IsHovered ? hoverBrush : normalBrush;
    internal bool HasVisibleHoverLayer => hoverVisual?.Opacity == 1;
    internal Windows.UI.Color? HoverLayerColor => hoverColor?.Color;
    internal bool HasReadyAccompanimentBar => readyBarVisual?.Opacity > 0.5f;
    internal bool HasSeparatingProgressFill => progressVisual?.Opacity > 0.5f;
    internal double AccompanimentFillFraction => accompanimentFillFraction;

    public SongRowSurface()
    {
        CornerRadius = new CornerRadius(8);
        SetColumnSpan(hoverHost, 3);
        Children.Add(hoverHost);
        hoverHost.Loaded += (_, _) => EnsureHoverVisual();
        hoverHost.SizeChanged += (_, _) => ResizeHoverVisual();
        DataContextChanged += (_, _) => SetHovered(false);
        Unloaded += (_, _) => SetHovered(false);
        AddHandler(PointerEnteredEvent, new PointerEventHandler((_, _) => SetHovered(true)), true);
        AddHandler(PointerMovedEvent, new PointerEventHandler((_, _) => { if (!IsHovered) SetHovered(true); }), true);
        AddHandler(PointerExitedEvent, new PointerEventHandler((_, _) => SetHovered(false)), true);
        AddHandler(PointerCanceledEvent, new PointerEventHandler((_, _) => SetHovered(false)), true);
    }

    public void Prepare(int index, Brush normal, Brush hover)
    {
        RowIndex = index;
        normalBrush = normal; hoverBrush = hover;
        SetHovered(false);
        if (!ReferenceEquals(Background, normal)) Background = normal;
        RefreshHoverPalette();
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

    internal void SetHovered(bool hovered)
    {
        if (HoverGroup is { } group)
        {
            if (hovered) group.Enter(this); else group.Leave(this);
        }
        else ApplyHoverState(hovered);
    }

    internal void ApplyHoverState(bool hovered)
    {
        if (IsHovered == hovered) return;
        IsHovered = hovered;
        if (hoverVisual is not null) hoverVisual.Opacity = hovered ? 1 : 0;
    }

    internal void RefreshHoverPalette()
    {
        if (hoverColor is not null && hoverBrush is SolidColorBrush brush && hoverColor.Color != brush.Color)
            hoverColor.Color = brush.Color;
    }

    private void EnsureHoverVisual()
    {
        if (hoverVisual is not null)
        {
            ResizeHoverVisual();
            ApplyAccompanimentVisualState();
            return;
        }
        var compositor = ElementCompositionPreview.GetElementVisual(hoverHost).Compositor;
        layerRoot = compositor.CreateContainerVisual();
        hoverGeometry = compositor.CreateRoundedRectangleGeometry();
        hoverGeometry.CornerRadius = new Vector2(8);
        hoverColor = compositor.CreateColorBrush();
        var shape = compositor.CreateSpriteShape(hoverGeometry);
        shape.FillBrush = hoverColor;
        hoverVisual = compositor.CreateShapeVisual();
        hoverVisual.Shapes.Add(shape);
        hoverVisual.Opacity = IsHovered ? 1 : 0;
        layerRoot.Children.InsertAtBottom(hoverVisual);
        ElementCompositionPreview.SetElementChildVisual(hoverHost, layerRoot);
        RefreshHoverPalette();
        ResizeHoverVisual();
        ApplyAccompanimentVisualState();
    }

    private void EnsureAccompanimentVisuals()
    {
        if (accompanimentClipVisual is not null || layerRoot is null) return;
        var compositor = layerRoot.Compositor;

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
        ResizeAccompanimentVisuals((float)hoverHost.ActualWidth, (float)hoverHost.ActualHeight);
    }

    private void ApplyAccompanimentVisualState()
    {
        if (!accompanimentReady && !accompanimentSeparating)
        {
            if (progressVisual is not null) progressVisual.Opacity = 0f;
            if (readyBarVisual is not null) readyBarVisual.Opacity = 0f;
            return;
        }

        if (layerRoot is null) return;
        EnsureAccompanimentVisuals();
        UpdateAccompanimentBrushes();
        ResizeAccompanimentVisuals((float)hoverHost.ActualWidth, (float)hoverHost.ActualHeight);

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

    private void ResizeHoverVisual()
    {
        if (hoverVisual is null || hoverGeometry is null) return;
        float w = (float)Math.Max(0, hoverHost.ActualWidth);
        float h = (float)Math.Max(0, hoverHost.ActualHeight);
        var size = new Vector2(w, h);
        if (layerRoot is not null && layerRoot.Size != size) layerRoot.Size = size;
        if (hoverVisual.Size != size) { hoverVisual.Size = size; hoverGeometry.Size = size; }
        ResizeAccompanimentVisuals(w, h);
    }

    private void ResizeAccompanimentVisuals(float w, float h)
    {
        if (accompanimentClipVisual is null || accompanimentClipGeometry is null) return;
        var fullSize = new Vector2(w, h);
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
