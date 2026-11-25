namespace Vesper.App;

public sealed partial class MainWindow
{
    private void InitializeHome(ShellPreferences preferences)
    {
        HomeSections.ApplyCardOrder(preferences.HomeBentoOrder);
        HomeSections.Bind(monitoring);
        HomeSections.StartSingingRequested += OnEnterSinging;
        HomeSections.LayoutOrderChanged += OnHomeLayoutOrderChanged;
        HomePage.Loaded += (_, _) => UpdateHomeConsoleActiveState();
        HomePage.Unloaded += (_, _) => UpdateHomeConsoleActiveState();
        Closed += (_, _) =>
        {
            HomeSections.StartSingingRequested -= OnEnterSinging;
            HomeSections.LayoutOrderChanged -= OnHomeLayoutOrderChanged;
            HomeSections.SetActive(false);
            HomeSections.Unbind();
        };
        UpdateHomeConsoleActiveState();
    }

    private void OnHomeLayoutOrderChanged()
    {
        if (ready && !closed) SavePreferences();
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
