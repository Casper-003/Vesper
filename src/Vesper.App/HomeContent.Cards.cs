using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Vesper.App;

public sealed partial class HomeContent
{
    private enum HomeCardDensity
    {
        Compact,
        Spacious
    }

    private readonly (HomeSlotSizeClass SizeClass, HomeCardDensity Density, bool Narrow, bool UltraNarrow)?[] appliedCardLayouts =
        new (HomeSlotSizeClass, HomeCardDensity, bool, bool)?[HomeBentoLayout.SlotCount];

    private readonly HomeCardKind?[] appliedCardKinds = new HomeCardKind?[HomeBentoLayout.SlotCount];

    private void InvalidateCardLayoutCache()
    {
        Array.Clear(appliedCardLayouts);
        Array.Clear(appliedCardKinds);
    }

    private void ApplyAllCardLayouts()
    {
        for (int i = 0; i < HomeBentoLayout.SlotCount; i++)
            ApplyCardForSlot(i);
    }

    private void ApplyCardForSlot(int slotIndex)
    {
        if (slotIndex < 0 || slotIndex >= HomeBentoLayout.SlotCount) return;

        HomeSlotSizeClass sizeClass = HomeBentoLayout.SlotSizeClasses[slotIndex];
        HomeCardDensity density = !narrowLayout && standardDensity ? HomeCardDensity.Spacious : HomeCardDensity.Compact;
        bool ultraNarrow = narrowLayout && lastWorkspaceWidth > 0 && lastWorkspaceWidth < 580;

        HomeCardKind kind = slotCards[slotIndex];
        var key = (sizeClass, density, narrowLayout, ultraNarrow);
        if (appliedCardLayouts[slotIndex] == key && appliedCardKinds[slotIndex] == kind)
            return;

        appliedCardLayouts[slotIndex] = key;
        appliedCardKinds[slotIndex] = kind;
        ApplyCardSlotLayout(kind, sizeClass, density);
    }

    private int FindSlotIndex(HomeCardKind kind)
    {
        for (int i = 0; i < HomeBentoLayout.SlotCount; i++)
        {
            if (slotCards[i] == kind) return i;
        }
        return -1;
    }

    private HomeSlotSizeClass GetCurrentSizeClass(HomeCardKind kind)
    {
        int index = FindSlotIndex(kind);
        return index >= 0 ? HomeBentoLayout.SlotSizeClasses[index] : HomeSlotSizeClass.Hero;
    }

    private HomeCardDensity GetCurrentDensity(HomeCardKind kind)
    {
        int index = FindSlotIndex(kind);
        if (index >= 0 && appliedCardLayouts[index] is { } cached) return cached.Density;
        return !narrowLayout && standardDensity ? HomeCardDensity.Spacious : HomeCardDensity.Compact;
    }

    private void UpdateStageImageMargin()
    {
        if (stageHasVideoFrame)
        {
            StagePreviewImage.Margin = new Thickness(0);
            return;
        }

        HomeSlotSizeClass sizeClass = GetCurrentSizeClass(HomeCardKind.SingingPreview);
        HomeCardDensity density = GetCurrentDensity(HomeCardKind.SingingPreview);
        if (sizeClass is HomeSlotSizeClass.Compact or HomeSlotSizeClass.Wide)
        {
            StagePreviewImage.Margin = density == HomeCardDensity.Spacious
                ? new Thickness(14, 10, 14, 28)
                : new Thickness(10, 6, 10, 24);
            return;
        }

        StagePreviewImage.Margin = density == HomeCardDensity.Spacious
            ? new Thickness(16, 10, 16, 36)
            : new Thickness(12, 8, 12, 30);
    }

    private void ApplyCardSlotLayout(HomeCardKind kind, HomeSlotSizeClass sizeClass)
    {
        int slotIndex = FindSlotIndex(kind);
        if (slotIndex >= 0)
        {
            appliedCardLayouts[slotIndex] = null;
            appliedCardKinds[slotIndex] = null;
            ApplyCardForSlot(slotIndex);
            return;
        }

        ApplyCardSlotLayout(kind, sizeClass, HomeCardDensity.Compact);
    }

    private void ApplyCardSlotLayout(HomeCardKind kind, HomeSlotSizeClass sizeClass, HomeCardDensity density)
    {
        switch (kind)
        {
            case HomeCardKind.SingingPreview:
                ApplySingingPreviewLayout(sizeClass, density);
                break;
            case HomeCardKind.VocalVolume:
                ApplyVolumeCardLayout(
                    VocalVolumeCard, VocalHeaderIcon, VocalHeaderTitle, VocalMuteButton, VocalMuteIcon,
                    VocalVolumeBody, VocalBodyCol0, VocalBodyCol1, VocalBodyRow0, VocalBodyRow1,
                    VocalReadoutGroup, VocalVolumeText, VocalVolumeHint, VocalVolumeSlider,
                    sizeClass, density);
                break;
            case HomeCardKind.BgmVolume:
                ApplyVolumeCardLayout(
                    BgmVolumeCard, BgmHeaderIcon, BgmHeaderTitle, BgmMuteButton, BgmMuteIcon,
                    BgmVolumeBody, BgmBodyCol0, BgmBodyCol1, BgmBodyRow0, BgmBodyRow1,
                    BgmReadoutGroup, BgmVolumeText, BgmVolumeHint, BgmVolumeSlider,
                    sizeClass, density);
                break;
            case HomeCardKind.AudioDevices:
                ApplyAudioDevicesLayout(sizeClass, density);
                break;
            case HomeCardKind.WasapiMode:
                ApplyWasapiModeLayout(sizeClass, density);
                break;
            case HomeCardKind.SingingEffects:
                ApplySingingEffectsLayout(sizeClass, density);
                break;
            case HomeCardKind.EarMonitoring:
                ApplyEarMonitoringLayout(sizeClass, density);
                break;
            case HomeCardKind.PendingQueue:
                ApplyPendingQueueLayout(sizeClass, density);
                break;
        }
    }

