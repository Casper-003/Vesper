using Vesper.Core;

namespace Vesper.Core.Checks;

internal static class SingingSeparationWaitChecks
{
    public static void Run(Action<bool, string> check)
    {
        // 1. Trigger eligibility
        check(!SingingSeparationWaitPolicy.ShouldWaitForSeparation(false, false, null),
            "未触发分离的曲目不进入全屏分离等待画面");

        var completedJob = new SeparationJobProgress("s1", "晴天", "kara_2", SeparationJobStage.Completed, 1.0, "已就绪", true);
        check(!SingingSeparationWaitPolicy.ShouldWaitForSeparation(false, false, completedJob),
            "已完成分离的曲目直接开唱不进入等待画面");

        var failedJob = new SeparationJobProgress("s1", "晴天", "kara_2", SeparationJobStage.Failed, 0.0, "失败", true, ErrorMessage: "解码失败");
        check(!SingingSeparationWaitPolicy.ShouldWaitForSeparation(false, false, failedJob),
            "已失败的旧分离任务不拦截下次开唱");

        var queuedPre = new SeparationJobProgress("s1", "晴天", "kara_2", SeparationJobStage.Queued, 0.0, "排队预分离中…", IsPreSeparation: true);
        check(SingingSeparationWaitPolicy.ShouldWaitForSeparation(false, false, queuedPre),
            "排队待分离曲目开唱时进入全屏分离等待画面");

        var runningPre = new SeparationJobProgress("s1", "晴天", "kara_2", SeparationJobStage.Separating, 0.42, "AI 分离中 (10/24)", IsPreSeparation: true);
        check(SingingSeparationWaitPolicy.ShouldWaitForSeparation(false, false, runningPre),
            "正在后台预分离的曲目开唱时进入全屏分离等待画面");

        check(!SingingSeparationWaitPolicy.ShouldWaitForSeparation(hasLocalInstrumental: true, hasMultiTrack: false, queuedPre),
            "已有本地伴奏时不被后台预分离任务拦截");
        check(!SingingSeparationWaitPolicy.ShouldWaitForSeparation(hasLocalInstrumental: false, hasMultiTrack: true, queuedPre),
            "已有原生多音轨伴奏时不被后台预分离任务拦截");

        var manualRunning = new SeparationJobProgress("s1", "晴天", "kara_2", SeparationJobStage.Separating, 0.35, "AI 分离中", IsPreSeparation: false);
        check(SingingSeparationWaitPolicy.ShouldWaitForSeparation(hasLocalInstrumental: true, hasMultiTrack: false, manualRunning),
            "用户手动发起的前台分离任务仍进入等待画面");

        // 2. Playback pacing bypass (avoid deadlock when monitoring is active + PauseDuringPlayback)
        check(SingingSeparationWaitPolicy.ShouldBypassPlaybackPacing(SeparationWaitStatus.Waiting, previewActive: false),
            "分离等待期间无试听播放时强制绕过播控降速/暂停策略");
        check(!SingingSeparationWaitPolicy.ShouldBypassPlaybackPacing(SeparationWaitStatus.Waiting, previewActive: true),
            "暂退浏览并主动试听其他歌曲时仍礼让试听");
        check(!SingingSeparationWaitPolicy.ShouldBypassPlaybackPacing(SeparationWaitStatus.ReadyWhileBrowsing, previewActive: false),
            "伴奏已就绪等待用户点击开唱时恢复常规策略");
        check(!SingingSeparationWaitPolicy.ShouldBypassPlaybackPacing(SeparationWaitStatus.None, previewActive: false),
            "非分离等待状态不绕过播控策略");

        // 3. Completion transition: fullscreen auto-start vs browsing prompt
        check(SingingSeparationWaitPolicy.ResolveTransitionOnCompleted(isFullscreenVisible: true) == SeparationWaitStatus.Starting,
            "停留在全屏等待画面时分离完成立即切入伴奏开唱");
        check(SingingSeparationWaitPolicy.ResolveTransitionOnCompleted(isFullscreenVisible: false) == SeparationWaitStatus.ReadyWhileBrowsing,
            "暂退主界面浏览时分离完成不强跳全屏不自动开播，转为就绪待确认态");

        // 4. Presentation states
        var waitQueued = SingingSeparationWaitPolicy.BuildPresentation(
            SeparationWaitStatus.Waiting, "s1", "晴天", "周杰伦", "KTV 留和声 (KARA_2)", queuedPre);
        check(waitQueued.IsActive && waitQueued.IsIndeterminate && waitQueued.ShowsProgressBar && !waitQueued.ShowsPercentText
            && waitQueued.CanSingOriginal && !waitQueued.CanRetrySeparation && !waitQueued.HighlightOriginalAsPrimary,
            "排队等待态展示不确定进度条、阶段提示与轻量直接唱原唱按钮");

        var waitProgress = SingingSeparationWaitPolicy.BuildPresentation(
            SeparationWaitStatus.Waiting, "s1", "晴天", "未知艺人", "KTV 留和声 (KARA_2)", runningPre);
        check(waitProgress.IsActive && !waitProgress.IsIndeterminate && waitProgress.ShowsPercentText
            && Math.Abs(waitProgress.ProgressPercent - 42.0) < 0.01 && waitProgress.Artist == ""
            && waitProgress.DetailText.Contains("KARA_2", StringComparison.Ordinal),
            "推理中展示确定百分比进度、过滤未知艺人占位并附带当前模型说明");

        var startingPres = SingingSeparationWaitPolicy.BuildPresentation(
            SeparationWaitStatus.Starting, "s1", "晴天", "周杰伦", "KTV 留和声 (KARA_2)", completedJob);
        check(startingPres.IsActive && startingPres.ShowsProgressBar && !startingPres.CanSingOriginal
            && startingPres.StageText == "伴奏已就绪",
            "伴奏就绪切入播放过渡期保持画面连贯不闪黑");

        var failedPres = SingingSeparationWaitPolicy.BuildPresentation(
            SeparationWaitStatus.Failed, "s1", "晴天", "周杰伦", "KTV 留和声 (KARA_2)", failedJob, "GPU 推理超时");
        check(failedPres.IsActive && !failedPres.ShowsProgressBar && failedPres.CanSingOriginal
            && failedPres.CanRetrySeparation && failedPres.HighlightOriginalAsPrimary
            && failedPres.DetailText == "GPU 推理超时",
            "分离失败态高亮直接唱原唱逃生口并提供重试分离与具体失败原因");

        var canceledPres = SingingSeparationWaitPolicy.BuildPresentation(
            SeparationWaitStatus.Canceled, "s1", "晴天", "周杰伦", "KTV 留和声 (KARA_2)", null);
        check(canceledPres.IsActive && !canceledPres.ShowsProgressBar && canceledPres.CanSingOriginal
            && canceledPres.CanRetrySeparation && canceledPres.HighlightOriginalAsPrimary,
            "分离取消态清晰提示并允许直接唱原唱或重新分离");

        // 5. Stage caption & queue current state labels
        check(SingingSeparationWaitPolicy.BuildStageCaption(SeparationWaitStatus.Waiting, "晴天", runningPre) == "正在分离伴奏 42% · 晴天",
            "暂退浏览时舞台入口标题展示实时分离百分比");
        check(SingingSeparationWaitPolicy.BuildStageCaption(SeparationWaitStatus.ReadyWhileBrowsing, "晴天", completedJob) == "伴奏已就绪 · 晴天",
            "暂退浏览就绪后舞台入口标题更新为伴奏已就绪");
        check(SingingSeparationWaitPolicy.BuildQueueCurrentStateLabel(PlaybackState.Loading, SeparationWaitStatus.Waiting) == "分离伴奏中"
            && SingingSeparationWaitPolicy.BuildQueueCurrentStateLabel(PlaybackState.Loading, SeparationWaitStatus.ReadyWhileBrowsing) == "伴奏已就绪"
            && SingingSeparationWaitPolicy.BuildQueueCurrentStateLabel(PlaybackState.Playing, SeparationWaitStatus.None) == "播放中",
            "待播当前曲目状态文案准确区分分离伴奏中、伴奏已就绪与常规播放状态");
    }
}
