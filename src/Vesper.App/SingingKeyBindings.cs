using Windows.System;

namespace Vesper.App;

internal enum SingingShortcutAction
{
    TogglePause,
    PreviousSong,
    NextSong,
    ReturnToBrowse,
    ExitSinging
}

internal sealed record SingingKeyBindings(
    VirtualKey ExitKey = VirtualKey.Escape,
    VirtualKey ReturnKey = VirtualKey.Back,
    VirtualKey PreviousKey = VirtualKey.PageUp,
    VirtualKey NextKey = VirtualKey.PageDown,
    VirtualKey PauseKey = VirtualKey.Space)
{
    public static SingingKeyBindings Defaults { get; } = new();

    public static SingingKeyBindings FromPreferences(ShellPreferences preferences)
    {
        VirtualKey exit = ParseBindableOrDefault(preferences.SingingExitKey, Defaults.ExitKey);
        VirtualKey ret = ParseBindableOrDefault(preferences.SingingReturnKey, Defaults.ReturnKey);
        VirtualKey prev = ParseBindableOrDefault(preferences.SingingPreviousKey, Defaults.PreviousKey);
        VirtualKey next = ParseBindableOrDefault(preferences.SingingNextKey, Defaults.NextKey);
        VirtualKey pause = ParseBindableOrDefault(preferences.SingingPauseKey, Defaults.PauseKey);

        var used = new HashSet<VirtualKey>();
        exit = EnsureUnique(exit, Defaults.ExitKey, used);
        ret = EnsureUnique(ret, Defaults.ReturnKey, used);
        prev = EnsureUnique(prev, Defaults.PreviousKey, used);
        next = EnsureUnique(next, Defaults.NextKey, used);
        pause = EnsureUnique(pause, Defaults.PauseKey, used);

        return new SingingKeyBindings(exit, ret, prev, next, pause);
    }

    public static string ToStorageName(VirtualKey key) => key.ToString();

    public static bool IsBindable(VirtualKey key)
    {
        if (key == VirtualKey.None) return false;
        switch (key)
        {
            case VirtualKey.Shift:
            case VirtualKey.LeftShift:
            case VirtualKey.RightShift:
            case VirtualKey.Control:
            case VirtualKey.LeftControl:
            case VirtualKey.RightControl:
            case VirtualKey.Menu:
            case VirtualKey.LeftMenu:
            case VirtualKey.RightMenu:
            case VirtualKey.LeftWindows:
            case VirtualKey.RightWindows:
            case VirtualKey.CapitalLock:
            case VirtualKey.NumberKeyLock:
            case VirtualKey.Scroll:
            case VirtualKey.Snapshot:
                return false;
        }

        int code = (int)key;
        if (key is VirtualKey.Escape or VirtualKey.Back or VirtualKey.Space or VirtualKey.Enter or VirtualKey.Tab
            or VirtualKey.PageUp or VirtualKey.PageDown or VirtualKey.Home or VirtualKey.End
            or VirtualKey.Insert or VirtualKey.Delete
            or VirtualKey.Left or VirtualKey.Up or VirtualKey.Right or VirtualKey.Down)
            return true;

        if (key is >= VirtualKey.Number0 and <= VirtualKey.Number9) return true;
        if (key is >= VirtualKey.A and <= VirtualKey.Z) return true;
        if (key is >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9) return true;
        if (key is >= VirtualKey.F1 and <= VirtualKey.F12) return true;
        if (key is VirtualKey.Multiply or VirtualKey.Add or VirtualKey.Separator
            or VirtualKey.Subtract or VirtualKey.Decimal or VirtualKey.Divide)
            return true;

        // Media keys (Next/Prev/Stop/PlayPause: 176..179) and OEM punctuation keys (186..222)
        return code is (>= 176 and <= 179) or (>= 186 and <= 222);
    }

    public static string FormatDisplayName(VirtualKey key)
    {
        if (key is >= VirtualKey.Number0 and <= VirtualKey.Number9)
            return ((char)('0' + (key - VirtualKey.Number0))).ToString();
        if (key is >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9)
            return $"Num {key - VirtualKey.NumberPad0}";
        if (key is >= VirtualKey.A and <= VirtualKey.Z)
            return key.ToString();
        if (key is >= VirtualKey.F1 and <= VirtualKey.F12)
            return key.ToString();

        return key switch
        {
            VirtualKey.Escape => "Esc",
            VirtualKey.Back => "Backspace",
            VirtualKey.Space => "Space",
            VirtualKey.Enter => "Enter",
            VirtualKey.Tab => "Tab",
            VirtualKey.PageUp => "PgUp",
            VirtualKey.PageDown => "PgDn",
            VirtualKey.Home => "Home",
            VirtualKey.End => "End",
            VirtualKey.Insert => "Ins",
            VirtualKey.Delete => "Del",
            VirtualKey.Left => "←",
            VirtualKey.Right => "→",
            VirtualKey.Up => "↑",
            VirtualKey.Down => "↓",
            VirtualKey.Add => "Num +",
            VirtualKey.Subtract => "Num -",
            VirtualKey.Multiply => "Num *",
            VirtualKey.Divide => "Num /",
            VirtualKey.Decimal => "Num .",
            (VirtualKey)176 => "Media Next",
            (VirtualKey)177 => "Media Prev",
            (VirtualKey)178 => "Media Stop",
            (VirtualKey)179 => "Media Play",
            (VirtualKey)186 => ";",
            (VirtualKey)187 => "=",
            (VirtualKey)188 => ",",
            (VirtualKey)189 => "-",
            (VirtualKey)190 => ".",
            (VirtualKey)191 => "/",
            (VirtualKey)192 => "`",
            (VirtualKey)219 => "[",
            (VirtualKey)220 => "\\",
            (VirtualKey)221 => "]",
            (VirtualKey)222 => "'",
            _ => key.ToString()
        };
    }

    public VirtualKey GetKey(SingingShortcutAction action) => action switch
    {
        SingingShortcutAction.TogglePause => PauseKey,
        SingingShortcutAction.PreviousSong => PreviousKey,
        SingingShortcutAction.NextSong => NextKey,
        SingingShortcutAction.ReturnToBrowse => ReturnKey,
        SingingShortcutAction.ExitSinging => ExitKey,
        _ => VirtualKey.None
    };

    public SingingShortcutAction? Match(VirtualKey key)
    {
        if (key == PauseKey) return SingingShortcutAction.TogglePause;
        if (key == PreviousKey) return SingingShortcutAction.PreviousSong;
        if (key == NextKey) return SingingShortcutAction.NextSong;
        if (key == ReturnKey) return SingingShortcutAction.ReturnToBrowse;
        if (key == ExitKey) return SingingShortcutAction.ExitSinging;
        return null;
    }

    public SingingKeyBindings WithKey(SingingShortcutAction action, VirtualKey newKey)
    {
        if (!IsBindable(newKey)) return this;
        VirtualKey oldKey = GetKey(action);
        if (oldKey == newKey) return this;

        VirtualKey exit = ExitKey;
        VirtualKey ret = ReturnKey;
        VirtualKey prev = PreviousKey;
        VirtualKey next = NextKey;
        VirtualKey pause = PauseKey;

        // Swap if another action currently holds newKey so no action becomes unbound.
        if (action != SingingShortcutAction.ExitSinging && exit == newKey) exit = oldKey;
        if (action != SingingShortcutAction.ReturnToBrowse && ret == newKey) ret = oldKey;
        if (action != SingingShortcutAction.PreviousSong && prev == newKey) prev = oldKey;
        if (action != SingingShortcutAction.NextSong && next == newKey) next = oldKey;
        if (action != SingingShortcutAction.TogglePause && pause == newKey) pause = oldKey;

        switch (action)
        {
            case SingingShortcutAction.ExitSinging: exit = newKey; break;
            case SingingShortcutAction.ReturnToBrowse: ret = newKey; break;
            case SingingShortcutAction.PreviousSong: prev = newKey; break;
            case SingingShortcutAction.NextSong: next = newKey; break;
            case SingingShortcutAction.TogglePause: pause = newKey; break;
        }

        return new SingingKeyBindings(exit, ret, prev, next, pause);
    }

    public int[] ToKeyCodeArray() => [(int)ExitKey, (int)ReturnKey, (int)PreviousKey, (int)NextKey, (int)PauseKey];

    private static VirtualKey ParseBindableOrDefault(string? raw, VirtualKey fallback)
    {
        if (!string.IsNullOrWhiteSpace(raw)
            && Enum.TryParse<VirtualKey>(raw.Trim(), ignoreCase: true, out VirtualKey parsed)
            && IsBindable(parsed))
            return parsed;
        return fallback;
    }

    private static VirtualKey EnsureUnique(VirtualKey candidate, VirtualKey fallback, HashSet<VirtualKey> used)
    {
        if (used.Add(candidate)) return candidate;
        if (used.Add(fallback)) return fallback;
        foreach (VirtualKey key in new[]
        {
            Defaults.ExitKey, Defaults.ReturnKey, Defaults.PreviousKey, Defaults.NextKey, Defaults.PauseKey,
            VirtualKey.F9, VirtualKey.F10, VirtualKey.F11, VirtualKey.F12
        })
        {
            if (used.Add(key)) return key;
        }
        return candidate;
    }
}
