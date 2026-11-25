using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace Vesper.App;

public sealed partial class HomeContent
{
    private const string VolumeWheelTooltip = "悬停滚轮调节音量（每格 ±2%，按住 Shift ±1%）";

    private int? hoveredSlotIndex;
    private double lastNonZeroVocalVolume = 20;
    private double lastNonZeroBgmVolume = 60;

    private static bool IsWheelControllableCard(HomeCardKind kind) =>
        kind is HomeCardKind.VocalVolume or HomeCardKind.BgmVolume;

    private void InitializeCardInteractions()
    {
        for (int i = 0; i < HomeBentoLayout.SlotCount; i++)
        {
            int slotIndex = i;
            Border slot = slotBorders[slotIndex];
            slot.SizeChanged += (_, _) =>
            {
                if (initialized) ApplyCardForSlot(slotIndex);
            };
            slot.PointerEntered += (_, _) => OnSlotPointerEntered(slotIndex);
            slot.PointerExited += (_, args) => OnSlotPointerExited(slotIndex, args);
            slot.PointerCaptureLost += (_, args) => OnSlotPointerCaptureLost(slotIndex, args);
        }

        // Transparent surface ensures hover tooltips and wheel events work across empty card padding too.
        VocalVolumeCard.Background = new SolidColorBrush(Colors.Transparent);
        BgmVolumeCard.Background = new SolidColorBrush(Colors.Transparent);

        ToolTipService.SetToolTip(VocalVolumeCard, VolumeWheelTooltip);
        ToolTipService.SetToolTip(BgmVolumeCard, VolumeWheelTooltip);

        VocalVolumeCard.PointerWheelChanged += OnVocalCardPointerWheelChanged;
        BgmVolumeCard.PointerWheelChanged += OnBgmCardPointerWheelChanged;

        SyncMuteIcons();
    }

    private void ClearCardHoverState()
    {
        if (hoveredSlotIndex is null) return;
        hoveredSlotIndex = null;
        ApplySlotChromeTheme();
    }

    private void OnSlotPointerEntered(int slotIndex)
    {
        if (!initialized || isEditing) return;
        if (hoveredSlotIndex == slotIndex) return;
        hoveredSlotIndex = slotIndex;
        ApplySlotChromeTheme();
    }

    private void OnSlotPointerExited(int slotIndex, PointerRoutedEventArgs e)
    {
        if (!initialized) return;
        if (IsPointerInsideSlot(slotIndex, e)) return;
        if (hoveredSlotIndex == slotIndex)
        {
            hoveredSlotIndex = null;
            ApplySlotChromeTheme();
        }
    }

    private void OnSlotPointerCaptureLost(int slotIndex, PointerRoutedEventArgs e)
    {
        if (!initialized) return;
        if (IsPointerInsideSlot(slotIndex, e)) return;
        if (hoveredSlotIndex == slotIndex)
        {
            hoveredSlotIndex = null;
            ApplySlotChromeTheme();
        }
    }

    private bool IsPointerInsideSlot(int slotIndex, PointerRoutedEventArgs e)
    {
        Border slot = slotBorders[slotIndex];
        if (slot.ActualWidth <= 0 || slot.ActualHeight <= 0) return false;
        Point point = e.GetCurrentPoint(slot).Position;
        return point.X >= 0 && point.Y >= 0 && point.X <= slot.ActualWidth && point.Y <= slot.ActualHeight;
    }

    private void OnVocalCardPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!initialized || isEditing || controller is null) return;
        double deltaStep = CalculateVolumeWheelDelta(sender as UIElement, e);
        if (deltaStep == 0) return;

        double next = Math.Clamp(Math.Round(controller.VocalVolume) + deltaStep, 0, 100);
        if (next > 0.5) lastNonZeroVocalVolume = next;
        controller.VocalVolume = next;
        SyncMuteIcons();
        e.Handled = true;
    }

    private void OnBgmCardPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!initialized || isEditing || controller is null) return;
        double deltaStep = CalculateVolumeWheelDelta(sender as UIElement, e);
        if (deltaStep == 0) return;

        double next = Math.Clamp(Math.Round(controller.BgmVolume) + deltaStep, 0, 100);
        if (next > 0.5) lastNonZeroBgmVolume = next;
        controller.BgmVolume = next;
        SyncMuteIcons();
        e.Handled = true;
    }

    private static double CalculateVolumeWheelDelta(UIElement? relativeTo, PointerRoutedEventArgs e)
    {
        int delta = e.GetCurrentPoint(relativeTo).Properties.MouseWheelDelta;
        if (delta == 0) return 0;

        int steps = Math.Sign(delta) * Math.Max(1, Math.Abs(delta) / 120);
        bool shiftDown = InputKeyboardSource
            .GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(CoreVirtualKeyStates.Down);
        double stepSize = shiftDown ? 1.0 : 2.0;
        return steps * stepSize;
    }

    private void OnVocalMuteClicked(object sender, RoutedEventArgs e)
    {
        if (!initialized || isEditing || controller is null) return;
        if (controller.VocalVolume > 0.5)
        {
            lastNonZeroVocalVolume = controller.VocalVolume;
            controller.VocalVolume = 0;
        }
        else
        {
            double restored = Math.Clamp(lastNonZeroVocalVolume > 0.5 ? lastNonZeroVocalVolume : 20, 1, 100);
            controller.VocalVolume = restored;
        }

        SyncMuteIcons();
    }

    private void OnBgmMuteClicked(object sender, RoutedEventArgs e)
    {
        if (!initialized || isEditing || controller is null) return;
        if (controller.BgmVolume > 0.5)
        {
            lastNonZeroBgmVolume = controller.BgmVolume;
            controller.BgmVolume = 0;
        }
        else
        {
            double restored = Math.Clamp(lastNonZeroBgmVolume > 0.5 ? lastNonZeroBgmVolume : 60, 1, 100);
            controller.BgmVolume = restored;
        }

        SyncMuteIcons();
    }

    private void SyncMuteIcons()
    {
        if (VocalMuteIcon is null || BgmMuteIcon is null || VocalMuteButton is null || BgmMuteButton is null)
            return;

        double vocal = controller?.VocalVolume ?? VocalVolumeSlider.Value;
        double bgm = controller?.BgmVolume ?? BgmVolumeSlider.Value;

        if (vocal <= 0.5)
        {
            VocalMuteIcon.Glyph = "\uE74F";
            ToolTipService.SetToolTip(VocalMuteButton, "恢复人声音量");
            AutomationProperties.SetName(VocalMuteButton, "恢复人声音量");
        }
        else
        {
            VocalMuteIcon.Glyph = "\uE720";
            ToolTipService.SetToolTip(VocalMuteButton, "静音人声");
            AutomationProperties.SetName(VocalMuteButton, "静音人声");
        }

        if (bgm <= 0.5)
        {
            BgmMuteIcon.Glyph = "\uE74F";
            ToolTipService.SetToolTip(BgmMuteButton, "恢复伴奏音量");
            AutomationProperties.SetName(BgmMuteButton, "恢复伴奏音量");
        }
        else
        {
            BgmMuteIcon.Glyph = "\uE767";
            ToolTipService.SetToolTip(BgmMuteButton, "静音伴奏");
            AutomationProperties.SetName(BgmMuteButton, "静音伴奏");
        }
    }
}
