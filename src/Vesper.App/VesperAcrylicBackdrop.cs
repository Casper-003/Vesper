using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Vesper.App;

internal interface IVesperSystemBackdrop
{
    void SetTheme(bool dark);
    void SetInputActive(bool isInputActive);
}

/// <summary>Desaturated, theme-tinted desktop acrylic backdrop for calm Fluent contrast.</summary>
internal sealed class VesperAcrylicBackdrop : SystemBackdrop, IVesperSystemBackdrop
{
    private DesktopAcrylicController? controller;
    private ICompositionSupportsSystemBackdrop? connectedTarget;
    private XamlRoot? connectedXamlRoot;
    private SystemBackdropConfiguration? configuration;
    private bool? forcedDark;
    private bool? appliedDark;

    public VesperAcrylicBackdrop(bool? initialDark = null)
    {
        forcedDark = initialDark;
    }

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        this.connectedTarget = connectedTarget;
        connectedXamlRoot = xamlRoot;

        bool dark = ResolveDark(xamlRoot);
        configuration = new SystemBackdropConfiguration();
        SyncDefaultConfigFlags(configuration, connectedTarget, xamlRoot, dark);

        controller = new DesktopAcrylicController { Kind = DesktopAcrylicKind.Base };
        ApplyPalette(controller, dark);
        controller.SetSystemBackdropConfiguration(configuration);
        controller.AddSystemBackdropTarget(connectedTarget);
        appliedDark = dark;
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        base.OnTargetDisconnected(disconnectedTarget);
        controller?.RemoveSystemBackdropTarget(disconnectedTarget);
        controller?.Dispose();
        controller = null;
        configuration = null;
        connectedTarget = null;
        connectedXamlRoot = null;
        appliedDark = null;
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        base.OnDefaultSystemBackdropConfigurationChanged(target, xamlRoot);
        if (target is null || xamlRoot is null) return;
        connectedTarget = target;
        connectedXamlRoot = xamlRoot;
        SyncBackdrop();
    }

    public void SetTheme(bool dark)
    {
        forcedDark = dark;
        SyncBackdrop();
    }

    public void SetInputActive(bool isInputActive)
    {
        if (configuration is not null)
            configuration.IsInputActive = isInputActive;
    }

    private void SyncBackdrop()
    {
        if (controller is null || connectedTarget is null || connectedXamlRoot is null || configuration is null)
            return;

        bool dark = ResolveDark(connectedXamlRoot);
        SyncDefaultConfigFlags(configuration, connectedTarget, connectedXamlRoot, dark);
        if (appliedDark != dark)
        {
            ApplyPalette(controller, dark);
            appliedDark = dark;
        }
        controller.SetSystemBackdropConfiguration(configuration);
    }

    private bool ResolveDark(XamlRoot xamlRoot) =>
        forcedDark ?? ((xamlRoot.Content as FrameworkElement)?.ActualTheme != ElementTheme.Light);

    private void SyncDefaultConfigFlags(
        SystemBackdropConfiguration targetConfig,
        ICompositionSupportsSystemBackdrop target,
        XamlRoot xamlRoot,
        bool dark)
    {
        var defaultConfig = GetDefaultSystemBackdropConfiguration(target, xamlRoot);
        targetConfig.IsInputActive = defaultConfig.IsInputActive;
        targetConfig.IsHighContrast = defaultConfig.IsHighContrast;
        targetConfig.HighContrastBackgroundColor = defaultConfig.HighContrastBackgroundColor;
        targetConfig.Theme = dark ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light;
    }

    private static void ApplyPalette(DesktopAcrylicController acrylic, bool dark)
    {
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

/// <summary>Theme-aware Mica backdrop that follows explicit app theme overrides on Windows 11.</summary>
internal sealed class VesperMicaBackdrop : SystemBackdrop, IVesperSystemBackdrop
{
    private readonly MicaKind kind;
    private MicaController? controller;
    private ICompositionSupportsSystemBackdrop? connectedTarget;
    private XamlRoot? connectedXamlRoot;
    private SystemBackdropConfiguration? configuration;
    private bool? forcedDark;

    public VesperMicaBackdrop(MicaKind kind, bool? initialDark = null)
    {
        this.kind = kind;
        forcedDark = initialDark;
    }

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        this.connectedTarget = connectedTarget;
        connectedXamlRoot = xamlRoot;

        bool dark = ResolveDark(xamlRoot);
        configuration = new SystemBackdropConfiguration();
        SyncDefaultConfigFlags(configuration, connectedTarget, xamlRoot, dark);

        controller = new MicaController { Kind = kind };
        controller.SetSystemBackdropConfiguration(configuration);
        controller.AddSystemBackdropTarget(connectedTarget);
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        base.OnTargetDisconnected(disconnectedTarget);
        controller?.RemoveSystemBackdropTarget(disconnectedTarget);
        controller?.Dispose();
        controller = null;
        configuration = null;
        connectedTarget = null;
        connectedXamlRoot = null;
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        base.OnDefaultSystemBackdropConfigurationChanged(target, xamlRoot);
        if (target is null || xamlRoot is null) return;
        connectedTarget = target;
        connectedXamlRoot = xamlRoot;
        SyncBackdrop();
    }

    public void SetTheme(bool dark)
    {
        forcedDark = dark;
        SyncBackdrop();
    }

    public void SetInputActive(bool isInputActive)
    {
        if (configuration is not null)
            configuration.IsInputActive = isInputActive;
    }

    private void SyncBackdrop()
    {
        if (controller is null || connectedTarget is null || connectedXamlRoot is null || configuration is null)
            return;

        bool dark = ResolveDark(connectedXamlRoot);
        SyncDefaultConfigFlags(configuration, connectedTarget, connectedXamlRoot, dark);
        controller.SetSystemBackdropConfiguration(configuration);
    }

    private bool ResolveDark(XamlRoot xamlRoot) =>
        forcedDark ?? ((xamlRoot.Content as FrameworkElement)?.ActualTheme != ElementTheme.Light);

    private void SyncDefaultConfigFlags(
        SystemBackdropConfiguration targetConfig,
        ICompositionSupportsSystemBackdrop target,
        XamlRoot xamlRoot,
        bool dark)
    {
        var defaultConfig = GetDefaultSystemBackdropConfiguration(target, xamlRoot);
        targetConfig.IsInputActive = defaultConfig.IsInputActive;
        targetConfig.IsHighContrast = defaultConfig.IsHighContrast;
        targetConfig.HighContrastBackgroundColor = defaultConfig.HighContrastBackgroundColor;
        targetConfig.Theme = dark ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light;
    }
}
