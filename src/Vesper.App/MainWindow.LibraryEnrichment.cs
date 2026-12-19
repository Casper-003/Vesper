using Microsoft.UI.Xaml;
using Vesper.Core;

namespace Vesper.App;

public sealed partial class MainWindow
{
    internal const string OfflineModeBlockedMessage = "当前处于离线模式，请先在设置中关闭离线模式";

    private LibraryEnrichmentController? libraryEnrichment;
    private volatile bool offlineMode;
    private volatile bool preferOnlineArtworkOverLocal;
    private readonly object onlineCancellationGate = new();
    private CancellationTokenSource onlineNetworkCancellation = new();

    internal bool IsOfflineMode => offlineMode;
    internal bool IsPreferOnlineArtworkOverLocal => preferOnlineArtworkOverLocal;
    internal event Action<bool>? OfflineModeChanged;

    internal void ReportOfflineModeBlocked() => viewModel.ReportNotice(OfflineModeBlockedMessage);

    private CancellationTokenSource CreateOnlineLinkedCancellation(CancellationToken token = default)
    {
        lock (onlineCancellationGate)
        {
            CancellationToken onlineToken = onlineNetworkCancellation.Token;
            return token.CanBeCanceled && token != metadataCancellation.Token
                ? CancellationTokenSource.CreateLinkedTokenSource(metadataCancellation.Token, onlineToken, token)
                : CancellationTokenSource.CreateLinkedTokenSource(metadataCancellation.Token, onlineToken);
        }
    }

    private void InitializeB1Preferences(ShellPreferences preferences)
    {
        offlineMode = preferences.OfflineMode;
        preferOnlineArtworkOverLocal = preferences.PreferOnlineArtworkOverLocal;
        OfflineModeSwitch.IsOn = offlineMode;
        PreferOnlineArtworkSwitch.IsOn = preferOnlineArtworkOverLocal;
        if (offlineMode)
        {
            CancellationTokenSource toCancel;
            lock (onlineCancellationGate) toCancel = onlineNetworkCancellation;
            toCancel.Cancel();
        }
    }

