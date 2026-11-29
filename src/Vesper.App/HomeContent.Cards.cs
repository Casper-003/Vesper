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
        double enterBtnSize = spacious ? Math.Round(Lerp(56, 68, t)) : 50;
        StageEnterButton.Width = enterBtnSize;
        StageEnterButton.Height = enterBtnSize;
        StageEnterButton.CornerRadius = new CornerRadius(enterBtnSize / 2.0);
        StagePlayGlyph.FontSize = spacious ? Math.Round(Lerp(22, 26, t)) : 19;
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
        StageEmptyIcon.FontSize = spacious ? Math.Round(Lerp(22, 27, t)) : 19;
        StageEmptyTitle.FontSize = spacious ? Math.Round(Lerp(13, 15.5, t), 1) : 12;
        UpdateStageImageMargin();

        double headerFont = spacious ? Math.Round(Lerp(15, 20, t)) : 14;
        double padX = spacious ? Math.Round(Lerp(16, 26, t)) : 14;
        double padY = spacious ? Math.Round(Lerp(12, 20, t)) : 10;
        double buttonW = spacious ? Math.Round(Lerp(28, 38, t)) : 26;
        double buttonH = spacious ? Math.Round(Lerp(26, 36, t)) : 24;
        double buttonIconFont = spacious ? Math.Round(Lerp(14, 18, t)) : 13;

        // Vocal & Bgm strip cards
        ApplyVolumeStripVisuals(VocalVolumeBorder, VocalVolumeCard, VocalVolumeBody, VocalHeaderIcon, VocalHeaderTitle, VocalMuteButton, VocalMuteIcon, VocalVolumeText, spacious, t, headerFont, padX, padY, buttonW, buttonH, buttonIconFont);
        ApplyVolumeStripVisuals(BgmVolumeBorder, BgmVolumeCard, BgmVolumeBody, BgmHeaderIcon, BgmHeaderTitle, BgmMuteButton, BgmMuteIcon, BgmVolumeText, spacious, t, headerFont, padX, padY, buttonW, buttonH, buttonIconFont);

        // EarMonitoring card
        EarMonitoringHeaderIcon.FontSize = headerFont;
        EarMonitoringHeaderTitle.FontSize = headerFont;
        double padBottom = spacious ? Math.Round(Lerp(12, 22, t)) : 10;
        EarMonitoringCard.Padding = new Thickness(padX, padY, padX, padBottom);
        EarMonitoringCard.RowSpacing = spacious ? Math.Round(Lerp(12, 18, t)) : 10;
        MicLevelPanel.Padding = spacious
            ? new Thickness(Math.Round(Lerp(12, 22, t)), Math.Round(Lerp(10, 18, t)), Math.Round(Lerp(12, 22, t)), Math.Round(Lerp(10, 18, t)))
            : new Thickness(10, 8, 10, 8);
        MicLevelGrid.RowSpacing = spacious ? Math.Round(Lerp(8, 14, t)) : 8;
        double meterFont = spacious ? Math.Round(Lerp(13, 17, t)) : 12;
        MicLevelLabelText.FontSize = meterFont;
        MicLevelPercentText.FontSize = meterFont;
        MicLevelStateText.FontSize = meterFont;
        MicLevelPercentCol.Width = new GridLength(spacious ? Math.Round(Lerp(46, 62, t)) : 42);
        MicLevelStateCol.Width = new GridLength(spacious ? Math.Round(Lerp(48, 68, t)) : 44);
        MicLevelBar.Height = spacious ? Math.Round(Lerp(7, 12, t)) : 6;

        // AudioDevices & WasapiMode cards
        double hwMinHeight = spacious ? Math.Round(Lerp(104, 168, t)) : 0;
        AudioDevicesBorder.MinHeight = hwMinHeight;
        WasapiModeBorder.MinHeight = hwMinHeight;

        double controlHeight = spacious ? Math.Round(Lerp(34, 44, t)) : double.NaN;
        double controlFont = spacious ? Math.Round(Lerp(14, 17, t), 1) : 14;
        double deviceIconFont = spacious ? Math.Round(Lerp(14, 18, t)) : 13;
        double hwPadBottom = spacious ? Math.Round(Lerp(12, 22, t)) : 12;
        double hwRowGap = spacious ? Math.Round(Lerp(8, 14, t)) : 8;

        AudioDevicesHeaderIcon.FontSize = headerFont;
        AudioDevicesHeaderTitle.FontSize = headerFont;
        double refreshSize = spacious ? Math.Round(Lerp(28, 38, t)) : 26;
        RefreshDevicesButton.Width = refreshSize;
        RefreshDevicesButton.Height = refreshSize;
        RefreshDevicesIcon.FontSize = buttonIconFont;
        AudioDevicesCard.Padding = new Thickness(padX, padY, padX, hwPadBottom);
        AudioDevicesCard.RowSpacing = hwRowGap;
        InputDeviceIcon.FontSize = deviceIconFont;
        OutputDeviceIcon.FontSize = deviceIconFont;
        double deviceIconGap = spacious ? Math.Round(Lerp(8, 12, t)) : 6;
        InputDeviceGroup.ColumnSpacing = deviceIconGap;
        OutputDeviceGroup.ColumnSpacing = deviceIconGap;
        InputDeviceBox.Height = controlHeight;
        OutputDeviceBox.Height = controlHeight;
        InputDeviceBox.FontSize = controlFont;
        OutputDeviceBox.FontSize = controlFont;

        if (narrowLayout && !stackedHardware)
        {
            DevicesCol0.Width = new GridLength(1, GridUnitType.Star);
            DevicesCol1.Width = new GridLength(0);
            DevicesRow0.Height = GridLength.Auto;
            DevicesRow1.Height = GridLength.Auto;
            AudioDevicesBody.ColumnSpacing = 0;
            AudioDevicesBody.RowSpacing = 8;
            Grid.SetRow(InputDeviceGroup, 0);
            Grid.SetColumn(InputDeviceGroup, 0);
            Grid.SetRow(OutputDeviceGroup, 1);
            Grid.SetColumn(OutputDeviceGroup, 0);
        }
        else
        {
            DevicesCol0.Width = new GridLength(1, GridUnitType.Star);
            DevicesCol1.Width = new GridLength(1, GridUnitType.Star);
            DevicesRow0.Height = GridLength.Auto;
            DevicesRow1.Height = new GridLength(0);
            AudioDevicesBody.ColumnSpacing = spacious ? Math.Round(Lerp(14, 20, t)) : 10;
            AudioDevicesBody.RowSpacing = 0;
            Grid.SetRow(InputDeviceGroup, 0);
            Grid.SetColumn(InputDeviceGroup, 0);
            Grid.SetRow(OutputDeviceGroup, 0);
            Grid.SetColumn(OutputDeviceGroup, 1);
        }

        // WasapiMode card
        WasapiHeaderRow.Height = spacious ? Math.Round(Lerp(28, 38, t)) : 26;
        WasapiHeaderIcon.FontSize = headerFont;
        WasapiHeaderTitle.FontSize = headerFont;
        WasapiModeCard.Padding = new Thickness(padX, padY, padX, hwPadBottom);
        WasapiModeCard.RowSpacing = hwRowGap;
        AudioModeBox.Height = controlHeight;
        AudioModeBox.FontSize = controlFont;
        AudioStatusBar.Height = spacious ? Math.Round(Lerp(34, 44, t)) : 30;
        double statusPadX = spacious ? Math.Round(Lerp(12, 16, t)) : 10;
        AudioStatusBar.Padding = new Thickness(statusPadX, 0, statusPadX, 0);
        double statusIconFont = spacious ? Math.Round(Lerp(13, 17, t)) : 12;
        double statusIconHostSize = spacious ? Math.Round(Lerp(15, 20, t)) : 14;
        AudioStatusIconHost.Width = statusIconHostSize;
        AudioStatusIconHost.Height = statusIconHostSize;
        StatusIdleIcon.FontSize = statusIconFont;
        StatusActiveIcon.FontSize = statusIconFont;
        StatusCautionIcon.FontSize = statusIconFont;
        AudioStatusText.FontSize = spacious ? Math.Round(Lerp(13, 17, t)) : 12;

        if (narrowLayout && !stackedHardware)
        {
            WasapiCol0.Width = new GridLength(1, GridUnitType.Star);
            WasapiCol1.Width = new GridLength(0);
            WasapiRow0.Height = GridLength.Auto;
            WasapiRow1.Height = GridLength.Auto;
            WasapiBodyGrid.ColumnSpacing = 0;
            WasapiBodyGrid.RowSpacing = 8;
            Grid.SetRow(AudioModeBox, 0);
            Grid.SetColumn(AudioModeBox, 0);
            Grid.SetRow(AudioStatusBar, 1);
            Grid.SetColumn(AudioStatusBar, 0);
        }
        else
        {
            WasapiCol0.Width = new GridLength(1, GridUnitType.Star);
            WasapiCol1.Width = new GridLength(1, GridUnitType.Star);
            WasapiRow0.Height = GridLength.Auto;
            WasapiRow1.Height = new GridLength(0);
            WasapiBodyGrid.ColumnSpacing = spacious ? Math.Round(Lerp(12, 18, t)) : 10;
            WasapiBodyGrid.RowSpacing = 0;
            Grid.SetRow(AudioModeBox, 0);
            Grid.SetColumn(AudioModeBox, 0);
            Grid.SetRow(AudioStatusBar, 0);
            Grid.SetColumn(AudioStatusBar, 1);
        }

        // PendingQueue card
        QueueHeaderIcon.FontSize = headerFont;
        QueueHeaderTitle.FontSize = headerFont;
        HomeQueueCount.FontSize = spacious ? Math.Round(Lerp(14, 18, t)) : 13;
        QueueHeaderGrid.Margin = spacious
            ? new Thickness(Math.Round(Lerp(16, 22, t)), Math.Round(Lerp(12, 18, t)), Math.Round(Lerp(16, 22, t)), 0)
            : new Thickness(14, 12, 14, 0);
        HomeQueueCurrentArea.Margin = spacious
            ? new Thickness(Math.Round(Lerp(12, 16, t)), Math.Round(Lerp(8, 12, t)), Math.Round(Lerp(12, 16, t)), 0)
            : new Thickness(10, 6, 10, 0);
        HomeQueueCurrentState.FontSize = spacious ? Math.Round(Lerp(12, 14, t)) : 11;
        HomeQueueSongs.Padding = new Thickness(8, 0, 8, 0);
        HomeQueueEmptyIcon.FontSize = spacious ? Math.Round(Lerp(28, 40, t)) : 24;
        HomeQueueEmptyTitle.FontSize = spacious ? Math.Round(Lerp(14, 17, t), 1) : 13;
    }

    private static void ApplyVolumeStripVisuals(
        Border border,
        Grid card,
        Grid body,
        FontIcon headerIcon,
        TextBlock headerTitle,
        Button muteButton,
        FontIcon muteIcon,
        TextBlock valueText,
        bool spacious,
        double t,
        double headerFont,
        double padX,
        double padY,
        double buttonW,
        double buttonH,
        double buttonIconFont)
    {
        border.MinHeight = spacious ? Math.Round(Lerp(96, 172, t)) : 0;
        headerIcon.FontSize = headerFont;
        headerTitle.FontSize = headerFont;
        muteButton.Width = buttonW;
        muteButton.Height = buttonH;
        muteIcon.FontSize = buttonIconFont;
        card.Padding = spacious ? new Thickness(padX, padY, padX, padY) : new Thickness(14, 9, 14, 9);
        card.RowSpacing = spacious ? Math.Round(Lerp(6, 14, t)) : 4;
        body.ColumnSpacing = spacious ? Math.Round(Lerp(14, 22, t)) : 12;
        valueText.FontSize = spacious ? Math.Round(Lerp(26, 40, t)) : 22;
        valueText.LineHeight = spacious ? Math.Round(Lerp(30, 46, t)) : 26;
        valueText.MinWidth = spacious ? Math.Round(Lerp(64, 98, t)) : 56;
    }
}
