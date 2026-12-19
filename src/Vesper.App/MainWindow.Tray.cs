using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Vesper.Core;
using Windows.Media.Playback;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private const uint TrayCallbackMessage = 0x8000u + 0x101u; // WM_APP + 0x101
    private const uint TrayIconId = 1u;
    private const uint WmLButtonUp = 0x0202u;
    private const uint WmLButtonDblClk = 0x0203u;
    private const uint WmRButtonUp = 0x0205u;
    private const uint WmContextMenu = 0x007Bu;
    private const uint WmNull = 0x0000u;
    private const uint WmNcMouseMove = 0x00A0u;
    private const nuint HtNowhere = 0u;

    private const uint NimAdd = 0x00000000u;
    private const uint NimModify = 0x00000001u;
    private const uint NimDelete = 0x00000002u;
    private const uint NimSetVersion = 0x00000004u;
    private const uint NotifyIconVersion4 = 4u;

    private const uint NifMessage = 0x00000001u;
    private const uint NifIcon = 0x00000002u;
    private const uint NifTip = 0x00000004u;

    private const uint MfString = 0x00000000u;
    private const uint MfSeparator = 0x00000800u;
    private const uint MfGrayed = 0x00000001u;

    private const uint TpmRightButton = 0x0002u;
    private const uint TpmReturnCmd = 0x0100u;
    private const uint TpmBottomAlign = 0x0020u;

    private const int SwRestore = 9;

    private const uint MenuCmdShow = 1001u;
    private const uint MenuCmdTogglePlay = 1002u;
    private const uint MenuCmdToggleMonitoring = 1003u;
    private const uint MenuCmdExit = 1004u;

    private nint trayHwnd;
    private nint trayColorIconHandle;
    private nint trayMonoIconHandle;
    private uint taskbarCreatedMessage;
    private SubclassProc? traySubclassDelegate;
    private bool trayInitialized;
    private bool trayColorActive;
    private string trayTip = "";
    private bool windowHiddenToTray;
    private bool trayExitRequested;
    private bool trayMenuOpen;

    private delegate nint SubclassProc(nint hwnd, uint uMsg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconDataW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Point
    {
        public int X;
        public int Y;
    }

    private void InitializeTrayIcon()
    {
        if (trayInitialized || IsIsolatedUiCheck() || Environment.GetEnvironmentVariable("VESPER_PAGE_CHECK_PATH") is { Length: > 0 })
            return;

        trayHwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        if (trayHwnd == 0) return;

        uint dpi = GetDpiForWindow(trayHwnd);
        if (dpi == 0) dpi = 96u;
        int iconSize = Math.Max(16, GetSystemMetricsForDpi(49, dpi)); // SM_CXSMICON

        string colorPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Vesper.ico");
        string monoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "VesperMono.ico");
        if (File.Exists(colorPath))
            trayColorIconHandle = LoadImageW(0, colorPath, 1u, iconSize, iconSize, 0x0010u);
        if (File.Exists(monoPath))
            trayMonoIconHandle = LoadImageW(0, monoPath, 1u, iconSize, iconSize, 0x0010u);
        if (trayMonoIconHandle == 0)
            trayMonoIconHandle = trayColorIconHandle;

        taskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");
        traySubclassDelegate = OnTrayWindowMessage;
        if (!SetWindowSubclass(trayHwnd, traySubclassDelegate, 1u, 0))
            return;

        trayInitialized = true;
        AddOrUpdateTrayIcon(add: true);
        UpdateTrayIconState();
        AppWindow.Changed += OnAppWindowStateChanged;
        Program.RegisterSingleInstanceActivationHandler(OnSingleInstanceActivationRequested);
    }

    private void OnSingleInstanceActivationRequested()
    {
        if (closed) return;
        DispatcherQueue.TryEnqueue(RestoreFromTray);
    }

    private void OnAppWindowStateChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (closed) return;
        UpdateHomeConsoleActiveState();
        UpdateSingingPreviewFluidActive();
    }

    private bool IsWindowMinimizedOrHidden =>
        windowHiddenToTray
        || (AppWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Minimized);

    private void DisposeTrayIcon()
    {
        Program.RegisterSingleInstanceActivationHandler(null);
        if (trayInitialized)
        {
            AppWindow.Changed -= OnAppWindowStateChanged;
            var data = CreateBaseNotifyIconData();
            Shell_NotifyIconW(NimDelete, ref data);
            if (trayHwnd != 0 && traySubclassDelegate is not null)
                RemoveWindowSubclass(trayHwnd, traySubclassDelegate, 1u);
            trayInitialized = false;
        }
        if (trayMonoIconHandle != 0 && trayMonoIconHandle != trayColorIconHandle)
            DestroyIcon(trayMonoIconHandle);
        if (trayColorIconHandle != 0)
            DestroyIcon(trayColorIconHandle);
        trayMonoIconHandle = 0;
        trayColorIconHandle = 0;
        traySubclassDelegate = null;
        trayHwnd = 0;
    }

    private NotifyIconDataW CreateBaseNotifyIconData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NotifyIconDataW>(),
        hWnd = trayHwnd,
        uID = TrayIconId,
        szTip = "",
        szInfo = "",
        szInfoTitle = ""
    };

    private void AddOrUpdateTrayIcon(bool add)
    {
        if (!trayInitialized || trayHwnd == 0) return;
        var data = CreateBaseNotifyIconData();
        data.uFlags = NifMessage | NifIcon | NifTip;
        data.uCallbackMessage = TrayCallbackMessage;
        data.hIcon = trayColorActive && trayColorIconHandle != 0 ? trayColorIconHandle : trayMonoIconHandle;
        data.szTip = trayTip.Length == 0 ? "Vesper" : trayTip;
        Shell_NotifyIconW(add ? NimAdd : NimModify, ref data);
    }

    private void UpdateTrayIconState()
    {
        if (closed) return;
        SyncSeparationPlaybackPacing();
        if (!trayInitialized) return;
        bool singingPlaying = viewModel.Queue.Current is not null && viewModel.Queue.State == PlaybackState.Playing;
        bool previewPlaying = preview?.SongId is not null && preview.Playback.State == MediaPlaybackState.Playing && !preview.Ended;
        bool isPlaying = singingPlaying || previewPlaying;

        string tip = "Vesper";
        if (singingPlaying && viewModel.Queue.Current is { } entry)
        {
            string title = viewModel.FindSong(entry.SongId)?.Title ?? entry.Title;
            tip = $"Vesper · {title}";
        }
        else if (previewPlaying && preview is not null)
        {
            tip = $"Vesper · 预览 {preview.Title}";
        }
        if (tip.Length > 120) tip = tip[..117] + "...";

        if (isPlaying == trayColorActive && string.Equals(trayTip, tip, StringComparison.Ordinal))
            return;

        trayColorActive = isPlaying;
        trayTip = tip;
        AddOrUpdateTrayIcon(add: false);
    }

    private void HideToTray()
    {
        if (!trayInitialized || closed) return;
        windowHiddenToTray = true;
        AppWindow.Hide();
        UpdateHomeConsoleActiveState();
        UpdateSingingPreviewFluidActive();
    }

    private void ClearCaptionButtonHoverState()
    {
        nint hwnd = trayHwnd != 0 ? trayHwnd : Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        if (hwnd == 0 || !IsWindow(hwnd)) return;
        GetCursorPos(out var cursor);
        nint lParam = unchecked((nint)(((cursor.Y & 0xFFFF) << 16) | (cursor.X & 0xFFFF)));
        SendMessageW(hwnd, WmNcMouseMove, HtNowhere, lParam);
    }

    private void RestoreFromTray()
    {
        if (closed) return;
        windowHiddenToTray = false;
        ClearCaptionButtonHoverState();
        AppWindow.Show();
        if (trayHwnd != 0)
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Minimized)
                ShowWindow(trayHwnd, SwRestore);
            SetForegroundWindow(trayHwnd);
        }
        Activate();
        UpdateHomeConsoleActiveState();
        UpdateSingingPreviewFluidActive();
        RefreshUpdateUi();
    }

    private void ExitFromTray()
    {
        if (closed) return;
        trayExitRequested = true;
        windowHiddenToTray = false;
        Close();
    }

    private nint OnTrayWindowMessage(nint hwnd, uint uMsg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
    {
        if (!closed)
        {
            if (uMsg == TrayCallbackMessage)
            {
                uint notification = (uint)(lParam.ToInt64() & 0xFFFF);
                if (notification is WmLButtonUp or WmLButtonDblClk)
                {
                    DispatcherQueue.TryEnqueue(RestoreFromTray);
                    return 0;
                }
                if (notification == WmRButtonUp)
                {
                    DispatcherQueue.TryEnqueue(ShowTrayContextMenu);
                    return 0;
                }
            }
            else if (taskbarCreatedMessage != 0 && uMsg == taskbarCreatedMessage)
            {
                DispatcherQueue.TryEnqueue(() => AddOrUpdateTrayIcon(add: true));
            }
        }
        return DefSubclassProc(hwnd, uMsg, wParam, lParam);
    }

    private void ShowTrayContextMenu()
    {
        if (closed || !trayInitialized || trayHwnd == 0 || trayMenuOpen) return;
        trayMenuOpen = true;
        try
        {
            bool hasSinging = viewModel.Queue.Current is not null;
            bool hasPreview = preview?.SongId is not null && !preview.Ended;
            bool canPlayPause = (hasSinging && singing.Ready && !singing.Loading) || (hasPreview && !preview!.Loading && preview.Error.Length == 0);
            bool isPlaying = (hasSinging && viewModel.Queue.State == PlaybackState.Playing)
                || (!hasSinging && hasPreview && preview!.Playback.State == MediaPlaybackState.Playing);

            string playPauseText = isPlaying ? "暂停" : "继续";
            bool canMonitor = monitoring.CanToggleMonitoring;
            string monitorText = monitoring.IsMonitoringActive || monitoring.IsStarting ? "关闭耳返" : "开启耳返";

            nint menu = CreatePopupMenu();
            if (menu == 0) return;
            try
            {
                AppendMenuW(menu, MfString, MenuCmdShow, "显示主界面");
                AppendMenuW(menu, canPlayPause ? MfString : (MfString | MfGrayed), MenuCmdTogglePlay, playPauseText);
                AppendMenuW(menu, canMonitor ? MfString : (MfString | MfGrayed), MenuCmdToggleMonitoring, monitorText);
                AppendMenuW(menu, MfSeparator, 0, null);
                AppendMenuW(menu, MfString, MenuCmdExit, "退出");

                GetCursorPos(out var cursor);
                SetForegroundWindow(trayHwnd);
                uint selected = TrackPopupMenuEx(menu, TpmRightButton | TpmReturnCmd | TpmBottomAlign, cursor.X, cursor.Y, trayHwnd, 0);
                PostMessageW(trayHwnd, WmNull, 0, 0);

                switch (selected)
                {
                    case MenuCmdShow:
                        RestoreFromTray();
                        break;
                    case MenuCmdTogglePlay:
                        if (hasSinging && singing.Ready && !singing.Loading) singing.TogglePause();
                        else if (hasPreview) preview!.TogglePause();
                        break;
                    case MenuCmdToggleMonitoring:
                        if (monitoring.CanToggleMonitoring) _ = monitoring.ToggleMonitoringAsync();
                        break;
                    case MenuCmdExit:
                        ExitFromTray();
                        break;
                }
            }
            finally
            {
                DestroyMenu(menu);
            }
        }
        finally
        {
            trayMenuOpen = false;
        }
    }

    private void OnCloseToTrayPreferenceChanged(object sender, RoutedEventArgs e)
    {
        if (ready) SavePreferences();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconDataW lpData);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint hWnd, SubclassProc pfnSubclass, nuint uIdSubclass, nuint dwRefData);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint hWnd, SubclassProc pfnSubclass, nuint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hWnd, uint uMsg, nuint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(nint hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(nint hmenu, uint fuFlags, int x, int y, nint hwnd, nint lptpm);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(nint hMenu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Win32Point lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint hWnd, uint Msg, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint hWnd, uint Msg, nuint wParam, nint lParam);
}