    private void ApplySingingPreviewLayout(HomeSlotSizeClass sizeClass, HomeCardDensity density)
    {
        bool spacious = density == HomeCardDensity.Spacious;

        switch (sizeClass)
        {
            case HomeSlotSizeClass.Compact:
                if (spacious)
                {
                    StageEnterButton.Width = 54;
                    StageEnterButton.Height = 54;
                    StageEnterButton.CornerRadius = new CornerRadius(27);
                    StagePlayGlyph.FontSize = 20;
                    StageLoadingRing.Width = 22;
                    StageLoadingRing.Height = 22;
                    StageCaptionBar.Height = 34;
                    StageCaptionBar.Padding = new Thickness(12, 0, 12, 0);
                    StageCaptionText.FontSize = 13;
                    StageEmptyPlaceholder.Spacing = 6;
                    StageEmptyBadge.Width = 44;
                    StageEmptyBadge.Height = 44;
                    StageEmptyBadge.CornerRadius = new CornerRadius(10);
                    StageEmptyIcon.FontSize = 20;
                    StageEmptyTitle.FontSize = 13;
                }
                else
                {
                    StageEnterButton.Width = 44;
                    StageEnterButton.Height = 44;
                    StageEnterButton.CornerRadius = new CornerRadius(22);
                    StagePlayGlyph.FontSize = 17;
                    StageLoadingRing.Width = 18;
                    StageLoadingRing.Height = 18;
                    StageCaptionBar.Height = 28;
                    StageCaptionBar.Padding = new Thickness(10, 0, 10, 0);
                    StageCaptionText.FontSize = 12;
                    StageEmptyPlaceholder.Spacing = 6;
                    StageEmptyBadge.Width = 34;
                    StageEmptyBadge.Height = 34;
                    StageEmptyBadge.CornerRadius = new CornerRadius(8);
                    StageEmptyIcon.FontSize = 16;
                    StageEmptyTitle.FontSize = 12;
                }
                break;

            case HomeSlotSizeClass.Wide:
                if (spacious)
                {
                    StageEnterButton.Width = 50;
                    StageEnterButton.Height = 50;
                    StageEnterButton.CornerRadius = new CornerRadius(25);
                    StagePlayGlyph.FontSize = 18;
                    StageLoadingRing.Width = 20;
                    StageLoadingRing.Height = 20;
                    StageCaptionBar.Height = 30;
                    StageCaptionBar.Padding = new Thickness(12, 0, 12, 0);
                    StageCaptionText.FontSize = 13;
                    StageEmptyPlaceholder.Spacing = 6;
                    StageEmptyBadge.Width = 36;
                    StageEmptyBadge.Height = 36;
                    StageEmptyBadge.CornerRadius = new CornerRadius(8);
                    StageEmptyIcon.FontSize = 16;
                    StageEmptyTitle.FontSize = 12.5;
                }
                else
                {
                    StageEnterButton.Width = 42;
                    StageEnterButton.Height = 42;
                    StageEnterButton.CornerRadius = new CornerRadius(21);
                    StagePlayGlyph.FontSize = 16;
                    StageLoadingRing.Width = 18;
                    StageLoadingRing.Height = 18;
                    StageCaptionBar.Height = 26;
                    StageCaptionBar.Padding = new Thickness(10, 0, 10, 0);
                    StageCaptionText.FontSize = 12;
                    StageEmptyPlaceholder.Spacing = 4;
                    StageEmptyBadge.Width = 32;
                    StageEmptyBadge.Height = 32;
                    StageEmptyBadge.CornerRadius = new CornerRadius(8);
                    StageEmptyIcon.FontSize = 15;
                    StageEmptyTitle.FontSize = 12;
                }
                break;

            default:
                if (spacious)
                {
                    StageEnterButton.Width = 58;
                    StageEnterButton.Height = 58;
                    StageEnterButton.CornerRadius = new CornerRadius(29);
                    StagePlayGlyph.FontSize = 22;
                    StageLoadingRing.Width = 24;
                    StageLoadingRing.Height = 24;
                    StageCaptionBar.Height = 36;
                    StageCaptionBar.Padding = new Thickness(14, 0, 14, 0);
                    StageCaptionText.FontSize = 14;
                    StageEmptyPlaceholder.Spacing = 8;
                    StageEmptyBadge.Width = 48;
                    StageEmptyBadge.Height = 48;
                    StageEmptyBadge.CornerRadius = new CornerRadius(10);
                    StageEmptyIcon.FontSize = 22;
                    StageEmptyTitle.FontSize = 14;
                }
                else
                {
                    StageEnterButton.Width = 50;
                    StageEnterButton.Height = 50;
                    StageEnterButton.CornerRadius = new CornerRadius(25);
                    StagePlayGlyph.FontSize = 20;
                    StageLoadingRing.Width = 22;
                    StageLoadingRing.Height = 22;
                    StageCaptionBar.Height = 32;
                    StageCaptionBar.Padding = new Thickness(12, 0, 12, 0);
                    StageCaptionText.FontSize = 13;
                    StageEmptyPlaceholder.Spacing = 8;
                    StageEmptyBadge.Width = 40;
                    StageEmptyBadge.Height = 40;
                    StageEmptyBadge.CornerRadius = new CornerRadius(8);
                    StageEmptyIcon.FontSize = 18;
                    StageEmptyTitle.FontSize = 13;
                }
                break;
        }

        UpdateStageImageMargin();
    }