    private void OnOfflineModeChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || closed) return;
        SetOfflineMode(OfflineModeSwitch.IsOn);
        SavePreferences();
    }

    private void SetOfflineMode(bool offline)
    {
        if (offlineMode == offline) return;
        offlineMode = offline;

        CancellationTokenSource? toCancel = null;
        lock (onlineCancellationGate)
        {
            if (offline)
            {
                toCancel = onlineNetworkCancellation;
            }
            else
            {
                // Replace with a fresh plain CTS; leave the old timer-less CTS undisposed so any
                // in-flight CreateLinkedTokenSource or callback can never hit ObjectDisposedException.
                onlineNetworkCancellation = new CancellationTokenSource();
            }
        }
        toCancel?.Cancel();

        if (offline)
        {
            libraryEnrichment?.SetOfflineMode(true);
            CancelOnlineListCoverLoads();
        }
        else
        {
            ClearArtworkRetryCooldowns();
            libraryEnrichment?.SetOfflineMode(false);
            ScheduleViewportArtworkSweep();
            RequestEntityRefresh(artistAssetsChanged: true);
            if ((ContentFrame.Content as ShellPage)?.PageKey is { } pageKey
                && pageContent.GetValueOrDefault(pageKey) is SongDetailsView detailsView
                && detailsView.DataContext is LibrarySongItem currentSong)
            {
                _ = LoadDetailsAsync(currentSong);
            }
        }

        OfflineModeChanged?.Invoke(offline);
        RefreshSettingsHeroSummary();
    }

    private void OnPreferOnlineArtworkChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || closed) return;
        bool next = PreferOnlineArtworkSwitch.IsOn;
        if (preferOnlineArtworkOverLocal == next) return;
        preferOnlineArtworkOverLocal = next;
        SavePreferences();
        RefreshArtworkForLocalPriorityToggle();
    }

    private void StartLibraryEnrichment()
    {
        if (closed || libraryEnrichment is not null || viewModel.ReadOnly) return;
        if (!offlineMode)
        {
            lock (onlineCancellationGate)
            {
                if (onlineNetworkCancellation.IsCancellationRequested)
                    onlineNetworkCancellation = new CancellationTokenSource();
            }
        }
        _ = AutomaticLookup;
        artistProfileClient = new(lookupHttp, SongLookup);
        // M09 O0.4: 默认暂停后台整库 B 站 MV 爬虫（仅产外链且当前无法在应用内播放），保留代码待后续启用。
        // M02 策略 C：后台静默预热采用低并发（2 路）并在前台活跃时主动让路。
        libraryEnrichment = new(viewModel, ReadBackgroundLocalMetadataAsync, LookupBackgroundMetadataAsync, DispatchEnrichmentAsync,
            synchronizeAssets: SynchronizeLibraryAssetsAsync, onlineConcurrency: 2,
            synchronizeVideo: null, initialOfflineMode: offlineMode);
        libraryEnrichment.StateChanged += OnLibraryEnrichmentStateChanged;
        libraryEnrichment.Start();
    }

    private Task DispatchEnrichmentAsync(Func<Task> action)
    {
        if (closed) return Task.FromCanceled(new CancellationToken(true));
        if (DispatcherQueue.HasThreadAccess) return action();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            try
            {
                if (closed) completion.TrySetCanceled();
                else { await action(); completion.TrySetResult(); }
            }
            catch (OperationCanceledException) { completion.TrySetCanceled(); }
            catch (Exception ex) { completion.TrySetException(ex); }
        })) completion.TrySetCanceled();
        return completion.Task;
    }

    private async Task<LibraryMetadataRead?> ReadBackgroundLocalMetadataAsync(Song song, CancellationToken token)
    {
        // Share the bounded disk-read slots with visible rows; never require a row container.
        await metadataSlots.WaitAsync(token);
        try
        {
            var read = await Task.Run(() => ReadFileMetadataAsync(song, token), token);
            token.ThrowIfCancellationRequested();
            if (read.Path is null) return null;
            if (!IsVideoFile(read.Path))
            {
                try
                {
                    string? thumbPath = await EnsureLocalEmbeddedThumbnailAsync(read.Path, token).ConfigureAwait(false);
                    if (thumbPath is not null)
                    {
                        _ = DispatchEnrichmentAsync(() =>
                        {
                            if (!closed) QueueVisibleArtworkForSong(song.Id);
                            return Task.CompletedTask;
                        });
                    }
                }
                catch (Exception) when (!token.IsCancellationRequested) { }
            }
            if (read.Metadata is not null) return new(read.Path, read.Metadata, read.Resolution);
            // Some media have no Windows property handler. A readable file can
            // still be identified from its filename; do not trap it in the local lane.
            try
            {
                await using var probe = new FileStream(read.Path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous);
                await probe.ReadAtLeastAsync(new byte[1], 1, throwOnEndOfStream: false, cancellationToken: token);
                return new(read.Path, new SongMetadata(), read.Resolution);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }
        finally { metadataSlots.Release(); }
    }

    private async Task<SongLookupResult> LookupBackgroundMetadataAsync(SongLookupInput input, CancellationToken token)
    {
        if (IsOfflineMode) throw new OperationCanceledException(token);
        using var onlineLink = CreateOnlineLinkedCancellation(token);
        var linkedToken = onlineLink.Token;

        // Tier 2 silent prewarm yields immediately whenever Tier 1 foreground tasks are active.
        await foregroundPriorityGate.WaitForForegroundIdleAsync(linkedToken, TimeSpan.FromMilliseconds(120)).ConfigureAwait(false);
        await backgroundLookupSlots.WaitAsync(linkedToken).ConfigureAwait(false);
        try
        {
            if (IsOfflineMode) throw new OperationCanceledException(linkedToken);
            await foregroundPriorityGate.WaitForForegroundIdleAsync(linkedToken, TimeSpan.FromMilliseconds(80)).ConfigureAwait(false);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(linkedToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(45));
            try { return await AutomaticLookup.LookupAsync(input, deadline.Token); }
            catch (OperationCanceledException) when (!linkedToken.IsCancellationRequested && !IsOfflineMode)
            { return new(null, null, LookupOutcome.Unavailable, LookupOutcome.Unavailable); }
        }
        finally { backgroundLookupSlots.Release(); }
    }

    private int enrichmentStatusPending;
    private void OnLibraryEnrichmentStateChanged(object? sender, EventArgs args)
    {
        if (Interlocked.Exchange(ref enrichmentStatusPending, 1) != 0) return;
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            Interlocked.Exchange(ref enrichmentStatusPending, 0);
            if (closed || libraryEnrichment is null) return;
            var state = libraryEnrichment.State;
            // M01 B1: 常态后台联网预热与静默补图不进入左下角活动圆环，仅批量本地文件标签读取显式展示。
            viewModel.SetEnrichmentActivity(state.IsExplicitLocalBusy, state.LocalLabel, state.LocalTooltip);
        })) Interlocked.Exchange(ref enrichmentStatusPending, 0);
    }

    private void CloseLibraryEnrichment()
    {
        CancellationTokenSource toCancel;
        lock (onlineCancellationGate) toCancel = onlineNetworkCancellation;
        toCancel.Cancel();
        if (libraryEnrichment is null) return;
        libraryEnrichment.StateChanged -= OnLibraryEnrichmentStateChanged;
        libraryEnrichment.Dispose();
        libraryEnrichment = null;
        viewModel.SetEnrichmentActivity(false, "", "");
    }
}
