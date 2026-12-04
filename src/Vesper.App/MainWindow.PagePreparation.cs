using Microsoft.UI.Xaml;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private readonly TaskCompletionSource libraryPrepared = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? startupHintCancellation;
    private long startupHintRevision;

    private static bool IsIsolatedUiCheck() => new[] { "VESPER_ARTWORK_CHECK_PATH", "VESPER_NAVIGATION_CHECK_PATH",
        "VESPER_SEARCH_CHECK_PATH", "VESPER_QUEUE_CHECK_PATH", "VESPER_RUNTIME_CHECK_PATH", "VESPER_COLOR_CHECK_PATH", "VESPER_CHROME_CHECK_PATH" }
        .Any(name => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)));

    private void BeginStartupLoadingHint()
    {
        EndStartupLoadingHint();
        long revision = ++startupHintRevision;
        startupHintCancellation = CancellationTokenSource.CreateLinkedTokenSource(metadataCancellation.Token);
        PageLoadingLabel.Text = "正在读取曲库…";
        PageLoadingBar.IsIndeterminate = true;
        PageLoadingCount.Text = "";
        PageLoadingCount.Visibility = Visibility.Collapsed;
        _ = RevealStartupLoadingHintAsync(revision, startupHintCancellation.Token);
    }

    private async Task RevealStartupLoadingHintAsync(long revision, CancellationToken token)
    {
        try
        {
            await Task.Delay(250, token);
            if (!closed && startupHintRevision == revision && !token.IsCancellationRequested)
                PageLoading.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException) { }
    }

    private void EndStartupLoadingHint()
    {
        startupHintRevision++;
        startupHintCancellation?.Cancel();
        startupHintCancellation?.Dispose();
        startupHintCancellation = null;
        PageLoading.Visibility = Visibility.Collapsed;
        ContentFrame.IsHitTestVisible = true;
    }
}
