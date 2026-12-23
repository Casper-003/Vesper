using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace Vesper.App;

public sealed partial class HomeContent
{
    private int? hoveredCardIndex;
    private double lastNonZeroVocalVolume = 20;
    private double lastNonZeroBgmVolume = 60;

    private void InitializeCardInteractions()
    {
        for (int i = 0; i < cards.Length; i++)
        {
            int index = i;
            Border card = cards[index];
            card.PointerEntered += (_, _) => OnCardPointerEntered(index);
            card.PointerExited += (_, args) => OnCardPointerExited(index, args);
            card.PointerCaptureLost += (_, args) => OnCardPointerCaptureLost(index, args);
        }

        SyncMuteIcons();
    }

    private void ClearCardHoverState()
    {
        if (hoveredCardIndex is null) return;
        hoveredCardIndex = null;
        ApplyCardChromeTheme();
    }

    private void OnCardPointerEntered(int index)
    {
        if (!initialized || hoveredCardIndex == index) return;
        hoveredCardIndex = index;
        ApplyCardChromeTheme();
    }

    private void OnCardPointerExited(int index, PointerRoutedEventArgs e)
    {
        if (!initialized) return;
        if (!ReferenceEquals(cards[index], SingingPreviewBorder) && IsPointerInsideCard(index, e)) return;
        if (hoveredCardIndex == index)
        {
            hoveredCardIndex = null;
            ApplyCardChromeTheme();
        }
    }

    private void OnCardPointerCaptureLost(int index, PointerRoutedEventArgs e)
    {
        if (!initialized) return;
        if (!ReferenceEquals(cards[index], SingingPreviewBorder) && IsPointerInsideCard(index, e)) return;
        if (hoveredCardIndex == index)
        {
            hoveredCardIndex = null;
            ApplyCardChromeTheme();
        }
    }

    private bool IsPointerInsideCard(int index, PointerRoutedEventArgs e)
    {
        Border card = cards[index];
        if (card.ActualWidth <= 0 || card.ActualHeight <= 0) return false;
        Point point = e.GetCurrentPoint(card).Position;
        return point.X >= 0 && point.Y >= 0 && point.X <= card.ActualWidth && point.Y <= card.ActualHeight;
    }

    private void OnVocalMuteClicked(object sender, RoutedEventArgs e)
    {
        if (!initialized || controller is null) return;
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
        if (!initialized || controller is null) return;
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
            ToolTipService.SetToolTip(VocalMuteButton, "取消静音");
            AutomationProperties.SetName(VocalMuteButton, "恢复人声音量");
        }
        else
        {
            VocalMuteIcon.Glyph = "\uE720";
            ToolTipService.SetToolTip(VocalMuteButton, "静音");
            AutomationProperties.SetName(VocalMuteButton, "静音人声");
        }

        if (bgm <= 0.5)
        {
            BgmMuteIcon.Glyph = "\uE74F";
            ToolTipService.SetToolTip(BgmMuteButton, "取消静音");
            AutomationProperties.SetName(BgmMuteButton, "恢复伴奏音量");
        }
        else
        {
            BgmMuteIcon.Glyph = "\uE767";
            ToolTipService.SetToolTip(BgmMuteButton, "静音");
            AutomationProperties.SetName(BgmMuteButton, "静音伴奏");
        }
    }
}
