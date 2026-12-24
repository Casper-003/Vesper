namespace Vesper.Core;

public enum BackgroundTaskKind
{
    ModelDownload = 0,
    ManualSeparation = 1,
    PreSeparation = 2,
    CacheMigration = 3,
    MetadataEnrichment = 4,
    LibraryScan = 5,
    AppUpdateDownload = 6,
    LocalTagRead = 7,
    ExplicitRefresh = 8,
    SilentPrewarm = 9
}

public enum BackgroundTaskStatus
{
    Running = 0,
    Queued = 1,
    Completed = 2,
    Canceled = 3,
    Failed = 4
}

public sealed record BackgroundTaskEntry(
    string Id,
    BackgroundTaskKind Kind,
    BackgroundTaskStatus Status,
    string ShortLabel,
    string Title,
    string Detail,
    double? Progress01 = null,
    bool CanCancel = false,
    bool CanOpenModelManager = false,
    bool CanRetry = false,
    string? ModelId = null,
    string? SongId = null,
    int OrderHint = 0,
    DateTimeOffset UpdatedAt = default)
{
    /// <summary>When true, task stays hidden from the bottom-left activity ring and flyout.</summary>
    public bool IsSilent { get; init; }
    /// <summary>Optional target version string for AppUpdateDownload tasks.</summary>
    public string? UpdateVersion { get; init; }
    public bool IsActive => Status is BackgroundTaskStatus.Running or BackgroundTaskStatus.Queued;
    public bool IsVisibleInIndicator => !IsSilent && BackgroundActivityPlanner.IsExplicitTaskKind(Kind);
    public bool IsDeterminate => Progress01.HasValue;
    public double ProgressPercent => Progress01.HasValue ? Math.Clamp(Progress01.Value, 0.0, 1.0) * 100.0 : 0.0;
    public int RoundedPercent => Progress01.HasValue ? (int)Math.Round(Math.Clamp(Progress01.Value, 0.0, 1.0) * 100.0) : 0;
}

public sealed record BackgroundActivityMainSlot(
    bool IsBusy,
    string Label,
    string Tooltip,
    string Glyph,
    bool IsIndeterminate,
    double ProgressPercent,
    string TaskKey,
    bool ShowAccentBadge = false,
    bool ShowCautionBadge = false);

public sealed class BackgroundActivityHistory
{
    public const int DefaultMaxEntries = 5;
    private readonly int maxEntries;
    private readonly List<BackgroundTaskEntry> entries = [];

    public BackgroundActivityHistory(int maxEntries = DefaultMaxEntries)
    {
        this.maxEntries = Math.Max(1, maxEntries);
    }

    public static bool IsImportantTaskKind(BackgroundTaskKind kind) =>
        kind is BackgroundTaskKind.ModelDownload
            or BackgroundTaskKind.AppUpdateDownload
            or BackgroundTaskKind.ManualSeparation
            or BackgroundTaskKind.PreSeparation
            or BackgroundTaskKind.CacheMigration;

    public bool Record(BackgroundTaskEntry entry)
    {
        if (entry.IsActive || !entry.IsVisibleInIndicator || !IsImportantTaskKind(entry.Kind))
            return false;

        entries.RemoveAll(existing => string.Equals(existing.Id, entry.Id, StringComparison.Ordinal));
        entries.Insert(0, entry);
        if (entries.Count > maxEntries)
            entries.RemoveRange(maxEntries, entries.Count - maxEntries);
        return true;
    }

    public bool RemoveById(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        return entries.RemoveAll(existing => string.Equals(existing.Id, id, StringComparison.Ordinal)) > 0;
    }

    public bool Clear()
    {
        if (entries.Count == 0) return false;
        entries.Clear();
        return true;
    }

    public IReadOnlyList<BackgroundTaskEntry> Snapshot() => entries.ToArray();
}

public static class BackgroundActivityPlanner
{
    public static bool IsExplicitTaskKind(BackgroundTaskKind kind) =>
        kind != BackgroundTaskKind.SilentPrewarm;

    public static int GetPriority(BackgroundTaskKind kind) => kind switch
    {
        BackgroundTaskKind.ModelDownload => 0,
        BackgroundTaskKind.AppUpdateDownload => 1,
        BackgroundTaskKind.ManualSeparation => 2,
        BackgroundTaskKind.PreSeparation => 3,
        BackgroundTaskKind.CacheMigration => 4,
        BackgroundTaskKind.ExplicitRefresh => 5,
        BackgroundTaskKind.LocalTagRead => 6,
        BackgroundTaskKind.MetadataEnrichment => 7,
        BackgroundTaskKind.LibraryScan => 8,
        BackgroundTaskKind.SilentPrewarm => 99,
        _ => 100
    };

    /// <summary>Returns active explicit/core tasks visible in the bottom-left indicator and flyout, sorted by priority.</summary>
    public static IReadOnlyList<BackgroundTaskEntry> SortActiveTasks(IEnumerable<BackgroundTaskEntry> tasks) =>
        tasks
            .Where(t => t.IsActive && t.IsVisibleInIndicator)
            .OrderBy(t => GetPriority(t.Kind))
            .ThenBy(t => t.Status == BackgroundTaskStatus.Running ? 0 : 1)
            .ThenBy(t => t.OrderHint)
            .ThenBy(t => t.Id, StringComparer.Ordinal)
            .ToArray();

