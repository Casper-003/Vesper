using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private const float SettingsTabSlideDistance = 18f;

    private string activeSettingsTab = "General";
    private int activeSettingsTabIndex;
    private bool syncingSettingsTab;
    private int settingsTabTransitionRevision;

    internal string ActiveSettingsTabKey => activeSettingsTab;

    private static int GetSettingsTabIndex(string key) => key switch
    {
        "General" => 0,
        "Library" => 1,
        "Singing" => 2,
        "AudioAi" => 3,
        "Storage" => 4,
        "About" => 5,
        _ => 0
    };

    private static string NormalizeSettingsTabKey(string? key) => key switch
    {
        "Library" => "Library",
        "Singing" => "Singing",
        "AudioAi" => "AudioAi",
        "Storage" => "Storage",
        "About" => "About",
        _ => "General"
    };

    private SelectorBarItem ResolveSettingsTabItem(string key) => key switch
    {
        "Library" => SettingsTabLibrary,
        "Singing" => SettingsTabSinging,
        "AudioAi" => SettingsTabAudioAi,
        "Storage" => SettingsTabStorage,
        "About" => SettingsTabAbout,
        _ => SettingsTabGeneral
    };

    private FrameworkElement ResolveSettingsTabPanel(string key) => key switch
    {
        "Library" => SettingsPanelLibrary,
        "Singing" => SettingsPanelSinging,
        "AudioAi" => SettingsPanelAudioAi,
        "Storage" => SettingsPanelStorage,
        "About" => SettingsPanelAbout,
        _ => SettingsPanelGeneral
    };

    private void OnSettingsCategorySelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (closed || syncingSettingsTab) return;
        string key = NormalizeSettingsTabKey(sender.SelectedItem?.Tag as string);
        ApplySettingsTabSelection(key, animate: true);
    }

    internal void SelectSettingsTab(string tabKey, bool animate = false)
    {
        if (closed) return;
        string normalized = NormalizeSettingsTabKey(tabKey);
        var item = ResolveSettingsTabItem(normalized);
        if (!ReferenceEquals(SettingsCategoryBar.SelectedItem, item))
        {
            syncingSettingsTab = true;
            try
            {
                SettingsCategoryBar.SelectedItem = item;
            }
            finally
            {
                syncingSettingsTab = false;
            }
        }
        ApplySettingsTabSelection(normalized, animate);
    }

    private void ApplySettingsTabSelection(string key, bool animate)
    {
        if (SettingsPanelGeneral is null
            || SettingsPanelLibrary is null
            || SettingsPanelSinging is null
            || SettingsPanelAudioAi is null
            || SettingsPanelStorage is null
            || SettingsPanelAbout is null)
            return;

        string normalized = NormalizeSettingsTabKey(key);
        int previousIndex = activeSettingsTabIndex;
        int nextIndex = GetSettingsTabIndex(normalized);
        bool changed = !string.Equals(activeSettingsTab, normalized, StringComparison.Ordinal);

        if (changed && string.Equals(activeSettingsTab, "Singing", StringComparison.Ordinal))
            CancelSettingsShortcutCapture();

        activeSettingsTab = normalized;
        activeSettingsTabIndex = nextIndex;

        SettingsPanelGeneral.Visibility = normalized == "General" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelLibrary.Visibility = normalized == "Library" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelSinging.Visibility = normalized == "Singing" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelAudioAi.Visibility = normalized == "AudioAi" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelStorage.Visibility = normalized == "Storage" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelAbout.Visibility = normalized == "About" ? Visibility.Visible : Visibility.Collapsed;

        SettingsScrollViewer?.ChangeView(null, 0, null, disableAnimation: true);

        var targetPanel = ResolveSettingsTabPanel(normalized);
        if (animate && changed && ready && systemUi.AnimationsEnabled)
        {
            int dir = nextIndex >= previousIndex ? 1 : -1;
            AnimateSettingsTabPanel(targetPanel, dir);
        }
        else
        {
            ResetSettingsTabPanelVisual(targetPanel);
        }

        if (ready && !closed)
        {
            if (normalized == "AudioAi")
            {
                UpdateSettingsAudioDiagnostics();
                RefreshSettingsCacheAndModelUi();
            }
            else if (normalized == "Storage")
            {
                RefreshSettingsCacheAndModelUi();
            }
            else if (normalized == "About")
            {
                RefreshUpdateSettingsUi();
            }
        }
    }

    private static void ResetSettingsTabPanelVisual(FrameworkElement panel)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(panel, true);
        var visual = ElementCompositionPreview.GetElementVisual(panel);
        visual.StopAnimation("Translation.X");
        visual.StopAnimation("Opacity");
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        visual.Opacity = 1f;
    }

    private void AnimateSettingsTabPanel(FrameworkElement panel, int direction)
    {
        int revision = ++settingsTabTransitionRevision;
        ElementCompositionPreview.SetIsTranslationEnabled(panel, true);
        var visual = ElementCompositionPreview.GetElementVisual(panel);
        visual.StopAnimation("Translation.X");
        visual.StopAnimation("Opacity");
        visual.Properties.InsertVector3("Translation", new Vector3(direction * SettingsTabSlideDistance, 0f, 0f));
        visual.Opacity = 0f;

        var compositor = visual.Compositor;
        var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1.0f));

        var slide = compositor.CreateScalarKeyFrameAnimation();
        slide.InsertKeyFrame(0, direction * SettingsTabSlideDistance);
        slide.InsertKeyFrame(1, 0f, easing);
        slide.Duration = TimeSpan.FromMilliseconds(140);

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, 0f);
        fade.InsertKeyFrame(1, 1f, easing);
        fade.Duration = TimeSpan.FromMilliseconds(140);

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        visual.StartAnimation("Translation.X", slide);
        visual.StartAnimation("Opacity", fade);
        void OnCompleted(object? _, CompositionBatchCompletedEventArgs __)
        {
            batch.Completed -= OnCompleted;
            batch.Dispose();
            if (closed || revision != settingsTabTransitionRevision) return;
            visual.StopAnimation("Translation.X");
            visual.StopAnimation("Opacity");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Opacity = 1f;
        }
        batch.Completed += OnCompleted;
        batch.End();
    }
}
