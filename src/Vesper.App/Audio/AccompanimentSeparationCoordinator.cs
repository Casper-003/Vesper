using System.Collections.Concurrent;
using Vesper.Core;

namespace Vesper.App.Audio;

internal sealed class AccompanimentSeparationCoordinator : IDisposable
{
    private sealed class JobRequest(
        string songId,
        string songTitle,
        string mediaPath,
        string modelId,
        int? preferredStreamIndex,
        bool isPreSeparation,
        bool forceRegenerate)
    {
        public string SongId { get; } = songId;
        public string SongTitle { get; } = songTitle;
        public string MediaPath { get; } = mediaPath;
        public string ModelId { get; } = modelId;
        public int? PreferredStreamIndex { get; } = preferredStreamIndex;
        public bool IsPreSeparation { get; } = isPreSeparation;
        public bool ForceRegenerate { get; } = forceRegenerate;
        public CancellationTokenSource Cts { get; } = new();
    }

    private readonly Lock stateLock = new();
    private readonly SemaphoreSlim wakeSignal = new(0);
    private readonly CancellationTokenSource coordinatorCts = new();
    private readonly SeparationModelDownloader downloader;
    private readonly SeparationWorkerClient workerClient;
    private readonly DxgiAdapterChoice detectedGpu;
    private OnnxMdxSeparator? inProcessFallbackSeparator;
    private readonly SeparatedCacheStore cacheStore;

    private readonly ConcurrentDictionary<string, SeparationJobProgress> jobStates = new(StringComparer.Ordinal);
    private readonly LinkedList<JobRequest> pendingQueue = new();
    private JobRequest? currentJob;
    private readonly Task workerTask;

    private string selectedModelId;
    private bool autoPreSeparateNextSong;
    private int cacheLimitGb;
    private readonly SeparationGpuYieldPolicy gpuYieldPolicy = new();
    private bool disposed;

    public event Action<SeparationJobProgress>? JobProgressChanged;
    public event Action<string, string, string>? SeparationCompleted;
    public event Action? CacheChanged;

    public string SelectedModelId
    {
        get { lock (stateLock) return selectedModelId; }
        set
        {
            string normalized = SeparationModelCatalog.GetById(value).Id;
            lock (stateLock) selectedModelId = normalized;
        }
    }

    public bool AutoPreSeparateNextSong
    {
        get { lock (stateLock) return autoPreSeparateNextSong; }
        set { lock (stateLock) autoPreSeparateNextSong = value; }
    }

    public int CacheLimitGb
    {
        get { lock (stateLock) return cacheLimitGb; }
        set { lock (stateLock) cacheLimitGb = SeparationCacheLimits.NormalizeCacheLimitGb(value); }
    }

    public SeparationPlaybackPolicy PlaybackPolicy
    {
        get => gpuYieldPolicy.Policy;
        set
        {
            gpuYieldPolicy.Policy = value;
            workerClient.SetPlaybackPolicy(value);
        }
    }

    public string ModelsDirectory => downloader.ModelsDirectory;
    public string CacheDirectory => cacheStore.CacheDirectory;
    public DxgiAdapterChoice DetectedGpu => detectedGpu;
    public bool HasCacheIndexWarning => cacheStore.IndexCorruptedOnLoad;
    public string? CacheIndexWarning => cacheStore.IndexWarningMessage;

    public AccompanimentSeparationCoordinator(
        string? modelsDirectory = null,
        string? cacheDirectory = null,
        string? initialModelId = null,
        bool autoPreSeparateNextSong = false,
        int cacheLimitGb = SeparationCacheLimits.DefaultCacheLimitGb,
        SeparationPlaybackPolicy initialPlaybackPolicy = SeparationPlaybackPolicies.Default,
        HttpClient? httpClient = null)
    {
        downloader = new SeparationModelDownloader(modelsDirectory, httpClient);
        detectedGpu = DxgiGpuSelector.DetectPreferredAdapter();
        workerClient = new SeparationWorkerClient();
        string resolvedCacheDir = AppStoragePaths.ResolveSeparatedCacheDirectory(cacheDirectory);
        cacheStore = new SeparatedCacheStore(resolvedCacheDir);
        selectedModelId = SeparationModelCatalog.GetById(initialModelId).Id;
        this.autoPreSeparateNextSong = autoPreSeparateNextSong;
        this.cacheLimitGb = SeparationCacheLimits.NormalizeCacheLimitGb(cacheLimitGb);
        gpuYieldPolicy.Policy = initialPlaybackPolicy;
        workerClient.SetPlaybackPolicy(initialPlaybackPolicy);

        workerTask = Task.Run(ProcessQueueLoopAsync);
    }

