using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Vesper.App;

public sealed partial class HomeContent
{
    private void UpdateStageImageMargin()
    {
        if (stageHasVideoFrame)
        {
            StagePreviewImage.Margin = new Thickness(0);
            return;
        }

        bool spacious = !narrowLayout && standardDensity;
        StagePreviewImage.Margin = spacious
            ? new Thickness(16, 10, 16, 36)
            : new Thickness(12, 8, 12, 30);
    }

    private void ApplyCardDensityVisuals()
    {
        bool spacious = !narrowLayout && standardDensity;
        double t = spacious ? largeScale : 0.0;

        // 16:9 SingingPreview controls
        double enterBtnSize = spacious ? Math.Round(Lerp(52, 64, t)) : 46;
        double glyphSize = spacious ? Math.Round(Lerp(20, 24, t)) : 18;
        StageActionsPanel.Spacing = spacious ? 12 : 10;
        StageEnterButton.Width = enterBtnSize;
        StageEnterButton.Height = enterBtnSize;
        StageEnterButton.CornerRadius = new CornerRadius(enterBtnSize / 2.0);
        StagePauseButton.Width = enterBtnSize;
        StagePauseButton.Height = enterBtnSize;
        StagePauseButton.CornerRadius = new CornerRadius(enterBtnSize / 2.0);
        StagePlayVectorHost.Width = glyphSize;
        StagePlayVectorHost.Height = glyphSize;
        StageReturnVectorHost.Width = glyphSize;
        StageReturnVectorHost.Height = glyphSize;
        StagePauseIconHost.Width = glyphSize;
        StagePauseIconHost.Height = glyphSize;
        StagePlayGlyph.FontSize = glyphSize;
        double ringSize = spacious ? Math.Round(Lerp(24, 28, t)) : 20;
        StageLoadingRing.Width = ringSize;
        StageLoadingRing.Height = ringSize;
        StageCaptionBar.Height = spacious ? Math.Round(Lerp(36, 44, t)) : 32;
        double capPadX = spacious ? Math.Round(Lerp(14, 18, t)) : 12;
        StageCaptionBar.Padding = new Thickness(capPadX, 0, capPadX, 0);
        StageCaptionText.FontSize = spacious ? Math.Round(Lerp(13.5, 16, t), 1) : 12.5;
        StageEmptyPlaceholder.Spacing = 6;
        double badgeSize = spacious ? Math.Round(Lerp(48, 60, t)) : 42;
        StageEmptyBadge.Width = badgeSize;
        StageEmptyBadge.Height = badgeSize;
        StageEmptyBadge.CornerRadius = new CornerRadius(Math.Round(badgeSize * 36.0 / 236.0, 1));
        StageEmptyTitle.FontSize = spacious ? Math.Round(Lerp(13, 15.5, t), 1) : 12;
        UpdateStageImageMargin();

        // Win11 Settings-style native list metrics
        ControlsDeckGrid.Spacing = spacious ? Math.Round(Lerp(18, 24, t)) : 16;
        MixingGroupPanel.Spacing = 4;
        AiAccompanimentGroupPanel.Spacing = 4;
        AudioGroupPanel.Spacing = 4;

        double groupTitleFont = spacious ? Math.Round(Lerp(13.5, 15, t), 1) : 13;
        MixingGroupTitle.FontSize = groupTitleFont;
        AiAccompanimentGroupTitle.FontSize = groupTitleFont;
        AudioGroupTitle.FontSize = groupTitleFont;

        double headerFont = spacious ? Math.Round(Lerp(14.5, 16, t), 1) : 14;
        double padX = spacious ? Math.Round(Lerp(16, 20, t)) : 14;
        double padY = spacious ? Math.Round(Lerp(12, 15, t)) : 10;
        double rowMinHeight = spacious ? Math.Round(Lerp(58, 68, t)) : 52;
        double rowColGap = spacious ? 16 : 12;

        double buttonSize = spacious ? Math.Round(Lerp(32, 36, t)) : 30;
        double buttonIconFont = spacious ? Math.Round(Lerp(14, 16, t)) : 13;

        // Empty-library first-run guide banner
        EmptyLibraryBannerCard.Padding = new Thickness(padX, spacious ? Math.Round(Lerp(14, 18, t)) : 12, padX, spacious ? Math.Round(Lerp(14, 18, t)) : 12);
        EmptyLibraryBannerCard.ColumnSpacing = rowColGap;
        double guideIconBox = spacious ? Math.Round(Lerp(40, 46, t)) : 36;
        EmptyLibraryIconBadge.Width = guideIconBox;
        EmptyLibraryIconBadge.Height = guideIconBox;
        EmptyLibraryIcon.FontSize = spacious ? Math.Round(Lerp(18, 21, t)) : 16;
        EmptyLibraryTitle.FontSize = headerFont;
        EmptyLibrarySubtitle.FontSize = spacious ? Math.Round(Lerp(12.5, 14, t), 1) : 12;
        EmptyLibraryAddButton.Height = spacious ? Math.Round(Lerp(34, 38, t)) : 32;
        EmptyLibraryAddButton.FontSize = spacious ? Math.Round(Lerp(13.5, 14.5, t), 1) : 13;

        double usableDeck = Math.Max(260, currentDeckWidth);
        double sliderWidth = Math.Clamp(Math.Round(usableDeck * 0.34), 120, 400);
        double comboWidth = Math.Clamp(Math.Round(usableDeck * 0.44), 168, 420);
        double statusWidth = Math.Clamp(Math.Round(comboWidth * 0.34), 84, 128);

        double volumeFont = spacious ? Math.Round(Lerp(15, 17, t), 1) : 14;
        double volumeMinW = spacious ? Math.Round(Lerp(48, 56, t)) : 44;

        // Group 1: Vocal & Bgm volume rows
        ApplyVolumeStripVisuals(VocalVolumeCard, VocalVolumeBody, VocalHeaderIcon, VocalHeaderTitle, VocalVolumeSlider, VocalMuteButton, VocalMuteIcon, VocalVolumeText, headerFont, padX, padY, rowMinHeight, rowColGap, sliderWidth, volumeFont, volumeMinW, buttonSize, buttonIconFont);
        ApplyVolumeStripVisuals(BgmVolumeCard, BgmVolumeBody, BgmHeaderIcon, BgmHeaderTitle, BgmVolumeSlider, BgmMuteButton, BgmMuteIcon, BgmVolumeText, headerFont, padX, padY, rowMinHeight, rowColGap, sliderWidth, volumeFont, volumeMinW, buttonSize, buttonIconFont);

        // Group 1: EarMonitoring compound row
        EarMonitoringMainRow.Padding = new Thickness(padX, padY, padX, padY);
        EarMonitoringMainRow.MinHeight = rowMinHeight;
        EarMonitoringMainRow.ColumnSpacing = rowColGap;
        EarMonitoringHeaderIcon.FontSize = headerFont;
        EarMonitoringHeaderTitle.FontSize = headerFont;

        double meterPadY = spacious ? Math.Round(Lerp(10, 13, t)) : 9;
        MicLevelPanel.Padding = new Thickness(padX, meterPadY, padX, meterPadY);
        MicLevelGrid.ColumnSpacing = spacious ? 12 : 10;
        double meterFont = spacious ? Math.Round(Lerp(12.5, 14, t), 1) : 12;
        MicLevelLabelText.FontSize = meterFont;
        MicLevelPercentText.FontSize = meterFont;
        MicLevelStateText.FontSize = meterFont;
        MicLevelPercentCol.Width = new GridLength(spacious ? Math.Round(Lerp(44, 52, t)) : 40);
        MicLevelStateCol.Width = new GridLength(spacious ? Math.Round(Lerp(46, 56, t)) : 42);
        MicLevelBar.Height = spacious ? Math.Round(Lerp(6, 8, t)) : 6;

        // Group 2: Audio header refresh button & device/mode rows
        RefreshDevicesButton.Width = buttonSize;
        RefreshDevicesButton.Height = buttonSize;
        RefreshDevicesIcon.FontSize = buttonIconFont;

        double controlHeight = spacious ? Math.Round(Lerp(32, 38, t)) : 32;
        double controlFont = spacious ? Math.Round(Lerp(14, 15, t), 1) : 13.5;

        // Group 1: EarMonitoring howling protection sub-row
        HowlingProtectionPanel.Padding = new Thickness(padX, meterPadY, padX, meterPadY);
        HowlingProtectionGrid.ColumnSpacing = spacious ? 12 : 10;
        HowlingProtectionIcon.FontSize = spacious ? Math.Round(Lerp(13.5, 15, t), 1) : 13;
        HowlingProtectionText.FontSize = meterFont;
        HowlingProtectionHint.FontSize = spacious ? Math.Round(Lerp(11.5, 12.5, t), 1) : 11;
        HowlingProtectionHint.Visibility = !narrowLayout && currentDeckWidth >= 420 ? Visibility.Visible : Visibility.Collapsed;
        HowlingActiveBadgeText.FontSize = spacious ? Math.Round(Lerp(11.5, 12.5, t), 1) : 11;

        // Group 1: Reverb compound row
        ReverbMainRow.Padding = new Thickness(padX, padY, padX, padY);
        ReverbMainRow.MinHeight = rowMinHeight;
        ReverbMainRow.ColumnSpacing = rowColGap;
        ReverbHeaderIcon.FontSize = headerFont;
        ReverbHeaderTitle.FontSize = headerFont;
        ReverbPresetGrid.Width = Math.Max(220, comboWidth - 8);
        double reverbButtonHeight = Math.Max(28, controlHeight - 4);
        double reverbButtonFont = spacious ? Math.Round(Lerp(13, 14, t), 1) : 12.5;
        foreach (Button btn in new[] { ReverbPresetOffButton, ReverbPresetSoftButton, ReverbPresetKtvButton, ReverbPresetHallButton })
        {
            btn.Height = reverbButtonHeight;
            btn.FontSize = reverbButtonFont;
        }
        ReverbIntensityPanel.Padding = new Thickness(padX, meterPadY, padX, meterPadY);
        ReverbIntensityGrid.ColumnSpacing = spacious ? 12 : 10;
        ReverbIntensityLabelText.FontSize = meterFont;
        ReverbIntensityText.FontSize = meterFont;
        ReverbIntensityValueCol.Width = new GridLength(spacious ? Math.Round(Lerp(44, 52, t)) : 40);

        // Group 2: AI Accompaniment rows
        HomeManageModelsButton.Height = buttonSize;
        HomeManageModelsText.FontSize = spacious ? Math.Round(Lerp(12.5, 13.5, t), 1) : 12;
        HomeManageModelsChevron.FontSize = spacious ? Math.Round(Lerp(11, 12, t), 1) : 10.5;

        AiModelMainRow.Padding = new Thickness(padX, padY, padX, padY);
        AiModelMainRow.MinHeight = rowMinHeight;
        AiModelMainRow.ColumnSpacing = rowColGap;
        AiModelHeaderIcon.FontSize = headerFont;
        AiModelHeaderTitle.FontSize = headerFont;
        AiModelBodyGrid.Width = comboWidth;
        AiModelBodyGrid.ColumnSpacing = spacious ? 10 : 8;
        HomeAiModelBox.Height = controlHeight;
        HomeAiModelBox.FontSize = controlFont;
        HomeAiModelActionButton.Width = statusWidth;
        HomeAiModelActionButton.Height = controlHeight;
        double aiStatusFont = spacious ? Math.Round(Lerp(12.5, 14, t), 1) : 12;
        HomeAiModelActionIcon.FontSize = aiStatusFont;
        HomeAiModelActionText.FontSize = aiStatusFont;
        AiModelDownloadPanel.Padding = new Thickness(padX, meterPadY, padX, meterPadY);
        HomeAiDownloadStatusText.FontSize = meterFont;
        HomeAiDownloadPercentText.FontSize = meterFont;

        AiAutoPreSepCard.Padding = new Thickness(padX, padY, padX, padY);
        AiAutoPreSepCard.MinHeight = rowMinHeight;
        AiAutoPreSepCard.ColumnSpacing = rowColGap;
        AiAutoPreSepIcon.FontSize = headerFont;
        AiAutoPreSepTitle.FontSize = headerFont;
        AiAutoPreSepHint.FontSize = spacious ? Math.Round(Lerp(11.5, 12.5, t), 1) : 11;
        AiAutoPreSepHint.Visibility = !narrowLayout && currentDeckWidth >= 360 ? Visibility.Visible : Visibility.Collapsed;

        InputDeviceCard.Padding = new Thickness(padX, padY, padX, padY);
        InputDeviceCard.MinHeight = rowMinHeight;
        InputDeviceCard.ColumnSpacing = rowColGap;
        InputDeviceIcon.FontSize = headerFont;
        InputDeviceTitle.FontSize = headerFont;
        InputDeviceBox.Width = comboWidth;
        InputDeviceBox.Height = controlHeight;
        InputDeviceBox.FontSize = controlFont;

        OutputDeviceCard.Padding = new Thickness(padX, padY, padX, padY);
        OutputDeviceCard.MinHeight = rowMinHeight;
        OutputDeviceCard.ColumnSpacing = rowColGap;
        OutputDeviceIcon.FontSize = headerFont;
        OutputDeviceTitle.FontSize = headerFont;
        OutputDeviceBox.Width = comboWidth;
        OutputDeviceBox.Height = controlHeight;
        OutputDeviceBox.FontSize = controlFont;

        WasapiModeCard.Padding = new Thickness(padX, padY, padX, padY);
        WasapiModeCard.MinHeight = rowMinHeight;
        WasapiModeCard.ColumnSpacing = rowColGap;
        WasapiHeaderIcon.FontSize = headerFont;
        WasapiHeaderTitle.FontSize = headerFont;
        WasapiBodyGrid.Width = comboWidth;
        WasapiBodyGrid.ColumnSpacing = spacious ? 10 : 8;
        AudioModeBox.Height = controlHeight;
        AudioModeBox.FontSize = controlFont;
        AudioStatusBar.Width = statusWidth;
        AudioStatusBar.Height = controlHeight;
        double statusPadX = spacious ? 10 : 8;
        AudioStatusBar.Padding = new Thickness(statusPadX, 0, statusPadX, 0);
        double statusFont = spacious ? Math.Round(Lerp(12.5, 14, t), 1) : 12;
        double statusIconHostSize = spacious ? Math.Round(Lerp(15, 18, t)) : 14;
        AudioStatusIconHost.Width = statusIconHostSize;
        AudioStatusIconHost.Height = statusIconHostSize;
        StatusIdleIcon.FontSize = statusFont;
        StatusActiveIcon.FontSize = statusFont;
        StatusCautionIcon.FontSize = statusFont;
        AudioStatusText.FontSize = statusFont;

        // PendingQueue card
        QueueHeaderIcon.FontSize = headerFont;
        QueueHeaderTitle.FontSize = headerFont;
        HomeQueueCount.FontSize = spacious ? Math.Round(Lerp(13.5, 15.5, t), 1) : 13;
        QueueHeaderGrid.Margin = spacious
            ? new Thickness(Math.Round(Lerp(16, 20, t)), Math.Round(Lerp(12, 16, t)), Math.Round(Lerp(16, 20, t)), 0)
            : new Thickness(14, 12, 14, 0);
        HomeQueueCurrentArea.Margin = spacious
            ? new Thickness(Math.Round(Lerp(12, 16, t)), Math.Round(Lerp(8, 12, t)), Math.Round(Lerp(12, 16, t)), 0)
            : new Thickness(10, 6, 10, 0);
        HomeQueueCurrentState.FontSize = spacious ? Math.Round(Lerp(12, 13.5, t), 1) : 11;
        HomeQueueSongs.Padding = new Thickness(8, 0, 8, 0);
        HomeQueueEmptyTitle.FontSize = spacious ? Math.Round(Lerp(13.5, 15.5, t), 1) : 13.5;
    }

    private static void ApplyVolumeStripVisuals(
        Grid card,
        Grid body,
        FontIcon headerIcon,
        TextBlock headerTitle,
        Slider slider,
        Button muteButton,
        FontIcon muteIcon,
        TextBlock valueText,
        double headerFont,
        double padX,
        double padY,
        double minHeight,
        double colGap,
        double sliderWidth,
        double volumeFont,
        double volumeMinW,
        double buttonSize,
        double buttonIconFont)
    {
        card.Padding = new Thickness(padX, padY, padX, padY);
        card.MinHeight = minHeight;
        card.ColumnSpacing = colGap;
        headerIcon.FontSize = headerFont;
        headerTitle.FontSize = headerFont;
        body.ColumnSpacing = 12;
        valueText.FontSize = volumeFont;
        valueText.MinWidth = volumeMinW;
        slider.Width = sliderWidth;
        muteButton.Width = buttonSize;
        muteButton.Height = buttonSize;
        muteIcon.FontSize = buttonIconFont;
    }
}