    private void ApplyVolumeCardLayout(
        Grid card,
        FontIcon headerIcon,
        TextBlock headerTitle,
        Button muteButton,
        FontIcon muteIcon,
        Grid body,
        ColumnDefinition col0,
        ColumnDefinition col1,
        RowDefinition row0,
        RowDefinition row1,
        StackPanel readoutGroup,
        TextBlock valueText,
        TextBlock hintText,
        Slider slider,
        HomeSlotSizeClass sizeClass,
        HomeCardDensity density)
    {
        bool spacious = density == HomeCardDensity.Spacious;

        headerIcon.FontSize = spacious ? 15 : 14;
        headerTitle.FontSize = spacious ? 15 : 14;
        muteButton.Width = spacious ? 28 : 26;
        muteButton.Height = spacious ? 28 : 26;
        muteButton.CornerRadius = new CornerRadius(4);
        muteIcon.FontSize = spacious ? 14 : 13;

        if (sizeClass == HomeSlotSizeClass.Wide)
        {
            card.Padding = spacious ? new Thickness(20, 10, 20, 10) : new Thickness(14, 8, 14, 8);
            card.RowSpacing = spacious ? 4 : 2;
            body.HorizontalAlignment = HorizontalAlignment.Stretch;
            body.VerticalAlignment = VerticalAlignment.Center;
            body.MaxWidth = spacious ? 620 : 540;
            body.RowSpacing = 0;
            body.ColumnSpacing = spacious ? 20 : 14;
            col0.Width = GridLength.Auto;
            col1.Width = new GridLength(1, GridUnitType.Star);
            row0.Height = GridLength.Auto;
            row1.Height = new GridLength(0);

            Grid.SetRow(readoutGroup, 0);
            Grid.SetColumn(readoutGroup, 0);
            Grid.SetRow(slider, 0);
            Grid.SetColumn(slider, 1);

            readoutGroup.HorizontalAlignment = HorizontalAlignment.Left;
            readoutGroup.Spacing = 2;
            valueText.HorizontalAlignment = HorizontalAlignment.Left;
            valueText.TextAlignment = TextAlignment.Left;
            valueText.FontSize = spacious ? 30 : 26;
            valueText.LineHeight = spacious ? 34 : 30;
            valueText.MinWidth = spacious ? 84 : 72;
            hintText.HorizontalAlignment = HorizontalAlignment.Left;
            hintText.TextAlignment = TextAlignment.Left;
            hintText.FontSize = 12;
            hintText.Visibility = Visibility.Collapsed;
            return;
        }

        body.ColumnSpacing = 0;
        col0.Width = new GridLength(1, GridUnitType.Star);
        col1.Width = new GridLength(0);

        Grid.SetRow(readoutGroup, 0);
        Grid.SetColumn(readoutGroup, 0);
        Grid.SetRow(slider, 1);
        Grid.SetColumn(slider, 0);
        valueText.MinWidth = 0;

        if (spacious)
        {
            card.Padding = new Thickness(16, 12, 16, 10);
            card.RowSpacing = 4;

            body.HorizontalAlignment = HorizontalAlignment.Stretch;
            body.MaxWidth = 340;
            body.VerticalAlignment = VerticalAlignment.Center;
            body.RowSpacing = 6;
            row0.Height = GridLength.Auto;
            row1.Height = GridLength.Auto;

            readoutGroup.HorizontalAlignment = HorizontalAlignment.Center;
            readoutGroup.Spacing = 2;

            valueText.HorizontalAlignment = HorizontalAlignment.Center;
            valueText.TextAlignment = TextAlignment.Center;
            valueText.FontSize = 34;
            valueText.LineHeight = 38;

            hintText.HorizontalAlignment = HorizontalAlignment.Center;
            hintText.TextAlignment = TextAlignment.Center;
            hintText.FontSize = 12;
            hintText.Visibility = Visibility.Visible;
            return;
        }

        body.HorizontalAlignment = HorizontalAlignment.Stretch;
        body.MaxWidth = double.PositiveInfinity;
        readoutGroup.HorizontalAlignment = HorizontalAlignment.Left;
        readoutGroup.Spacing = 2;
        valueText.HorizontalAlignment = HorizontalAlignment.Left;
        valueText.TextAlignment = TextAlignment.Left;
        hintText.HorizontalAlignment = HorizontalAlignment.Left;
        hintText.TextAlignment = TextAlignment.Left;
        hintText.FontSize = 12;

        switch (sizeClass)
        {
            case HomeSlotSizeClass.Compact:
                card.Padding = narrowLayout ? new Thickness(12, 10, 12, 8) : new Thickness(14, 10, 14, 8);
                card.RowSpacing = 2;
                body.VerticalAlignment = VerticalAlignment.Center;
                body.RowSpacing = narrowLayout ? 4 : 6;
                row0.Height = GridLength.Auto;
                row1.Height = GridLength.Auto;
                valueText.FontSize = narrowLayout ? 24 : 28;
                valueText.LineHeight = narrowLayout ? 28 : 32;
                hintText.Visibility = Visibility.Collapsed;
                break;

            case HomeSlotSizeClass.Hero:
                card.Padding = new Thickness(16, 12, 16, 10);
                card.RowSpacing = 6;
                body.VerticalAlignment = VerticalAlignment.Center;
                body.RowSpacing = 6;
                row0.Height = GridLength.Auto;
                row1.Height = GridLength.Auto;
                valueText.FontSize = 32;
                valueText.LineHeight = 36;
                hintText.Visibility = Visibility.Visible;
                break;

            default:
                card.Padding = new Thickness(14, 10, 14, 10);
                card.RowSpacing = 4;
                body.VerticalAlignment = VerticalAlignment.Center;
                body.RowSpacing = 4;
                row0.Height = GridLength.Auto;
                row1.Height = GridLength.Auto;
                valueText.FontSize = 26;
                valueText.LineHeight = 30;
                hintText.Visibility = Visibility.Visible;
                break;
        }
    }

