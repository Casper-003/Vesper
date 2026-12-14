namespace Vesper.Core;

public enum SeparationWaitStatus
{
    None = 0,
    Waiting = 1,
    Starting = 2,
    ReadyWhileBrowsing = 3,
    Failed = 4,
    Canceled = 5
}

public sealed record SeparationWaitPresentation(
    SeparationWaitStatus Status,
    string SongId,
    string Title,
    string Artist,
    string ModelLabel,
    bool IsIndeterminate,
    double ProgressPercent,
    string StageText,
    string DetailText,
    bool CanSingOriginal,
    bool CanRetrySeparation,
    bool HighlightOriginalAsPrimary)
{
    public bool IsActive => Status != SeparationWaitStatus.None;
    public bool ShowsProgressBar => Status is SeparationWaitStatus.Waiting or SeparationWaitStatus.Starting;
    public bool ShowsPercentText => Status == SeparationWaitStatus.Waiting && !IsIndeterminate;
}

public static class SingingSeparationWaitPolicy
{
    public static bool ShouldWaitForSeparation(
        bool hasLocalInstrumental,
        bool hasMultiTrack,
        SeparationJobProgress? job)
    {
        if (job is null || !job.IsActive)
            return false;

        if (job.IsPreSeparation && (hasLocalInstrumental || hasMultiTrack))
            return false;

        return true;
    }

    public static bool ShouldBypassPlaybackPacing(SeparationWaitStatus status, bool previewActive) =>
        status == SeparationWaitStatus.Waiting && !previewActive;

    public static SeparationWaitStatus ResolveTransitionOnCompleted(bool isFullscreenVisible) =>
        isFullscreenVisible ? SeparationWaitStatus.Starting : SeparationWaitStatus.ReadyWhileBrowsing;

