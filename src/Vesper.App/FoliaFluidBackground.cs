using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Vesper.Core;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace Vesper.App;

/// <summary>
/// Folia「流光」风格原生多层流体氛围背景：以斜向深色底幕叠加五层大尺度拉伸柔光色带
/// 与缓慢流淌的液态网状渐变（消除点光源圆球边界），窗口失焦或最小化时自动暂停控耗。
/// </summary>
internal sealed class FoliaFluidBackground : Grid
{
    private readonly Border baseLayer = new();
    private readonly Grid meshStage = new() { IsHitTestVisible = false };
    private readonly Ellipse bandPrimary = CreateBand();
    private readonly Ellipse bandSecondary = CreateBand();
    private readonly Ellipse bandAccent = CreateBand();
    private readonly Ellipse bandBridge = CreateBand();
    private readonly Ellipse bandGlow = CreateBand();
    private readonly Border ribbonSheen = new() { IsHitTestVisible = false, Opacity = 0.22 };
    private readonly CompositeTransform primaryTransform = new() { Rotation = -24 };
    private readonly CompositeTransform secondaryTransform = new() { Rotation = 22 };
    private readonly CompositeTransform accentTransform = new() { Rotation = -12 };
    private readonly CompositeTransform bridgeTransform = new() { Rotation = 34 };
    private readonly CompositeTransform glowTransform = new() { Rotation = -38 };
    private readonly CompositeTransform ribbonTransform = new() { Rotation = -18 };
    private readonly Border vignetteLayer = new() { IsHitTestVisible = false };
    private readonly RectangleGeometry stageClip = new();

    private Storyboard? fluidStoryboard;
    private uint? lastArgb;
    private bool active;
    private bool animationsRunning;

    public FoliaFluidBackground()
    {
        IsHitTestVisible = false;
        Clip = stageClip;
        Children.Add(baseLayer);

        bandPrimary.RenderTransform = primaryTransform;
        bandSecondary.RenderTransform = secondaryTransform;
        bandAccent.RenderTransform = accentTransform;
        bandBridge.RenderTransform = bridgeTransform;
        bandGlow.RenderTransform = glowTransform;
        ribbonSheen.RenderTransform = ribbonTransform;
        ribbonSheen.RenderTransformOrigin = new Point(0.5, 0.5);

        meshStage.Children.Add(bandPrimary);
        meshStage.Children.Add(bandSecondary);
        meshStage.Children.Add(bandAccent);
        meshStage.Children.Add(bandBridge);
        meshStage.Children.Add(bandGlow);
        meshStage.Children.Add(ribbonSheen);
        Children.Add(meshStage);

        var vignette = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        vignette.GradientStops.Add(new GradientStop { Color = Color.FromArgb(32, 0, 0, 0), Offset = 0.0 });
        vignette.GradientStops.Add(new GradientStop { Color = Color.FromArgb(8, 0, 0, 0), Offset = 0.42 });
        vignette.GradientStops.Add(new GradientStop { Color = Color.FromArgb(74, 0, 0, 0), Offset = 1.0 });
        vignetteLayer.Background = vignette;
        Children.Add(vignetteLayer);

        ApplyPaletteColors(null);

        SizeChanged += OnStageSizeChanged;
        Loaded += (_, _) => SyncAnimations();
        Unloaded += (_, _) => StopAnimations();
    }

    internal double StageCornerRadius { get; set; }

    internal void SetPresentation(uint? dominantArgb, bool isActive)
    {
        if (lastArgb != dominantArgb)
        {
            lastArgb = dominantArgb;
            ApplyPaletteColors(dominantArgb);
        }
        if (active != isActive)
        {
            active = isActive;
            SyncAnimations();
        }
    }

    private static Ellipse CreateBand() => new()
    {
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        RenderTransformOrigin = new Point(0.5, 0.5)
    };