    public void SetPlaybackActive(bool active)
    {
        gpuYieldPolicy.SetPlaybackActive(active, Environment.TickCount64);
        workerClient.SetPlaybackActive(active);
    }

    public bool IsModelDownloaded(string? modelId = null)
    {
        var spec = SeparationModelCatalog.GetById(modelId ?? SelectedModelId);
        return downloader.IsModelPresentQuick(spec);
    }

    public SeparatedCacheHit? LookupCache(string? mediaPath, string? preferredModelId = null)
    {
        if (string.IsNullOrWhiteSpace(mediaPath)) return null;
        string modelId = SeparationModelCatalog.GetById(preferredModelId ?? SelectedModelId).Id;
        return cacheStore.TryLookupByFilePath(mediaPath, modelId, out var hit) ? hit : null;
    }

    public SeparationJobProgress? GetJobState(string songId)
    {
        return jobStates.TryGetValue(songId, out var state) ? state : null;
    }

    public (long TotalBytes, int FileCount) GetCacheUsageStats() => cacheStore.GetUsageStats();

    public void RequestSeparation(
        string songId,
        string songTitle,
        string mediaPath,
        int? preferredStreamIndex = null,
        bool isPreSeparation = false,
        bool forceRegenerate = false)
    {
        if (disposed || string.IsNullOrWhiteSpace(songId) || string.IsNullOrWhiteSpace(mediaPath) || !File.Exists(mediaPath))
            return;

        string modelId = SelectedModelId;
        string fullMedia = Path.GetFullPath(mediaPath);

        if (!forceRegenerate && cacheStore.TryLookupByFilePath(fullMedia, modelId, out var existing) && existing is not null && existing.MatchesPreferredModel)
        {
            var doneProgress = new SeparationJobProgress(songId, songTitle, modelId, SeparationJobStage.Completed, 1.0, "AI 伴奏已就绪", isPreSeparation);
            jobStates[songId] = doneProgress;
            JobProgressChanged?.Invoke(doneProgress);
            SeparationCompleted?.Invoke(songId, modelId, existing.FilePath);
            return;
        }

        lock (stateLock)
        {
            if (disposed) return;

            if (currentJob is not null && string.Equals(currentJob.SongId, songId, StringComparison.Ordinal))
            {
                if (string.Equals(currentJob.ModelId, modelId, StringComparison.OrdinalIgnoreCase) && !forceRegenerate)
                    return;
                currentJob.Cts.Cancel();
            }

            // Deduplicate pending entry for the same song.
            var node = pendingQueue.First;
            while (node is not null)
            {
                var next = node.Next;
                if (string.Equals(node.Value.SongId, songId, StringComparison.Ordinal))
                {
                    if (!isPreSeparation || node.Value.IsPreSeparation)
                    {
                        node.Value.Cts.Cancel();
                        pendingQueue.Remove(node);
                    }
                    else
                    {
                        return; // Keep manual foreground request ahead of pre-separation.
                    }
                }
                node = next;
            }

            var job = new JobRequest(songId, songTitle, fullMedia, modelId, preferredStreamIndex, isPreSeparation, forceRegenerate);
            if (!isPreSeparation)
            {
                pendingQueue.AddFirst(job);
                // Foreground manual request preempts an active background pre-separation job.
                if (currentJob is { IsPreSeparation: true } activePre)
                {
                    var requeue = new JobRequest(activePre.SongId, activePre.SongTitle, activePre.MediaPath,
                        activePre.ModelId, activePre.PreferredStreamIndex, isPreSeparation: true, activePre.ForceRegenerate);
                    activePre.Cts.Cancel();
                    pendingQueue.AddLast(requeue);
                }
            }
            else
            {
                pendingQueue.AddLast(job);
            }

            PublishProgress(new SeparationJobProgress(
                songId, songTitle, modelId, SeparationJobStage.Queued, 0.0,
                isPreSeparation ? "排队预分离中…" : "准备分离…", isPreSeparation));
        }

        wakeSignal.Release();
    }