    public static SeparationWaitPresentation BuildPresentation(
        SeparationWaitStatus status,
        string songId,
        string title,
        string artist,
        string modelShortLabel,
        SeparationJobProgress? job,
        string? errorMessage = null)
    {
        string safeTitle = string.IsNullOrWhiteSpace(title) ? "未命名歌曲" : title.Trim();
        string safeArtist = string.IsNullOrWhiteSpace(artist) || string.Equals(artist.Trim(), "未知艺人", StringComparison.Ordinal)
            ? ""
            : artist.Trim();
        string safeModel = string.IsNullOrWhiteSpace(modelShortLabel) ? SeparationModelCatalog.Default.ShortLabel : modelShortLabel.Trim();

        switch (status)
        {
            case SeparationWaitStatus.Waiting:
            {
                double clamped = job is null ? 0.0 : Math.Clamp(job.Progress01, 0.0, 1.0);
                double percent = Math.Round(clamped * 100.0, 0, MidpointRounding.AwayFromZero);
                bool indeterminate = job is null
                    || job.Stage == SeparationJobStage.Queued
                    || (job.Stage is SeparationJobStage.PreparingAudio or SeparationJobStage.DownloadingModel or SeparationJobStage.Separating && clamped <= 0.001);

                string stageText = job?.Stage switch
                {
                    SeparationJobStage.Queued => "正在优先准备分离…",
                    SeparationJobStage.DownloadingModel => "正在下载伴奏模型",
                    SeparationJobStage.PreparingAudio => "正在解码音频",
                    SeparationJobStage.Separating => "正在分离人声与伴奏",
                    SeparationJobStage.Encoding => "正在生成无损伴奏",
                    _ => "正在准备 AI 伴奏…"
                };

                string statusDetail = !string.IsNullOrWhiteSpace(job?.StatusText)
                    ? job!.StatusText
                    : "伴奏就绪后将自动开始演唱";
                string detailText = $"{safeModel} · {statusDetail}";

                return new SeparationWaitPresentation(
                    Status: SeparationWaitStatus.Waiting,
                    SongId: songId,
                    Title: safeTitle,
                    Artist: safeArtist,
                    ModelLabel: safeModel,
                    IsIndeterminate: indeterminate,
                    ProgressPercent: indeterminate ? 0.0 : Math.Clamp(percent, 1.0, 100.0),
                    StageText: stageText,
                    DetailText: detailText,
                    CanSingOriginal: true,
                    CanRetrySeparation: false,
                    HighlightOriginalAsPrimary: false);
            }

            case SeparationWaitStatus.Starting:
                return new SeparationWaitPresentation(
                    Status: SeparationWaitStatus.Starting,
                    SongId: songId,
                    Title: safeTitle,
                    Artist: safeArtist,
                    ModelLabel: safeModel,
                    IsIndeterminate: true,
                    ProgressPercent: 100.0,
                    StageText: "伴奏已就绪",
                    DetailText: "正在进入演唱…",
                    CanSingOriginal: false,
                    CanRetrySeparation: false,
                    HighlightOriginalAsPrimary: false);

            case SeparationWaitStatus.ReadyWhileBrowsing:
                return new SeparationWaitPresentation(
                    Status: SeparationWaitStatus.ReadyWhileBrowsing,
                    SongId: songId,
                    Title: safeTitle,
                    Artist: safeArtist,
                    ModelLabel: safeModel,
                    IsIndeterminate: false,
                    ProgressPercent: 100.0,
                    StageText: "伴奏已就绪",
                    DetailText: "伴奏已分离完成，可以开始演唱",
                    CanSingOriginal: false,
                    CanRetrySeparation: false,
                    HighlightOriginalAsPrimary: false);

            case SeparationWaitStatus.Failed:
            {
                string reason = !string.IsNullOrWhiteSpace(errorMessage)
                    ? errorMessage.Trim()
                    : !string.IsNullOrWhiteSpace(job?.ErrorMessage)
                        ? job!.ErrorMessage.Trim()
                        : !string.IsNullOrWhiteSpace(job?.StatusText)
                            ? job!.StatusText.Trim()
                            : "分离过程遇到异常，你可以直接唱原唱或重试分离。";

                return new SeparationWaitPresentation(
                    Status: SeparationWaitStatus.Failed,
                    SongId: songId,
                    Title: safeTitle,
                    Artist: safeArtist,
                    ModelLabel: safeModel,
                    IsIndeterminate: false,
                    ProgressPercent: 0.0,
                    StageText: "伴奏分离失败",
                    DetailText: reason,
                    CanSingOriginal: true,
                    CanRetrySeparation: true,
                    HighlightOriginalAsPrimary: true);
            }

            case SeparationWaitStatus.Canceled:
                return new SeparationWaitPresentation(
                    Status: SeparationWaitStatus.Canceled,
                    SongId: songId,
                    Title: safeTitle,
                    Artist: safeArtist,
                    ModelLabel: safeModel,
                    IsIndeterminate: false,
                    ProgressPercent: 0.0,
                    StageText: "已取消伴奏分离",
                    DetailText: "你可以直接唱原唱，或重新开始分离。",
                    CanSingOriginal: true,
                    CanRetrySeparation: true,
                    HighlightOriginalAsPrimary: true);

            default:
                return new SeparationWaitPresentation(
                    Status: SeparationWaitStatus.None,
                    SongId: songId,
                    Title: safeTitle,
                    Artist: safeArtist,
                    ModelLabel: safeModel,
                    IsIndeterminate: false,
                    ProgressPercent: 0.0,
                    StageText: "",
                    DetailText: "",
                    CanSingOriginal: false,
                    CanRetrySeparation: false,
                    HighlightOriginalAsPrimary: false);
        }
    }

    public static string BuildStageCaption(
        SeparationWaitStatus status,
        string title,
        SeparationJobProgress? job)
    {
        string safeTitle = string.IsNullOrWhiteSpace(title) ? "" : title.Trim();
        return status switch
        {
            SeparationWaitStatus.Waiting when job is { IsActive: true } && job.Progress01 > 0.005 =>
                $"正在分离伴奏 {Math.Clamp(Math.Round(job.Progress01 * 100.0), 1, 99):0}% · {safeTitle}",
            SeparationWaitStatus.Waiting => $"正在分离伴奏 · {safeTitle}",
            SeparationWaitStatus.Starting => $"伴奏已就绪 · {safeTitle}",
            SeparationWaitStatus.ReadyWhileBrowsing => $"伴奏已就绪 · {safeTitle}",
            SeparationWaitStatus.Failed => $"伴奏分离失败 · {safeTitle}",
            SeparationWaitStatus.Canceled => $"已取消分离 · {safeTitle}",
            _ => safeTitle
        };
    }

    public static string BuildQueueCurrentStateLabel(PlaybackState queueState, SeparationWaitStatus waitStatus)
    {
        return waitStatus switch
        {
            SeparationWaitStatus.Waiting => "分离伴奏中",
            SeparationWaitStatus.Starting => "伴奏已就绪",
            SeparationWaitStatus.ReadyWhileBrowsing => "伴奏已就绪",
            SeparationWaitStatus.Failed => "分离失败",
            SeparationWaitStatus.Canceled => "已取消分离",
            _ => queueState switch
            {
                PlaybackState.Playing => "播放中",
                PlaybackState.Paused => "已暂停",
                PlaybackState.Loading => "正在准备",
                _ => ""
            }
        };
    }
}
