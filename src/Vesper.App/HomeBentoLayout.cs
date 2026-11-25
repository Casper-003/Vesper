namespace Vesper.App;

internal enum HomeCardKind
{
    SingingPreview,
    VocalVolume,
    BgmVolume,
    AudioDevices,
    WasapiMode,
    SingingEffects,
    EarMonitoring,
    PendingQueue
}

internal enum HomeSlotSizeClass
{
    Hero,
    Compact,
    Medium,
    Wide,
    RightTop,
    Tall
}

internal static class HomeBentoLayout
{
    internal const int SlotCount = 8;

    internal static readonly HomeCardKind[] DefaultOrder =
    [
        HomeCardKind.SingingPreview,
        HomeCardKind.VocalVolume,
        HomeCardKind.BgmVolume,
        HomeCardKind.AudioDevices,
        HomeCardKind.WasapiMode,
        HomeCardKind.SingingEffects,
        HomeCardKind.EarMonitoring,
        HomeCardKind.PendingQueue
    ];

    internal static readonly HomeSlotSizeClass[] SlotSizeClasses =
    [
        HomeSlotSizeClass.Hero,
        HomeSlotSizeClass.Compact,
        HomeSlotSizeClass.Compact,
        HomeSlotSizeClass.Medium,
        HomeSlotSizeClass.Medium,
        HomeSlotSizeClass.Wide,
        HomeSlotSizeClass.RightTop,
        HomeSlotSizeClass.Tall
    ];

    private static readonly int[] VisualSlotNumbers = [1, 2, 3, 5, 6, 4, 7, 8];

    internal static int VisualSlotNumber(int slotIndex) =>
        slotIndex >= 0 && slotIndex < VisualSlotNumbers.Length ? VisualSlotNumbers[slotIndex] : slotIndex + 1;

    internal static HomeCardKind[] Normalize(IReadOnlyList<string>? savedNames)
    {
        var result = new List<HomeCardKind>(SlotCount);
        var seen = new HashSet<HomeCardKind>();
        if (savedNames is not null)
        {
            foreach (string? raw in savedNames)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string trimmed = raw.Trim();
                if (trimmed.Contains(',') || !char.IsLetter(trimmed[0])) continue;
                if (Enum.TryParse(trimmed, ignoreCase: true, out HomeCardKind kind)
                    && Enum.IsDefined(kind)
                    && seen.Add(kind))
                {
                    result.Add(kind);
                }
            }
        }
        foreach (HomeCardKind kind in DefaultOrder)
            if (seen.Add(kind)) result.Add(kind);
        return [.. result];
    }

    internal static string[] Serialize(IReadOnlyList<HomeCardKind> order)
    {
        var result = new List<string>(SlotCount);
        var seen = new HashSet<HomeCardKind>();
        if (order is not null)
        {
            foreach (HomeCardKind kind in order)
                if (Enum.IsDefined(kind) && seen.Add(kind)) result.Add(kind.ToString());
        }
        foreach (HomeCardKind kind in DefaultOrder)
            if (seen.Add(kind)) result.Add(kind.ToString());
        return [.. result];
    }

    internal static string DisplayName(HomeCardKind kind) => kind switch
    {
        HomeCardKind.SingingPreview => "演唱预览",
        HomeCardKind.VocalVolume => "MIC 人声音量",
        HomeCardKind.BgmVolume => "BGM 伴奏音量",
        HomeCardKind.AudioDevices => "音频设备",
        HomeCardKind.WasapiMode => "WASAPI 模式",
        HomeCardKind.SingingEffects => "演唱音效",
        HomeCardKind.EarMonitoring => "耳返与试麦",
        HomeCardKind.PendingQueue => "待播队列",
        _ => kind.ToString()
    };
}