    public void CancelSong(string songId)
    {
        if (disposed || string.IsNullOrWhiteSpace(songId)) return;
        lock (stateLock)
        {
            if (currentJob is not null && string.Equals(currentJob.SongId, songId, StringComparison.Ordinal))
                currentJob.Cts.Cancel();

            var node = pendingQueue.First;
            while (node is not null)
            {
                var next = node.Next;
                if (string.Equals(node.Value.SongId, songId, StringComparison.Ordinal))
                {
                    node.Value.Cts.Cancel();
                    pendingQueue.Remove(node);
                    PublishProgress(new SeparationJobProgress(songId, node.Value.SongTitle, node.Value.ModelId,
                        SeparationJobStage.Canceled, 0, "已取消分离", node.Value.IsPreSeparation));
                }
                node = next;
            }
        }
    }

    public async Task CancelAllJobsAsync()
    {
        Task? waitCurrent = null;
        lock (stateLock)
        {
            foreach (var pending in pendingQueue)
            {
                pending.Cts.Cancel();
                PublishProgress(new SeparationJobProgress(pending.SongId, pending.SongTitle, pending.ModelId,
                    SeparationJobStage.Canceled, 0, "已取消", pending.IsPreSeparation));
            }
            pendingQueue.Clear();
            currentJob?.Cts.Cancel();
            if (currentJob is not null)
                waitCurrent = Task.Delay(120);
        }
        if (waitCurrent is not null) await waitCurrent.ConfigureAwait(false);
    }

    public async Task<CacheMigrationResult> MigrateCacheDirectoryAsync(
        string newDirectory,
        IProgress<CacheMigrationProgress>? progress = null,
        CancellationToken ct = default)
    {
        await CancelAllJobsAsync().ConfigureAwait(false);
        var result = await cacheStore.MigrateDirectoryAsync(newDirectory, progress, ct).ConfigureAwait(false);
        if (result.Succeeded)
        {
            EnforceCacheLimitInternal(protectedPath: null);
            CacheChanged?.Invoke();
        }
        return result;
    }

    public (long FreedBytes, int DeletedCount) ApplyCacheLimit(int limitGb, string? protectedFilePath = null)
    {
        CacheLimitGb = limitGb;
        var res = EnforceCacheLimitInternal(protectedFilePath);
        if (res.DeletedCount > 0) CacheChanged?.Invoke();
        return res;
    }

    public (long FreedBytes, int DeletedCount, int SkippedLockedCount) ClearCache(string? protectedFilePath = null)
    {
        var res = cacheStore.ClearAll(protectedFilePath);
        CacheChanged?.Invoke();
        return res;
    }

    private (long FreedBytes, int DeletedCount) EnforceCacheLimitInternal(string? protectedPath)
    {
        long limitBytes = SeparationCacheLimits.CacheLimitGbToBytes(CacheLimitGb);
        if (limitBytes <= 0) return (0, 0);
        return cacheStore.EnforceLruLimit(limitBytes, protectedPath);
    }

