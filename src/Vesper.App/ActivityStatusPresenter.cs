using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Vesper.Core;

namespace Vesper.App;

public sealed record ActivitySnapshot(
    bool IsBusy,
    string Label,
    string Tooltip,
    string Glyph,
    bool IsIndeterminate = true,
    double ProgressPercent = 0,
    string TaskKey = "",
    bool ShowAccentBadge = false,
    bool ShowCautionBadge = false);

public sealed record ActivityUpdateCardState(
    string Title,
    string Message,
    string Glyph,
    bool IsError,
    bool IsReady,
    string PrimaryActionText,
    string PrimaryActionTag,
    bool ShowPrimaryAction,
    bool ShowChangelogAction,
    bool ShowIgnoreAction,
    bool ShowDismissAction,
    string SlotLabel,
    string SlotTooltip);

// 后台可频繁报告进度，界面只展示最新快照，每个已展示状态至少保持一秒；
// 同一确定进度任务的百分比平滑推进，不打破跨任务切换的防抖保持。
public sealed class ActivityStatusPresenter : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private ActivitySnapshot current = new(false, "就绪", "暂无后台任务", "\uE73E", true, 0, "idle:ready");
    private ActivitySnapshot? pending;
    private TimeSpan changedAt = -TimeSpan.FromSeconds(1);
    private bool isPaneOpen = true;

    public TimeSpan MinimumDuration { get; } = TimeSpan.FromSeconds(1);
    public bool IsBusy => current.IsBusy;
    public bool Idle => !current.IsBusy;
    public bool IsIndeterminate => current.IsIndeterminate;
    public bool IsIndeterminateBusy => current.IsBusy && current.IsIndeterminate;
    public bool IsDeterminateBusy => current.IsBusy && !current.IsIndeterminate;
    public double ProgressPercent => current.ProgressPercent;
    public string Label => current.Label;
    public string Tooltip => current.Tooltip;
    public string Glyph => current.Glyph;
    public bool ShowAccentBadge => !current.IsBusy && current.ShowAccentBadge;
    public bool ShowCautionBadge => !current.IsBusy && current.ShowCautionBadge;
    public bool IsPaneOpen
    {
        get => isPaneOpen;
        set { if (isPaneOpen == value) return; isPaneOpen = value; Notify(); }
    }

    public bool Request(ActivitySnapshot latest, TimeSpan now)
    {
        if (latest == current)
        {
            pending = null;
            return false;
        }

        // Same determinate task: update progress arc and text immediately without resetting changedAt,
        // so progress moves smoothly while minimum 1-second hold before switching away is preserved.
        if (pending is null
            && !string.IsNullOrEmpty(current.TaskKey)
            && string.Equals(current.TaskKey, latest.TaskKey, StringComparison.Ordinal)
            && current.IsBusy && latest.IsBusy
            && !current.IsIndeterminate && !latest.IsIndeterminate)
        {
            current = latest;
            NotifySnapshotProperties();
            return true;
        }

        pending = latest;
        return Flush(now);
    }

    public bool Flush(TimeSpan now)
    {
        if (pending is null || now - changedAt < MinimumDuration) return false;
        current = pending;
        pending = null;
        changedAt = now;
        NotifySnapshotProperties();
        return true;
    }

    private void NotifySnapshotProperties()
    {
        foreach (string property in new[]
        {
            nameof(IsBusy),
            nameof(Idle),
            nameof(IsIndeterminate),
            nameof(IsIndeterminateBusy),
            nameof(IsDeterminateBusy),
            nameof(ProgressPercent),
            nameof(Label),
            nameof(Tooltip),
            nameof(Glyph),
            nameof(ShowAccentBadge),
            nameof(ShowCautionBadge)
        })
        {
            Notify(property);
        }
    }

    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}

