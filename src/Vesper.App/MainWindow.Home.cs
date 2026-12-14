using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.UI.Xaml;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private void InitializeHome(ShellPreferences preferences)
    {
        HomeSections.Bind(monitoring);
        HomeSections.StartSingingRequested += OnHomeStartSingingRequested;
        HomeSections.ToggleSingingPauseRequested += OnHomeToggleSingingPauseRequested;
        HomeSections.AudioDiagnosticsRequested += OnHomeAudioDiagnosticsRequested;
        HomeSections.AddFolderRequested += OnHomeAddFolderRequested;
        HomeSections.AiModelSelected += OnHomeAiModelSelected;
        HomeSections.AiModelDownloadRequested += OnHomeAiModelDownloadRequested;
        HomeSections.AiModelDownloadCancelRequested += OnHomeAiModelDownloadCancelRequested;
        HomeSections.ManageModelsRequested += OnHomeManageModelsRequested;
        HomeSections.AutoPreSeparateToggled += OnHomeAutoPreSeparateToggled;
        HomeSections.PreSeparateAllRequested += OnHomePreSeparateAllRequested;
        viewModel.PropertyChanged += OnHomeLibraryPropertyChanged;
        viewModel.Directories.CollectionChanged += OnHomeDirectoriesChanged;
        HomePage.Loaded += (_, _) =>
        {
            UpdateHomeConsoleActiveState();
            UpdateHomeEmptyLibraryGuide();
            RefreshHomeAiAccompanimentUi();
        };
        HomePage.Unloaded += (_, _) => UpdateHomeConsoleActiveState();
        Closed += (_, _) =>
        {
            HomeSections.StartSingingRequested -= OnHomeStartSingingRequested;
            HomeSections.ToggleSingingPauseRequested -= OnHomeToggleSingingPauseRequested;
            HomeSections.AudioDiagnosticsRequested -= OnHomeAudioDiagnosticsRequested;
            HomeSections.AddFolderRequested -= OnHomeAddFolderRequested;
            HomeSections.AiModelSelected -= OnHomeAiModelSelected;
            HomeSections.AiModelDownloadRequested -= OnHomeAiModelDownloadRequested;
            HomeSections.AiModelDownloadCancelRequested -= OnHomeAiModelDownloadCancelRequested;
            HomeSections.ManageModelsRequested -= OnHomeManageModelsRequested;
            HomeSections.AutoPreSeparateToggled -= OnHomeAutoPreSeparateToggled;
            HomeSections.PreSeparateAllRequested -= OnHomePreSeparateAllRequested;
            viewModel.PropertyChanged -= OnHomeLibraryPropertyChanged;
            viewModel.Directories.CollectionChanged -= OnHomeDirectoriesChanged;
            HomeSections.SetActive(false);
            HomeSections.Unbind();
        };
        UpdateHomeConsoleActiveState();
        UpdateHomeEmptyLibraryGuide();
        RefreshHomeAiAccompanimentUi();
    }

    private void OnHomeLibraryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (closed) return;
        if (e.PropertyName is nameof(MainViewModel.HasNoDirectories)
            or nameof(MainViewModel.CanManage)
            or nameof(MainViewModel.ReadOnly))
        {
            UpdateHomeEmptyLibraryGuide();
        }
    }

    private void OnHomeDirectoriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!closed) UpdateHomeEmptyLibraryGuide();
    }

    private void UpdateHomeEmptyLibraryGuide()
    {
        if (closed) return;
        bool showGuide = viewModel.HasNoDirectories && !viewModel.ReadOnly;
        HomeSections.SetEmptyLibraryGuide(showGuide, viewModel.CanManage);
    }

    private void OnHomeAddFolderRequested()
    {
        if (closed) return;
        OnAddFolder(HomeSections, new RoutedEventArgs());
    }

    private void OnHomeAiModelSelected(string modelId)
    {
        if (closed) return;
        SelectSeparationModel(modelId);
    }

    private void OnHomeAiModelDownloadRequested(string modelId)
    {
        if (closed) return;
        StartStandaloneModelDownload(modelId);
    }

    private void OnHomeAiModelDownloadCancelRequested(string modelId)
    {
        if (closed) return;
        CancelStandaloneModelDownload(modelId);
    }

    private void OnHomeManageModelsRequested()
    {
        if (closed) return;
        NavigateToModelManager();
    }

    private void OnHomeAutoPreSeparateToggled(bool enabled)
    {
        if (closed) return;
        SetAutoPreSeparateNextSong(enabled);
    }

    private void OnHomePreSeparateAllRequested()
    {
        if (closed) return;
        _ = PreSeparateAllPendingAsync();
    }

    private void OnHomeAudioDiagnosticsRequested()
    {
        if (closed) return;
        NavigateShell(new ShellNavigationRequest("设置", this));
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closed || !AudioDiagnosticsHeading.IsLoaded) return;
            AppearancePanel.UpdateLayout();
            double targetY = AudioDiagnosticsHeading.TransformToVisual(AppearanceContent).TransformPoint(default).Y;
            AppearancePanel.ChangeView(null, Math.Clamp(targetY - 12, 0, Math.Max(0, AppearancePanel.ScrollableHeight)), null, false);
        });
    }

    private void OnHomeStartSingingRequested()
    {
        if (closed || singingExitPrompt || singingEntryRequested) return;
        if (!singing.Ready && !singing.Loading && VisiblePendingCount == 0)
        {
            NavigateShell(new ShellNavigationRequest("曲库", this));
            return;
        }
        OnEnterSinging();
    }

    private void OnHomeToggleSingingPauseRequested() => OnSingingStagePauseTriggered();

    private void UpdateHomeConsoleActiveState()
    {
        bool active = !closed
            && !IsIsolatedUiCheck()
            && windowActive
            && !IsWindowMinimizedOrHidden
            && !singingVisible
            && HomePage.IsLoaded
            && (ContentFrame.Content as ShellPage)?.PageKey == "首页";
        HomeSections.SetActive(active);
        SyncQueueAvailabilityTimer();
    }
}
