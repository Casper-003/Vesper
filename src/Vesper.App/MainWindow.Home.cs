namespace Vesper.App;

public sealed partial class MainWindow
{
    private void InitializeHome(ShellPreferences preferences)
    {
        HomeSections.Bind(monitoring);
        HomeSections.StartSingingRequested += OnHomeStartSingingRequested;
        HomePage.Loaded += (_, _) => UpdateHomeConsoleActiveState();
        HomePage.Unloaded += (_, _) => UpdateHomeConsoleActiveState();
        Closed += (_, _) =>
        {
            HomeSections.StartSingingRequested -= OnHomeStartSingingRequested;
            HomeSections.SetActive(false);
            HomeSections.Unbind();
        };
        UpdateHomeConsoleActiveState();
    }

    private void OnHomeStartSingingRequested()
    {
        if (closed || singingExitPrompt || singingEntryRequested) return;
        if (!singing.Ready && !singing.Loading && viewModel.Queue.Pending.Count == 0)
        {
            NavigateShell(new ShellNavigationRequest("曲库", this));
            return;
        }
        OnEnterSinging();
    }

    private void UpdateHomeConsoleActiveState()
    {
        bool active = !closed
            && !IsIsolatedUiCheck()
            && !singingVisible
            && HomePage.IsLoaded
            && (ContentFrame.Content as ShellPage)?.PageKey == "首页";
        HomeSections.SetActive(active);
    }

    private static Task PrepareHomeResourcesAsync(CancellationToken token) => Task.CompletedTask;
}