public sealed class ActivityTaskRowModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private BackgroundTaskEntry entry;

    public ActivityTaskRowModel(BackgroundTaskEntry entry)
    {
        this.entry = entry;
    }

    public string Id => entry.Id;
    public BackgroundTaskKind Kind => entry.Kind;
    public BackgroundTaskStatus Status => entry.Status;
    public string Title => entry.Title;
    public string Detail => entry.Detail;
    public string? ModelId => entry.ModelId;
    public string? SongId => entry.SongId;
    public bool IsActive => entry.IsActive;
    public bool IsQueued => entry.Status == BackgroundTaskStatus.Queued;
    public bool IsRunning => entry.Status == BackgroundTaskStatus.Running;
    public bool ShowProgressBar => entry.IsActive;
    public bool IsIndeterminate => entry.IsActive && !entry.IsDeterminate;
    public bool IsDeterminate => entry.IsActive && entry.IsDeterminate;
    public double ProgressPercent => entry.ProgressPercent;
    public string PercentText => entry.IsActive && entry.IsDeterminate ? $"{entry.RoundedPercent}%" : "";
    public bool HasPercentText => entry.IsActive && entry.IsDeterminate;
    public bool CanCancel => entry.CanCancel;
    public bool CanOpenModelManager => entry.CanOpenModelManager;
    public bool CanRetry => entry.CanRetry;
    public bool HasDetail => !string.IsNullOrWhiteSpace(entry.Detail);
    public bool ShowFailedDetail => entry.Status == BackgroundTaskStatus.Failed && !string.IsNullOrWhiteSpace(entry.Detail);
    public bool IsFailed => entry.Status == BackgroundTaskStatus.Failed;
    public bool IsCompleted => entry.Status == BackgroundTaskStatus.Completed;
    public bool IsCanceled => entry.Status == BackgroundTaskStatus.Canceled;

    public string RowTooltip => string.IsNullOrWhiteSpace(entry.Detail)
        ? entry.Title
        : $"{entry.Title}\n{entry.Detail}";

    public string KindTag => entry.Kind switch
    {
        BackgroundTaskKind.ModelDownload => "模型下载",
        BackgroundTaskKind.AppUpdateDownload => "应用更新",
        BackgroundTaskKind.ManualSeparation => "AI 分离",
        BackgroundTaskKind.PreSeparation => "后台预分离",
        BackgroundTaskKind.CacheMigration => "缓存迁移",
        BackgroundTaskKind.ExplicitRefresh => "刷新资料",
        BackgroundTaskKind.LocalTagRead => "本地标签",
        BackgroundTaskKind.MetadataEnrichment => "资料补全",
        BackgroundTaskKind.LibraryScan => "曲库扫描",
        BackgroundTaskKind.SilentPrewarm => "后台预热",
        _ => "后台任务"
    };

    public string StatusGlyph => entry.Status switch
    {
        BackgroundTaskStatus.Completed => "\uE73E",
        BackgroundTaskStatus.Canceled => "\uE711",
        BackgroundTaskStatus.Failed => "\uE783",
        BackgroundTaskStatus.Queued => "\uE823",
        _ => entry.Kind switch
        {
            BackgroundTaskKind.ModelDownload or BackgroundTaskKind.AppUpdateDownload => "\uE896",
            BackgroundTaskKind.ManualSeparation or BackgroundTaskKind.PreSeparation => "\uE9F5",
            BackgroundTaskKind.CacheMigration => "\uE8DE",
            BackgroundTaskKind.ExplicitRefresh => "\uE72C",
            BackgroundTaskKind.LocalTagRead => "\uE8F1",
            BackgroundTaskKind.MetadataEnrichment or BackgroundTaskKind.SilentPrewarm => "\uE774",
            _ => "\uE72C"
        }
    };

    public string StatusBadge => entry.Status switch
    {
        BackgroundTaskStatus.Queued => "排队中",
        BackgroundTaskStatus.Completed => "已完成",
        BackgroundTaskStatus.Canceled => "已取消",
        BackgroundTaskStatus.Failed => "失败",
        _ => ""
    };

    public bool HasStatusBadge => !string.IsNullOrEmpty(StatusBadge);

    public void Update(BackgroundTaskEntry next)
    {
        if (entry == next) return;
        var prev = entry;
        entry = next;

        if (!string.Equals(prev.Title, next.Title, StringComparison.Ordinal))
        {
            Notify(nameof(Title));
            Notify(nameof(RowTooltip));
        }
        if (!string.Equals(prev.Detail, next.Detail, StringComparison.Ordinal))
        {
            Notify(nameof(Detail));
            Notify(nameof(HasDetail));
            Notify(nameof(ShowFailedDetail));
            Notify(nameof(RowTooltip));
        }
        if (!string.Equals(prev.ModelId, next.ModelId, StringComparison.Ordinal)) Notify(nameof(ModelId));
        if (!string.Equals(prev.SongId, next.SongId, StringComparison.Ordinal)) Notify(nameof(SongId));
        if (prev.Kind != next.Kind) Notify(nameof(KindTag));

        if (prev.Status != next.Status)
        {
            Notify(nameof(Status));
            Notify(nameof(IsActive));
            Notify(nameof(IsQueued));
            Notify(nameof(IsRunning));
            Notify(nameof(ShowProgressBar));
            Notify(nameof(IsFailed));
            Notify(nameof(IsCompleted));
            Notify(nameof(IsCanceled));
            Notify(nameof(ShowFailedDetail));
            Notify(nameof(StatusGlyph));
            Notify(nameof(StatusBadge));
            Notify(nameof(HasStatusBadge));
        }

        if (prev.Progress01 != next.Progress01 || prev.IsActive != next.IsActive)
        {
            Notify(nameof(IsIndeterminate));
            Notify(nameof(IsDeterminate));
            Notify(nameof(ProgressPercent));
            Notify(nameof(PercentText));
            Notify(nameof(HasPercentText));
        }

        if (prev.CanCancel != next.CanCancel) Notify(nameof(CanCancel));
        if (prev.CanOpenModelManager != next.CanOpenModelManager) Notify(nameof(CanOpenModelManager));
        if (prev.CanRetry != next.CanRetry) Notify(nameof(CanRetry));
    }

    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}

