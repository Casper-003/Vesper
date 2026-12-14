using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Vesper.App.Audio;
using Vesper.Core;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private AccompanimentSeparationCoordinator? separationCoordinator;
    private ModelManagerView? modelManagerView;
    private SeparationJobProgress? latestActiveSeparationJob;
    private string? isolatedSeparationTempRoot;
    private int artworkCacheLimitMb = SeparationCacheLimits.DefaultArtworkLimitMb;
    private string customSeparatedCacheDirectory = "";
    private bool syncingSeparationSettings;
    private bool cacheMigrationBusy;
    private bool batchPreSeparateBusy;
    private string lastDetectedGpuLabel = "正在检测图形设备…";
    private readonly ConcurrentDictionary<string, (long LastWriteUtcTicks, bool HasMultiTrack)> songMultiTrackCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> activeMultiTrackProbes = new(StringComparer.OrdinalIgnoreCase);

    internal event Action<string?>? SeparationStateChanged;

    internal AccompanimentSeparationCoordinator? SeparationCoordinator => separationCoordinator;
    internal bool IsLibraryReadOnly => viewModel.ReadOnly;
    internal string GetSeparationBackendLabel() => lastDetectedGpuLabel;
    internal static string FormatByteSizeStatic(long bytes) => FormatByteSize(bytes);

    private ModelManagerView GetOrCreateModelManagerView() => modelManagerView ??= new ModelManagerView(this);

    internal void NavigateToModelManager()
    {
        if (closed) return;
        NavigateShell(new ShellNavigationRequest(ModelManagerPageKey, this));
    }

    internal void RefreshModelManagerUi()
    {
        if (closed) return;
        modelManagerView?.RefreshAll();
    }

    internal void RefreshHomeAiAccompanimentUi()
    {
        if (closed || separationCoordinator is null || HomeSections is null) return;
        string modelId = separationCoordinator.SelectedModelId;
        bool downloaded = separationCoordinator.IsModelDownloaded(modelId);
        long partialBytes = downloaded ? 0 : separationCoordinator.GetPartialModelDownloadBytes(modelId);
        var dlState = separationCoordinator.GetModelDownloadState(modelId);
        HomeSections.UpdateAiAccompanimentState(
            selectedModelId: modelId,
            isDownloaded: downloaded,
            partialBytes: partialBytes,
            downloadState: dlState,
            autoPreSeparate: separationCoordinator.AutoPreSeparateNextSong,
            canManage: !viewModel.ReadOnly);
    }

    internal void SelectSeparationModel(string modelId)
    {
        if (closed || separationCoordinator is null) return;
        string normalized = SeparationModelCatalog.GetById(modelId).Id;
        if (string.Equals(separationCoordinator.SelectedModelId, normalized, StringComparison.OrdinalIgnoreCase))
            return;

        separationCoordinator.SelectedModelId = normalized;
        ApplySeparationSettingsToUi();
        RefreshSettingsCacheAndModelUi();
        RefreshHomeAiAccompanimentUi();
        RefreshModelManagerUi();
        UpdateSingingAudioDrawer();
        SeparationStateChanged?.Invoke(null);
        SavePreferences();
        MaybeScheduleQueuePreSeparation();
    }

    internal void SetAutoPreSeparateNextSong(bool enabled)
    {
        if (closed || separationCoordinator is null) return;
        if (separationCoordinator.AutoPreSeparateNextSong == enabled)
            return;

        separationCoordinator.AutoPreSeparateNextSong = enabled;
        ApplySeparationSettingsToUi();
        RefreshHomeAiAccompanimentUi();
        SavePreferences();
        MaybeScheduleQueuePreSeparation();
    }

    internal void StartStandaloneModelDownload(string modelId)
    {
        if (closed || viewModel.ReadOnly || separationCoordinator is null) return;
        _ = separationCoordinator.DownloadModelAsync(modelId);
    }

    internal void CancelStandaloneModelDownload(string modelId)
    {
        if (closed || separationCoordinator is null) return;
        separationCoordinator.CancelModelDownload(modelId);
    }

    internal async Task DeleteSeparationModelAsync(string modelId, bool alsoDeleteModelCaches)
    {
        if (closed || viewModel.ReadOnly || separationCoordinator is null) return;
        string? protectedCachePath = singing.Playback.AiBlendInstrumentalPath;
        var result = await separationCoordinator.DeleteModelAsync(modelId, alsoDeleteModelCaches, protectedCachePath);
        if (closed) return;

        if (!result.Succeeded && !string.IsNullOrWhiteSpace(result.ErrorMessage))
        {
            viewModel.ReportProblem(result.ErrorMessage);
            return;
        }

        ApplySeparationSettingsToUi();
        RefreshSettingsCacheAndModelUi();
        RefreshHomeAiAccompanimentUi();
        RefreshModelManagerUi();
        UpdateSingingAudioDrawer();
        SeparationStateChanged?.Invoke(null);
        SavePreferences();
    }

    internal void OpenModelsDirectory()
    {
        if (closed) return;
        string dir = separationCoordinator?.ModelsDirectory ?? AppStoragePaths.GetFixedModelsDirectory();
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            viewModel.ReportProblem($"无法打开模型目录：{ex.Message}");
        }
    }

    private void InitializeSeparation(ShellPreferences preferences)
    {
        artworkCacheLimitMb = SeparationCacheLimits.NormalizeArtworkLimitMb(preferences.ArtworkCacheLimitMb);
        bool isolated = IsIsolatedUiCheck() || Environment.GetEnvironmentVariable("VESPER_PAGE_CHECK_PATH") is { Length: > 0 };

        string modelsDir;
        string? cacheDir;
        bool autoPreSep;

        if (isolated)
        {
            isolatedSeparationTempRoot = Path.Combine(Path.GetTempPath(), $"VesperIsolatedSep-{Environment.ProcessId}");
            modelsDir = Path.Combine(isolatedSeparationTempRoot, "Models");
            cacheDir = Path.Combine(isolatedSeparationTempRoot, "SeparatedCache");
            customSeparatedCacheDirectory = "";
            autoPreSep = false;
        }
        else
        {
            modelsDir = AppStoragePaths.GetFixedModelsDirectory();
            customSeparatedCacheDirectory = string.IsNullOrWhiteSpace(preferences.SeparatedCacheDirectory)
                ? ""
                : preferences.SeparatedCacheDirectory.Trim();
            cacheDir = AppStoragePaths.ResolveSeparatedCacheDirectory(customSeparatedCacheDirectory);
            autoPreSep = preferences.AutoPreSeparateNextSong;
        }

        separationCoordinator = new AccompanimentSeparationCoordinator(
            modelsDirectory: modelsDir,
            cacheDirectory: cacheDir,
            initialModelId: preferences.SeparationModelId,
            autoPreSeparateNextSong: autoPreSep,
            cacheLimitGb: preferences.SeparatedCacheLimitGb,
            initialPlaybackPolicy: SeparationPlaybackPolicies.Parse(preferences.SeparationPlaybackPolicy),
            httpClient: null);

        separationCoordinator.JobProgressChanged += OnSeparationJobProgressChanged;
        separationCoordinator.SeparationCompleted += OnSeparationCompleted;
        separationCoordinator.CacheChanged += OnSeparationCacheChanged;
        separationCoordinator.ModelDownloadStateChanged += OnModelDownloadStateChanged;
        separationCoordinator.ModelsChanged += OnSeparationModelsChanged;

        lastDetectedGpuLabel = separationCoordinator.DetectedGpu.IsHardware
            ? $"DirectML GPU · {separationCoordinator.DetectedGpu.Description}"
            : $"CPU 回退 · {separationCoordinator.DetectedGpu.Description}";

        ApplySeparationSettingsToUi();
        RefreshSettingsCacheAndModelUi();
        SyncSeparationPlaybackPacing();

        if (!isolated && !string.IsNullOrWhiteSpace(separationCoordinator.CacheIndexWarning))
            viewModel.ReportProblem(separationCoordinator.CacheIndexWarning);

        if (!isolated && artworkCacheLimitMb > 0)
        {
            long maxBytes = SeparationCacheLimits.ArtworkLimitMbToBytes(artworkCacheLimitMb);
            _ = Task.Run(() => artworkCache.EnforceLruLimit(maxBytes));
        }

        Closed += (_, _) =>
        {
            if (separationCoordinator is { } coord)
            {
                coord.JobProgressChanged -= OnSeparationJobProgressChanged;
                coord.SeparationCompleted -= OnSeparationCompleted;
                coord.CacheChanged -= OnSeparationCacheChanged;
                coord.ModelDownloadStateChanged -= OnModelDownloadStateChanged;
                coord.ModelsChanged -= OnSeparationModelsChanged;
                coord.Dispose();
                separationCoordinator = null;
            }
            if (!string.IsNullOrWhiteSpace(isolatedSeparationTempRoot))
            {
                try { if (Directory.Exists(isolatedSeparationTempRoot)) Directory.Delete(isolatedSeparationTempRoot, recursive: true); }
                catch { /* Best effort cleanup. */ }
                isolatedSeparationTempRoot = null;
            }
        };
    }

    internal void SyncSeparationPlaybackPacing()
    {
        if (closed || separationCoordinator is null) return;
        bool singingActive = (viewModel.Queue.Current is not null && viewModel.Queue.State == PlaybackState.Playing)
            || singing?.Loading == true
            || singing?.Playback.State is Windows.Media.Playback.MediaPlaybackState.Playing or Windows.Media.Playback.MediaPlaybackState.Opening;
        bool previewActive = preview?.SongId is not null
            && (preview.Loading
                || (preview.Playback.State is Windows.Media.Playback.MediaPlaybackState.Playing or Windows.Media.Playback.MediaPlaybackState.Opening && !preview.Ended));
        bool monitoringActive = monitoring?.IsMonitoringActive == true || monitoring?.IsStarting == true;
        bool bypassForSeparationWait = singing is not null
            && SingingSeparationWaitPolicy.ShouldBypassPlaybackPacing(singing.SeparationWaitStatus, previewActive);
        separationCoordinator.SetPlaybackActive(!bypassForSeparationWait && (singingActive || previewActive || monitoringActive));
    }

    internal (string ModelId, string ShortLabel, double SizeMb, bool IsDownloaded, string ModelsDir) GetSeparationModelSnapshot()
    {
        string modelId = separationCoordinator?.SelectedModelId ?? SeparationModelCatalog.Default.Id;
        var spec = SeparationModelCatalog.GetById(modelId);
        bool downloaded = separationCoordinator?.IsModelDownloaded(spec.Id) ?? false;
        string modelsDir = separationCoordinator?.ModelsDirectory ?? AppStoragePaths.GetFixedModelsDirectory();
        return (spec.Id, spec.ShortLabel, spec.SizeMb, downloaded, modelsDir);
    }

    internal SeparatedCacheHit? LookupSongAiCache(Song? song)
    {
        if (song is null || separationCoordinator is null) return null;
        string? path = song.AvailablePath;
        if (string.IsNullOrWhiteSpace(path)) return null;
        return separationCoordinator.LookupCache(path);
    }

    internal SeparationJobProgress? GetSongSeparationJob(string? songId)
    {
        if (string.IsNullOrWhiteSpace(songId) || separationCoordinator is null) return null;
        return separationCoordinator.GetJobState(songId);
    }

    internal void RecordSongMultiTrackCapability(string? mediaPath, bool hasMultiTrack)
    {
        if (string.IsNullOrWhiteSpace(mediaPath) || !QueueAccompanimentPlanner.IsMultiTrackContainerPath(mediaPath))
            return;
        try
        {
            string fullPath = Path.GetFullPath(mediaPath);
            if (!File.Exists(fullPath)) return;
            long ticks = File.GetLastWriteTimeUtc(fullPath).Ticks;
            songMultiTrackCache[fullPath] = (ticks, hasMultiTrack);
        }
        catch { /* Best effort cache update. */ }
    }

    private bool TryGetCachedMultiTrack(string? mediaPath, out bool hasMultiTrack)
    {
        hasMultiTrack = false;
        if (string.IsNullOrWhiteSpace(mediaPath) || !QueueAccompanimentPlanner.IsMultiTrackContainerPath(mediaPath))
            return true;

        try
        {
            string fullPath = Path.GetFullPath(mediaPath);
            if (!songMultiTrackCache.TryGetValue(fullPath, out var cached))
                return false;
            if (!File.Exists(fullPath))
                return true;
            long ticks = File.GetLastWriteTimeUtc(fullPath).Ticks;
            if (cached.LastWriteUtcTicks != ticks)
                return false;
            hasMultiTrack = cached.HasMultiTrack;
            return true;
        }
        catch
        {
            return true;
        }
    }

    private void ScheduleMultiTrackProbeIfNeeded(string songId, string mediaPath)
    {
        if (closed || IsIsolatedUiCheck() || !QueueAccompanimentPlanner.IsMultiTrackContainerPath(mediaPath))
            return;
        string fullPath;
        try { fullPath = Path.GetFullPath(mediaPath); }
        catch { return; }

        if (!activeMultiTrackProbes.TryAdd(fullPath, 0))
            return;

        _ = Task.Run(() =>
        {
            try
            {
                if (closed || !File.Exists(fullPath)) return;
                long ticks = File.GetLastWriteTimeUtc(fullPath).Ticks;
                bool hasMulti = FfmpegAudioDecoder.TryCountAudioTracks(fullPath) >= 2;
                songMultiTrackCache[fullPath] = (ticks, hasMulti);
                if (!closed && hasMulti)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!closed) RefreshQueueAccompanimentStates(songId);
                    });
                }
            }
            catch { /* Best effort probe. */ }
            finally
            {
                activeMultiTrackProbes.TryRemove(fullPath, out _);
            }
        });
    }

    internal QueueAccompanimentState ResolveQueueSongAccompanimentState(
        Song? song,
        bool isAvailable,
        bool scheduleMultiTrackProbe = true)
    {
        if (song is null)
            return QueueAccompanimentState.Empty;

        var job = GetSongSeparationJob(song.Id);
        if (!isAvailable)
            return QueueAccompanimentPlanner.ResolveState(false, false, false, false, false, job);

        SongAudioPreferences audio = viewModel.GetSongDetails(song.Id).Audio ?? new();
        bool hasManual = !string.IsNullOrWhiteSpace(audio.ManualInstrumentalPath) && File.Exists(audio.ManualInstrumentalPath);
        bool hasAuto = !audio.AutoInstrumentalDismissed && song.AvailableAutoInstrumentalPath is not null;
        bool hasLocal = hasManual || hasAuto;

        bool hasMultiTrack = false;
        string? path = song.AvailablePath;
        if (!hasLocal && !string.IsNullOrWhiteSpace(path))
        {
            if (singing?.CurrentSong?.Id == song.Id && singing.Playback.Tracks.Count >= 2)
            {
                hasMultiTrack = true;
                RecordSongMultiTrackCapability(path, true);
            }
            else if (!TryGetCachedMultiTrack(path, out hasMultiTrack) && scheduleMultiTrackProbe)
            {
                ScheduleMultiTrackProbeIfNeeded(song.Id, path);
            }
        }

        SeparatedCacheHit? aiHit = (!hasLocal && !hasMultiTrack) ? LookupSongAiCache(song) : null;
        return QueueAccompanimentPlanner.ResolveState(
            isAvailable: true,
            hasLocalInstrumental: hasLocal,
            hasMultiTrack: hasMultiTrack,
            hasAiCache: aiHit is not null,
            aiCacheMatchesPreferredModel: aiHit?.MatchesPreferredModel == true,
            job: job);
    }

    internal bool RequestQueueSongPreSeparation(Song song, bool forceRegenerate = false)
    {
        if (closed || viewModel.ReadOnly || separationCoordinator is null) return false;
        string? path = song.AvailablePath;
        if (string.IsNullOrWhiteSpace(path)) return false;
        int? preferredTrack = singing?.CurrentSong?.Id == song.Id && singing.Playback.ActiveTrackIndex >= 0
            ? singing.Playback.ActiveTrackIndex
            : null;
        SyncSeparationPlaybackPacing();
        separationCoordinator.RequestSeparation(
            song.Id,
            song.Title,
            path,
            preferredTrack,
            isPreSeparation: true,
            forceRegenerate: forceRegenerate);
        return true;
    }

    internal async Task PreSeparateAllPendingAsync()
    {
        if (closed || viewModel.ReadOnly || separationCoordinator is null || batchPreSeparateBusy)
            return;

        batchPreSeparateBusy = true;
        try
        {
            var visibleEntries = GetVisiblePendingEntries();
            if (visibleEntries.Count == 0)
                return;

            // Probe any uncached video/multi-track containers off the UI thread so native multi-track MVs are skipped.
            if (!IsIsolatedUiCheck())
            {
                var unprobedPaths = new List<string>();
                var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in visibleEntries)
                {
                    var item = viewModel.FindSong(entry.SongId);
                    if (item is null || !IsQueueEntryAvailable(entry, item)) continue;
                    string? mediaPath = item.Song.AvailablePath;
                    if (string.IsNullOrWhiteSpace(mediaPath)) continue;
                    if (!TryGetCachedMultiTrack(mediaPath, out _))
                    {
                        string fullPath = Path.GetFullPath(mediaPath);
                        if (seenPaths.Add(fullPath))
                            unprobedPaths.Add(fullPath);
                    }
                }

                if (unprobedPaths.Count > 0)
                {
                    await Task.Run(() =>
                    {
                        foreach (string fullPath in unprobedPaths)
                        {
                            if (closed || !File.Exists(fullPath)) continue;
                            try
                            {
                                long ticks = File.GetLastWriteTimeUtc(fullPath).Ticks;
                                bool hasMulti = FfmpegAudioDecoder.TryCountAudioTracks(fullPath) >= 2;
                                songMultiTrackCache[fullPath] = (ticks, hasMulti);
                            }
                            catch { /* Best effort probe. */ }
                        }
                    });
                    if (closed) return;
                }
            }

            // Re-read visible pending order in case the user modified the queue during probe.
            var latestEntries = GetVisiblePendingEntries();
            var candidates = new List<QueueBatchCandidate>(latestEntries.Count);
            var songsById = new Dictionary<string, Song>(StringComparer.Ordinal);
            foreach (var entry in latestEntries)
            {
                var item = viewModel.FindSong(entry.SongId);
                bool available = IsQueueEntryAvailable(entry, item);
                var state = ResolveQueueSongAccompanimentState(item?.Song, available, scheduleMultiTrackProbe: false);
                candidates.Add(new QueueBatchCandidate(entry.SongId, available, state));
                if (item is not null && !songsById.ContainsKey(entry.SongId))
                    songsById[entry.SongId] = item.Song;
            }

            var plannedSongIds = QueueAccompanimentPlanner.PlanBatchPreSeparation(candidates);
            foreach (string songId in plannedSongIds)
            {
                if (songsById.TryGetValue(songId, out var song))
                    RequestQueueSongPreSeparation(song, forceRegenerate: false);
            }

            RefreshQueueAccompanimentStates(null);
        }
        finally
        {
            batchPreSeparateBusy = false;
        }
    }

    internal bool PrioritizeSongAiSeparationForWait(Song song)
    {
        if (closed || viewModel.ReadOnly || separationCoordinator is null) return false;
        string? path = song.AvailablePath;
        if (string.IsNullOrWhiteSpace(path)) return false;
        int? preferredTrack = singing.CurrentSong?.Id == song.Id && singing.Playback.ActiveTrackIndex >= 0
            ? singing.Playback.ActiveTrackIndex
            : null;
        SyncSeparationPlaybackPacing();
        separationCoordinator.PrioritizeForSingingWait(song.Id, song.Title, path, preferredTrack);
        return true;
    }

    internal bool RequestSongAiSeparation(Song song, bool forceRegenerate = false)
    {
        if (closed || viewModel.ReadOnly || separationCoordinator is null) return false;
        string? path = song.AvailablePath;
        if (string.IsNullOrWhiteSpace(path)) return false;
        int? preferredTrack = singing.CurrentSong?.Id == song.Id && singing.Playback.ActiveTrackIndex >= 0
            ? singing.Playback.ActiveTrackIndex
            : null;
        SyncSeparationPlaybackPacing();
        separationCoordinator.RequestSeparation(song.Id, song.Title, path, preferredTrack, isPreSeparation: false, forceRegenerate: forceRegenerate);
        return true;
    }

    internal void CancelSongAiSeparation(string songId)
    {
        separationCoordinator?.CancelSong(songId);
    }

    internal void MaybeScheduleQueuePreSeparation()
    {
        if (closed || viewModel.ReadOnly || separationCoordinator is null) return;
        if (IsIsolatedUiCheck() || Environment.GetEnvironmentVariable("VESPER_PAGE_CHECK_PATH") is { Length: > 0 }) return;
        if (!separationCoordinator.AutoPreSeparateNextSong || !separationCoordinator.IsModelDownloaded()) return;

        foreach (var entry in viewModel.Queue.Pending)
        {
            var item = viewModel.FindSong(entry.SongId);
            if (item is null) continue;
            Song song = item.Song;
            string? path = song.AvailablePath;
            if (string.IsNullOrWhiteSpace(path)) continue;

            SongAudioPreferences audio = viewModel.GetSongDetails(song.Id).Audio ?? new();
            bool hasManual = !string.IsNullOrWhiteSpace(audio.ManualInstrumentalPath) && File.Exists(audio.ManualInstrumentalPath);
            bool hasAuto = !audio.AutoInstrumentalDismissed && song.AvailableAutoInstrumentalPath is not null;
            if (hasManual || hasAuto) continue;
            if (TryGetCachedMultiTrack(path, out bool hasMultiTrack) && hasMultiTrack) continue;

            var hit = separationCoordinator.LookupCache(path);
            if (hit is { MatchesPreferredModel: true }) continue;
            var existingJob = separationCoordinator.GetJobState(song.Id);
            if (existingJob is { Stage: SeparationJobStage.Failed or SeparationJobStage.Canceled }) continue;

            SyncSeparationPlaybackPacing();
            separationCoordinator.RequestSeparation(song.Id, song.Title, path, isPreSeparation: true, forceRegenerate: false);
            break;
        }
    }

    private void SyncSeparationActivityStatus()
    {
        if (closed || separationCoordinator is null) return;

        var activeModelDownload = separationCoordinator.GetActiveModelDownloads().FirstOrDefault();
        if (activeModelDownload is not null)
        {
            var spec = SeparationModelCatalog.GetById(activeModelDownload.ModelId);
            viewModel.SetSeparationActivity(true, "下载伴奏模型", $"{spec.ShortLabel} · {activeModelDownload.StatusText}");
            RefreshBackgroundActivity();
            return;
        }

        var activeJob = separationCoordinator.GetActiveJobsSnapshot().FirstOrDefault() ?? (latestActiveSeparationJob is { IsActive: true } j ? j : null);
        if (activeJob is not null)
        {
            string label = activeJob.Stage == SeparationJobStage.DownloadingModel ? "下载伴奏模型"
                : activeJob.IsPreSeparation ? "后台预分离伴奏"
                : "AI 伴奏分离";
            viewModel.SetSeparationActivity(true, label, $"{activeJob.SongTitle} · {activeJob.StatusText}");
            RefreshBackgroundActivity();
            return;
        }

        viewModel.SetSeparationActivity(false, "", "");
        RefreshBackgroundActivity();
    }

    private void OnModelDownloadStateChanged(ModelDownloadState state)
    {
        if (closed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closed) return;
            RecordModelDownloadActivity(state);
            SyncSeparationActivityStatus();
            RefreshHomeAiAccompanimentUi();
            RefreshModelManagerUi();
            if (!state.IsActive)
                RefreshSettingsCacheAndModelUi();
        });
    }

    private void OnSeparationModelsChanged()
    {
        if (closed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closed) return;
            ApplySeparationSettingsToUi();
            RefreshSettingsCacheAndModelUi();
            RefreshHomeAiAccompanimentUi();
            RefreshModelManagerUi();
            UpdateSingingAudioDrawer();
            SeparationStateChanged?.Invoke(null);
            MaybeScheduleQueuePreSeparation();
        });
    }

    private void OnSeparationJobProgressChanged(SeparationJobProgress progress)
    {
        if (closed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closed) return;
            if (progress.IsActive)
            {
                latestActiveSeparationJob = progress;
            }
            else if (latestActiveSeparationJob is null || string.Equals(latestActiveSeparationJob.SongId, progress.SongId, StringComparison.Ordinal))
            {
                latestActiveSeparationJob = null;
            }
            RecordSeparationJobActivity(progress);
            SyncSeparationActivityStatus();

            if (singing?.CurrentSong?.Id == progress.SongId)
            {
                if (singing.SeparationWaitStatus == SeparationWaitStatus.Waiting)
                {
                    if (progress.Stage == SeparationJobStage.Failed)
                    {
                        singing.MarkSeparationWaitFailed(progress.SongId,
                            string.IsNullOrWhiteSpace(progress.ErrorMessage) ? progress.StatusText : progress.ErrorMessage);
                    }
                    else if (progress.Stage == SeparationJobStage.Canceled)
                    {
                        singing.MarkSeparationWaitCanceled(progress.SongId);
                    }
                    else
                    {
                        RefreshSinging();
                    }
                }
                else
                {
                    UpdateSingingAudioDrawer();
                }
            }

            SeparationStateChanged?.Invoke(progress.SongId);
        });
    }

    private void OnSeparationCompleted(string songId, string modelId, string flacPath)
    {
        if (closed) return;
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (closed) return;
            RefreshSettingsCacheAndModelUi();
            SeparationStateChanged?.Invoke(songId);

            if (singing is not null
                && singing.WaitingForSeparation
                && singing.CurrentSong is { } waitingSong
                && string.Equals(waitingSong.Id, songId, StringComparison.Ordinal))
            {
                SeparationWaitStatus nextStatus = SingingSeparationWaitPolicy.ResolveTransitionOnCompleted(singingVisible);
                if (nextStatus == SeparationWaitStatus.Starting)
                {
                    forceAccompanimentSongId = waitingSong.Id;
                    sessionPreferAccompaniment = true;
                    await singing.ResumeFromSeparationWaitAsync(keepStartingOverlay: true);
                }
                else
                {
                    separationReadyBannerSongId = waitingSong.Id;
                    separationReadyBannerDismissed = false;
                    singing.MarkSeparationWaitReadyWhileBrowsing(waitingSong.Id);
                }
                MaybeScheduleQueuePreSeparation();
                return;
            }

            if (singing is not null && singing.Ready && singing.CurrentSong is { } active
                && string.Equals(active.Id, songId, StringComparison.Ordinal)
                && !singing.Playback.IsUsingCompatibilityFallback)
            {
                SongDetails details = viewModel.GetSongDetails(active.Id);
                SongAudioPreferences audio = details.Audio ?? new();
                var job = separationCoordinator?.GetJobState(active.Id);
                bool wasManualRequest = job is { IsPreSeparation: false };
                bool wasAutoFadeFromWait = string.Equals(autoFadeInAfterOriginalWaitSongId, active.Id, StringComparison.Ordinal);
                if (wasAutoFadeFromWait) autoFadeInAfterOriginalWaitSongId = null;
                bool manualLocalExists = !string.IsNullOrWhiteSpace(audio.ManualInstrumentalPath) && File.Exists(audio.ManualInstrumentalPath);

                if (!manualLocalExists && (wasManualRequest || wasAutoFadeFromWait || singing.Playback.AccompanimentMode != AccompanimentMode.Original || sessionPreferAccompaniment || audio.RememberedAccompanimentOn == true))
                {
                    AccompanimentMode targetMode = audio.PreferredAccompanimentTier is AccompanimentMode.GuideVocal25
                        ? AccompanimentMode.GuideVocal25
                        : AccompanimentMode.Accompaniment;
                    sessionPreferAccompaniment = true;

                    var (_, _, _, origTrack, _, _) = ResolveSongAudioResources(active, audio);
                    singing.Playback.SetAudioConfiguration(
                        trackIndex: origTrack >= 0 ? origTrack : null,
                        channelMode: StereoChannelMode.Stereo,
                        accompanimentMode: targetMode,
                        externalInstrumentalPath: flacPath,
                        updateExternalPath: true,
                        isAiSyncedBlend: true,
                        slowAutoFadeIn: true);

                    if (!viewModel.ReadOnly)
                    {
                        await viewModel.SaveSongAudioPreferencesAsync(active.Id, prev => prev with
                        {
                            PreferredSource = AccompanimentSourceKind.AiCache,
                            RememberedAccompanimentOn = true,
                            PreferredAccompanimentTier = targetMode
                        });
                    }
                }
            }

            UpdateSingingAudioDrawer();
            MaybeScheduleQueuePreSeparation();
        });
    }

    private void OnSeparationCacheChanged()
    {
        if (closed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closed) return;
            RefreshSettingsCacheAndModelUi();
            RefreshModelManagerUi();
            UpdateSingingAudioDrawer();
            SeparationStateChanged?.Invoke(null);
        });
    }

    private void ApplySeparationSettingsToUi()
    {
        if (separationCoordinator is null) return;
        syncingSeparationSettings = true;
        try
        {
            string modelId = separationCoordinator.SelectedModelId;
            foreach (ComboBoxItem item in SettingsSeparationModelCombo.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Tag as string, modelId, StringComparison.OrdinalIgnoreCase))
                {
                    SettingsSeparationModelCombo.SelectedItem = item;
                    break;
                }
            }

            SettingsAutoPreSeparateSwitch.IsOn = separationCoordinator.AutoPreSeparateNextSong;

            string policyTag = SeparationPlaybackPolicies.ToStorageName(separationCoordinator.PlaybackPolicy);
            foreach (ComboBoxItem item in SettingsSeparationPlaybackPolicyCombo.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Tag as string, policyTag, StringComparison.OrdinalIgnoreCase))
                {
                    SettingsSeparationPlaybackPolicyCombo.SelectedItem = item;
                    break;
                }
            }
            UpdateSeparationPolicyHintText(separationCoordinator.PlaybackPolicy);

            string limitTag = separationCoordinator.CacheLimitGb.ToString();
            foreach (ComboBoxItem item in SettingsSeparatedCacheLimitCombo.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Tag as string, limitTag, StringComparison.Ordinal))
                {
                    SettingsSeparatedCacheLimitCombo.SelectedItem = item;
                    break;
                }
            }

            string artLimitTag = artworkCacheLimitMb.ToString();
            foreach (ComboBoxItem item in SettingsArtworkCacheLimitCombo.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Tag as string, artLimitTag, StringComparison.Ordinal))
                {
                    SettingsArtworkCacheLimitCombo.SelectedItem = item;
                    break;
                }
            }
        }
        finally
        {
            syncingSeparationSettings = false;
        }
    }

    private async void RefreshSettingsCacheAndModelUi()
    {
        if (closed || separationCoordinator is null) return;
        var (modelId, shortLabel, sizeMb, downloaded, modelsDir) = GetSeparationModelSnapshot();
        string cacheDir = separationCoordinator.CacheDirectory;
        bool isCustom = AppStoragePaths.IsCustomSeparatedCacheDirectory(customSeparatedCacheDirectory);

        SettingsSeparationModelHintText.Text = downloaded
            ? $"已就绪：{shortLabel}（约 {sizeMb:F1} MB，本地 SHA-256 校验通过）"
            : $"未下载：{shortLabel}（约 {sizeMb:F1} MB，可在首页「AI 伴奏」或「管理 AI 模型」随时下载，或在分离时按需下载）";
        SettingsSeparationGpuText.Text = $"推理后端：{lastDetectedGpuLabel}";
        SettingsModelsPathText.Text = $"模型固定路径（C 盘防误删）：{modelsDir}";
        SettingsSeparatedCachePathText.Text = cacheDir;
        SettingsCustomCacheNotice.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
        SettingsResetCacheLocationButton.IsEnabled = !cacheMigrationBusy && isCustom;
        SettingsChangeCacheLocationButton.IsEnabled = !cacheMigrationBusy;
        SettingsClearSeparatedCacheButton.IsEnabled = !cacheMigrationBusy;

        var coord = separationCoordinator;
        var (sepBytes, sepCount, artBytes, artCount) = await Task.Run(() =>
        {
            var sep = coord.GetCacheUsageStats();
            var art = artworkCache.GetUsageStats();
            return (sep.TotalBytes, sep.FileCount, art.TotalBytes, art.FileCount);
        });
        if (closed) return;

        SettingsSeparatedCacheUsageText.Text = $"已缓存 {sepCount} 首无损伴奏 · 共 {FormatByteSize(sepBytes)}";
        SettingsArtworkCacheUsageText.Text = $"已缓存 {artCount} 个封面与缩略图 · 共 {FormatByteSize(artBytes)}";
    }

    private static string FormatByteSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    private void OnSettingsManageModelsClicked(object sender, RoutedEventArgs e)
    {
        if (closed) return;
        NavigateToModelManager();
    }

    private void OnSettingsSeparationModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || syncingSeparationSettings || separationCoordinator is null) return;
        if (SettingsSeparationModelCombo.SelectedItem is not ComboBoxItem { Tag: string modelId }) return;
        SelectSeparationModel(modelId);
    }

    private void OnSettingsAutoPreSeparateToggled(object sender, RoutedEventArgs e)
    {
        if (!ready || syncingSeparationSettings || separationCoordinator is null) return;
        SetAutoPreSeparateNextSong(SettingsAutoPreSeparateSwitch.IsOn);
    }

    private void OnSettingsSeparationPlaybackPolicyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || syncingSeparationSettings || separationCoordinator is null) return;
        if (SettingsSeparationPlaybackPolicyCombo.SelectedItem is not ComboBoxItem { Tag: string policyTag }) return;
        var policy = SeparationPlaybackPolicies.Parse(policyTag);
        separationCoordinator.PlaybackPolicy = policy;
        UpdateSeparationPolicyHintText(policy);
        SavePreferences();
    }

    private void UpdateSeparationPolicyHintText(SeparationPlaybackPolicy policy)
    {
        SettingsSeparationPolicyHintText.Text = policy switch
        {
            SeparationPlaybackPolicy.AlwaysGpu => "切换即时生效：在独立低优先子进程中持续启用 GPU（DirectML）全速分离；如遇到个别 USB 声卡/主板偶发杂音，可切至下方两档。",
            SeparationPlaybackPolicy.YieldGpu => "切换即时生效：前台播放或开耳返时避让显卡改用低载 CPU，停播 3 秒后自动回切全速 GPU。",
            SeparationPlaybackPolicy.PauseDuringPlayback => "切换即时生效：前台播放或开耳返期间暂停分离推进（0% CPU/GPU），停播 3 秒后从断点自动续跑。",
            _ => ""
        };
    }

    private async void OnSettingsSeparatedCacheLimitChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || syncingSeparationSettings || separationCoordinator is null) return;
        if (SettingsSeparatedCacheLimitCombo.SelectedItem is not ComboBoxItem { Tag: string tag }
            || !int.TryParse(tag, out int limitGb))
            return;

        string? protectedPath = singing.Playback.AiBlendInstrumentalPath;
        var coord = separationCoordinator;
        await Task.Run(() => coord.ApplyCacheLimit(limitGb, protectedPath));
        if (closed) return;
        RefreshSettingsCacheAndModelUi();
        SavePreferences();
    }

    private void ShowSettingsCacheNotice(InfoBarSeverity severity, string message)
    {
        if (closed) return;
        SettingsCacheNoticeBar.Severity = severity;
        SettingsCacheNoticeBar.Message = message;
        SettingsCacheNoticeBar.IsOpen = !string.IsNullOrWhiteSpace(message);
    }

    private async void OnSettingsChangeCacheLocationClicked(object sender, RoutedEventArgs e)
    {
        if (closed || cacheMigrationBusy || separationCoordinator is null) return;
        try
        {
            var picker = new FolderPicker(AppWindow.Id) { CommitButtonText = "迁移至此处" };
            var picked = await picker.PickSingleFolderAsync();
            if (closed || picked is null || string.IsNullOrWhiteSpace(picked.Path)) return;

            await MigrateSeparatedCacheLocationAsync(picked.Path, isResetToDefault: false);
        }
        catch (Exception ex)
        {
            if (closed) return;
            string msg = $"无法打开文件夹选择器或切换缓存目录：{ex.Message}";
            ShowSettingsCacheNotice(InfoBarSeverity.Warning, msg);
            viewModel.ReportProblem(msg);
        }
    }

    private async void OnSettingsResetCacheLocationClicked(object sender, RoutedEventArgs e)
    {
        if (closed || cacheMigrationBusy || separationCoordinator is null) return;
        try
        {
            string defaultDir = AppStoragePaths.GetDefaultSeparatedCacheDirectory();
            await MigrateSeparatedCacheLocationAsync(defaultDir, isResetToDefault: true);
        }
        catch (Exception ex)
        {
            if (closed) return;
            string msg = $"无法恢复默认缓存目录：{ex.Message}";
            ShowSettingsCacheNotice(InfoBarSeverity.Warning, msg);
            viewModel.ReportProblem(msg);
        }
    }

    private async Task MigrateSeparatedCacheLocationAsync(string destinationDir, bool isResetToDefault)
    {
        if (closed || cacheMigrationBusy || separationCoordinator is null) return;

        SettingsCacheNoticeBar.IsOpen = false;
        string targetNormalized = SeparatedCacheStore.NormalizeDirectoryPath(destinationDir);
        string currentNormalized = SeparatedCacheStore.NormalizeDirectoryPath(separationCoordinator.CacheDirectory);
        if (string.Equals(targetNormalized, currentNormalized, StringComparison.OrdinalIgnoreCase))
        {
            const string msg = "目标目录与当前伴奏缓存目录相同，无需更改。";
            ShowSettingsCacheNotice(InfoBarSeverity.Informational, msg);
            return;
        }
        if (SeparatedCacheStore.PathsOverlap(currentNormalized, targetNormalized))
        {
            const string msg = "新缓存目录不能与原目录互相包含，请选择独立文件夹。";
            ShowSettingsCacheNotice(InfoBarSeverity.Warning, msg);
            return;
        }

        string? overlappingLib = SeparatedCacheStore.FindOverlappingLibraryDirectory(targetNormalized, viewModel.Library.Directories);
        if (overlappingLib is not null)
        {
            string msg = $"伴奏缓存目录不能与曲库文件夹（{overlappingLib}）重合或互相包含，请选择独立文件夹。";
            ShowSettingsCacheNotice(InfoBarSeverity.Warning, msg);
            return;
        }

        if (!isResetToDefault && Root.XamlRoot is not null)
        {
            int unrelatedFlacs = SeparatedCacheStore.CountUnrelatedFlacFiles(targetNormalized);
            if (unrelatedFlacs > 0)
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = Root.XamlRoot,
                    Title = "目标文件夹内已有其他 FLAC 文件",
                    Content = $"目标文件夹中已存在 {unrelatedFlacs} 个非 Vesper 伴奏缓存的 .flac 文件。\nVesper 只会管理自身生成的伴奏缓存文件，建议选择空文件夹或专用目录。",
                    PrimaryButtonText = "仍要迁移",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed || cacheMigrationBusy || separationCoordinator is null)
                    return;
            }
        }

        cacheMigrationBusy = true;
        cacheMigrationProgress = new CacheMigrationProgress(0, 0, 0, 0, "正在校验磁盘空间并准备迁移…");
        activityHistory.RemoveById(CacheMigrationTaskId);
        SettingsCacheMigrationPanel.Visibility = Visibility.Visible;
        SettingsCacheMigrationBar.IsIndeterminate = true;
        SettingsCacheMigrationText.Text = "正在校验磁盘空间并准备迁移…";
        RefreshSettingsCacheAndModelUi();
        RefreshBackgroundActivity();

        try
        {
            string? oldActiveAiPath = singing.Playback.IsAiBlendActive ? singing.Playback.AiBlendInstrumentalPath : null;
            var progress = new Progress<CacheMigrationProgress>(p =>
            {
                if (closed) return;
                cacheMigrationProgress = p;
                if (p.TotalFiles > 0)
                {
                    SettingsCacheMigrationBar.IsIndeterminate = false;
                    SettingsCacheMigrationBar.Value = Math.Clamp(p.CompletedFiles * 100.0 / p.TotalFiles, 0, 100);
                }
                else
                {
                    SettingsCacheMigrationBar.IsIndeterminate = true;
                }
                SettingsCacheMigrationText.Text = p.StatusText;
                RefreshBackgroundActivity();
            });

            var result = await separationCoordinator.MigrateCacheDirectoryAsync(targetNormalized, progress);
            if (closed) return;

            if (!result.Succeeded)
            {
                string err = result.ErrorMessage ?? "缓存迁移失败。";
                RecordCacheMigrationActivity(false, err);
                ShowSettingsCacheNotice(InfoBarSeverity.Warning, err);
                viewModel.ReportProblem(err);
                return;
            }

            if (!string.IsNullOrWhiteSpace(oldActiveAiPath) && singing.Playback.IsAiBlendActive)
            {
                string reboundPath = Path.Combine(targetNormalized, Path.GetFileName(oldActiveAiPath));
                if (File.Exists(reboundPath))
                    singing.Playback.RebindAiBlendPath(reboundPath);
            }

            if (result.DeferredOldFiles.Count > 0)
            {
                var deferred = result.DeferredOldFiles.ToArray();
                _ = Task.Run(async () =>
                {
                    await Task.Delay(500);
                    foreach (string oldPath in deferred)
                    {
                        try { if (File.Exists(oldPath)) File.Delete(oldPath); }
                        catch { /* Best effort cleanup once playback unlocks old handle. */ }
                    }
                });
            }

            customSeparatedCacheDirectory = isResetToDefault ? "" : targetNormalized;
            SavePreferences();
            RefreshSettingsCacheAndModelUi();
            UpdateSingingAudioDrawer();
            SeparationStateChanged?.Invoke(null);
            string successMsg = result.MigratedFiles > 0
                ? $"已将 {result.MigratedFiles} 个伴奏缓存迁移至：{targetNormalized}"
                : $"已将伴奏缓存目录切换至：{targetNormalized}";
            RecordCacheMigrationActivity(true, result.MigratedFiles > 0 ? $"已迁移 {result.MigratedFiles} 个伴奏缓存" : "已切换伴奏缓存目录");
            ShowSettingsCacheNotice(InfoBarSeverity.Success, successMsg);
        }
        finally
        {
            cacheMigrationBusy = false;
            cacheMigrationProgress = null;
            if (!closed)
            {
                SettingsCacheMigrationBar.IsIndeterminate = false;
                SettingsCacheMigrationPanel.Visibility = Visibility.Collapsed;
                RefreshSettingsCacheAndModelUi();
                RefreshBackgroundActivity();
            }
        }
    }

    private async void OnSettingsClearSeparatedCacheClicked(object sender, RoutedEventArgs e)
    {
        if (closed || cacheMigrationBusy || separationCoordinator is null || Root.XamlRoot is null) return;
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "清空 AI 伴奏缓存？",
            Content = "将删除所有已生成的无损 FLAC 伴奏缓存文件（正在演唱且使用 AI 伴奏的曲目将自动跳过）；本地歌曲原文件与已下载的 AI 模型不受影响。",
            PrimaryButtonText = "清空缓存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed) return;

        string? protectedPath = singing.Playback.AiBlendInstrumentalPath;
        var coord = separationCoordinator;
        await Task.Run(() => coord.ClearCache(protectedPath));
        if (closed) return;
        RefreshSettingsCacheAndModelUi();
        UpdateSingingAudioDrawer();
        SeparationStateChanged?.Invoke(null);
    }

    private async void OnSettingsArtworkCacheLimitChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || syncingSeparationSettings) return;
        if (SettingsArtworkCacheLimitCombo.SelectedItem is not ComboBoxItem { Tag: string tag }
            || !int.TryParse(tag, out int limitMb))
            return;

        artworkCacheLimitMb = SeparationCacheLimits.NormalizeArtworkLimitMb(limitMb);
        long maxBytes = SeparationCacheLimits.ArtworkLimitMbToBytes(artworkCacheLimitMb);
        if (maxBytes > 0)
            await Task.Run(() => artworkCache.EnforceLruLimit(maxBytes));
        if (closed) return;
        RefreshSettingsCacheAndModelUi();
        SavePreferences();
    }

    private async void OnSettingsClearArtworkCacheClicked(object sender, RoutedEventArgs e)
    {
        if (closed || Root.XamlRoot is null) return;
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "清空封面磁盘缓存？",
            Content = "将删除本地缓存的专辑封面与 128px 缩略图；曲库浏览时会自动按需重新生成或拉取。",
            PrimaryButtonText = "清空封面缓存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed) return;

        await Task.Run(() => artworkCache.ClearAll());
        if (closed) return;

        sharedThumbnailLru.Clear();
        sharedThumbnailMap.Clear();
        RefreshSettingsCacheAndModelUi();
    }
}
