using Vesper.Core;

namespace Vesper.Core.Checks;

internal static class QueueAccompanimentChecks
{
    public static void Run(Action<bool, string> check)
    {
        // 1. State resolution priority & fill fractions
        var none = QueueAccompanimentPlanner.ResolveState(
            isAvailable: true,
            hasLocalInstrumental: false,
            hasMultiTrack: false,
            hasAiCache: false,
            aiCacheMatchesPreferredModel: false,
            job: null);
        check(none.Kind == QueueAccompanimentKind.None && !none.IsReady && !none.IsSeparating
            && none.NeedsPreSeparation && none.FillFraction == 0.0 && none.TooltipText is null,
            "缺伴奏且无分离任务时保持极简无竖条无填充状态");

        var unavailable = QueueAccompanimentPlanner.ResolveState(
            isAvailable: false,
            hasLocalInstrumental: true,
            hasMultiTrack: true,
            hasAiCache: true,
            aiCacheMatchesPreferredModel: true,
            job: null);
        check(unavailable.Kind == QueueAccompanimentKind.None && !unavailable.IsReady && unavailable.FillFraction == 0.0,
            "不可用待播歌曲不显示伴奏就绪竖条");

        var localReady = QueueAccompanimentPlanner.ResolveState(
            isAvailable: true,
            hasLocalInstrumental: true,
            hasMultiTrack: false,
            hasAiCache: false,
            aiCacheMatchesPreferredModel: false,
            job: null);
        check(localReady.Kind == QueueAccompanimentKind.ReadyLocal && localReady.IsReady && !localReady.NeedsPreSeparation
            && localReady.FillFraction == 0.0 && localReady.TooltipText == "本地伴奏已就绪",
            "本地伴奏文件识别为已就绪状态");

        var multiTrackReady = QueueAccompanimentPlanner.ResolveState(
            isAvailable: true,
            hasLocalInstrumental: false,
            hasMultiTrack: true,
            hasAiCache: false,
            aiCacheMatchesPreferredModel: false,
            job: null);
        check(multiTrackReady.Kind == QueueAccompanimentKind.ReadyMultiTrack && multiTrackReady.IsReady && !multiTrackReady.NeedsPreSeparation
            && multiTrackReady.TooltipText == "原生多音轨伴奏已就绪",
            "原生多音轨媒体识别为已就绪状态");

        var aiReady = QueueAccompanimentPlanner.ResolveState(
            isAvailable: true,
            hasLocalInstrumental: false,
            hasMultiTrack: false,
            hasAiCache: true,
            aiCacheMatchesPreferredModel: true,
            job: null);
        check(aiReady.Kind == QueueAccompanimentKind.ReadyAi && aiReady.IsReady && !aiReady.NeedsPreSeparation && !aiReady.CanRegenerateWithCurrentModel,
            "当前模型 AI 伴奏缓存识别为已就绪且无需重分离");

        var aiOtherModel = QueueAccompanimentPlanner.ResolveState(
            isAvailable: true,
            hasLocalInstrumental: false,
            hasMultiTrack: false,
            hasAiCache: true,
            aiCacheMatchesPreferredModel: false,
            job: null);
        check(aiOtherModel.Kind == QueueAccompanimentKind.ReadyAiOtherModel && aiOtherModel.IsReady
            && !aiOtherModel.NeedsPreSeparation && aiOtherModel.CanRegenerateWithCurrentModel,
            "旧模型 AI 伴奏缓存仍视作可播已就绪并允许右键用当前模型重分离");

        var queuedJob = new SeparationJobProgress("s1", "歌 1", "kara_2", SeparationJobStage.Queued, 0.0, "排队预分离中…", IsPreSeparation: true);
        var queuedState = QueueAccompanimentPlanner.ResolveState(true, false, false, false, false, queuedJob);
        check(queuedState.Kind == QueueAccompanimentKind.Queued && queuedState.IsSeparating && !queuedState.IsReady
            && queuedState.FillFraction is > 0.0 and <= 0.06,
            "排队中的预分离任务呈现轻量起始填充并隐藏就绪竖条");

        var runningJob = new SeparationJobProgress("s1", "歌 1", "kara_2", SeparationJobStage.Separating, 0.54, "AI 分离中 54%", IsPreSeparation: true);
        var runningState = QueueAccompanimentPlanner.ResolveState(true, false, false, true, false, runningJob);
        check(runningState.Kind == QueueAccompanimentKind.Separating && runningState.IsSeparating && !runningState.IsReady
            && Math.Abs(runningState.FillFraction - 0.54) < 0.001,
            "正在重分离的曲目优先展示渐进填充进度而非静态就绪竖条");

        var finishedJob = new SeparationJobProgress("s1", "歌 1", "kara_2", SeparationJobStage.Completed, 1.0, "AI 伴奏已就绪", IsPreSeparation: true);
        var finishedState = QueueAccompanimentPlanner.ResolveState(true, false, false, true, true, finishedJob);
        check(finishedState.Kind == QueueAccompanimentKind.ReadyAi && finishedState.IsReady && finishedState.FillFraction == 0.0,
            "分离完成后行内进度填充收起并切为左缘伴奏就绪竖条");

        // 2. Batch pre-separation ordering & deduplication
        var candidates = new[]
        {
            new QueueBatchCandidate("ready-local", true, localReady),
            new QueueBatchCandidate("missing-1", true, none),
            new QueueBatchCandidate("offline", false, none),
            new QueueBatchCandidate("active-1", true, runningState),
            new QueueBatchCandidate("missing-2", true, none),
            new QueueBatchCandidate("missing-1", true, none), // duplicate in queue
            new QueueBatchCandidate("ready-ai-old", true, aiOtherModel),
            new QueueBatchCandidate("ready-mt", true, multiTrackReady),
        };

        var batchPlan = QueueAccompanimentPlanner.PlanBatchPreSeparation(candidates);
        check(batchPlan.Count == 2 && batchPlan[0] == "missing-1" && batchPlan[1] == "missing-2",
            "一键预分离全部严格按待播顺序去重，仅纳入可用且缺伴奏且未在队列中的曲目");

        var header = QueueAccompanimentPlanner.BuildHeaderState(candidates);
        check(header.MissingCount == 2 && header.ActiveCount == 1 && header.ReadyCount == 3 && header.TotalAvailableCount == 6
            && header.CanTriggerPreSeparateAll && header.HasActiveJobs
            && header.TooltipText.Contains("2 首", StringComparison.Ordinal) && header.TooltipText.Contains("1 首进行中", StringComparison.Ordinal),
            "待播顶栏预分离按钮统计去重后的缺伴奏数、进行中数与就绪数并生成清晰悬停提示");

        var allReadyHeader = QueueAccompanimentPlanner.BuildHeaderState([
            new QueueBatchCandidate("r1", true, aiReady),
            new QueueBatchCandidate("r2", true, localReady)
        ]);
        check(!allReadyHeader.CanTriggerPreSeparateAll && !allReadyHeader.HasActiveJobs
            && allReadyHeader.TooltipText == "待播曲目伴奏已全部就绪",
            "全部待播曲目均已有伴奏时顶栏预分离按钮禁用并提示已全部就绪");

        // 3. Multi-track container path filter
        check(QueueAccompanimentPlanner.IsMultiTrackContainerPath(@"C:\KTV\demo.mkv")
            && QueueAccompanimentPlanner.IsMultiTrackContainerPath(@"C:\KTV\demo.MP4")
            && !QueueAccompanimentPlanner.IsMultiTrackContainerPath(@"C:\KTV\demo.mp3")
            && !QueueAccompanimentPlanner.IsMultiTrackContainerPath(@"C:\KTV\demo.flac")
            && !QueueAccompanimentPlanner.IsMultiTrackContainerPath(@"C:\KTV\probe.tmp"),
            "仅视频/多轨容器路径进入多音轨探测，纯音频与临时文件零开销跳过");
    }
}
