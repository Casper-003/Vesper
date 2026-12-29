using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Windowing;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private const nuint ChromeMainSubclassId = 2u;
    private const nuint ChromeBridgeSubclassId = 3u;
    private const string DesktopChildSiteBridgeClass = "Microsoft.UI.Content.DesktopChildSiteBridge";

    private const uint WmSize = 0x0005;
    private const uint WmWindowPosChanging = 0x0046;
    private const uint WmWindowPosChanged = 0x0047;
    private const uint WmNcDestroy = 0x0082;
    private const uint WmParentNotify = 0x0210;
    private const uint WmDpiChanged = 0x02E0;

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private const uint PwRenderFullContent = 2u;

    // WinUI 3 with ExtendsContentIntoTitleBar shifts DesktopChildSiteBridge down by 1 physical px
    // in non-maximized windowed and fullscreen modes on both Windows 10 and Windows 11 (e.g. build 26300),
    // exposing row y=0 of the white Win32 host background (including a 1px white line in fullscreen singing).
    private const bool WindowChromeBridgeFixEnabled = true;

    private nint chromeMainHwnd;
    private nint chromeBridgeHwnd;
    private SubclassProc? chromeMainSubclassProc;
    private SubclassProc? chromeBridgeSubclassProc;
    private bool chromeMainSubclassed;
    private bool chromeBridgeSubclassed;
    private bool windowChromeInitialized;
    private bool syncingChromeBridge;

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32WindowPos
    {
        public nint hwnd;
        public nint hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    private delegate bool EnumChildProc(nint hwnd, nint lParam);

    private void InitializeWindowChromeBridge()
    {
        if (!WindowChromeBridgeFixEnabled || windowChromeInitialized) return;
        chromeMainHwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        if (chromeMainHwnd == 0) return;

        chromeMainSubclassProc = OnChromeMainMessage;
        chromeMainSubclassed = SetWindowSubclass(chromeMainHwnd, chromeMainSubclassProc, ChromeMainSubclassId, 0);
        AppWindow.Changed += OnChromeAppWindowChanged;
        windowChromeInitialized = true;
        SyncWindowChromeBridgeBounds();
    }

    private void DisposeWindowChromeBridge()
    {
        if (windowChromeInitialized)
        {
            AppWindow.Changed -= OnChromeAppWindowChanged;
            windowChromeInitialized = false;
        }
        if (chromeBridgeSubclassed && chromeBridgeHwnd != 0 && IsWindow(chromeBridgeHwnd) && chromeBridgeSubclassProc is not null)
            RemoveWindowSubclass(chromeBridgeHwnd, chromeBridgeSubclassProc, ChromeBridgeSubclassId);
        if (chromeMainSubclassed && chromeMainHwnd != 0 && IsWindow(chromeMainHwnd) && chromeMainSubclassProc is not null)
            RemoveWindowSubclass(chromeMainHwnd, chromeMainSubclassProc, ChromeMainSubclassId);

        chromeBridgeSubclassed = false;
        chromeMainSubclassed = false;
        chromeBridgeHwnd = 0;
        chromeMainHwnd = 0;
        chromeBridgeSubclassProc = null;
        chromeMainSubclassProc = null;
    }

    private void OnChromeAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (closed || !WindowChromeBridgeFixEnabled) return;
        if (args.DidSizeChange || args.DidPositionChange || args.DidPresenterChange)
            SyncWindowChromeBridgeBounds();
    }

    private void EnsureChromeBridgeSubclassed()
    {
        if (!WindowChromeBridgeFixEnabled || chromeMainHwnd == 0 || !IsWindow(chromeMainHwnd)) return;
        if (chromeBridgeHwnd != 0 && IsWindow(chromeBridgeHwnd)) return;

        chromeBridgeSubclassed = false;
        chromeBridgeHwnd = FindWindowExW(chromeMainHwnd, 0, DesktopChildSiteBridgeClass, null);
        if (chromeBridgeHwnd == 0) return;

        chromeBridgeSubclassProc ??= OnChromeBridgeMessage;
        chromeBridgeSubclassed = SetWindowSubclass(chromeBridgeHwnd, chromeBridgeSubclassProc, ChromeBridgeSubclassId, 0);
    }

    /// <summary>
    /// With ExtendsContentIntoTitleBar, WinUI shifts DesktopChildSiteBridge down by 1 px on Windows 10
    /// and Windows 11 (e.g. build 26300), exposing row y=0 of the white Win32 host background in windowed and fullscreen modes.
    /// </summary>
    private void SyncWindowChromeBridgeBounds()
    {
        if (closed || !WindowChromeBridgeFixEnabled || syncingChromeBridge) return;
        if (chromeMainHwnd == 0 || !IsWindow(chromeMainHwnd)) return;

        EnsureChromeBridgeSubclassed();
        if (chromeBridgeHwnd == 0 || !IsWindow(chromeBridgeHwnd)) return;
        if (!GetClientRect(chromeMainHwnd, out Win32Rect client) || client.Right <= 0 || client.Bottom <= 0) return;
        if (!GetWindowRect(chromeBridgeHwnd, out Win32Rect bridgeRect)) return;

        Win32Point origin = default;
        if (!ClientToScreen(chromeMainHwnd, ref origin)) return;

        int bridgeWidth = bridgeRect.Right - bridgeRect.Left;
        int bridgeHeight = bridgeRect.Bottom - bridgeRect.Top;
        if (bridgeRect.Left == origin.X
            && bridgeRect.Top == origin.Y
            && bridgeWidth == client.Right
            && bridgeHeight == client.Bottom)
            return;

        syncingChromeBridge = true;
        try
        {
            SetWindowPos(chromeBridgeHwnd, 0, 0, 0, client.Right, client.Bottom,
                SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder);
        }
        finally
        {
            syncingChromeBridge = false;
        }
    }

    private nint OnChromeMainMessage(nint hwnd, uint uMsg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
    {
        if (uMsg == WmNcDestroy)
        {
            if (chromeMainSubclassed && chromeMainSubclassProc is not null)
                RemoveWindowSubclass(hwnd, chromeMainSubclassProc, ChromeMainSubclassId);
            chromeMainSubclassed = false;
            chromeMainHwnd = 0;
            return DefSubclassProc(hwnd, uMsg, wParam, lParam);
        }

        nint result = DefSubclassProc(hwnd, uMsg, wParam, lParam);
        if (!closed && uMsg is WmSize or WmWindowPosChanged or WmDpiChanged or WmParentNotify)
            SyncWindowChromeBridgeBounds();
        return result;
    }

    private nint OnChromeBridgeMessage(nint hwnd, uint uMsg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
    {
        if (uMsg == WmNcDestroy)
        {
            if (chromeBridgeSubclassed && chromeBridgeSubclassProc is not null)
                RemoveWindowSubclass(hwnd, chromeBridgeSubclassProc, ChromeBridgeSubclassId);
            chromeBridgeSubclassed = false;
            chromeBridgeHwnd = 0;
            return DefSubclassProc(hwnd, uMsg, wParam, lParam);
        }

        if (!closed && uMsg == WmWindowPosChanging && lParam != 0 && chromeMainHwnd != 0 && IsWindow(chromeMainHwnd))
        {
            var pos = Marshal.PtrToStructure<Win32WindowPos>(lParam);
            if (GetClientRect(chromeMainHwnd, out Win32Rect client) && client.Right > 0 && client.Bottom > 0)
            {
                bool shiftedTop = (pos.flags & SwpNoMove) == 0 && pos.y > 0 && pos.y <= 4;
                bool clippedHeight = (pos.flags & SwpNoSize) == 0 && pos.cy > 0 && pos.cy < client.Bottom && client.Bottom - pos.cy <= 4;
                if (shiftedTop || clippedHeight)
                {
                    pos.x = 0;
                    pos.y = 0;
                    pos.cx = client.Right;
                    pos.cy = client.Bottom;
                    pos.flags &= ~(SwpNoMove | SwpNoSize);
                    Marshal.StructureToPtr(pos, lParam, fDeleteOld: false);
                }
            }
        }

        return DefSubclassProc(hwnd, uMsg, wParam, lParam);
    }

    private sealed record ChromeChildInfo(
        string ClassName,
        bool Visible,
        int Left,
        int Top,
        int Right,
        int Bottom,
        int TopOffsetFromClient,
        int Width,
        int Height);

    private sealed record ChromePixelSample(int ClientY, int R, int G, int B);

    private sealed record ChromeStateSnapshot(
        string Stage,
        int ClientOriginX,
        int ClientOriginY,
        int ClientWidth,
        int ClientHeight,
        double RootPixelHeight,
        bool PrintWindowSucceeded,
        bool BridgeFound,
        int BridgeTopOffsetFromClient,
        int BridgeWidth,
        int BridgeHeight,
        IReadOnlyList<ChromeChildInfo> Children,
        IReadOnlyList<ChromePixelSample> Pixels);

    private ChromeStateSnapshot CaptureChromeState(string stage, params int[] sampleClientYs)
    {
        nint hwnd = chromeMainHwnd != 0 ? chromeMainHwnd : Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        Win32Rect winRect = default;
        Win32Rect client = default;
        Win32Point origin = default;
        GetWindowRect(hwnd, out winRect);
        GetClientRect(hwnd, out client);
        ClientToScreen(hwnd, ref origin);

        var children = new List<ChromeChildInfo>();
        var gcHandle = GCHandle.Alloc((children, origin.Y));
        try
        {
            EnumChildWindows(hwnd, static (child, statePtr) =>
            {
                var (list, clientTop) = ((List<ChromeChildInfo>, int))GCHandle.FromIntPtr(statePtr).Target!;
                var sb = new StringBuilder(256);
                _ = GetClassNameW(child, sb, sb.Capacity);
                GetWindowRect(child, out Win32Rect r);
                list.Add(new ChromeChildInfo(
                    ClassName: sb.ToString(),
                    Visible: IsWindowVisible(child),
                    Left: r.Left,
                    Top: r.Top,
                    Right: r.Right,
                    Bottom: r.Bottom,
                    TopOffsetFromClient: r.Top - clientTop,
                    Width: r.Right - r.Left,
                    Height: r.Bottom - r.Top));
                return true;
            }, GCHandle.ToIntPtr(gcHandle));
        }
        finally
        {
            gcHandle.Free();
        }

        var bridge = children.FirstOrDefault(c => string.Equals(c.ClassName, DesktopChildSiteBridgeClass, StringComparison.Ordinal));
        double scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
        double rootPixelHeight = Math.Round(Root.ActualHeight * scale, 1);

        var pixels = new List<ChromePixelSample>();
        bool printOk = false;
        int winW = Math.Max(1, winRect.Right - winRect.Left);
        int winH = Math.Max(1, winRect.Bottom - winRect.Top);
        int dx = origin.X - winRect.Left;
        int dy = origin.Y - winRect.Top;
        int midX = dx + Math.Max(1, client.Right / 2);

        nint screenDc = GetDC(0);
        if (screenDc != 0)
        {
            nint memDc = 0;
            nint bmp = 0;
            nint prev = 0;
            try
            {
                memDc = CreateCompatibleDC(screenDc);
                bmp = CreateCompatibleBitmap(screenDc, winW, winH);
                if (memDc != 0 && bmp != 0)
                {
                    prev = SelectObject(memDc, bmp);
                    printOk = PrintWindow(hwnd, memDc, PwRenderFullContent);
                    if (printOk)
                    {
                        foreach (int clientY in sampleClientYs)
                        {
                            uint color = GetPixel(memDc, midX, dy + clientY);
                            pixels.Add(new ChromePixelSample(
                                clientY,
                                (int)(color & 0xFF),
                                (int)((color >> 8) & 0xFF),
                                (int)((color >> 16) & 0xFF)));
                        }
                    }
                }
            }
            finally
            {
                if (memDc != 0 && prev != 0) SelectObject(memDc, prev);
                if (bmp != 0) DeleteObject(bmp);
                if (memDc != 0) DeleteDC(memDc);
                ReleaseDC(0, screenDc);
            }
        }

        return new ChromeStateSnapshot(
            Stage: stage,
            ClientOriginX: origin.X,
            ClientOriginY: origin.Y,
            ClientWidth: client.Right,
            ClientHeight: client.Bottom,
            RootPixelHeight: rootPixelHeight,
            PrintWindowSucceeded: printOk,
            BridgeFound: bridge is not null,
            BridgeTopOffsetFromClient: bridge?.TopOffsetFromClient ?? -999,
            BridgeWidth: bridge?.Width ?? 0,
            BridgeHeight: bridge?.Height ?? 0,
            Children: children,
            Pixels: pixels);
    }

    private async Task RunWindowChromeChecksAsync(string reportPath)
    {
        canSave = false;
        PreferenceNotice.IsOpen = false;
        var timer = Stopwatch.StartNew();
        var checks = new List<object>();
        var failures = new List<string>();
        var snapshots = new List<ChromeStateSnapshot>();

        void Check(bool condition, string description)
        {
            checks.Add(new { Description = description, Passed = condition });
            if (!condition) failures.Add(description);
        }

        static bool BottomClean(ChromeStateSnapshot snap)
        {
            int y2 = snap.ClientHeight - 2;
            int y1 = snap.ClientHeight - 1;
            var p2 = snap.Pixels.FirstOrDefault(p => p.ClientY == y2);
            var p1 = snap.Pixels.FirstOrDefault(p => p.ClientY == y1);
            if (p2 is null || p1 is null) return false;
            bool pureWhiteContrast = p1.R >= 250 && p1.G >= 250 && p1.B >= 250 && (p2.R < 245 || p2.G < 245 || p2.B < 245);
            return !pureWhiteContrast;
        }

        try
        {
            Activate();
            nint hwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
            if (hwnd != 0) SetForegroundWindow(hwnd);
            await Task.Delay(450);
            SyncWindowChromeBridgeBounds();

            GetClientRect(hwnd, out Win32Rect normClient);
            var normal = CaptureChromeState("Normal", 0, 1, 2, normClient.Bottom - 2, normClient.Bottom - 1);
            snapshots.Add(normal);
            Check(normal.PrintWindowSucceeded
                && normal.BridgeFound
                && normal.BridgeTopOffsetFromClient == 0
                && normal.BridgeWidth == normal.ClientWidth
                && normal.BridgeHeight == normal.ClientHeight
                && Math.Abs(normal.RootPixelHeight - normal.ClientHeight) <= 2,
                "Normal mode: DesktopChildSiteBridge starts at y=0 and fills full client height (PrintWindow captured).");

            var captionControls = normal.Children.FirstOrDefault(c => c.ClassName == "ReunionWindowingCaptionControls");
            Check(captionControls is { Visible: true, TopOffsetFromClient: 0 },
                "Normal mode: ReunionWindowingCaptionControls remains visible at top=0.");

            if (normal.Pixels.Count >= 5)
            {
                var p0 = normal.Pixels.First(p => p.ClientY == 0);
                var p1 = normal.Pixels.First(p => p.ClientY == 1);
                bool row0MatchesRow1 = Math.Abs(p0.R - p1.R) <= 15
                    && Math.Abs(p0.G - p1.G) <= 15
                    && Math.Abs(p0.B - p1.B) <= 15;
                Check(row0MatchesRow1 && BottomClean(normal),
                    $"Normal mode: top row RGB({p0.R},{p0.G},{p0.B}) matches row 1 RGB({p1.R},{p1.G},{p1.B}) and bottom edge is clean.");
            }
            else
            {
                Check(false, "Normal mode: failed to capture expected top/bottom pixel samples.");
            }

            if (AppWindow.Presenter is OverlappedPresenter overlapped)
            {
                overlapped.Maximize();
                await Task.Delay(450);
                GetClientRect(hwnd, out Win32Rect maxClient);
                var maximized = CaptureChromeState("Maximized", 0, 1, 2, maxClient.Bottom - 2, maxClient.Bottom - 1);
                snapshots.Add(maximized);
                Check(maximized.PrintWindowSucceeded
                    && maximized.BridgeFound
                    && maximized.BridgeTopOffsetFromClient == 0
                    && maximized.BridgeWidth == maximized.ClientWidth
                    && maximized.BridgeHeight == maximized.ClientHeight
                    && Math.Abs(maximized.RootPixelHeight - maximized.ClientHeight) <= 2,
                    "Maximized mode: DesktopChildSiteBridge starts at y=0 and fills full client height.");
                if (maximized.Pixels.Count >= 5)
                {
                    var p0 = maximized.Pixels.First(p => p.ClientY == 0);
                    var p1 = maximized.Pixels.First(p => p.ClientY == 1);
                    bool row0MatchesRow1 = Math.Abs(p0.R - p1.R) <= 15
                        && Math.Abs(p0.G - p1.G) <= 15
                        && Math.Abs(p0.B - p1.B) <= 15;
                    Check(row0MatchesRow1 && BottomClean(maximized),
                        $"Maximized mode: top row RGB({p0.R},{p0.G},{p0.B}) matches row 1 RGB({p1.R},{p1.G},{p1.B}) and bottom edge is clean.");
                }
                else
                {
                    Check(false, "Maximized mode: failed to capture expected top/bottom pixel samples.");
                }
                overlapped.Restore();
                await Task.Delay(350);
            }

            ShowSinging();
            await Task.Delay(500);
            GetClientRect(hwnd, out Win32Rect fsClient);
            var fullScreen = CaptureChromeState("FullScreen", 0, 1, 2, 16, 32, fsClient.Bottom - 2, fsClient.Bottom - 1);
            snapshots.Add(fullScreen);
            Check(fullScreen.PrintWindowSucceeded
                && fullScreen.BridgeFound
                && fullScreen.BridgeTopOffsetFromClient == 0
                && fullScreen.BridgeWidth == fullScreen.ClientWidth
                && fullScreen.BridgeHeight == fullScreen.ClientHeight
                && Math.Abs(fullScreen.RootPixelHeight - fullScreen.ClientHeight) <= 2,
                "FullScreen mode: DesktopChildSiteBridge starts at y=0 and fills full client height.");
            Check(fullScreen.Pixels.Count >= 7
                && fullScreen.Pixels.All(p => p.R <= 20 && p.G <= 20 && p.B <= 20),
                "FullScreen mode: rows y=0..32 and bottom rows paint dark/black SingingView surface without any white bar.");

            ReturnToBrowsing();
            await Task.Delay(500);
            GetClientRect(hwnd, out Win32Rect restClient);
            var restored = CaptureChromeState("Restored", 0, 1, 2);
            snapshots.Add(restored);
            Check(restored.PrintWindowSucceeded
                && restored.BridgeFound
                && restored.BridgeTopOffsetFromClient == 0
                && restored.BridgeWidth == restored.ClientWidth
                && restored.BridgeHeight == restored.ClientHeight
                && Math.Abs(restored.RootPixelHeight - restored.ClientHeight) <= 2,
                "Restored mode after FullScreen: DesktopChildSiteBridge starts at y=0 and fills full client height.");
            if (restored.Pixels.Count >= 2)
            {
                var p0 = restored.Pixels.First(p => p.ClientY == 0);
                var p1 = restored.Pixels.First(p => p.ClientY == 1);
                Check(Math.Abs(p0.R - p1.R) <= 15 && Math.Abs(p0.G - p1.G) <= 15 && Math.Abs(p0.B - p1.B) <= 15,
                    $"Restored mode: top row RGB({p0.R},{p0.G},{p0.B}) matches row 1 RGB({p1.R},{p1.G},{p1.B}).");
            }

            static double AvgLuma(ChromeStateSnapshot snap, int clientY)
            {
                var p = snap.Pixels.FirstOrDefault(x => x.ClientY == clientY);
                return p is null ? double.NaN : (p.R + p.G + p.B) / 3.0;
            }

            OpenSettingsSubpage("General");
            await Task.Delay(250);
            BackdropAuto.IsChecked = true;
            await Task.Delay(250);

            ThemeDark.IsChecked = true;
            await Task.Delay(400);
            var themeDark = CaptureChromeState("ThemeDark", 16);
            snapshots.Add(themeDark);
            var td = themeDark.Pixels.FirstOrDefault(p => p.ClientY == 16);
            Check(themeDark.PrintWindowSucceeded && td is not null && td.R <= 95 && td.G <= 95 && td.B <= 95,
                $"ThemeDark (Auto backdrop): y=16 RGB({td?.R},{td?.G},{td?.B}) is dark (<=95).");

            ThemeLight.IsChecked = true;
            await Task.Delay(400);
            var themeLight = CaptureChromeState("ThemeLight", 16);
            snapshots.Add(themeLight);
            var tl = themeLight.Pixels.FirstOrDefault(p => p.ClientY == 16);
            double deltaToLight = AvgLuma(themeLight, 16) - AvgLuma(themeDark, 16);
            Check(themeLight.PrintWindowSucceeded && tl is not null && tl.R >= 170 && tl.G >= 170 && tl.B >= 170 && deltaToLight >= 110,
                $"ThemeLight (Auto backdrop): y=16 RGB({tl?.R},{tl?.G},{tl?.B}) is light (>=170), delta={deltaToLight:F1}.");

            ThemeDark.IsChecked = true;
            await Task.Delay(400);
            var themeDarkAgain = CaptureChromeState("ThemeDarkAgain", 16);
            snapshots.Add(themeDarkAgain);
            var tda = themeDarkAgain.Pixels.FirstOrDefault(p => p.ClientY == 16);
            double deltaToDark = AvgLuma(themeLight, 16) - AvgLuma(themeDarkAgain, 16);
            Check(themeDarkAgain.PrintWindowSucceeded && tda is not null && tda.R <= 95 && tda.G <= 95 && tda.B <= 95 && deltaToDark >= 110,
                $"ThemeDarkAgain (Auto backdrop): y=16 RGB({tda?.R},{tda?.G},{tda?.B}) is dark (<=95), delta={deltaToDark:F1}.");

            BackdropSolid.IsChecked = true;
            ThemeLight.IsChecked = true;
            await Task.Delay(300);
            var solidLight = CaptureChromeState("SolidLight", 16);
            snapshots.Add(solidLight);
            var sl = solidLight.Pixels.FirstOrDefault(p => p.ClientY == 16);
            Check(solidLight.PrintWindowSucceeded && sl is not null && sl.R >= 180 && sl.G >= 180 && sl.B >= 180,
                $"SolidLight: y=16 RGB({sl?.R},{sl?.G},{sl?.B}) is light (>=180).");

            ThemeDark.IsChecked = true;
            await Task.Delay(300);
            var solidDark = CaptureChromeState("SolidDark", 16);
            snapshots.Add(solidDark);
            var sd = solidDark.Pixels.FirstOrDefault(p => p.ClientY == 16);
            Check(solidDark.PrintWindowSucceeded && sd is not null && sd.R <= 80 && sd.G <= 80 && sd.B <= 80,
                $"SolidDark: y=16 RGB({sd?.R},{sd?.G},{sd?.B}) is dark (<=80).");
        }
        catch (Exception ex)
        {
            failures.Add(ex.ToString());
        }
        finally
        {
            try
            {
                string path = Path.GetFullPath(reportPath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
                {
                    Passed = failures.Count == 0,
                    OsBuild = Environment.OSVersion.Version.ToString(),
                    WindowChromeBridgeFixEnabled,
                    CheckCount = checks.Count,
                    Checks = checks,
                    Failures = failures,
                    Snapshots = snapshots,
                    ElapsedMilliseconds = Math.Round(timer.Elapsed.TotalMilliseconds, 1)
                }, new JsonSerializerOptions { WriteIndented = true }));
            }
            finally
            {
                queueCloseApproved = true;
                Close();
            }
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowExW(nint hwndParent, nint hwndChildAfter, string lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint hWnd, out Win32Rect lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out Win32Rect lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(nint hWnd, ref Win32Point lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(nint hwndParent, EnumChildProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint nFlags);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleBitmap(nint hdc, int cx, int cy);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint h);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint ho);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern uint GetPixel(nint hdc, int x, int y);
}