    private async Task ProcessQueueLoopAsync()
    {
        try
        {
            while (!coordinatorCts.IsCancellationRequested)
            {
                JobRequest? nextJob = null;
                lock (stateLock)
                {
                    if (pendingQueue.First is { } first)
                    {
                        nextJob = first.Value;
                        pendingQueue.RemoveFirst();
                        currentJob = nextJob;
                    }
                    else
                    {
                        currentJob = null;
                    }
                }

                if (nextJob is null)
                {
                    await wakeSignal.WaitAsync(coordinatorCts.Token).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    await ExecuteJobAsync(nextJob).ConfigureAwait(false);
                }
                finally
                {
                    lock (stateLock)
                    {
                        if (ReferenceEquals(currentJob, nextJob))
                            currentJob = null;
                    }
                    nextJob.Cts.Dispose();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Coordinator shutting down.
        }
    }

    private async Task ExecuteJobAsync(JobRequest job)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(coordinatorCts.Token, job.Cts.Token);
        CancellationToken ct = linked.Token;
        var spec = SeparationModelCatalog.GetById(job.ModelId);

        try
        {
            ct.ThrowIfCancellationRequested();

            // 1. Content hash + cache lookup (handles duplicate files in library).
            PublishProgress(new SeparationJobProgress(job.SongId, job.SongTitle, spec.Id,
                SeparationJobStage.PreparingAudio, 0.02, "正在校验曲目指纹…", job.IsPreSeparation));

            string contentHash = await SeparatedCacheStore.ComputeFileSha256Async(job.MediaPath, ct).ConfigureAwait(false);
            if (!job.ForceRegenerate
                && cacheStore.TryLookupByContentHash(contentHash, spec.Id, job.MediaPath, out var cacheHit)
                && cacheHit is not null
                && cacheHit.MatchesPreferredModel)
            {
                cacheStore.Touch(contentHash, spec.Id);
                PublishProgress(new SeparationJobProgress(job.SongId, job.SongTitle, spec.Id,
                    SeparationJobStage.Completed, 1.0, "已命中本地 AI 伴奏缓存", job.IsPreSeparation));
                SeparationCompleted?.Invoke(job.SongId, spec.Id, cacheHit.FilePath);
                CacheChanged?.Invoke();
                return;
            }

            // 2. Ensure ONNX weight is downloaded and SHA-256 verified.
            string modelPath;
            if (!downloader.IsModelPresentQuick(spec))
            {
                PublishProgress(new SeparationJobProgress(job.SongId, job.SongTitle, spec.Id,
                    SeparationJobStage.DownloadingModel, 0.03, $"正在下载模型 {spec.ShortLabel}…", job.IsPreSeparation));
            }
            var dlProgress = new Progress<ModelDownloadProgress>(p =>
            {
                double dlPct = p.TotalBytes > 0 ? Math.Clamp((double)p.DownloadedBytes / p.TotalBytes, 0, 1) : 0;
                double dlMb = p.DownloadedBytes / (1024.0 * 1024.0);
                double totMb = p.TotalBytes / (1024.0 * 1024.0);
                PublishProgress(new SeparationJobProgress(job.SongId, job.SongTitle, spec.Id,
                    SeparationJobStage.DownloadingModel,
                    0.03 + dlPct * 0.17,
                    $"下载模型 {dlMb:F1}/{totMb:F1} MB ({dlPct * 100:F0}%) · {p.MirrorHost}",
                    job.IsPreSeparation));
            });
            modelPath = await downloader.EnsureModelReadyAsync(spec, dlProgress, ct).ConfigureAwait(false);

            // 3–5. Decode -> Separate -> Encode FLAC in an isolated low-priority worker subprocess
            // so heavy LOH / Gen2 GC pauses never stall the main process's real-time WASAPI audio thread.
            string targetFlac = cacheStore.GetTargetFlacPath(contentHash, spec.Id);
            string providerUsed;
            if (workerClient.IsSupported)
            {
                string workerJobId = Guid.NewGuid().ToString("N");
                providerUsed = await workerClient.RunSeparationJobAsync(
                    workerJobId,
                    spec,
                    modelPath,
                    job.MediaPath,
                    job.PreferredStreamIndex,
                    targetFlac,
                    onProgress: (stage, frac, statusText, provider) => PublishProgress(new SeparationJobProgress(
                        job.SongId, job.SongTitle, spec.Id, stage, frac, statusText, job.IsPreSeparation, provider ?? "")),
                    ct).ConfigureAwait(false);
            }
            else
            {
                providerUsed = await RunInProcessFallbackAsync(job, spec, modelPath, targetFlac, ct).ConfigureAwait(false);
            }

            cacheStore.RegisterFile(job.MediaPath, contentHash, spec.Id, targetFlac);
            EnforceCacheLimitInternal(protectedPath: targetFlac);

            PublishProgress(new SeparationJobProgress(job.SongId, job.SongTitle, spec.Id,
                SeparationJobStage.Completed, 1.0, $"AI 伴奏已就绪 · {providerUsed}", job.IsPreSeparation, providerUsed));
            SeparationCompleted?.Invoke(job.SongId, spec.Id, targetFlac);
            CacheChanged?.Invoke();
        }
        catch (OperationCanceledException)
        {
            PublishProgress(new SeparationJobProgress(job.SongId, job.SongTitle, spec.Id,
                SeparationJobStage.Canceled, 0, "已取消分离", job.IsPreSeparation));
        }
        catch (Exception ex)
        {
            PublishProgress(new SeparationJobProgress(job.SongId, job.SongTitle, spec.Id,
                SeparationJobStage.Failed, 0, $"分离失败：{ex.Message}", job.IsPreSeparation, ErrorMessage: ex.Message));
        }
    }

    private async Task<string> RunInProcessFallbackAsync(
        JobRequest job,
        SeparationModelSpec spec,
        string modelPath,
        string targetFlac,
        CancellationToken ct)
    {
        inProcessFallbackSeparator ??= new OnnxMdxSeparator();

        PublishProgress(new SeparationJobProgress(job.SongId, job.SongTitle, spec.Id,
            SeparationJobStage.PreparingAudio, 0.21, "正在解码原始音频…", job.IsPreSeparation));

        double lastFraction = 0.21;
        void WaitWhilePaused(CancellationToken token)
        {
            bool announced = false;
            while (gpuYieldPolicy.ShouldPauseWork(Environment.TickCount64))
            {
                token.ThrowIfCancellationRequested();
                if (!announced)
                {
                    announced = true;
                    PublishProgress(new SeparationJobProgress(
                        job.SongId, job.SongTitle, spec.Id,
                        SeparationJobStage.Separating, lastFraction,
                        "已暂停分离（播放中让路）", job.IsPreSeparation, "已暂停"));
                }
                if (token.WaitHandle.WaitOne(150))
                    token.ThrowIfCancellationRequested();
            }
        }

        WaitWhilePaused(ct);

        var (left, right) = await RunOnLowestPriorityThreadAsync(() =>
            FfmpegFlacCodec.DecodeAllTo44k1StereoFloat32(
                job.MediaPath,
                job.PreferredStreamIndex,
                ct,
                decodeFrac =>
                {
                    lastFraction = 0.21 + decodeFrac * 0.09;
                    PublishProgress(new SeparationJobProgress(
                        job.SongId, job.SongTitle, spec.Id,
                        SeparationJobStage.PreparingAudio,
                        lastFraction,
                        $"正在解码音频 ({decodeFrac * 100:F0}%)…",
                        job.IsPreSeparation));
                },
                shouldYield: () => gpuYieldPolicy.IsPlaybackActive)).ConfigureAwait(false);

        var (instL, instR, providerUsed) = await RunOnLowestPriorityThreadAsync(() =>
            inProcessFallbackSeparator.SeparateAsync(
                spec,
                modelPath,
                left,
                right,
                onChunkProgress: (chunk, total, provider) =>
                {
                    double sepFrac = total > 0 ? (double)chunk / total : 0;
                    lastFraction = 0.30 + sepFrac * 0.58;
                    PublishProgress(new SeparationJobProgress(
                        job.SongId, job.SongTitle, spec.Id,
                        SeparationJobStage.Separating,
                        lastFraction,
                        $"AI 分离中 ({chunk}/{total}) · {provider}",
                        job.IsPreSeparation,
                        ExecutionProvider: provider));
                },
                ct: ct,
                getInterChunkDelayMs: () => gpuYieldPolicy.IsPlaybackActive
                    ? SeparationWorkerProcess.PlaybackInterChunkDelayMs
                    : 0,
                shouldYieldGpuToCpu: () => gpuYieldPolicy.ShouldYieldGpuToCpu(Environment.TickCount64),
                waitWhilePaused: WaitWhilePaused).GetAwaiter().GetResult()).ConfigureAwait(false);

        left = [];
        right = [];

        PublishProgress(new SeparationJobProgress(job.SongId, job.SongTitle, spec.Id,
            SeparationJobStage.Encoding, 0.90, "正在写入无损 FLAC 伴奏缓存…", job.IsPreSeparation, providerUsed));

        await RunOnLowestPriorityThreadAsync(() =>
        {
            FfmpegFlacCodec.EncodeStereoFlac16Bit(
                targetFlac,
                instL,
                instR,
                MdxStftProcessor.TargetSampleRate,
                ct,
                shouldYield: () => gpuYieldPolicy.IsPlaybackActive);
            return 0;
        }).ConfigureAwait(false);

        return providerUsed;
    }

    private static Task<T> RunOnLowestPriorityThreadAsync<T>(Func<T> action)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { tcs.TrySetResult(action()); }
            catch (OperationCanceledException oce) { tcs.TrySetCanceled(oce.CancellationToken); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.Lowest,
            Name = "Vesper In-Process Separation Fallback"
        };
        thread.Start();
        return tcs.Task;
    }

    private void PublishProgress(SeparationJobProgress progress)
    {
        jobStates[progress.SongId] = progress;
        JobProgressChanged?.Invoke(progress);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        coordinatorCts.Cancel();
        lock (stateLock)
        {
            currentJob?.Cts.Cancel();
            foreach (var p in pendingQueue) p.Cts.Cancel();
            pendingQueue.Clear();
        }
        wakeSignal.Release();
        try { workerTask.Wait(TimeSpan.FromSeconds(2)); }
        catch { /* Ignore shutdown timeout. */ }
        workerClient.Dispose();
        inProcessFallbackSeparator?.Dispose();
        downloader.Dispose();
        wakeSignal.Dispose();
        coordinatorCts.Dispose();
    }
}