    private void ApplyAudioDevicesLayout(HomeSlotSizeClass sizeClass, HomeCardDensity density)
    {
        bool spacious = density == HomeCardDensity.Spacious;
        bool sideBySide = sizeClass is HomeSlotSizeClass.Wide or HomeSlotSizeClass.Compact;

        AudioDevicesHeaderIcon.FontSize = spacious ? 15 : 14;
        AudioDevicesHeaderTitle.FontSize = spacious ? 15 : 14;
        RefreshDevicesButton.Width = spacious ? 28 : 26;
        RefreshDevicesButton.Height = spacious ? 28 : 26;
        RefreshDevicesButton.CornerRadius = new CornerRadius(4);
        RefreshDevicesIcon.FontSize = spacious ? 14 : 13;

        InputDeviceLabel.FontSize = 12;
        OutputDeviceLabel.FontSize = 12;
        InputDeviceBox.Height = spacious ? 32 : double.NaN;
        OutputDeviceBox.Height = spacious ? 32 : double.NaN;
        InputDeviceBox.FontSize = spacious ? 13 : 13;
        OutputDeviceBox.FontSize = spacious ? 13 : 13;
        InputDeviceGroup.Spacing = 2;
        OutputDeviceGroup.Spacing = 2;

        AudioDevicesBody.HorizontalAlignment = HorizontalAlignment.Stretch;
        AudioDevicesBody.VerticalAlignment = VerticalAlignment.Center;

        if (sideBySide)
        {
            bool compactSlot = sizeClass == HomeSlotSizeClass.Compact;
            if (spacious)
            {
                AudioDevicesCard.Padding = compactSlot ? new Thickness(16, 10, 16, 10) : new Thickness(18, 10, 18, 10);
                AudioDevicesCard.RowSpacing = 6;
                AudioDevicesBody.MaxWidth = compactSlot ? 480 : 840;
                AudioDevicesBody.RowSpacing = 0;
                AudioDevicesBody.ColumnSpacing = compactSlot ? 12 : 20;
            }
            else
            {
                AudioDevicesCard.Padding = compactSlot ? new Thickness(12, 8, 12, 8) : new Thickness(14, 8, 14, 8);
                AudioDevicesCard.RowSpacing = compactSlot ? 4 : 4;
                AudioDevicesBody.MaxWidth = double.PositiveInfinity;
                AudioDevicesBody.RowSpacing = 0;
                AudioDevicesBody.ColumnSpacing = compactSlot ? 8 : 12;
            }

            DevicesCol0.Width = new GridLength(1, GridUnitType.Star);
            DevicesCol1.Width = new GridLength(1, GridUnitType.Star);
            DevicesRow0.Height = GridLength.Auto;
            DevicesRow1.Height = new GridLength(0);

            Grid.SetRow(InputDeviceGroup, 0);
            Grid.SetColumn(InputDeviceGroup, 0);
            Grid.SetRow(OutputDeviceGroup, 0);
            Grid.SetColumn(OutputDeviceGroup, 1);

            bool hideLabels = compactSlot && !spacious;
            InputDeviceLabel.Visibility = hideLabels ? Visibility.Collapsed : Visibility.Visible;
            OutputDeviceLabel.Visibility = hideLabels ? Visibility.Collapsed : Visibility.Visible;
            InputDeviceBox.PlaceholderText = hideLabels ? "麦克风" : "选择麦克风";
            OutputDeviceBox.PlaceholderText = hideLabels ? "输出设备" : "选择输出设备";
            return;
        }

        if (spacious)
        {
            AudioDevicesCard.Padding = new Thickness(16, 10, 16, 10);
            AudioDevicesCard.RowSpacing = 4;
            AudioDevicesBody.MaxWidth = 420;
            AudioDevicesBody.RowSpacing = 6;
            AudioDevicesBody.ColumnSpacing = 0;
        }
        else
        {
            bool hero = sizeClass == HomeSlotSizeClass.Hero;
            AudioDevicesCard.Padding = hero ? new Thickness(16, 10, 16, 10) : new Thickness(14, 8, 14, 8);
            AudioDevicesCard.RowSpacing = hero ? 6 : 4;
            AudioDevicesBody.MaxWidth = double.PositiveInfinity;
            AudioDevicesBody.RowSpacing = sizeClass is HomeSlotSizeClass.Medium or HomeSlotSizeClass.RightTop ? 4 : 8;
            AudioDevicesBody.ColumnSpacing = 0;
        }

        DevicesCol0.Width = new GridLength(1, GridUnitType.Star);
        DevicesCol1.Width = new GridLength(0);
        DevicesRow0.Height = GridLength.Auto;
        DevicesRow1.Height = GridLength.Auto;

        Grid.SetRow(InputDeviceGroup, 0);
        Grid.SetColumn(InputDeviceGroup, 0);
        Grid.SetRow(OutputDeviceGroup, 1);
        Grid.SetColumn(OutputDeviceGroup, 0);

        InputDeviceLabel.Visibility = Visibility.Visible;
        OutputDeviceLabel.Visibility = Visibility.Visible;
        InputDeviceBox.PlaceholderText = "选择麦克风";
        OutputDeviceBox.PlaceholderText = "选择输出设备";
    }