    private void ApplyPaletteColors(uint? dominantArgb)
    {
        FluidStagePalette palette = CoverPalette.CreateFluidPalette(dominantArgb);

        var baseGrad = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        baseGrad.GradientStops.Add(new GradientStop { Color = FromArgb(BlendColor(palette.DeepBase, palette.PrimaryOrb, 0.16)), Offset = 0.0 });
        baseGrad.GradientStops.Add(new GradientStop { Color = FromArgb(palette.DeepBase), Offset = 0.55 });
        baseGrad.GradientStops.Add(new GradientStop { Color = FromArgb(BlendColor(palette.DeepBase, palette.SecondaryOrb, 0.14)), Offset = 1.0 });
        baseLayer.Background = baseGrad;

        bandPrimary.Fill = CreateSmoothMistBrush(palette.PrimaryOrb, 118);
        bandSecondary.Fill = CreateSmoothMistBrush(palette.SecondaryOrb, 112);
        bandAccent.Fill = CreateSmoothMistBrush(palette.AccentOrb, 102);
        bandBridge.Fill = CreateSmoothMistBrush(BlendColor(palette.PrimaryOrb, palette.SecondaryOrb, 0.5), 96);
        bandGlow.Fill = CreateSmoothMistBrush(BlendColor(palette.AccentOrb, palette.PrimaryOrb, 0.4), 88);

        var sheen = new LinearGradientBrush { StartPoint = new Point(0, 0.15), EndPoint = new Point(1, 0.85) };
        Color c1 = FromArgb(palette.AccentOrb);
        Color c2 = FromArgb(palette.SecondaryOrb);
        sheen.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, c1.R, c1.G, c1.B), Offset = 0.0 });
        sheen.GradientStops.Add(new GradientStop { Color = Color.FromArgb(46, c1.R, c1.G, c1.B), Offset = 0.36 });
        sheen.GradientStops.Add(new GradientStop { Color = Color.FromArgb(38, c2.R, c2.G, c2.B), Offset = 0.68 });
        sheen.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, c2.R, c2.G, c2.B), Offset = 1.0 });
        ribbonSheen.Background = sheen;
    }

    private static RadialGradientBrush CreateSmoothMistBrush(uint argb, byte peakAlpha)
    {
        Color rgb = FromArgb(argb);
        var brush = new RadialGradientBrush
        {
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        // 6-stop 平滑余弦衰减，消除径向点光源轮廓感
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(peakAlpha, rgb.R, rgb.G, rgb.B), Offset = 0.0 });
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb((byte)(peakAlpha * 0.78), rgb.R, rgb.G, rgb.B), Offset = 0.24 });
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb((byte)(peakAlpha * 0.46), rgb.R, rgb.G, rgb.B), Offset = 0.48 });
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb((byte)(peakAlpha * 0.20), rgb.R, rgb.G, rgb.B), Offset = 0.70 });
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb((byte)(peakAlpha * 0.05), rgb.R, rgb.G, rgb.B), Offset = 0.88 });
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, rgb.R, rgb.G, rgb.B), Offset = 1.0 });
        return brush;
    }

    private static Color FromArgb(uint argb) =>
        Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    private static uint BlendColor(uint first, uint second, double factor)
    {
        byte r = (byte)Math.Clamp((int)Math.Round(((byte)(first >> 16)) * (1 - factor) + ((byte)(second >> 16)) * factor), 0, 255);
        byte g = (byte)Math.Clamp((int)Math.Round(((byte)(first >> 8)) * (1 - factor) + ((byte)(second >> 8)) * factor), 0, 255);
        byte b = (byte)Math.Clamp((int)Math.Round(((byte)first) * (1 - factor) + ((byte)second) * factor), 0, 255);
        return 0xFF000000u | (uint)r << 16 | (uint)g << 8 | b;
    }

    private void OnStageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double w = e.NewSize.Width;
        double h = e.NewSize.Height;
        if (w <= 0 || h <= 0) return;

        stageClip.Rect = new Rect(0, 0, w, h);

        double baseDim = Math.Max(w, h);
        LayoutBand(bandPrimary, baseDim * 1.95, baseDim * 1.15, new Thickness(-w * 0.42, -h * 0.36, 0, 0));
        LayoutBand(bandSecondary, baseDim * 1.85, baseDim * 1.08, new Thickness(w * 0.40, h * 0.34, 0, 0));
        LayoutBand(bandAccent, baseDim * 1.70, baseDim * 0.98, new Thickness(w * 0.36, -h * 0.30, 0, 0));
        LayoutBand(bandBridge, baseDim * 1.78, baseDim * 1.04, new Thickness(-w * 0.34, h * 0.28, 0, 0));
        LayoutBand(bandGlow, baseDim * 1.55, baseDim * 0.92, new Thickness(0, 0, 0, 0));
        ribbonSheen.Width = baseDim * 1.8;
        ribbonSheen.Height = baseDim * 0.72;

        if (active)
        {
            StopAnimations();
            SyncAnimations();
        }
    }

    private static void LayoutBand(Ellipse band, double width, double height, Thickness margin)
    {
        band.Width = width;
        band.Height = height;
        band.Margin = margin;
    }

    private void SyncAnimations()
    {
        if (!active || !IsLoaded || ActualWidth < 8 || ActualHeight < 8 || !new UISettings().AnimationsEnabled)
        {
            StopAnimations();
            return;
        }
        if (animationsRunning) return;

        double dx = Math.Max(36, ActualWidth * 0.26);
        double dy = Math.Max(26, ActualHeight * 0.24);
        var storyboard = new Storyboard();

        AddBandAnimations(storyboard, primaryTransform, 17, 23, -dx * 0.55, dx * 0.65, -dy * 0.45, dy * 0.55, -24, -10, 0.96, 1.16);
        AddBandAnimations(storyboard, secondaryTransform, 21, 19, dx * 0.60, -dx * 0.50, dy * 0.45, -dy * 0.50, 22, 8, 1.12, 0.94);
        AddBandAnimations(storyboard, accentTransform, 19, 25, dx * 0.45, -dx * 0.65, -dy * 0.55, dy * 0.45, -12, 6, 0.94, 1.18);
        AddBandAnimations(storyboard, bridgeTransform, 23, 17, -dx * 0.50, dx * 0.55, dy * 0.50, -dy * 0.45, 34, 18, 1.08, 0.92);
        AddBandAnimations(storyboard, glowTransform, 29, 31, -dx * 0.35, dx * 0.40, -dy * 0.35, dy * 0.35, -38, -20, 0.92, 1.14);
        AddBandAnimations(storyboard, ribbonTransform, 27, 29, -dx * 0.28, dx * 0.28, -dy * 0.20, dy * 0.20, -18, -4, 0.98, 1.10);

        fluidStoryboard = storyboard;
        animationsRunning = true;
        storyboard.Begin();
    }

    private static void AddBandAnimations(
        Storyboard storyboard,
        CompositeTransform target,
        double txSeconds,
        double tySeconds,
        double fromX,
        double toX,
        double fromY,
        double toY,
        double fromRot,
        double toRot,
        double fromScale,
        double toScale)
    {
        target.TranslateX = fromX;
        target.TranslateY = fromY;
        target.Rotation = fromRot;
        target.ScaleX = target.ScaleY = fromScale;
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };

        void Add(string property, double from, double to, double seconds)
        {
            var anim = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = TimeSpan.FromSeconds(seconds),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EnableDependentAnimation = true,
                EasingFunction = ease
            };
            Storyboard.SetTarget(anim, target);
            Storyboard.SetTargetProperty(anim, property);
            storyboard.Children.Add(anim);
        }

        Add(nameof(CompositeTransform.TranslateX), fromX, toX, txSeconds);
        Add(nameof(CompositeTransform.TranslateY), fromY, toY, tySeconds);
        Add(nameof(CompositeTransform.Rotation), fromRot, toRot, (txSeconds + tySeconds) * 0.65);
        Add(nameof(CompositeTransform.ScaleX), fromScale, toScale, (txSeconds + tySeconds) * 0.48);
        Add(nameof(CompositeTransform.ScaleY), toScale, fromScale, (txSeconds + tySeconds) * 0.54);
    }

    private void StopAnimations()
    {
        if (fluidStoryboard is not null)
        {
            fluidStoryboard.Stop();
            fluidStoryboard = null;
        }
        animationsRunning = false;
        primaryTransform.Rotation = -24;
        secondaryTransform.Rotation = 22;
        accentTransform.Rotation = -12;
        bridgeTransform.Rotation = 34;
        glowTransform.Rotation = -38;
        ribbonTransform.Rotation = -18;
        foreach (CompositeTransform t in new[] { primaryTransform, secondaryTransform, accentTransform, bridgeTransform, glowTransform, ribbonTransform })
        {
            t.TranslateX = 0;
            t.TranslateY = 0;
            t.ScaleX = 1;
            t.ScaleY = 1;
        }
    }
}