    /// <summary>Returns all active tasks including silent background prewarm tasks (for diagnostics/telemetry only).</summary>
    public static IReadOnlyList<BackgroundTaskEntry> SortAllActiveTasks(IEnumerable<BackgroundTaskEntry> tasks) =>
        tasks
            .Where(t => t.IsActive)
            .OrderBy(t => GetPriority(t.Kind))
            .ThenBy(t => t.Status == BackgroundTaskStatus.Running ? 0 : 1)
            .ThenBy(t => t.OrderHint)
            .ThenBy(t => t.Id, StringComparer.Ordinal)
            .ToArray();

    public static BackgroundActivityMainSlot BuildMainSlot(
        IReadOnlyList<BackgroundTaskEntry> activeTasks,
        IReadOnlyList<BackgroundTaskEntry> recentTasks,
        bool hasProblem,
        string problem,
        bool hasUpdateAttention = false,
        string? updateLabel = null,
        string? updateTooltip = null,
        bool updateIsError = false)
    {
        string glyph = hasProblem ? "\uE7BA" : "\uE73E";
        var sorted = SortActiveTasks(activeTasks);

        if (sorted.Count > 0)
        {
            var primary = sorted[0];
            int extra = sorted.Count - 1;

            string label;
            if (primary.IsDeterminate)
            {
                int pct = primary.RoundedPercent;
                label = extra > 0 ? $"{primary.ShortLabel} · {pct}% +{extra}" : $"{primary.ShortLabel} · {pct}%";
            }
            else
            {
                label = extra > 0 ? $"{primary.ShortLabel} +{extra}" : primary.ShortLabel;
            }

            string detailPart = string.IsNullOrWhiteSpace(primary.Detail)
                ? primary.Title
                : $"{primary.Title} · {primary.Detail}";
            string tooltip = extra > 0
                ? $"{detailPart}\n另有 {extra} 项后台任务，点击查看。"
                : $"{detailPart}\n点击查看后台任务。";
            string taskKey = $"{primary.Id}:{(primary.IsDeterminate ? "D" : "I")}:{primary.ShortLabel}";

            return new BackgroundActivityMainSlot(
                IsBusy: true,
                Label: label,
                Tooltip: tooltip,
                Glyph: glyph,
                IsIndeterminate: !primary.IsDeterminate,
                ProgressPercent: primary.ProgressPercent,
                TaskKey: taskKey);
        }

        if (hasProblem)
        {
            return new BackgroundActivityMainSlot(
                IsBusy: false,
                Label: "需要注意",
                Tooltip: string.IsNullOrWhiteSpace(problem) ? "需要注意，点击查看。" : problem,
                Glyph: "\uE7BA",
                IsIndeterminate: true,
                ProgressPercent: 0,
                TaskKey: "idle:problem",
                ShowCautionBadge: true);
        }

        if (hasUpdateAttention)
        {
            string uLabel = string.IsNullOrWhiteSpace(updateLabel)
                ? (updateIsError ? "更新异常" : "发现新版本")
                : updateLabel.Trim();
            string uTooltip = string.IsNullOrWhiteSpace(updateTooltip)
                ? (updateIsError ? "上次应用更新未完成，点击查看详情。" : "发现新版本，点击查看并更新。")
                : updateTooltip.Trim();

            return new BackgroundActivityMainSlot(
                IsBusy: false,
                Label: uLabel,
                Tooltip: uTooltip,
                Glyph: updateIsError ? "\uE7BA" : "\uE777",
                IsIndeterminate: true,
                ProgressPercent: 0,
                TaskKey: updateIsError ? "idle:update-error" : $"idle:update:{uLabel}",
                ShowAccentBadge: !updateIsError,
                ShowCautionBadge: updateIsError);
        }

        string idleTooltip;
        if (recentTasks.Count > 0)
        {
            var latest = recentTasks[0];
            string prefix = latest.Status switch
            {
                BackgroundTaskStatus.Completed => "最近完成",
                BackgroundTaskStatus.Canceled => "最近取消",
                BackgroundTaskStatus.Failed => "最近失败",
                _ => "最近活动"
            };
            string summary = string.IsNullOrWhiteSpace(latest.Detail)
                ? latest.Title
                : $"{latest.Title} · {latest.Detail}";
            idleTooltip = $"{prefix}：{summary}\n点击查看后台任务。";
        }
        else
        {
            idleTooltip = "暂无后台任务";
        }

        return new BackgroundActivityMainSlot(
            IsBusy: false,
            Label: "就绪",
            Tooltip: idleTooltip,
            Glyph: "\uE73E",
            IsIndeterminate: true,
            ProgressPercent: 0,
            TaskKey: "idle:ready");
    }

    public static string FormatScanFooter(ScanStatistics? stats)
    {
        if (stats is null)
            return "曲库扫描：本次尚未完成扫描";

        return $"曲库扫描：{stats.Files} 个文件 · 用时 {stats.Elapsed.TotalSeconds:F2} 秒（核对 {stats.HashedFiles} 个 · {stats.HashedBytes / 1048576d:F1} MB）";
    }
}
