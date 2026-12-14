namespace Vesper.Core;

public enum QueueAccompanimentKind
{
    None = 0,
    Queued = 1,
    Separating = 2,
    ReadyLocal = 3,
    ReadyMultiTrack = 4,
    ReadyAi = 5,
    ReadyAiOtherModel = 6
}

public readonly record struct QueueAccompanimentState(
    QueueAccompanimentKind Kind,
    double Progress01,
    string StatusText)
{
    public static readonly QueueAccompanimentState Empty = new(QueueAccompanimentKind.None, 0.0, "");

    public bool IsReady => Kind is QueueAccompanimentKind.ReadyLocal
        or QueueAccompanimentKind.ReadyMultiTrack
        or QueueAccompanimentKind.ReadyAi
        or QueueAccompanimentKind.ReadyAiOtherModel;

    public bool IsSeparating => Kind is QueueAccompanimentKind.Queued or QueueAccompanimentKind.Separating;

    public bool NeedsPreSeparation => Kind == QueueAccompanimentKind.None;

    public bool CanRegenerateWithCurrentModel => Kind == QueueAccompanimentKind.ReadyAiOtherModel;

    public double FillFraction => Kind switch
    {
        QueueAccompanimentKind.Queued => 0.04,
        QueueAccompanimentKind.Separating => Math.Clamp(Progress01, 0.05, 1.0),
        _ => 0.0
    };

    public string? TooltipText => Kind switch
    {
        QueueAccompanimentKind.None => null,
        QueueAccompanimentKind.Queued => string.IsNullOrWhiteSpace(StatusText) ? "排队预分离中…" : StatusText,
        QueueAccompanimentKind.Separating => string.IsNullOrWhiteSpace(StatusText)
            ? $"正在分离伴奏 · {(int)Math.Round(Math.Clamp(Progress01, 0.0, 1.0) * 100)}%"
            : StatusText,
        QueueAccompanimentKind.ReadyLocal => string.IsNullOrWhiteSpace(StatusText) ? "本地伴奏已就绪" : StatusText,
        QueueAccompanimentKind.ReadyMultiTrack => string.IsNullOrWhiteSpace(StatusText) ? "原生多音轨伴奏已就绪" : StatusText,
        QueueAccompanimentKind.ReadyAi => string.IsNullOrWhiteSpace(StatusText) ? "AI 伴奏已就绪" : StatusText,
        QueueAccompanimentKind.ReadyAiOtherModel => string.IsNullOrWhiteSpace(StatusText) ? "AI 伴奏已就绪（其他模型）" : StatusText,
        _ => null
    };
}

public readonly record struct QueueBatchCandidate(
    string SongId,
    bool IsAvailable,
    QueueAccompanimentState State);

public readonly record struct QueuePreSeparationHeaderState(
    int MissingCount,
    int ActiveCount,
    int ReadyCount,
    int TotalAvailableCount)
{
    public bool CanTriggerPreSeparateAll => MissingCount > 0;
    public bool HasActiveJobs => ActiveCount > 0;

    public string TooltipText
    {
        get
        {
            if (MissingCount > 0 && ActiveCount > 0)
                return $"预分离剩余 {MissingCount} 首缺伴奏曲目（{ActiveCount} 首进行中）";
            if (MissingCount > 0)
                return $"预分离全部（待播 {MissingCount} 首缺伴奏）";
            if (ActiveCount > 0)
                return $"正在预分离待播伴奏（{ActiveCount} 首进行中）";
            if (TotalAvailableCount > 0)
                return "待播曲目伴奏已全部就绪";
            return "暂无可预分离的待播曲目";
        }
    }
}

public static class QueueAccompanimentPlanner
{
    private static readonly HashSet<string> MultiTrackContainerExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".avi", ".wmv", ".mov", ".webm", ".mka", ".ts", ".m2ts"
    };

    public static bool IsMultiTrackContainerPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && MultiTrackContainerExtensions.Contains(ext);
    }

    public static QueueAccompanimentState ResolveState(
        bool isAvailable,
        bool hasLocalInstrumental,
        bool hasMultiTrack,
        bool hasAiCache,
        bool aiCacheMatchesPreferredModel,
        SeparationJobProgress? job)
    {
        if (job is { IsActive: true })
        {
            if (job.Stage == SeparationJobStage.Queued)
            {
                return new QueueAccompanimentState(
                    QueueAccompanimentKind.Queued,
                    0.0,
                    string.IsNullOrWhiteSpace(job.StatusText) ? "排队预分离中…" : job.StatusText);
            }

            double clamped = Math.Clamp(job.Progress01, 0.0, 1.0);
            int pct = (int)Math.Round(clamped * 100.0);
            string detail = string.IsNullOrWhiteSpace(job.StatusText)
                ? $"正在分离伴奏 · {pct}%"
                : job.StatusText;
            return new QueueAccompanimentState(QueueAccompanimentKind.Separating, clamped, detail);
        }

        if (!isAvailable)
            return QueueAccompanimentState.Empty;

        if (hasLocalInstrumental)
            return new QueueAccompanimentState(QueueAccompanimentKind.ReadyLocal, 0.0, "本地伴奏已就绪");

        if (hasMultiTrack)
            return new QueueAccompanimentState(QueueAccompanimentKind.ReadyMultiTrack, 0.0, "原生多音轨伴奏已就绪");

        if (hasAiCache)
        {
            return aiCacheMatchesPreferredModel
                ? new QueueAccompanimentState(QueueAccompanimentKind.ReadyAi, 0.0, "AI 伴奏已就绪")
                : new QueueAccompanimentState(QueueAccompanimentKind.ReadyAiOtherModel, 0.0, "AI 伴奏已就绪（其他模型）");
        }

        return QueueAccompanimentState.Empty;
    }

    public static IReadOnlyList<string> PlanBatchPreSeparation(IEnumerable<QueueBatchCandidate> candidates)
    {
        var planned = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate.SongId) || !candidate.IsAvailable)
                continue;
            if (!seen.Add(candidate.SongId))
                continue;
            if (candidate.State.NeedsPreSeparation)
                planned.Add(candidate.SongId);
        }
        return planned;
    }

    public static QueuePreSeparationHeaderState BuildHeaderState(IEnumerable<QueueBatchCandidate> candidates)
    {
        int missing = 0;
        int active = 0;
        int ready = 0;
        int totalAvailable = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate.SongId))
                continue;
            if (!seen.Add(candidate.SongId))
                continue;

            if (candidate.State.IsSeparating)
            {
                active++;
                if (candidate.IsAvailable) totalAvailable++;
                continue;
            }

            if (!candidate.IsAvailable)
                continue;

            totalAvailable++;
            if (candidate.State.IsReady)
                ready++;
            else if (candidate.State.NeedsPreSeparation)
                missing++;
        }

        return new QueuePreSeparationHeaderState(missing, active, ready, totalAvailable);
    }
}
