using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Vesper.Core;
using Windows.Foundation;
using Windows.Services.Store;

namespace Vesper.App;

internal sealed class WindowsStorePackageUpdateClient : IStorePackageUpdateClient
{
    private readonly DispatcherQueue dispatcher;
    private readonly Func<nint> hwndProvider;

    // UI-thread-owned StoreContext and cached update list.
    private StoreContext? storeContext;
    private nint initializedHwnd;
    private IReadOnlyList<StorePackageUpdate>? cachedUpdates;

    public WindowsStorePackageUpdateClient(DispatcherQueue dispatcher, Func<nint> hwndProvider)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(hwndProvider);
        this.dispatcher = dispatcher;
        this.hwndProvider = hwndProvider;
    }

    public Task<StorePackageUpdateCheckSnapshot> QueryUpdatesAsync(CancellationToken ct = default)
    {
        return RunOnUiThreadAsync(async () =>
        {
            var context = GetOrInitializeContextOnUiThread();
            var op = context.GetAppAndOptionalStorePackageUpdatesAsync();
            using var reg = ct.Register(() =>
            {
                try { op.Cancel(); }
                catch { /* Best-effort cancellation. */ }
            });

            IReadOnlyList<StorePackageUpdate> updates;
            try
            {
                updates = await op.AsTask();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }

            cachedUpdates = updates;
            bool hasMandatory = false;
            for (int i = 0; i < updates.Count; i++)
            {
                if (updates[i].Mandatory)
                {
                    hasMandatory = true;
                    break;
                }
            }

            return new StorePackageUpdateCheckSnapshot(updates.Count, hasMandatory);
        }, ct);
    }

    public Task<StorePackageUpdateOperationResult> DownloadUpdatesAsync(
        IProgress<StorePackageUpdateProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        return RunOnUiThreadAsync(async () =>
        {
            var context = GetOrInitializeContextOnUiThread();
            var updates = await EnsureUpdatesOnUiThreadAsync(context, ct);
            if (updates.Count == 0)
                return new StorePackageUpdateOperationResult(StorePackageUpdateOperationState.Completed);

            var op = context.CanSilentlyDownloadStorePackageUpdates
                ? context.TrySilentDownloadStorePackageUpdatesAsync(updates)
                : context.RequestDownloadStorePackageUpdatesAsync(updates);

            return await AwaitStoreOperationAsync(op, progress, ct);
        }, ct);
    }

    public Task<StorePackageUpdateOperationResult> InstallDownloadedUpdatesAsync(
        IProgress<StorePackageUpdateProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        return RunOnUiThreadAsync(async () =>
        {
            var context = GetOrInitializeContextOnUiThread();
            var updates = await EnsureUpdatesOnUiThreadAsync(context, ct);
            if (updates.Count == 0)
                return new StorePackageUpdateOperationResult(StorePackageUpdateOperationState.Completed);

            var op = context.CanSilentlyDownloadStorePackageUpdates
                ? context.TrySilentDownloadAndInstallStorePackageUpdatesAsync(updates)
                : context.RequestDownloadAndInstallStorePackageUpdatesAsync(updates);

            return await AwaitStoreOperationAsync(op, progress, ct);
        }, ct);
    }

    private StoreContext GetOrInitializeContextOnUiThread()
    {
        nint hwnd = hwndProvider();
        if (hwnd == 0)
            throw new InvalidOperationException("主窗口句柄尚未就绪。");

        if (storeContext is null || initializedHwnd != hwnd)
        {
            var context = StoreContext.GetDefault();
            WinRT.Interop.InitializeWithWindow.Initialize(context, hwnd);
            storeContext = context;
            initializedHwnd = hwnd;
        }

        return storeContext;
    }

    private async Task<IReadOnlyList<StorePackageUpdate>> EnsureUpdatesOnUiThreadAsync(
        StoreContext context,
        CancellationToken ct)
    {
        if (cachedUpdates is { Count: > 0 } existing)
            return existing;

        var op = context.GetAppAndOptionalStorePackageUpdatesAsync();
        using var reg = ct.Register(() =>
        {
            try { op.Cancel(); }
            catch { /* Best-effort cancellation. */ }
        });

        try
        {
            cachedUpdates = await op.AsTask();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }

        return cachedUpdates;
    }

    private static async Task<StorePackageUpdateOperationResult> AwaitStoreOperationAsync(
        IAsyncOperationWithProgress<StorePackageUpdateResult, StorePackageUpdateStatus> op,
        IProgress<StorePackageUpdateProgressSnapshot>? progress,
        CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        long lastReportMs = -1000;
        StorePackageUpdateState? lastState = null;

        op.Progress = (_, status) =>
        {
            if (progress is null) return;
            long nowMs = clock.ElapsedMilliseconds;
            bool stateChanged = lastState != status.PackageUpdateState;
            if (!stateChanged && nowMs - lastReportMs < 80)
                return;

            lastReportMs = nowMs;
            lastState = status.PackageUpdateState;
            progress.Report(new StorePackageUpdateProgressSnapshot(
                State: MapState(status.PackageUpdateState),
                TotalDownloadProgress: status.TotalDownloadProgress,
                PackageBytesDownloaded: status.PackageBytesDownloaded,
                PackageDownloadSizeInBytes: status.PackageDownloadSizeInBytes));
        };

        using var reg = ct.Register(() =>
        {
            try { op.Cancel(); }
            catch { /* Best-effort cancellation. */ }
        });

        StorePackageUpdateResult result;
        try
        {
            result = await op.AsTask();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }

        var (extendedHr, extendedMsg) = ExtractFirstExtendedError(result);
        return new StorePackageUpdateOperationResult(
            OverallState: MapState(result.OverallState),
            ExtendedErrorHResult: extendedHr,
            ErrorMessage: extendedMsg);
    }

    private static (int HResult, string? Message) ExtractFirstExtendedError(StorePackageUpdateResult result)
    {
        try
        {
            var items = result.StoreQueueItems;
            if (items is null)
                return (0, null);

            for (int i = 0; i < items.Count; i++)
            {
                var status = items[i].GetCurrentStatus();
                if (status?.ExtendedError is { } ex && ex.HResult != 0)
                    return (ex.HResult, ex.Message);
            }
        }
        catch
        {
            // Ignore queue status inspection errors; OverallState remains authoritative.
        }

        return (0, null);
    }

    private static StorePackageUpdateOperationState MapState(StorePackageUpdateState state) => state switch
    {
        StorePackageUpdateState.Pending => StorePackageUpdateOperationState.Pending,
        StorePackageUpdateState.Downloading => StorePackageUpdateOperationState.Downloading,
        StorePackageUpdateState.Deploying => StorePackageUpdateOperationState.Deploying,
        StorePackageUpdateState.Completed => StorePackageUpdateOperationState.Completed,
        StorePackageUpdateState.Canceled => StorePackageUpdateOperationState.Canceled,
        StorePackageUpdateState.ErrorLowBattery => StorePackageUpdateOperationState.ErrorLowBattery,
        StorePackageUpdateState.ErrorWiFiRecommended => StorePackageUpdateOperationState.ErrorWiFiRecommended,
        StorePackageUpdateState.ErrorWiFiRequired => StorePackageUpdateOperationState.ErrorWiFiRequired,
        _ => StorePackageUpdateOperationState.OtherError
    };

    private async Task<T> RunOnUiThreadAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (dispatcher.HasThreadAccess)
            return await action();

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));

        bool enqueued = dispatcher.TryEnqueue(async () =>
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                return;
            }

            try
            {
                var value = await action();
                tcs.TrySetResult(value);
            }
            catch (OperationCanceledException ex)
            {
                tcs.TrySetCanceled(ex.CancellationToken.CanBeCanceled ? ex.CancellationToken : ct);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        if (!enqueued)
            throw new InvalidOperationException("无法在主界面线程调用 Microsoft Store 更新服务。");

        return await tcs.Task.ConfigureAwait(false);
    }
}