    private void ApplyWasapiModeLayout(HomeSlotSizeClass sizeClass, HomeCardDensity density)
    {
        bool spacious = density == HomeCardDensity.Spacious;

        WasapiHeaderRow.Height = spacious ? 28 : 26;
        WasapiHeaderIcon.FontSize = spacious ? 15 : 14;
        WasapiHeaderTitle.FontSize = spacious ? 15 : 14;
        AudioModeBox.Height = spacious ? 32 : double.NaN;
        AudioModeBox.FontSize = 13;
        AudioModeHintText.FontSize = 12;
        AudioStatusBar.CornerRadius = new CornerRadius(4);
        AudioStatusText.FontSize = 12;
        double statusIconSize = spacious ? 13 : 12.5;
        StatusIdleIcon.FontSize = statusIconSize;
        StatusActiveIcon.FontSize = statusIconSize;
        StatusCautionIcon.FontSize = statusIconSize;

        WasapiBodyGrid.HorizontalAlignment = HorizontalAlignment.Stretch;

        if (sizeClass == HomeSlotSizeClass.Wide)
        {
            WasapiModeCard.Padding = spacious ? new Thickness(18, 10, 18, 10) : new Thickness(14, 8, 14, 8);
            WasapiModeCard.RowSpacing = spacious ? 6 : 4;
            WasapiBodyGrid.MaxWidth = spacious ? 840 : double.PositiveInfinity;
            WasapiBodyGrid.VerticalAlignment = VerticalAlignment.Center;
            WasapiBodyGrid.RowSpacing = 0;
            WasapiBodyGrid.ColumnSpacing = spacious ? 18 : 12;

            WasapiCol0.Width = new GridLength(1, GridUnitType.Star);
            WasapiCol1.Width = new GridLength(1.65, GridUnitType.Star);
            WasapiRow0.Height = GridLength.Auto;
            WasapiRow1.Height = new GridLength(0);

            Grid.SetRow(WasapiSelectorGroup, 0);
            Grid.SetColumn(WasapiSelectorGroup, 0);
            Grid.SetRow(AudioStatusBar, 0);
            Grid.SetColumn(AudioStatusBar, 1);

            AudioModeHintText.Visibility = Visibility.Collapsed;
            AudioStatusBar.Height = spacious ? 32 : 28;
            return;
        }

        WasapiBodyGrid.ColumnSpacing = 0;
        WasapiCol0.Width = new GridLength(1, GridUnitType.Star);
        WasapiCol1.Width = new GridLength(0);

        Grid.SetRow(WasapiSelectorGroup, 0);
        Grid.SetColumn(WasapiSelectorGroup, 0);
        Grid.SetRow(AudioStatusBar, 1);
        Grid.SetColumn(AudioStatusBar, 0);

        if (spacious)
        {
            bool compactSlot = sizeClass == HomeSlotSizeClass.Compact;
            WasapiModeCard.Padding = compactSlot ? new Thickness(16, 10, 16, 10) : new Thickness(16, 10, 16, 10);
            WasapiModeCard.RowSpacing = 6;
            WasapiBodyGrid.MaxWidth = 420;
            WasapiBodyGrid.VerticalAlignment = VerticalAlignment.Center;
            WasapiBodyGrid.RowSpacing = 8;
            WasapiRow0.Height = GridLength.Auto;
            WasapiRow1.Height = GridLength.Auto;
            AudioModeHintText.Visibility = compactSlot ? Visibility.Collapsed : Visibility.Visible;
            AudioModeHintText.MaxLines = sizeClass is HomeSlotSizeClass.Medium or HomeSlotSizeClass.RightTop ? 2 : 2;
            AudioStatusBar.Height = 30;
            return;
        }

        WasapiBodyGrid.MaxWidth = double.PositiveInfinity;
        WasapiBodyGrid.VerticalAlignment = VerticalAlignment.Stretch;
        WasapiRow0.Height = new GridLength(1, GridUnitType.Star);
        WasapiRow1.Height = GridLength.Auto;

        switch (sizeClass)
        {
            case HomeSlotSizeClass.Compact:
                WasapiModeCard.Padding = new Thickness(12, 8, 12, 8);
                WasapiModeCard.RowSpacing = 4;
                WasapiBodyGrid.RowSpacing = 4;
                AudioModeHintText.Visibility = Visibility.Collapsed;
                AudioStatusBar.Height = 26;
                break;

            case HomeSlotSizeClass.Medium:
            case HomeSlotSizeClass.RightTop:
                WasapiModeCard.Padding = new Thickness(14, 8, 14, 8);
                WasapiModeCard.RowSpacing = 4;
                WasapiBodyGrid.RowSpacing = 6;
                AudioModeHintText.Visibility = Visibility.Visible;
                AudioModeHintText.MaxLines = 1;
                AudioStatusBar.Height = 28;
                break;

            case HomeSlotSizeClass.Hero:
                WasapiModeCard.Padding = new Thickness(16, 10, 16, 10);
                WasapiModeCard.RowSpacing = 6;
                WasapiBodyGrid.RowSpacing = 8;
                AudioModeHintText.Visibility = Visibility.Visible;
                AudioModeHintText.MaxLines = 2;
                AudioStatusBar.Height = 30;
                break;

            default:
                WasapiModeCard.Padding = new Thickness(14, 10, 14, 10);
                WasapiModeCard.RowSpacing = 6;
                WasapiBodyGrid.RowSpacing = 8;
                AudioModeHintText.Visibility = Visibility.Visible;
                AudioModeHintText.MaxLines = 2;
                AudioStatusBar.Height = 30;
                break;
        }
    }

