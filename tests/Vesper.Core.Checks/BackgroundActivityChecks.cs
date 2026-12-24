using Vesper.App;
using Vesper.Core;

namespace Vesper.Core.Checks;

internal static class BackgroundActivityChecks
{
    public static void Run(Action<bool, string> check)
    {
        var scan = new BackgroundTaskEntry(
            "library-scan", BackgroundTaskKind.LibraryScan, BackgroundTaskStatus.Running,
            "检查曲库", "曲库扫描与核对", "正在扫描 · 12/80");
        var enrich = new BackgroundTaskEntry(
            "enrichment", BackgroundTaskKind.MetadataEnrichment, BackgroundTaskStatus.Running,
            "补全资料", "补全歌曲资料", "联网资料：1 首处理中");
        var migrate = new BackgroundTaskEntry(
            "cache-migration", BackgroundTaskKind.CacheMigration, BackgroundTaskStatus.Running,
            "缓存迁移", "迁移 AI 伴奏缓存", "正在迁移 (2/4)…", Progress01: 0.5);
        var preQueued = new BackgroundTaskEntry(
            "sep:song-pre-2", BackgroundTaskKind.PreSeparation, BackgroundTaskStatus.Queued,
            "排队预分离", "预分离歌曲 B", "排队预分离中…", OrderHint: 2, CanCancel: true, CanOpenModelManager: true, SongId: "song-pre-2");
        var preRunning = new BackgroundTaskEntry(
            "sep:song-pre-1", BackgroundTaskKind.PreSeparation, BackgroundTaskStatus.Running,
            "预分离", "预分离歌曲 A", "AI 分离中", Progress01: 0.35, OrderHint: 1, CanCancel: true, CanOpenModelManager: true, SongId: "song-pre-1");
        var manual = new BackgroundTaskEntry(
            "sep:song-manual", BackgroundTaskKind.ManualSeparation, BackgroundTaskStatus.Running,
            "伴奏分离", "手动歌曲", "AI 分离中 (6/10)", Progress01: 0.68, OrderHint: 0, CanCancel: true, CanOpenModelManager: true, SongId: "song-manual");
        var download = new BackgroundTaskEntry(
            "model-dl:mdx23c", BackgroundTaskKind.ModelDownload, BackgroundTaskStatus.Running,
            "下载模型", "下载模型 · MDX23C", "下载中 42/100 MB", Progress01: 0.42, CanCancel: true, CanOpenModelManager: true, ModelId: "mdx23c");

        var sorted = BackgroundActivityPlanner.SortActiveTasks([scan, preQueued, migrate, enrich, preRunning, manual, download]);
        check(
            sorted.Select(t => t.Id).SequenceEqual([
                "model-dl:mdx23c",
                "sep:song-manual",
                "sep:song-pre-1",
                "sep:song-pre-2",
                "cache-migration",
                "enrichment",
                "library-scan"
            ]),
            "后台任务严格按 模型下载 > 手动分离 > 后台预分离(运行优先于排队) > 缓存迁移 > 资料补全 > 曲库扫描 排序");

        var slotMulti = BackgroundActivityPlanner.BuildMainSlot(sorted, [], false, "");
        check(
            slotMulti.IsBusy
            && !slotMulti.IsIndeterminate
            && Math.Abs(slotMulti.ProgressPercent - 42.0) < 0.01
            && slotMulti.Label == "下载模型 · 42% +6"
            && slotMulti.Tooltip.Contains("另有 6 项后台任务", StringComparison.Ordinal),
            "左下角主槽按最高优先级展示确定百分比并附带剩余任务计数");

        var slotSingleIndet = BackgroundActivityPlanner.BuildMainSlot([enrich, scan], [], false, "");
        check(
            slotSingleIndet.IsBusy
            && slotSingleIndet.IsIndeterminate
            && slotSingleIndet.Label == "补全资料 +1",
            "无确定百分比任务保持不定进度并正确显示额外任务计数");

        var slotIdleEmpty = BackgroundActivityPlanner.BuildMainSlot([], [], false, "");
        check(
            !slotIdleEmpty.IsBusy
            && slotIdleEmpty.Label == "就绪"
            && slotIdleEmpty.Tooltip == "暂无后台任务",
            "无活动且无最近重要记录时，空闲悬停显示「暂无后台任务」");

        var history = new BackgroundActivityHistory();
        check(!history.Record(download), "进行中任务不写入最近完成记录");
        check(!history.Record(scan with { Status = BackgroundTaskStatus.Completed }), "曲库扫描完成不挤占重要任务最近记录");
        check(!history.Record(enrich with { Status = BackgroundTaskStatus.Completed }), "资料补全完成不挤占重要任务最近记录");

        for (int i = 1; i <= 7; i++)
        {
            history.Record(new BackgroundTaskEntry(
                $"sep:s{i}", BackgroundTaskKind.ManualSeparation, BackgroundTaskStatus.Completed,
                "伴奏分离", $"歌曲 {i}", "AI 伴奏已就绪", CanOpenModelManager: true, SongId: $"s{i}"));
        }
        var recent = history.Snapshot();
        check(
            recent.Count == 5
            && recent[0].Id == "sep:s7"
            && recent[4].Id == "sep:s3",
            "最近完成历史仅保留最新 5 条重要任务");

        var slotIdleWithRecent = BackgroundActivityPlanner.BuildMainSlot([], recent, false, "");
        check(
            !slotIdleWithRecent.IsBusy
            && slotIdleWithRecent.Tooltip.StartsWith("最近完成：歌曲 7", StringComparison.Ordinal),
            "空闲态存在最近重要记录时，悬停显示最近活动摘要");

        var slotIdleProblem = BackgroundActivityPlanner.BuildMainSlot([], recent, true, "磁盘空间不足");
        check(
            !slotIdleProblem.IsBusy
            && slotIdleProblem.Label == "需要注意"
            && slotIdleProblem.Glyph == "\uE7BA"
            && slotIdleProblem.Tooltip == "磁盘空间不足",
            "存在异常提示时优先展示警告状态与说明");

        // ActivityStatusPresenter: smooth determinate updates within same task + strict 1s hold on transitions.
        var presenter = new ActivityStatusPresenter();
        var dl10 = new ActivitySnapshot(true, "下载模型 · 10%", "10%", "\uE73E", IsIndeterminate: false, ProgressPercent: 10, TaskKey: "model-dl:mdx23c:D:下载模型");
        var dl45 = new ActivitySnapshot(true, "下载模型 · 45%", "45%", "\uE73E", IsIndeterminate: false, ProgressPercent: 45, TaskKey: "model-dl:mdx23c:D:下载模型");
        var idleSnap = new ActivitySnapshot(false, "就绪", "暂无后台任务", "\uE73E", IsIndeterminate: true, ProgressPercent: 0, TaskKey: "idle:ready");
        check(presenter.Request(dl10, TimeSpan.Zero) && presenter.IsDeterminateBusy && Math.Abs(presenter.ProgressPercent - 10) < 0.01,
            "首个确定进度任务立即展示确定百分比小圆环");
        check(presenter.Request(dl45, TimeSpan.FromMilliseconds(200)) && presenter.Label == "下载模型 · 45%" && Math.Abs(presenter.ProgressPercent - 45) < 0.01,
            "同一确定进度任务的百分比平滑推进，不等待 1 秒");
        presenter.Request(idleSnap, TimeSpan.FromMilliseconds(350));
        check(!presenter.Flush(TimeSpan.FromMilliseconds(950)) && presenter.IsDeterminateBusy && presenter.Label == "下载模型 · 45%",
            "确定进度任务切回空闲仍遵守至少 1 秒防抖保持");
        check(presenter.Flush(TimeSpan.FromSeconds(1)) && presenter.Idle && presenter.Label == "就绪",
            "满 1 秒后平滑切换至最新空闲状态");

        // ActivityFlyoutViewModel: in-place reconciliation preserves row object identity.
        var flyoutVm = new ActivityFlyoutViewModel();
        flyoutVm.ApplySnapshot([download, manual], recent, null);
        check(flyoutVm.HasActiveTasks && flyoutVm.HasRecentTasks && !flyoutVm.ShowEmptyState && flyoutVm.ShowHeader && flyoutVm.HeaderSummary == "2 项",
            "任务浮层视图模型正确聚合进行中、最近完成与摘要计数");
        var originalRow = flyoutVm.ActiveTasks[0];
        var changedProps = new List<string>();
        originalRow.PropertyChanged += (_, args) => { if (args.PropertyName is not null) changedProps.Add(args.PropertyName); };
        flyoutVm.ApplySnapshot([download with { Progress01 = 0.77, Detail = "77.0 / 100.0 MB" }, manual], recent, null);
        check(
            ReferenceEquals(flyoutVm.ActiveTasks[0], originalRow)
            && originalRow.PercentText == "77%"
            && changedProps.Contains(nameof(ActivityTaskRowModel.ProgressPercent))
            && changedProps.Contains(nameof(ActivityTaskRowModel.Detail)),
            "进度刷新原地更新既有行对象并精确通知变化属性，不重建按钮打断点击");

        history.Clear();
        flyoutVm.ApplySnapshot([], history.Snapshot(), null);
        check(flyoutVm.ShowEmptyState && !flyoutVm.ShowHeader && !flyoutVm.HasActiveTasks && !flyoutVm.HasRecentTasks,
            "清空历史且无活动任务后浮层正确切换至无标题极简空态");

        // Batch B: AppUpdateDownload (determinate, cancellable, important history) + silent background prewarm hidden from indicator
        var updateDl = new BackgroundTaskEntry(
            "app-update:v0.1.4", BackgroundTaskKind.AppUpdateDownload, BackgroundTaskStatus.Running,
            "更新下载", "下载 Vesper v0.1.4", "18.2 / 28.0 MB", Progress01: 0.65, CanCancel: true)
        { UpdateVersion = "0.1.4" };
        var explicitRefresh = new BackgroundTaskEntry(
            "refresh:song-1", BackgroundTaskKind.ExplicitRefresh, BackgroundTaskStatus.Running,
            "刷新资料", "手动刷新歌曲资料", "正在检索…");
        var localTagRead = new BackgroundTaskEntry(
            "local-tags", BackgroundTaskKind.LocalTagRead, BackgroundTaskStatus.Running,
            "读取标签", "批量读取本地标签", "12 / 40 首");
        var silentPrewarm = new BackgroundTaskEntry(
            "silent-prewarm", BackgroundTaskKind.SilentPrewarm, BackgroundTaskStatus.Running,
            "静默预热", "后台静默预热曲库", "低并发补全中");
        var silentFlagged = new BackgroundTaskEntry(
            "silent-enrich", BackgroundTaskKind.MetadataEnrichment, BackgroundTaskStatus.Running,
            "补全资料", "后台自动补图", "静默补全中")
        { IsSilent = true };

        var silentOnlySlot = BackgroundActivityPlanner.BuildMainSlot([silentPrewarm, silentFlagged], [], false, "");
        check(!silentOnlySlot.IsBusy && silentOnlySlot.Label == "就绪"
            && BackgroundActivityPlanner.SortActiveTasks([silentPrewarm, silentFlagged]).Count == 0
            && BackgroundActivityPlanner.SortAllActiveTasks([silentPrewarm, silentFlagged]).Count == 2,
            "常态静默预热与标记静默的任务完全隐藏于左下角圆环与任务浮层，保持就绪态");

        var mixedVisible = BackgroundActivityPlanner.SortActiveTasks([scan, silentPrewarm, localTagRead, explicitRefresh, manual, updateDl, download, silentFlagged]);
        check(mixedVisible.Select(t => t.Id).SequenceEqual([
                "model-dl:mdx23c",
                "app-update:v0.1.4",
                "sep:song-manual",
                "refresh:song-1",
                "local-tags",
                "library-scan"
            ]),
            "显性任务严格按 模型下载 > 应用更新下载 > AI 分离 > 显式刷新 > 本地标签读取 > 曲库扫描 排序并剔除静默任务");

        var updateSlot = BackgroundActivityPlanner.BuildMainSlot([updateDl, silentPrewarm], [], false, "");
        check(updateSlot.IsBusy && !updateSlot.IsIndeterminate
            && Math.Abs(updateSlot.ProgressPercent - 65.0) < 0.01
            && updateSlot.Label == "更新下载 · 65%"
            && !updateSlot.Label.Contains('+'),
            "应用更新下载以确定百分比圆环呈现且可取消，静默预热不计入额外任务数 +N");

        var updateHistory = new BackgroundActivityHistory();
        check(!updateHistory.Record(silentPrewarm with { Status = BackgroundTaskStatus.Completed })
            && updateHistory.Record(updateDl with { Status = BackgroundTaskStatus.Completed, Detail = "下载完成，准备更新" })
            && updateHistory.Snapshot().Single().Kind == BackgroundTaskKind.AppUpdateDownload,
            "应用更新下载纳入重要最近任务历史，静默预热结果不写入历史");

        var updateNoticeSlot = BackgroundActivityPlanner.BuildMainSlot(
            [], [], false, "",
            hasUpdateAttention: true,
            updateLabel: "新版 v0.2.0",
            updateTooltip: "发现新版本 v0.2.0",
            updateIsError: false);
        check(!updateNoticeSlot.IsBusy
            && updateNoticeSlot.Glyph == "\uE777"
            && updateNoticeSlot.Label == "新版 v0.2.0"
            && updateNoticeSlot.ShowAccentBadge
            && !updateNoticeSlot.ShowCautionBadge,
            "空闲时发现新版在左下角状态位展示更新图标、短文案与强调色角标");

        var updateErrorSlot = BackgroundActivityPlanner.BuildMainSlot(
            [], [], false, "",
            hasUpdateAttention: true,
            updateLabel: "更新异常",
            updateTooltip: "上次更新未完成",
            updateIsError: true);
        check(!updateErrorSlot.IsBusy
            && updateErrorSlot.Glyph == "\uE7BA"
            && updateErrorSlot.Label == "更新异常"
            && !updateErrorSlot.ShowAccentBadge
            && updateErrorSlot.ShowCautionBadge,
            "空闲时更新异常在左下角状态位展示警告图标与警戒角标，不再弹窗覆盖主画布");

        var busyOverridesUpdate = BackgroundActivityPlanner.BuildMainSlot(
            [manual], [], false, "",
            hasUpdateAttention: true,
            updateLabel: "新版 v0.2.0",
            updateTooltip: "发现新版本 v0.2.0",
            updateIsError: false);
        check(busyOverridesUpdate.IsBusy
            && !busyOverridesUpdate.ShowAccentBadge
            && !busyOverridesUpdate.ShowCautionBadge,
            "存在显性进行中任务时优先展示任务进度圆环，不与更新角标冲突");
    }
}
