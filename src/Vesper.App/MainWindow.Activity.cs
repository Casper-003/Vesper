using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Vesper.Core;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private readonly BackgroundActivityHistory activityHistory = new();
    private readonly ActivityFlyoutViewModel activityFlyoutModel = new();
    private CacheMigrationProgress? cacheMigrationProgress;
    private bool activityFlyoutOpen;
    private long activityFlyoutClosedTick;

    private void InitializeActivityFlyout()
    {
        ActivityFlyoutPanel.DataContext = activityFlyoutModel;
        RefreshBackgroundActivity();
    }

    private void OnActivityItemTapped(object sender, TappedRoutedEventArgs e)
    {
        if (closed) return;
        e.Handled = true;
        ToggleActivityFlyout();
    }

    private void OnActivityItemKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (closed) return;
        if (e.Key is VirtualKey.Enter or VirtualKey.Space)
        {
            e.Handled = true;
            ToggleActivityFlyout();
        }
    }

    private void ToggleActivityFlyout()
    {
        if (closed || Root.XamlRoot is null) return;
        if (activityFlyoutOpen)
        {
            ActivityFlyout.Hide();
            return;
        }

        // Prevent immediate reopen when light-dismiss just closed the flyout on this same click.
        if (Environment.TickCount64 - activityFlyoutClosedTick < 220)
            return;

        RefreshBackgroundActivity();
        ShowActivityFlyout();
    }

    private void ShowActivityFlyout()
    {
        var itemOrigin = ActivityNavigationItem.TransformToVisual(Root).TransformPoint(default);
        ActivityFlyout.ShowAt(ActivityNavigationItem, new FlyoutShowOptions
        {
            Placement = FlyoutPlacementMode.TopEdgeAlignedLeft,
            Position = new Windows.Foundation.Point(shellSeam - itemOrigin.X, -6)
        });
    }

    private void OnActivityFlyoutOpening(object sender, object e)
    {
        activityFlyoutOpen = true;
        RefreshBackgroundActivity();
    }

    private void OnActivityFlyoutClosed(object sender, object e)
    {
        activityFlyoutOpen = false;
        activityFlyoutClosedTick = Environment.TickCount64;
    }

    internal void RefreshBackgroundActivity()
    {
        if (closed) return;

        var active = CollectActiveBackgroundTasks();
        var recent = activityHistory.Snapshot();
        var updateCard = BuildActivityUpdateCardState();

        var mainSlot = BackgroundActivityPlanner.BuildMainSlot(
            active,
            recent,
            viewModel.HasProblem,
            viewModel.Problem,
            hasUpdateAttention: updateCard is not null,
            updateLabel: updateCard?.SlotLabel,
            updateTooltip: updateCard?.SlotTooltip,
            updateIsError: updateCard?.IsError == true);

        activityDisplay.Request(
            new ActivitySnapshot(
                mainSlot.IsBusy,
                mainSlot.Label,
                mainSlot.Tooltip,
                mainSlot.Glyph,
                mainSlot.IsIndeterminate,
                mainSlot.ProgressPercent,
                mainSlot.TaskKey,
                mainSlot.ShowAccentBadge,
                mainSlot.ShowCautionBadge),
            activityClock.Elapsed);

        activityFlyoutModel.ApplySnapshot(
            active,
            recent,
            viewModel.HasProblem ? viewModel.Problem : null,
            updateCard);
    }

    private IReadOnlyList<BackgroundTaskEntry> CollectActiveBackgroundTasks()
    {
        var tasks = new List<BackgroundTaskEntry>();

        if (separationCoordinator is { } coord)
        {
            var downloads = coord.GetActiveModelDownloads();
            for (int i = 0; i < downloads.Count; i++)
            {
                var dl = downloads[i];
                var spec = SeparationModelCatalog.GetById(dl.ModelId);
                bool verifying = dl.Stage == ModelDownloadStage.Verifying;
                double? progress01 = !verifying && dl.TotalBytes > 0
                    ? Math.Clamp((double)dl.DownloadedBytes / dl.TotalBytes, 0.0, 1.0)
                    : null;

                tasks.Add(new BackgroundTaskEntry(
                    Id: ModelDownloadTaskId(dl.ModelId),
                    Kind: BackgroundTaskKind.ModelDownload,
                    Status: BackgroundTaskStatus.Running,
                    ShortLabel: verifying ? "校验模型" : "下载模型",
                    Title: spec.ShortLabel,
                    Detail: FormatCompactModelDetail(dl),
                    Progress01: progress01,
                    CanCancel: true,
                    CanOpenModelManager: true,
                    CanRetry: false,
                    ModelId: dl.ModelId,
                    OrderHint: i));
            }

            var jobs = coord.GetActiveJobsSnapshot();
            for (int i = 0; i < jobs.Count; i++)
            {
                var job = jobs[i];
                var kind = job.IsPreSeparation ? BackgroundTaskKind.PreSeparation : BackgroundTaskKind.ManualSeparation;
                var status = job.Stage == SeparationJobStage.Queued ? BackgroundTaskStatus.Queued : BackgroundTaskStatus.Running;
                double? progress01 = job.Stage is SeparationJobStage.PreparingAudio
                    or SeparationJobStage.Separating
                    or SeparationJobStage.Encoding
                    ? Math.Clamp(job.Progress01, 0.0, 1.0)
                    : null;

                string shortLabel = job.Stage switch
                {
                    SeparationJobStage.DownloadingModel => "等待模型",
                    SeparationJobStage.Queued => job.IsPreSeparation ? "排队预分离" : "等待分离",
                    _ => job.IsPreSeparation ? "预分离" : "伴奏分离"
                };

                string detail = job.Stage == SeparationJobStage.DownloadingModel
                    ? "等待伴奏模型下载完成…"
                    : string.IsNullOrWhiteSpace(job.StatusText)
                        ? (status == BackgroundTaskStatus.Queued ? "排队等待处理…" : "正在分离伴奏…")
                        : job.StatusText;

                tasks.Add(new BackgroundTaskEntry(
                    Id: SeparationTaskId(job.SongId),
                    Kind: kind,
                    Status: status,
                    ShortLabel: shortLabel,
                    Title: string.IsNullOrWhiteSpace(job.SongTitle) ? "AI 伴奏分离" : job.SongTitle,
                    Detail: detail,
                    Progress01: progress01,
                    CanCancel: true,
                    CanOpenModelManager: true,
                    CanRetry: false,
                    ModelId: job.ModelId,
                    SongId: job.SongId,
                    OrderHint: i));
            }
        }

        if (GetActiveAppUpdateDownload() is { } updateDl)
        {
            bool verifying = updateDl.Stage == AppUpdateDownloadStage.Verifying;
            bool isStore = updateCoordinator?.IsPackaged == true;
            tasks.Add(new BackgroundTaskEntry(
                Id: AppUpdateDownloadTaskId,
                Kind: BackgroundTaskKind.AppUpdateDownload,
                Status: BackgroundTaskStatus.Running,
                ShortLabel: verifying ? (isStore ? "安装更新" : "校验更新") : "下载更新",
                Title: isStore ? "Microsoft Store 更新" : $"应用更新 {updateDl.VersionTag}",
                Detail: string.IsNullOrWhiteSpace(updateDl.StatusText) ? "正在下载更新…" : updateDl.StatusText,
                Progress01: updateDl.Progress01,
                CanCancel: !verifying,
                CanOpenModelManager: false,
                CanRetry: false));
        }

        if (cacheMigrationBusy)
        {
            var mig = cacheMigrationProgress;
            double? progress01 = mig is { TotalFiles: > 0 }
                ? (mig.TotalBytes > 0
                    ? Math.Clamp((double)mig.CopiedBytes / mig.TotalBytes, 0.0, 1.0)
                    : Math.Clamp((double)mig.CompletedFiles / mig.TotalFiles, 0.0, 1.0))
                : null;

            tasks.Add(new BackgroundTaskEntry(
                Id: CacheMigrationTaskId,
                Kind: BackgroundTaskKind.CacheMigration,
                Status: BackgroundTaskStatus.Running,
                ShortLabel: "缓存迁移",
                Title: "迁移 AI 伴奏缓存",
                Detail: string.IsNullOrWhiteSpace(mig?.StatusText) ? "正在校验磁盘空间并准备迁移…" : mig.StatusText,
                Progress01: progress01,
                CanCancel: false,
                CanOpenModelManager: false,
                CanRetry: false));
        }

        if (viewModel.IsEnrichmentBusy)
        {
            // M01 B1: 仅批量本地文件标签读取显式展示；常态后台联网预热与静默补图保持静默不转圈。
            string label = string.IsNullOrWhiteSpace(viewModel.EnrichmentActivityLabel)
                ? "读取本地歌曲资料"
                : viewModel.EnrichmentActivityLabel;

            tasks.Add(new BackgroundTaskEntry(
                Id: "local-tag-read",
                Kind: BackgroundTaskKind.LocalTagRead,
                Status: BackgroundTaskStatus.Running,
                ShortLabel: "本地标签",
                Title: label,
                Detail: string.IsNullOrWhiteSpace(viewModel.EnrichmentActivityTooltip)
                    ? "正在批量读取本地文件标签…"
                    : viewModel.EnrichmentActivityTooltip,
                Progress01: null,
                CanCancel: false,
                OrderHint: 0));
        }

        if (viewModel.ActiveMetadataReadCount > 0)
        {
            // M01 B1: 仅用户主动触发的显式刷新／检索操作进入左下角活动指示器。
            tasks.Add(new BackgroundTaskEntry(
                Id: "explicit-refresh",
                Kind: BackgroundTaskKind.ExplicitRefresh,
                Status: BackgroundTaskStatus.Running,
                ShortLabel: "刷新资料",
                Title: "正在检索歌曲与艺人资料",
                Detail: "正在处理手动刷新或检索请求…",
                Progress01: null,
                CanCancel: false,
                OrderHint: 1));
        }

        if (viewModel.Busy)
        {
            string detail = string.IsNullOrWhiteSpace(viewModel.ScanActivityDetail)
                ? "正在检查曲库"
                : viewModel.ScanActivityDetail;

            tasks.Add(new BackgroundTaskEntry(
                Id: "library-scan",
                Kind: BackgroundTaskKind.LibraryScan,
                Status: BackgroundTaskStatus.Running,
                ShortLabel: "检查曲库",
                Title: "曲库扫描与核对",
                Detail: detail,
                Progress01: null,
                CanCancel: false));
        }

        return BackgroundActivityPlanner.SortActiveTasks(tasks);
    }

    private void RecordModelDownloadActivity(ModelDownloadState state)
    {
        string id = ModelDownloadTaskId(state.ModelId);
        if (state.IsActive)
        {
            activityHistory.RemoveById(id);
            return;
        }

        if (state.Stage is not (ModelDownloadStage.Completed or ModelDownloadStage.Canceled or ModelDownloadStage.Failed))
            return;

        var spec = SeparationModelCatalog.GetById(state.ModelId);
        var status = state.Stage switch
        {
            ModelDownloadStage.Completed => BackgroundTaskStatus.Completed,
            ModelDownloadStage.Canceled => BackgroundTaskStatus.Canceled,
            _ => BackgroundTaskStatus.Failed
        };

        string detail = !string.IsNullOrWhiteSpace(state.StatusText)
            ? state.StatusText
            : status switch
            {
                BackgroundTaskStatus.Completed => "模型已就绪",
                BackgroundTaskStatus.Canceled => "已取消下载",
                _ => string.IsNullOrWhiteSpace(state.ErrorMessage) ? "下载失败" : state.ErrorMessage
            };

        activityHistory.Record(new BackgroundTaskEntry(
            Id: id,
            Kind: BackgroundTaskKind.ModelDownload,
            Status: status,
            ShortLabel: "下载模型",
            Title: spec.ShortLabel,
            Detail: detail,
            Progress01: null,
            CanCancel: false,
            CanOpenModelManager: true,
            CanRetry: status is BackgroundTaskStatus.Canceled or BackgroundTaskStatus.Failed,
            ModelId: state.ModelId,
            UpdatedAt: DateTimeOffset.UtcNow));
    }

    private void RecordSeparationJobActivity(SeparationJobProgress progress)
    {
        string id = SeparationTaskId(progress.SongId);
        if (progress.IsActive)
        {
            activityHistory.RemoveById(id);
            return;
        }

        if (progress.Stage is not (SeparationJobStage.Completed or SeparationJobStage.Canceled or SeparationJobStage.Failed))
            return;

        // If a pre-separation job was preempted and immediately re-queued behind a manual request,
        // avoid adding a transient "Canceled" record while it is still active in the queue.
        if (progress.Stage == SeparationJobStage.Canceled
            && separationCoordinator?.GetActiveJobsSnapshot().Any(j => string.Equals(j.SongId, progress.SongId, StringComparison.Ordinal)) == true)
        {
            return;
        }

        var status = progress.Stage switch
        {
            SeparationJobStage.Completed => BackgroundTaskStatus.Completed,
            SeparationJobStage.Canceled => BackgroundTaskStatus.Canceled,
            _ => BackgroundTaskStatus.Failed
        };

        string detail = !string.IsNullOrWhiteSpace(progress.StatusText)
            ? progress.StatusText
            : status switch
            {
                BackgroundTaskStatus.Completed => "AI 伴奏已就绪",
                BackgroundTaskStatus.Canceled => "已取消分离",
                _ => string.IsNullOrWhiteSpace(progress.ErrorMessage) ? "分离失败" : progress.ErrorMessage
            };

        activityHistory.Record(new BackgroundTaskEntry(
            Id: id,
            Kind: progress.IsPreSeparation ? BackgroundTaskKind.PreSeparation : BackgroundTaskKind.ManualSeparation,
            Status: status,
            ShortLabel: progress.IsPreSeparation ? "预分离" : "伴奏分离",
            Title: string.IsNullOrWhiteSpace(progress.SongTitle) ? "AI 伴奏分离" : progress.SongTitle,
            Detail: detail,
            Progress01: null,
            CanCancel: false,
            CanOpenModelManager: true,
            CanRetry: status is BackgroundTaskStatus.Canceled or BackgroundTaskStatus.Failed,
            ModelId: progress.ModelId,
            SongId: progress.SongId,
            UpdatedAt: DateTimeOffset.UtcNow));
    }

    private void RecordAppUpdateDownloadActivity(AppUpdateDownloadProgress progress)
    {
        if (progress.IsActive)
        {
            activityHistory.RemoveById(AppUpdateDownloadTaskId);
            return;
        }

        if (progress.Stage is not (AppUpdateDownloadStage.ReadyToInstall or AppUpdateDownloadStage.Canceled or AppUpdateDownloadStage.Failed))
            return;

        var status = progress.Stage switch
        {
            AppUpdateDownloadStage.ReadyToInstall => BackgroundTaskStatus.Completed,
            AppUpdateDownloadStage.Canceled => BackgroundTaskStatus.Canceled,
            _ => BackgroundTaskStatus.Failed
        };

        bool isStore = updateCoordinator?.IsPackaged == true;
        string detail = !string.IsNullOrWhiteSpace(progress.StatusText)
            ? progress.StatusText
            : status switch
            {
                BackgroundTaskStatus.Completed => isStore ? "商店更新已下载完成" : "安装包已通过 SHA-256 校验",
                BackgroundTaskStatus.Canceled => "已取消下载更新",
                _ => string.IsNullOrWhiteSpace(progress.ErrorMessage) ? "更新下载失败" : progress.ErrorMessage
            };

        activityHistory.Record(new BackgroundTaskEntry(
            Id: AppUpdateDownloadTaskId,
            Kind: BackgroundTaskKind.AppUpdateDownload,
            Status: status,
            ShortLabel: "应用更新",
            Title: isStore ? "Microsoft Store 更新" : $"应用更新 {progress.VersionTag}",
            Detail: detail,
            Progress01: null,
            CanCancel: false,
            CanOpenModelManager: false,
            CanRetry: status is BackgroundTaskStatus.Canceled or BackgroundTaskStatus.Failed,
            UpdatedAt: DateTimeOffset.UtcNow));
    }

    private void RecordCacheMigrationActivity(bool succeeded, string detail)
    {
        activityHistory.Record(new BackgroundTaskEntry(
            Id: CacheMigrationTaskId,
            Kind: BackgroundTaskKind.CacheMigration,
            Status: succeeded ? BackgroundTaskStatus.Completed : BackgroundTaskStatus.Failed,
            ShortLabel: "缓存迁移",
            Title: "迁移 AI 伴奏缓存",
            Detail: detail,
            Progress01: null,
            CanCancel: false,
            CanOpenModelManager: false,
            CanRetry: false,
            UpdatedAt: DateTimeOffset.UtcNow));
    }

    private void OnActivityTaskCancelClicked(object sender, RoutedEventArgs e)
    {
        if (closed || sender is not FrameworkElement { DataContext: ActivityTaskRowModel row }) return;
        if (!row.CanCancel) return;

        if (row.Kind == BackgroundTaskKind.ModelDownload && !string.IsNullOrWhiteSpace(row.ModelId))
            CancelStandaloneModelDownload(row.ModelId);
        else if (row.Kind == BackgroundTaskKind.AppUpdateDownload)
            CancelAppUpdateDownload();
        else if (row.Kind is BackgroundTaskKind.ManualSeparation or BackgroundTaskKind.PreSeparation && !string.IsNullOrWhiteSpace(row.SongId))
            CancelSongAiSeparation(row.SongId);

        RefreshBackgroundActivity();
    }

    private void OnActivityTaskRetryClicked(object sender, RoutedEventArgs e)
    {
        if (closed || sender is not FrameworkElement { DataContext: ActivityTaskRowModel row }) return;
        if (!row.CanRetry) return;

        if (row.Kind == BackgroundTaskKind.AppUpdateDownload)
        {
            activityHistory.RemoveById(row.Id);
            RetryAppUpdateDownload();
            RefreshBackgroundActivity();
            return;
        }

        if (row.Kind == BackgroundTaskKind.ModelDownload && !string.IsNullOrWhiteSpace(row.ModelId))
        {
            activityHistory.RemoveById(row.Id);
            StartStandaloneModelDownload(row.ModelId);
            RefreshBackgroundActivity();
            return;
        }

        if (row.Kind is BackgroundTaskKind.ManualSeparation or BackgroundTaskKind.PreSeparation && !string.IsNullOrWhiteSpace(row.SongId))
        {
            var songItem = viewModel.FindSong(row.SongId);
            if (songItem?.Song is { } song && song.IsAvailable)
            {
                activityHistory.RemoveById(row.Id);
                RequestSongAiSeparation(song);
                RefreshBackgroundActivity();
            }
            else
            {
                viewModel.ReportProblem("歌曲文件当前不可用，无法重新开始伴奏分离。");
                RefreshBackgroundActivity();
            }
        }
    }

    private void OnActivityOpenModelManagerClicked(object sender, RoutedEventArgs e)
    {
        if (closed) return;
        ActivityFlyout.Hide();
        NavigateToModelManager();
    }

    private void OnActivityClearRecentClicked(object sender, RoutedEventArgs e)
    {
        if (closed) return;
        if (activityHistory.Clear())
            RefreshBackgroundActivity();
    }

    private static string FormatCompactModelDetail(ModelDownloadState dl)
    {
        if (dl.Stage == ModelDownloadStage.Verifying)
            return "校验 SHA-256…";
        if (dl.TotalBytes > 0)
            return $"{dl.DownloadedBytes / 1048576.0:F1} / {dl.TotalBytes / 1048576.0:F1} MB";
        return string.IsNullOrWhiteSpace(dl.StatusText) ? "连接镜像…" : dl.StatusText;
    }

    private static string ModelDownloadTaskId(string modelId) => $"model-dl:{modelId.Trim().ToLowerInvariant()}";
    private static string SeparationTaskId(string songId) => $"sep:{songId}";
    private const string CacheMigrationTaskId = "cache-migration";
    private const string AppUpdateDownloadTaskId = "app-update-download";
}
