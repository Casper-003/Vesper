using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Vesper.App;

/// <summary>Desaturated, theme-tinted desktop acrylic backdrop for calm Fluent contrast.</summary>
internal sealed class VesperAcrylicBackdrop : SystemBackdrop
{
    private DesktopAcrylicController? controller;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        controller = new DesktopAcrylicController { Kind = DesktopAcrylicKind.Base };
        var config = GetDefaultSystemBackdropConfiguration(connectedTarget, xamlRoot);
        ApplyPalette(controller, config.Theme, xamlRoot);
        controller.SetSystemBackdropConfiguration(config);
        controller.AddSystemBackdropTarget(connectedTarget);
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        base.OnTargetDisconnected(disconnectedTarget);
        controller?.RemoveSystemBackdropTarget(disconnectedTarget);
        controller?.Dispose();
        controller = null;
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        if (target is null || controller is null) return;
        var config = GetDefaultSystemBackdropConfiguration(target, xamlRoot);
        ApplyPalette(controller, config.Theme, xamlRoot);
        controller.SetSystemBackdropConfiguration(config);
    }

    private static void ApplyPalette(DesktopAcrylicController acrylic, SystemBackdropTheme theme, XamlRoot xamlRoot)
    {
        bool dark = theme == SystemBackdropTheme.Dark
            || (theme == SystemBackdropTheme.Default && (xamlRoot.Content as FrameworkElement)?.ActualTheme != ElementTheme.Light);
        if (dark)
        {
            acrylic.TintColor = Color.FromArgb(255, 0x18, 0x18, 0x1B);
            acrylic.TintOpacity = 0.80f;
            acrylic.LuminosityOpacity = 0.94f;
            acrylic.FallbackColor = Color.FromArgb(255, 0x1E, 0x1E, 0x20);
        }
        else
        {
            acrylic.TintColor = Color.FromArgb(255, 0xEC, 0xEE, 0xF2);
            acrylic.TintOpacity = 0.78f;
            acrylic.LuminosityOpacity = 0.90f;
            acrylic.FallbackColor = Color.FromArgb(255, 0xF0, 0xF1, 0xF4);
        }
    }
}