    private void ApplySingingEffectsLayout(HomeSlotSizeClass sizeClass, HomeCardDensity density)
    {
        bool spacious = density == HomeCardDensity.Spacious;
        bool ultraNarrowEffects = sizeClass == HomeSlotSizeClass.Wide && narrowLayout && lastWorkspaceWidth > 0 && lastWorkspaceWidth < 580;
        bool horizontalGroups = (sizeClass is HomeSlotSizeClass.Wide or HomeSlotSizeClass.Hero) && !ultraNarrowEffects;
        bool inlineGroups = ultraNarrowEffects || sizeClass is HomeSlotSizeClass.Medium or HomeSlotSizeClass.RightTop or HomeSlotSizeClass.Compact;
        bool compactSlot = sizeClass == HomeSlotSizeClass.Compact;

        EffectsHeaderIcon.FontSize = spacious ? 15 : 14;
        EffectsHeaderTitle.FontSize = spacious ? 15 : 14;

        SingingEffectsCard.Padding = (sizeClass, spacious) switch
        {
            (HomeSlotSizeClass.Wide, true) => new Thickness(18, 8, 18, 8),
            (HomeSlotSizeClass.Hero, true) => new Thickness(16, 10, 16, 10),
            (_, true) => new Thickness(16, 10, 16, 10),
            (HomeSlotSizeClass.Hero, false) => new Thickness(16, 10, 16, 10),
            (HomeSlotSizeClass.Compact, false) => new Thickness(12, 8, 12, 6),
            (HomeSlotSizeClass.Medium, false) or (HomeSlotSizeClass.RightTop, false) => new Thickness(14, 8, 14, 8),
            _ => new Thickness(14, 6, 14, 6)
        };
        SingingEffectsCard.RowSpacing = compactSlot && !spacious ? 2 : spacious ? 4 : 2;

        bool enableScroll = (compactSlot && !spacious) || ultraNarrowEffects;
        SingingEffectsScroll.VerticalScrollMode = enableScroll ? ScrollMode.Enabled : ScrollMode.Disabled;
        SingingEffectsScroll.VerticalScrollBarVisibility = enableScroll ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        SingingEffectsBody.VerticalAlignment = enableScroll ? VerticalAlignment.Top : VerticalAlignment.Center;

        if (horizontalGroups)
        {
            EffectsRow0.Height = GridLength.Auto;
            EffectsRow1.Height = new GridLength(0);
            EffectsRow2.Height = new GridLength(0);
            SingingEffectsBody.RowSpacing = 0;

            Grid.SetRow(EffectsTrackGroup, 0);
            Grid.SetColumn(EffectsTrackGroup, 0);
            Grid.SetRow(EffectsPitchGroup, 0);
            Grid.SetColumn(EffectsPitchGroup, 1);
            Grid.SetRow(EffectsReverbGroup, 0);
            Grid.SetColumn(EffectsReverbGroup, 2);

            if (spacious)
            {
                // Center tactile fixed-size control groups cleanly so buttons never flatten into wide pancakes.
                SingingEffectsBody.HorizontalAlignment = HorizontalAlignment.Center;
                SingingEffectsBody.MaxWidth = 960;
                SingingEffectsBody.ColumnSpacing = 32;
                EffectsCol0.Width = GridLength.Auto;
                EffectsCol1.Width = GridLength.Auto;
                EffectsCol2.Width = GridLength.Auto;

                EffectsTrackGroup.MaxWidth = double.PositiveInfinity;
                EffectsPitchGroup.MaxWidth = double.PositiveInfinity;
                EffectsReverbGroup.MaxWidth = double.PositiveInfinity;

                EffectsTrackControls.ColumnSpacing = 8;
                EffectsOriginalToggle.Width = 92;
                EffectsOriginalToggle.MaxWidth = 92;
                EffectsOriginalToggle.Height = 34;
                EffectsOriginalToggle.FontSize = 13;
                EffectsAccompToggle.Width = 92;
                EffectsAccompToggle.MaxWidth = 92;
                EffectsAccompToggle.Height = 34;
                EffectsAccompToggle.FontSize = 13;

                EffectsPitchControls.ColumnSpacing = 6;
                EffectsFlatButton.Width = 52;
                EffectsFlatButton.MaxWidth = 52;
                EffectsFlatButton.Height = 34;
                EffectsFlatButton.FontSize = 14;
                EffectsNaturalButton.Width = 52;
                EffectsNaturalButton.MaxWidth = 52;
                EffectsNaturalButton.Height = 34;
                EffectsNaturalButton.FontSize = 14;
                EffectsSharpButton.Width = 52;
                EffectsSharpButton.MaxWidth = 52;
                EffectsSharpButton.Height = 34;
                EffectsSharpButton.FontSize = 14;

                PitchPillBorder.Height = 22;
                PitchPillBorder.MinWidth = 56;
                PitchDisplayText.FontSize = 11.5;

                EffectsTrackLabel.FontSize = 12;
                EffectsPitchLabel.FontSize = 12;
                EffectsReverbLabel.FontSize = 12;
                EffectsReverbValueText.FontSize = 12;
                EffectsReverbInlineValue.FontSize = 12;

                ReverbSlider.Width = 210;
                ReverbSlider.MaxWidth = 240;
            }
            else
            {
                SingingEffectsBody.HorizontalAlignment = HorizontalAlignment.Stretch;
                SingingEffectsBody.MaxWidth = 820;
                SingingEffectsBody.ColumnSpacing = 20;
                EffectsCol0.Width = new GridLength(1, GridUnitType.Star);
                EffectsCol1.Width = new GridLength(1.06, GridUnitType.Star);
                EffectsCol2.Width = new GridLength(1, GridUnitType.Star);

                EffectsTrackGroup.MaxWidth = 192;
                EffectsPitchGroup.MaxWidth = 180;
                EffectsReverbGroup.MaxWidth = 220;

                EffectsTrackControls.ColumnSpacing = 6;
                EffectsOriginalToggle.Width = double.NaN;
                EffectsOriginalToggle.MaxWidth = 92;
                EffectsOriginalToggle.Height = 30;
                EffectsOriginalToggle.FontSize = 12;
                EffectsAccompToggle.Width = double.NaN;
                EffectsAccompToggle.MaxWidth = 92;
                EffectsAccompToggle.Height = 30;
                EffectsAccompToggle.FontSize = 12;

                EffectsPitchControls.ColumnSpacing = 4;
                EffectsFlatButton.Width = double.NaN;
                EffectsFlatButton.MaxWidth = 56;
                EffectsFlatButton.Height = 30;
                EffectsFlatButton.FontSize = 13;
                EffectsNaturalButton.Width = double.NaN;
                EffectsNaturalButton.MaxWidth = 56;
                EffectsNaturalButton.Height = 30;
                EffectsNaturalButton.FontSize = 13;
                EffectsSharpButton.Width = double.NaN;
                EffectsSharpButton.MaxWidth = 56;
                EffectsSharpButton.Height = 30;
                EffectsSharpButton.FontSize = 13;

                PitchPillBorder.Height = double.NaN;
                PitchPillBorder.MinWidth = 54;
                PitchDisplayText.FontSize = 11;

                EffectsTrackLabel.FontSize = 12;
                EffectsPitchLabel.FontSize = 12;
                EffectsReverbLabel.FontSize = 12;
                EffectsReverbValueText.FontSize = 12;
                EffectsReverbInlineValue.FontSize = 12;

                ReverbSlider.Width = double.NaN;
                ReverbSlider.MaxWidth = double.PositiveInfinity;
            }
        }
        else
        {
            SingingEffectsBody.HorizontalAlignment = HorizontalAlignment.Stretch;
            SingingEffectsBody.MaxWidth = spacious ? 420 : double.PositiveInfinity;
            EffectsCol0.Width = new GridLength(1, GridUnitType.Star);
            EffectsCol1.Width = new GridLength(0);
            EffectsCol2.Width = new GridLength(0);
            EffectsRow0.Height = GridLength.Auto;
            EffectsRow1.Height = GridLength.Auto;
            EffectsRow2.Height = GridLength.Auto;
            SingingEffectsBody.ColumnSpacing = 0;
            SingingEffectsBody.RowSpacing = compactSlot && !spacious ? 4
                : sizeClass == HomeSlotSizeClass.Tall ? (spacious ? 14 : 12)
                : spacious ? 8 : 6;

            EffectsTrackGroup.MaxWidth = double.PositiveInfinity;
            EffectsPitchGroup.MaxWidth = double.PositiveInfinity;
            EffectsReverbGroup.MaxWidth = double.PositiveInfinity;

            double buttonHeight = spacious ? 32 : 28;
            double trackFontSize = 12;
            double pitchFontSize = 13;

            EffectsTrackControls.ColumnSpacing = spacious ? 8 : 6;
            EffectsOriginalToggle.Width = double.NaN;
            EffectsOriginalToggle.MaxWidth = spacious ? 108 : 92;
            EffectsOriginalToggle.Height = buttonHeight;
            EffectsOriginalToggle.FontSize = trackFontSize;
            EffectsAccompToggle.Width = double.NaN;
            EffectsAccompToggle.MaxWidth = spacious ? 108 : 92;
            EffectsAccompToggle.Height = buttonHeight;
            EffectsAccompToggle.FontSize = trackFontSize;

            EffectsPitchControls.ColumnSpacing = spacious ? 6 : 4;
            EffectsFlatButton.Width = double.NaN;
            EffectsFlatButton.MaxWidth = spacious ? 60 : 54;
            EffectsFlatButton.Height = buttonHeight;
            EffectsFlatButton.FontSize = pitchFontSize;
            EffectsNaturalButton.Width = double.NaN;
            EffectsNaturalButton.MaxWidth = spacious ? 60 : 54;
            EffectsNaturalButton.Height = buttonHeight;
            EffectsNaturalButton.FontSize = pitchFontSize;
            EffectsSharpButton.Width = double.NaN;
            EffectsSharpButton.MaxWidth = spacious ? 60 : 54;
            EffectsSharpButton.Height = buttonHeight;
            EffectsSharpButton.FontSize = pitchFontSize;

            PitchPillBorder.Height = spacious ? 22 : double.NaN;
            PitchDisplayText.FontSize = 11.5;

            EffectsTrackLabel.FontSize = 12;
            EffectsPitchLabel.FontSize = 12;
            EffectsReverbLabel.FontSize = 12;
            EffectsReverbValueText.FontSize = 12;
            EffectsReverbInlineValue.FontSize = 12;

            ReverbSlider.Width = double.NaN;
            ReverbSlider.MaxWidth = double.PositiveInfinity;

            Grid.SetRow(EffectsTrackGroup, 0);
            Grid.SetColumn(EffectsTrackGroup, 0);
            Grid.SetRow(EffectsPitchGroup, 1);
            Grid.SetColumn(EffectsPitchGroup, 0);
            Grid.SetRow(EffectsReverbGroup, 2);
            Grid.SetColumn(EffectsReverbGroup, 0);
        }

        if (inlineGroups)
        {
            EffectsTrackGroup.ColumnSpacing = 8;
            EffectsTrackGroup.RowSpacing = 0;
            EffectsTrackCol0.Width = new GridLength(spacious ? 48 : 44);
            EffectsTrackCol1.Width = new GridLength(1, GridUnitType.Star);
            EffectsTrackLabel.Text = "音轨";
            Grid.SetRow(EffectsTrackControls, 0);
            Grid.SetColumn(EffectsTrackControls, 1);

            EffectsPitchGroup.ColumnSpacing = 8;
            EffectsPitchGroup.RowSpacing = 0;
            EffectsPitchCol0.Width = GridLength.Auto;
            EffectsPitchCol1.Width = new GridLength(1, GridUnitType.Star);
            EffectsPitchHeader.ColumnSpacing = 0;
            EffectsPitchLabel.Visibility = Visibility.Collapsed;
            PitchPillBorder.MinWidth = spacious ? 52 : 48;
            Grid.SetRow(EffectsPitchControls, 0);
            Grid.SetColumn(EffectsPitchControls, 1);

            EffectsReverbGroup.ColumnSpacing = 8;
            EffectsReverbGroup.RowSpacing = 0;
            EffectsReverbCol0.Width = new GridLength(spacious ? 48 : 44);
            EffectsReverbCol1.Width = new GridLength(1, GridUnitType.Star);
            EffectsReverbValueText.Visibility = Visibility.Collapsed;
            EffectsReverbInlineValue.Visibility = Visibility.Visible;
            Grid.SetRow(EffectsReverbControls, 0);
            Grid.SetColumn(EffectsReverbControls, 1);
        }
        else
        {
            EffectsTrackGroup.ColumnSpacing = 0;
            EffectsTrackGroup.RowSpacing = spacious ? 4 : 3;
            EffectsTrackCol0.Width = new GridLength(1, GridUnitType.Star);
            EffectsTrackCol1.Width = new GridLength(0);
            EffectsTrackLabel.Text = "原唱 / 伴唱";
            Grid.SetRow(EffectsTrackControls, 1);
            Grid.SetColumn(EffectsTrackControls, 0);

            EffectsPitchGroup.ColumnSpacing = 0;
            EffectsPitchGroup.RowSpacing = spacious ? 4 : 3;
            EffectsPitchCol0.Width = new GridLength(1, GridUnitType.Star);
            EffectsPitchCol1.Width = new GridLength(0);
            EffectsPitchHeader.ColumnSpacing = 6;
            EffectsPitchLabel.Visibility = Visibility.Visible;
            PitchPillBorder.MinWidth = spacious ? 56 : 54;
            Grid.SetRow(EffectsPitchControls, 1);
            Grid.SetColumn(EffectsPitchControls, 0);

            EffectsReverbGroup.ColumnSpacing = 0;
            EffectsReverbGroup.RowSpacing = spacious ? 4 : 3;
            EffectsReverbCol0.Width = new GridLength(1, GridUnitType.Star);
            EffectsReverbCol1.Width = new GridLength(0);
            EffectsReverbValueText.Visibility = Visibility.Visible;
            EffectsReverbInlineValue.Visibility = Visibility.Collapsed;
            Grid.SetRow(EffectsReverbControls, 1);
            Grid.SetColumn(EffectsReverbControls, 0);
        }
    }

