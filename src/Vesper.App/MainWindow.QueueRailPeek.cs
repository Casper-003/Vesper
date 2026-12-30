using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private sealed record QueuePeekChrome(ShapeVisual Visual, CompositionRoundedRectangleGeometry FillGeometry,
        CompositionRoundedRectangleGeometry StrokeGeometry, CompositionColorBrush FillBrush, CompositionColorBrush StrokeBrush);
    private QueuePeekChrome? browserPanelPeekChrome, singingPanelPeekChrome, queuePanelPeekChrome;
    private CompositionPropertySet? queueRailPeekState;
    private ExpressionAnimation? singingPeekContentTranslation, queuePeekContentTranslation;
    private bool queuePeekContentTranslationRunning, queueRailPeekActive, queueRailPeekTarget;
    private int queueRailPeekRevision;
    private float queueRailPeekAmount;
    private Vector2 browserPeekPanelSize, singingPeekPanelSize, queuePeekPanelSize, queuePeekContentSize;
    private float browserPeekPanelFillInset, singingPeekPanelFillInset, queuePeekPanelFillInset;
    private double browserPeekPanelOpacity, singingPeekPanelOpacity, queuePeekPanelOpacity;

    private float QueueToggleBaseShift => (float)((shellSeam > 0 ? shellSeam : 4.0) * 0.5);

    private void InitializeQueueRailPeek()
    {
        // The wider hit area extends left by one shellSeam outside the 34-unit
        // rail. Only the content facade translation compensates half that difference.
        float baseShift = QueueToggleBaseShift;
        SingingToggleContent.Translation = new Vector3(baseShift, 0, 0);
        QueueToggleContent.Translation = new Vector3(baseShift, 0, 0);
        Root.SizeChanged += OnQueuePeekRootSizeChanged;
        Root.ActualThemeChanged += OnQueuePeekThemeChanged;
    }

    private void OnQueuePeekRootSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (queueRailPeekActive) ResetQueueRailPeek();
    }

    private void OnQueuePeekThemeChanged(FrameworkElement sender, object args) => ResetQueueRailPeek();

    private void CloseQueueRailPeek()
    {
        // AppWindow.Closing resets the live visuals before the native window is
        // destroyed. Closed cleanup only drops callbacks; no composition writes.
        if (!closed) ResetQueueRailPeek();
        else
        {
            ++queueRailPeekRevision;
            queueRailPeekActive = queueRailPeekTarget = queuePeekContentTranslationRunning = false;
        }
        Root.SizeChanged -= OnQueuePeekRootSizeChanged;
        Root.ActualThemeChanged -= OnQueuePeekThemeChanged;
    }

    private void AnimateQueueRailPeek(bool peek)
    {
        if (closed) return;
        peek = peek && queueSidebarVisible && !queueSidebarAnimating && !singingPanelOpen && !queuePanelOpen && !queueLayoutAnimating;
        if (!queueRailPeekActive)
        {
            if (!peek || !PrepareQueueRailPeek()) return;
        }
        else if (queueRailPeekTarget == peek) return;
        queueRailPeekTarget = peek;
        int revision = ++queueRailPeekRevision;
        BindQueuePeekExpressions();
        var compositor = queueRailPeekState!.Compositor;
        var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.InsertExpressionKeyFrame(0, "this.StartingValue");
        animation.InsertKeyFrame(1, peek ? (float)shellSeam : 0, compositor.CreateCubicBezierEasingFunction(new Vector2(.215f, .61f), new Vector2(.355f, 1)));
        animation.Duration = TimeSpan.FromMilliseconds(140);
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        queueRailPeekState.StartAnimation("Amount", animation);
        batch.Completed += (_, _) =>
        {
            if (closed) return;
            batch.Dispose();
            if (revision != queueRailPeekRevision || !queueRailPeekActive) return;
            float amount = peek ? (float)shellSeam : 0;
            queueRailPeekState.InsertScalar("Amount", amount);
            queueRailPeekState.StopAnimation("Amount");
            MaterializeQueueRailPeek(amount);
            if (!peek) ResetQueueRailPeek();
        };
        batch.End();
    }

    private bool PrepareQueueRailPeek()
    {
        ResetBrowserCardTransition();
        if (browserContentClipGeometry is null || BrowserCardChrome.ActualWidth <= 8
            || SingingShellChrome.ActualWidth <= 8 || QueueShellChrome.ActualWidth <= 8) return false;
        if (!TryQueuePeekBrushColor(BrowserCardChrome.Background, out var browserFill)
            || !TryQueuePeekBrushColor(BrowserCardChrome.BorderBrush, out var browserStroke)
            || !TryQueuePeekBrushColor(SingingShellChrome.Background, out var singingFill)
            || !TryQueuePeekBrushColor(SingingShellChrome.BorderBrush, out var singingStroke)
            || !TryQueuePeekBrushColor(QueueShellChrome.Background, out var queueFill)
            || !TryQueuePeekBrushColor(QueueShellChrome.BorderBrush, out var queueStroke)) return false;
        var compositor = ElementCompositionPreview.GetElementVisual(Root).Compositor;
        queueRailPeekState ??= compositor.CreatePropertySet();
        browserPanelPeekChrome ??= CreateBrowserPeekChrome(compositor, BrowserPeekChromeLayer);
        singingPanelPeekChrome ??= CreateQueuePeekChrome(compositor, SingingPeekChromeLayer);
        queuePanelPeekChrome ??= CreateQueuePeekChrome(compositor, QueuePeekChromeLayer);
        browserPeekPanelSize = new((float)BrowserCardChrome.ActualWidth, (float)BrowserCardChrome.ActualHeight);
        singingPeekPanelSize = new((float)SingingShellChrome.ActualWidth, (float)SingingShellChrome.ActualHeight);
        queuePeekPanelSize = new((float)QueueShellChrome.ActualWidth, (float)QueueShellChrome.ActualHeight);
        queuePeekContentSize = new((float)BrowserContentClip.ActualWidth, (float)BrowserContentClip.ActualHeight);
        browserPeekPanelFillInset = BrowserCardChrome.BackgroundSizing == BackgroundSizing.InnerBorderEdge ? 1 : 0;
        singingPeekPanelFillInset = SingingShellChrome.BackgroundSizing == BackgroundSizing.InnerBorderEdge ? 1 : 0;
        queuePeekPanelFillInset = QueueShellChrome.BackgroundSizing == BackgroundSizing.InnerBorderEdge ? 1 : 0;
        browserPeekPanelOpacity = BrowserCardChrome.Opacity;
        singingPeekPanelOpacity = SingingShellChrome.Opacity;
        queuePeekPanelOpacity = QueueShellChrome.Opacity;
        queueRailPeekState.InsertScalar("Amount", 0);
        queueRailPeekState.InsertVector2("BrowserSize", browserPeekPanelSize);
        queueRailPeekState.InsertVector2("SingingSize", singingPeekPanelSize);
        queueRailPeekState.InsertVector2("PanelSize", queuePeekPanelSize);
        queueRailPeekState.InsertVector2("ContentSize", queuePeekContentSize);
        browserPanelPeekChrome.FillBrush.Color = browserFill; browserPanelPeekChrome.StrokeBrush.Color = browserStroke;
        singingPanelPeekChrome.FillBrush.Color = singingFill; singingPanelPeekChrome.StrokeBrush.Color = singingStroke;
        queuePanelPeekChrome.FillBrush.Color = queueFill; queuePanelPeekChrome.StrokeBrush.Color = queueStroke;
        browserPanelPeekChrome.Visual.Size = browserPeekPanelSize;
        singingPanelPeekChrome.Visual.Size = singingPeekPanelSize + new Vector2((float)shellSeam, 0);
        queuePanelPeekChrome.Visual.Size = queuePeekPanelSize + new Vector2((float)shellSeam, 0);
        queueRailPeekActive = true;
        MaterializeQueueRailPeek(0);
        browserPanelPeekChrome.Visual.Opacity = (float)browserPeekPanelOpacity;
        singingPanelPeekChrome.Visual.Opacity = (float)singingPeekPanelOpacity;
        queuePanelPeekChrome.Visual.Opacity = (float)queuePeekPanelOpacity;
        BrowserCardChrome.Opacity = SingingShellChrome.Opacity = QueueShellChrome.Opacity = 0;
        return true;
    }

    private static bool TryQueuePeekBrushColor(Brush? brush, out Color color)
    {
        if (brush is SolidColorBrush solid)
        {
            color = solid.Color;
            color.A = (byte)Math.Clamp((int)Math.Round(color.A * solid.Opacity), 0, 255);
            return true;
        }
        color = default;
        return brush is null;
    }

    private static QueuePeekChrome CreateBrowserPeekChrome(Compositor compositor, UIElement layer)
    {
        var fillGeometry = compositor.CreateRoundedRectangleGeometry();
        var strokeGeometry = compositor.CreateRoundedRectangleGeometry();
        strokeGeometry.CornerRadius = new Vector2(7.5f);
        var fill = compositor.CreateColorBrush();
        var stroke = compositor.CreateColorBrush();
        var fillShape = compositor.CreateSpriteShape(fillGeometry); fillShape.FillBrush = fill;
        var strokeShape = compositor.CreateSpriteShape(strokeGeometry); strokeShape.StrokeBrush = stroke; strokeShape.StrokeThickness = 1;
        var visual = compositor.CreateShapeVisual();
        visual.Shapes.Add(fillShape); visual.Shapes.Add(strokeShape); visual.Opacity = 0;
        ElementCompositionPreview.SetElementChildVisual(layer, visual);
        return new(visual, fillGeometry, strokeGeometry, fill, stroke);
    }

    private QueuePeekChrome CreateQueuePeekChrome(Compositor compositor, UIElement layer)
    {
        var fillGeometry = compositor.CreateRoundedRectangleGeometry();
        var strokeGeometry = compositor.CreateRoundedRectangleGeometry();
        strokeGeometry.CornerRadius = new Vector2(7.5f);
        var fill = compositor.CreateColorBrush();
        var stroke = compositor.CreateColorBrush();
        var fillShape = compositor.CreateSpriteShape(fillGeometry); fillShape.FillBrush = fill;
        var strokeShape = compositor.CreateSpriteShape(strokeGeometry); strokeShape.StrokeBrush = stroke; strokeShape.StrokeThickness = 1;
        // Leave one seam of actual drawing extent on the left. Visual.Size ends at the
        // right window boundary, so InsetClip(0,0,0,0) clips off the extended right corners/stroke
        // to render an open-right "[" dock shape matching RightDockShellStyle.
        var shapes = compositor.CreateContainerShape();
        shapes.Offset = new Vector2((float)shellSeam, 0);
        shapes.Shapes.Add(fillShape); shapes.Shapes.Add(strokeShape);
        var visual = compositor.CreateShapeVisual();
        visual.Offset = new Vector3(-(float)shellSeam, 0, 0);
        visual.Clip = compositor.CreateInsetClip(0, 0, 0, 0);
        visual.Shapes.Add(shapes); visual.Opacity = 0;
        ElementCompositionPreview.SetElementChildVisual(layer, visual);
        return new(visual, fillGeometry, strokeGeometry, fill, stroke);
    }

    private ExpressionAnimation QueuePeekExpression(string expression)
    {
        var animation = queueRailPeekState!.Compositor.CreateExpressionAnimation(expression);
        animation.SetReferenceParameter("hint", queueRailPeekState);
        return animation;
    }

    private void BindQueuePeekExpressions()
    {
        BindBrowserPeekChrome(browserPanelPeekChrome!, browserPeekPanelFillInset);
        BindQueuePeekChrome(singingPanelPeekChrome!, "SingingSize", singingPeekPanelFillInset);
        BindQueuePeekChrome(queuePanelPeekChrome!, "PanelSize", queuePeekPanelFillInset);
        browserContentClipGeometry!.StartAnimation("Size", QueuePeekExpression("Vector2(Max(0, hint.ContentSize.X - hint.Amount), hint.ContentSize.Y)"));
        float baseShift = QueueToggleBaseShift;
        singingPeekContentTranslation ??= QueuePeekExpression("Vector3(baseShift - hint.Amount * 0.5, 0, 0)");
        singingPeekContentTranslation.SetScalarParameter("baseShift", baseShift);
        singingPeekContentTranslation.Target = "Translation";
        SingingToggleContent.StartAnimation(singingPeekContentTranslation);
        queuePeekContentTranslation ??= QueuePeekExpression("Vector3(baseShift - hint.Amount * 0.5, 0, 0)");
        queuePeekContentTranslation.SetScalarParameter("baseShift", baseShift);
        queuePeekContentTranslation.Target = "Translation";
        QueueToggleContent.StartAnimation(queuePeekContentTranslation);
        queuePeekContentTranslationRunning = true;
    }

    private void BindBrowserPeekChrome(QueuePeekChrome chrome, float fillInset)
    {
        foreach (var (geometry, inset) in new[] { (chrome.FillGeometry, fillInset), (chrome.StrokeGeometry, .5f) })
        {
            geometry.CornerRadius = new Vector2(8 - inset);
            geometry.Offset = new Vector2(inset, inset);
            var size = QueuePeekExpression("Vector2(Max(0, hint.BrowserSize.X - hint.Amount - inset * 2), Max(0, hint.BrowserSize.Y - inset * 2))");
            size.SetScalarParameter("inset", inset);
            geometry.StartAnimation("Size", size);
        }
    }

    private void BindQueuePeekChrome(QueuePeekChrome chrome, string size, float fillInset)
    {
        foreach (var (geometry, inset) in new[] { (chrome.FillGeometry, fillInset), (chrome.StrokeGeometry, .5f) })
        {
            var width = QueuePeekExpression($"Vector2(Max(0, hint.{size}.X + hint.Amount - inset + 16), Max(0, hint.{size}.Y - inset * 2))");
            width.SetScalarParameter("inset", inset);
            geometry.StartAnimation("Size", width);
            var offset = QueuePeekExpression("Vector2(inset - hint.Amount, inset)");
            offset.SetScalarParameter("inset", inset);
            geometry.StartAnimation("Offset", offset);
        }
    }

    private void MaterializeQueueRailPeek(float amount)
    {
        queueRailPeekAmount = amount;
        SetBrowserPeekChrome(browserPanelPeekChrome!, browserPeekPanelSize, amount, browserPeekPanelFillInset);
        SetQueuePeekChrome(singingPanelPeekChrome!, singingPeekPanelSize, amount, singingPeekPanelFillInset);
        SetQueuePeekChrome(queuePanelPeekChrome!, queuePeekPanelSize, amount, queuePeekPanelFillInset);
        if (browserContentClipGeometry is not null)
        {
            browserContentClipGeometry.Size = new Vector2(Math.Max(0, queuePeekContentSize.X - amount), queuePeekContentSize.Y);
            browserContentClipGeometry.StopAnimation("Size");
        }
        float baseShift = QueueToggleBaseShift;
        SingingToggleContent.Translation = new Vector3(baseShift - amount * .5f, 0, 0);
        QueueToggleContent.Translation = new Vector3(baseShift - amount * .5f, 0, 0);
        if (queuePeekContentTranslationRunning)
        {
            SingingToggleContent.StopAnimation(singingPeekContentTranslation!);
            QueueToggleContent.StopAnimation(queuePeekContentTranslation!);
            queuePeekContentTranslationRunning = false;
        }
    }

    private static void SetBrowserPeekChrome(QueuePeekChrome chrome, Vector2 size, float amount, float fillInset)
    {
        float width = size.X - amount;
        foreach (var (geometry, inset) in new[] { (chrome.FillGeometry, fillInset), (chrome.StrokeGeometry, .5f) })
        {
            geometry.CornerRadius = new Vector2(8 - inset);
            geometry.Size = new Vector2(Math.Max(0, width - inset * 2), Math.Max(0, size.Y - inset * 2));
            geometry.Offset = new Vector2(inset, inset);
            geometry.StopAnimation("Size");
        }
    }

    private static void SetQueuePeekChrome(QueuePeekChrome chrome, Vector2 size, float amount, float fillInset)
    {
        float width = size.X + amount;
        foreach (var (geometry, inset) in new[] { (chrome.FillGeometry, fillInset), (chrome.StrokeGeometry, .5f) })
        {
            geometry.CornerRadius = new Vector2(8 - inset);
            geometry.Size = new Vector2(Math.Max(0, width - inset + 16), Math.Max(0, size.Y - inset * 2));
            geometry.Offset = new Vector2(inset - amount, inset);
            geometry.StopAnimation("Size"); geometry.StopAnimation("Offset");
        }
    }

    private void ResetQueueRailPeek()
    {
        if (closed) return;
        ++queueRailPeekRevision;
        queueRailPeekState?.StopAnimation("Amount");
        queueRailPeekState?.InsertScalar("Amount", 0);
        if (queueRailPeekActive)
        {
            MaterializeQueueRailPeek(0);
            browserPanelPeekChrome!.Visual.Opacity = singingPanelPeekChrome!.Visual.Opacity = queuePanelPeekChrome!.Visual.Opacity = 0;
            BrowserCardChrome.Opacity = browserPeekPanelOpacity;
            SingingShellChrome.Opacity = singingPeekPanelOpacity;
            QueueShellChrome.Opacity = queuePeekPanelOpacity;
            queueRailPeekActive = false;
            UpdateBrowserContentClipSize(BrowserContentClip.ActualWidth, BrowserContentClip.ActualHeight);
        }
        queueRailPeekAmount = 0;
        queueRailPeekTarget = false;
        float baseShift = QueueToggleBaseShift;
        SingingToggleContent.Translation = new Vector3(baseShift, 0, 0);
        QueueToggleContent.Translation = new Vector3(baseShift, 0, 0);
    }
}