public sealed class ActivityFlyoutViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private string problemBannerText = "";
    private ActivityUpdateCardState? updateCard;

    public ObservableCollection<ActivityTaskRowModel> ActiveTasks { get; } = [];
    public ObservableCollection<ActivityTaskRowModel> RecentTasks { get; } = [];

    public bool HasActiveTasks => ActiveTasks.Count > 0;
    public bool HasRecentTasks => RecentTasks.Count > 0;
    public bool HasProblemBanner => !string.IsNullOrWhiteSpace(problemBannerText);
    public bool HasUpdateCard => updateCard is not null;
    public bool ShowEmptyState => ActiveTasks.Count == 0 && RecentTasks.Count == 0 && !HasProblemBanner && !HasUpdateCard;
    public bool ShowHeader => !ShowEmptyState;
    public bool ShowTasksScroll => HasActiveTasks || HasRecentTasks;
    public string HeaderTitle => (HasActiveTasks || HasRecentTasks || HasProblemBanner) ? "后台任务" : "应用更新";
    public string ProblemBannerText => problemBannerText;
    public string HeaderSummary => ActiveTasks.Count > 0 ? $"{ActiveTasks.Count} 项" : "";
    public bool HasHeaderSummary => ActiveTasks.Count > 0;

    public string UpdateCardTitle => updateCard?.Title ?? "";
    public string UpdateCardMessage => updateCard?.Message ?? "";
    public bool HasUpdateCardMessage => !string.IsNullOrWhiteSpace(updateCard?.Message);
    public string UpdateCardGlyph => updateCard?.Glyph ?? "\uE777";
    public bool UpdateCardIsError => updateCard?.IsError == true;
    public bool UpdateCardIsReady => updateCard is { IsError: false, IsReady: true };
    public bool UpdateCardIsInfo => updateCard is { IsError: false, IsReady: false };
    public string UpdatePrimaryActionText => updateCard?.PrimaryActionText ?? "";
    public string UpdatePrimaryActionTag => updateCard?.PrimaryActionTag ?? "";
    public bool ShowUpdatePrimaryAction => updateCard?.ShowPrimaryAction == true;
    public bool ShowUpdateChangelogAction => updateCard?.ShowChangelogAction == true;
    public bool ShowUpdateIgnoreAction => updateCard?.ShowIgnoreAction == true;
    public bool ShowUpdateDismissAction => updateCard?.ShowDismissAction == true;
    public bool ShowUpdateActionRow => ShowUpdatePrimaryAction || ShowUpdateChangelogAction || ShowUpdateIgnoreAction;

    public void ApplySnapshot(
        IReadOnlyList<BackgroundTaskEntry> active,
        IReadOnlyList<BackgroundTaskEntry> recent,
        string? problem,
        ActivityUpdateCardState? nextUpdateCard = null)
    {
        bool activeChanged = Reconcile(ActiveTasks, active);
        bool recentChanged = Reconcile(RecentTasks, recent);

        string nextProblem = problem?.Trim() ?? "";
        bool problemChanged = !string.Equals(problemBannerText, nextProblem, StringComparison.Ordinal);
        if (problemChanged)
        {
            problemBannerText = nextProblem;
            Notify(nameof(ProblemBannerText));
            Notify(nameof(HasProblemBanner));
        }

        bool updateChanged = !Equals(updateCard, nextUpdateCard);
        if (updateChanged)
        {
            updateCard = nextUpdateCard;
            Notify(nameof(HasUpdateCard));
            Notify(nameof(UpdateCardTitle));
            Notify(nameof(UpdateCardMessage));
            Notify(nameof(HasUpdateCardMessage));
            Notify(nameof(UpdateCardGlyph));
            Notify(nameof(UpdateCardIsError));
            Notify(nameof(UpdateCardIsReady));
            Notify(nameof(UpdateCardIsInfo));
            Notify(nameof(UpdatePrimaryActionText));
            Notify(nameof(UpdatePrimaryActionTag));
            Notify(nameof(ShowUpdatePrimaryAction));
            Notify(nameof(ShowUpdateChangelogAction));
            Notify(nameof(ShowUpdateIgnoreAction));
            Notify(nameof(ShowUpdateDismissAction));
            Notify(nameof(ShowUpdateActionRow));
        }

        if (activeChanged || recentChanged || problemChanged || updateChanged)
        {
            Notify(nameof(HasActiveTasks));
            Notify(nameof(HasRecentTasks));
            Notify(nameof(ShowTasksScroll));
            Notify(nameof(ShowEmptyState));
            Notify(nameof(ShowHeader));
            Notify(nameof(HeaderTitle));
            Notify(nameof(HeaderSummary));
            Notify(nameof(HasHeaderSummary));
        }
    }

    private static bool Reconcile(ObservableCollection<ActivityTaskRowModel> target, IReadOnlyList<BackgroundTaskEntry> source)
    {
        bool structuralChanged = false;
        var sourceIds = new HashSet<string>(source.Select(s => s.Id), StringComparer.Ordinal);

        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!sourceIds.Contains(target[i].Id))
            {
                target.RemoveAt(i);
                structuralChanged = true;
            }
        }

        for (int i = 0; i < source.Count; i++)
        {
            var entry = source[i];
            int existingIndex = -1;
            for (int j = i; j < target.Count; j++)
            {
                if (string.Equals(target[j].Id, entry.Id, StringComparison.Ordinal))
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex < 0)
            {
                target.Insert(i, new ActivityTaskRowModel(entry));
                structuralChanged = true;
            }
            else
            {
                if (existingIndex != i)
                {
                    target.Move(existingIndex, i);
                    structuralChanged = true;
                }
                target[i].Update(entry);
            }
        }

        return structuralChanged;
    }

    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}