    private void ApplyEarMonitoringLayout(HomeSlotSizeClass sizeClass, HomeCardDensity density)
    {
        bool spacious = density == HomeCardDensity.Spacious;
        bool compactSlot = sizeClass == HomeSlotSizeClass.Compact;

        EarMonitoringHeaderIcon.FontSize = spacious ? 15 : 14;
        EarMonitoringHeaderTitle.FontSize = spacious ? 15 : 14;
        MonitoringToggleSwitch.FontSize = 13;
        MonitoringToggleSwitch.OnContent = compactSlot && !spacious ? "" : "已开启";
        MonitoringToggleSwitch.OffContent = compactSlot && !spacious ? "" : "已关闭";

        EarMonitoringBody.HorizontalAlignment = HorizontalAlignment.Stretch;
        EarMonitoringBody.VerticalAlignment = VerticalAlignment.Center;
        MonitoringHintText.TextAlignment = TextAlignment.Left;

        if (spacious)
        {
            bool hideHint = sizeClass is HomeSlotSizeClass.Compact or HomeSlotSizeClass.Wide;
            EarMonitoringCard.Padding = hideHint ? new Thickness(18, 10, 18, 10) : new Thickness(16, 10, 16, 10);
            EarMonitoringCard.RowSpacing = hideHint ? 6 : 6;
            EarMonitoringBody.MaxWidth = sizeClass == HomeSlotSizeClass.Wide ? 640 : 420;
            EarMonitoringBody.RowSpacing = hideHint ? 0 : 8;

            MonitoringHintText.Visibility = hideHint ? Visibility.Collapsed : Visibility.Visible;
            MonitoringHintText.FontSize = 12;
            MonitoringHintText.MaxLines = 2;

            MicLevelPanel.Padding = new Thickness(12, 8, 12, 8);
            MicLevelPanel.CornerRadius = new CornerRadius(6);
            MicLevelLabelText.FontSize = 12;
            MicLevelPercentText.FontSize = 12;
            MicLevelStateText.FontSize = 12;
            MicLevelBar.Height = 6;
            return;
        }

        EarMonitoringBody.MaxWidth = double.PositiveInfinity;
        MonitoringHintText.FontSize = 12;
        MicLevelPanel.CornerRadius = new CornerRadius(6);
        MicLevelLabelText.FontSize = 12;
        MicLevelPercentText.FontSize = 12;
        MicLevelStateText.FontSize = 12;
        MicLevelBar.Height = 6;

        switch (sizeClass)
        {
            case HomeSlotSizeClass.Compact:
                EarMonitoringCard.Padding = new Thickness(12, 8, 12, 8);
                EarMonitoringCard.RowSpacing = 4;
                EarMonitoringBody.RowSpacing = 0;
                MonitoringHintText.Visibility = Visibility.Collapsed;
                MicLevelPanel.Padding = new Thickness(10, 6, 10, 6);
                break;

            case HomeSlotSizeClass.Wide:
                EarMonitoringCard.Padding = new Thickness(14, 8, 14, 8);
                EarMonitoringCard.RowSpacing = 4;
                EarMonitoringBody.RowSpacing = 0;
                MonitoringHintText.Visibility = Visibility.Collapsed;
                MicLevelPanel.Padding = new Thickness(10, 6, 10, 6);
                break;

            case HomeSlotSizeClass.Medium:
            case HomeSlotSizeClass.RightTop:
                EarMonitoringCard.Padding = new Thickness(14, 8, 14, 8);
                EarMonitoringCard.RowSpacing = 4;
                EarMonitoringBody.RowSpacing = 6;
                MonitoringHintText.Visibility = Visibility.Visible;
                MonitoringHintText.MaxLines = 1;
                MicLevelPanel.Padding = new Thickness(10, 6, 10, 6);
                break;

            case HomeSlotSizeClass.Hero:
                EarMonitoringCard.Padding = new Thickness(16, 10, 16, 10);
                EarMonitoringCard.RowSpacing = 6;
                EarMonitoringBody.RowSpacing = 8;
                MonitoringHintText.Visibility = Visibility.Visible;
                MonitoringHintText.MaxLines = 2;
                MicLevelPanel.Padding = new Thickness(12, 8, 12, 8);
                break;

            default:
                EarMonitoringCard.Padding = new Thickness(14, 10, 14, 10);
                EarMonitoringCard.RowSpacing = 6;
                EarMonitoringBody.RowSpacing = 8;
                MonitoringHintText.Visibility = Visibility.Visible;
                MonitoringHintText.MaxLines = 2;
                MicLevelPanel.Padding = new Thickness(10, 8, 10, 8);
                break;
        }
    }

