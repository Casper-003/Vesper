namespace Vesper.App;

public sealed record ShellPreferences(bool PaneOpen = true, bool SystemAccent = false, bool HideUnavailable = true,
    bool SingingSeekEnabled = true, bool LinkRightPanels = true, double RightSplitRatio = 0.382,
    double BgmVolume = 60, double VocalVolume = 20, string[]? HomeBentoOrder = null, bool CloseToTray = true,
    string WindowBackdrop = "Auto", bool RightPanelsLinked = false, bool PinSingingCard = false,
    string ReverbPreset = "Off", double ReverbIntensity = 0,
    bool ShowSingingLyricsShortcut = true, bool ShowSingingMixerShortcut = true, bool ShowSingingReverbShortcut = false,
    bool HowlingProtectionEnabled = false,
    string SingingExitKey = "Escape",
    string SingingReturnKey = "Back",
    string SingingPreviousKey = "PageUp",
    string SingingNextKey = "PageDown",
    string SingingPauseKey = "Space",
    bool ShowSingingAccompanimentShortcut = true,
    bool ShowSingingKeyShiftShortcut = false,
    string SelectedInputDeviceId = "",
    string SelectedOutputDeviceId = "",
    string AudioMode = "LowLatency");