    private void ApplyPendingQueueLayout(HomeSlotSizeClass sizeClass, HomeCardDensity density)
    {
        bool spacious = density == HomeCardDensity.Spacious;
        bool tight = sizeClass is HomeSlotSizeClass.Compact or HomeSlotSizeClass.Wide;

        QueueHeaderIcon.FontSize = spacious ? 15 : 14;
        QueueHeaderTitle.FontSize = spacious ? 15 : 14;
        HomeQueueCount.FontSize = spacious ? 14 : 13;

        if (tight)
        {
            if (spacious)
            {
                QueueHeaderGrid.Margin = new Thickness(16, 10, 16, 0);
                HomeQueueCurrentArea.Margin = new Thickness(12, 6, 12, 0);
                HomeQueueSongs.Padding = new Thickness(10, 0, 10, 0);
                HomeQueueEmpty.Orientation = sizeClass == HomeSlotSizeClass.Wide
                    ? Orientation.Horizontal
                    : Orientation.Vertical;
                HomeQueueEmpty.Spacing = 8;
                HomeQueueEmptyIcon.FontSize = 22;
                HomeQueueEmptyTitle.FontSize = 13;
            }
            else
            {
                QueueHeaderGrid.Margin = new Thickness(12, 8, 12, 0);
                HomeQueueCurrentArea.Margin = new Thickness(8, 4, 8, 0);
                HomeQueueSongs.Padding = new Thickness(6, 0, 6, 0);
                HomeQueueEmpty.Orientation = Orientation.Horizontal;
                HomeQueueEmpty.Spacing = 8;
                HomeQueueEmptyIcon.FontSize = 18;
                HomeQueueEmptyTitle.FontSize = 13;
            }
            return;
        }

        if (spacious)
        {
            QueueHeaderGrid.Margin = new Thickness(18, 12, 18, 0);
            HomeQueueCurrentArea.Margin = new Thickness(14, 8, 14, 0);
            HomeQueueSongs.Padding = new Thickness(10, 0, 10, 0);
            HomeQueueEmpty.Orientation = Orientation.Vertical;
            HomeQueueEmpty.Spacing = 6;
            HomeQueueEmptyIcon.FontSize = 28;
            HomeQueueEmptyTitle.FontSize = 13;
            return;
        }

        bool hero = sizeClass == HomeSlotSizeClass.Hero;
        QueueHeaderGrid.Margin = hero ? new Thickness(16, 12, 16, 0) : new Thickness(14, 10, 14, 0);
        HomeQueueCurrentArea.Margin = hero ? new Thickness(12, 6, 12, 0) : new Thickness(10, 6, 10, 0);
        HomeQueueSongs.Padding = hero ? new Thickness(10, 0, 10, 0) : new Thickness(8, 0, 8, 0);
        HomeQueueEmpty.Orientation = Orientation.Vertical;
        HomeQueueEmpty.Spacing = 6;
        HomeQueueEmptyIcon.FontSize = 24;
        HomeQueueEmptyTitle.FontSize = 13;
    }
}
