using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace Vesper.App;

public sealed partial class HomeContent
{
    private const double DragStartThresholdSquared = 36.0; // > 6px

    private sealed class SlotEditOverlay
    {
        internal required Border Root { get; init; }
        internal required Rectangle DashedFrame { get; init; }
        internal required Border TitlePill { get; init; }
        internal required FontIcon GripIcon { get; init; }
        internal required TextBlock TitleText { get; init; }
        internal required Border SlotNumberPill { get; init; }
        internal required TextBlock SlotNumberText { get; init; }
        internal required Border StatusBadge { get; init; }
        internal required TextBlock StatusText { get; init; }
    }

    private readonly SlotEditOverlay[] editOverlays = new SlotEditOverlay[HomeBentoLayout.SlotCount];

    private bool isEditing;
    private int? selectedSlotIndex;
    private int? hoveredEditSlot;
    private int? dragSourceSlot;
    private int? dragTargetSlot;
    private bool dragActive;
    private uint? dragPointerId;
    private Pointer? dragCapturedPointer;
    private Point dragPressPoint;
    private Border? dragGhost;
    private double dragGhostWidth;
    private double dragGhostHeight;

    private void InitializeEditOverlays()
    {
        for (int i = 0; i < HomeBentoLayout.SlotCount; i++)
        {
            int slotIndex = i;
            var dashed = new Rectangle
            {
                RadiusX = 7,
                RadiusY = 7,
                StrokeThickness = 1.5,
                StrokeDashArray = new DoubleCollection { 4, 3 },
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };

            var gripIcon = new FontIcon
            {
                Glyph = "\uE700",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            var titleText = new TextBlock
            {
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            };
            var titleStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center
            };
            titleStack.Children.Add(gripIcon);
            titleStack.Children.Add(titleText);

            var titlePill = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 4, 8, 4),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Child = titleStack
            };

            var slotNumText = new TextBlock
            {
                Text = HomeBentoLayout.VisualSlotNumber(slotIndex).ToString(),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var slotNumPill = new Border
            {
                MinWidth = 22,
                Height = 22,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 0, 5, 0),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Child = slotNumText
            };

            var topBar = new Grid { ColumnSpacing = 6 };
            topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topBar.Children.Add(titlePill);
            Grid.SetColumn(slotNumPill, 1);
            topBar.Children.Add(slotNumPill);

            var statusText = new TextBlock
            {
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var statusBadge = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 4, 10, 4),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Visibility = Visibility.Collapsed,
                Child = statusText
            };

            var overlayContent = new Grid { Padding = new Thickness(10, 8, 10, 8) };
            overlayContent.Children.Add(topBar);
            overlayContent.Children.Add(statusBadge);

            var wrapperGrid = new Grid();
            wrapperGrid.Children.Add(dashed);
            wrapperGrid.Children.Add(overlayContent);

            var overlayRoot = new Border
            {
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(2),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
                Child = wrapperGrid
            };

            overlayRoot.PointerEntered += (_, _) => OnSlotOverlayPointerEntered(slotIndex);
            overlayRoot.PointerExited += (_, _) => OnSlotOverlayPointerExited(slotIndex);
            overlayRoot.PointerPressed += (_, args) => OnSlotOverlayPointerPressed(slotIndex, args);
            overlayRoot.PointerMoved += (_, args) => OnSlotOverlayPointerMoved(args);
            overlayRoot.PointerReleased += (_, args) => OnSlotOverlayPointerReleased(args);
            overlayRoot.PointerCanceled += (_, args) => OnSlotOverlayPointerCanceled(args);
            overlayRoot.PointerCaptureLost += (_, args) => OnSlotOverlayPointerCanceled(args);

            slotRoots[slotIndex].Children.Add(overlayRoot);

            editOverlays[slotIndex] = new SlotEditOverlay
            {
                Root = overlayRoot,
                DashedFrame = dashed,
                TitlePill = titlePill,
                GripIcon = gripIcon,
                TitleText = titleText,
                SlotNumberPill = slotNumPill,
                SlotNumberText = slotNumText,
                StatusBadge = statusBadge,
                StatusText = statusText
            };
        }
    }

    private void OnEnterEditModeClicked(object sender, RoutedEventArgs e)
    {
        if (!initialized) return;
        EnterEditMode();
    }

    private void OnFinishEditModeClicked(object sender, RoutedEventArgs e)
    {
        if (!initialized) return;
        ExitEditMode();
    }

    private void OnResetLayoutClicked(object sender, RoutedEventArgs e)
    {
        if (!initialized) return;
        CleanupDragState();
        selectedSlotIndex = null;

        for (int i = 0; i < HomeBentoLayout.SlotCount; i++)
            slotCards[i] = HomeBentoLayout.DefaultOrder[i];

        RebuildSlotAssignments();
        RefreshEditOverlays();
        LayoutOrderChanged?.Invoke();
    }

    private void OnHomeKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!initialized || !isEditing || e.Key != VirtualKey.Escape) return;

        if (dragActive || dragPointerId is not null)
        {
            CleanupDragState();
            RefreshEditOverlays();
        }
        else if (selectedSlotIndex is not null)
        {
            selectedSlotIndex = null;
            RefreshEditOverlays();
        }
        else
        {
            ExitEditMode();
        }

        e.Handled = true;
    }

    private void EnterEditMode()
    {
        if (isEditing) return;

        isEditing = true;
        selectedSlotIndex = null;
        hoveredEditSlot = null;
        CleanupDragState();

        stagePointerInside = false;
        RefreshStageEnterButtonVisibility();

        EnterEditModeButton.Visibility = Visibility.Collapsed;
        ActiveEditToolbar.Visibility = Visibility.Visible;

        for (int i = 0; i < HomeBentoLayout.SlotCount; i++)
        {
            slotHosts[i].IsHitTestVisible = false;
            slotHosts[i].Opacity = 0.72;
            editOverlays[i].Root.Visibility = Visibility.Visible;
            editOverlays[i].Root.IsHitTestVisible = true;
        }

        RefreshEditOverlays();
        FinishEditModeButton.Focus(FocusState.Programmatic);
    }

    private void ExitEditMode()
    {
        if (!isEditing) return;

        CleanupDragState();
        isEditing = false;
        selectedSlotIndex = null;
        hoveredEditSlot = null;

        ActiveEditToolbar.Visibility = Visibility.Collapsed;
        EnterEditModeButton.Visibility = Visibility.Visible;

        for (int i = 0; i < HomeBentoLayout.SlotCount; i++)
        {
            slotHosts[i].IsHitTestVisible = true;
            slotHosts[i].Opacity = 1.0;
            editOverlays[i].Root.Visibility = Visibility.Collapsed;
            editOverlays[i].Root.IsHitTestVisible = false;
        }

        RefreshStageEnterButtonVisibility();
    }

    private void RefreshEditOverlays()
    {
        if (!isEditing) return;

        bool dark = ActualTheme != ElementTheme.Light;
        Color accent = Color.FromArgb(255, 0x39, 0xC5, 0xBB);
        Color accentSoft = Color.FromArgb(dark ? (byte)56 : (byte)42, 0x39, 0xC5, 0xBB);
        Color accentTarget = Color.FromArgb(dark ? (byte)74 : (byte)56, 0x39, 0xC5, 0xBB);
        Color scrimNormal = dark ? Color.FromArgb(58, 0x0B, 0x0E, 0x13) : Color.FromArgb(24, 0x0F, 0x17, 0x2A);
        Color scrimHover = dark ? Color.FromArgb(42, 0x14, 0x24, 0x26) : Color.FromArgb(30, 0x39, 0xC5, 0xBB);
        Color pillBg = dark ? Color.FromArgb(228, 0x1D, 0x22, 0x2B) : Color.FromArgb(238, 0xFF, 0xFF, 0xFF);
        Color pillBorder = dark ? Color.FromArgb(140, 0x45, 0x4E, 0x5E) : Color.FromArgb(120, 0x94, 0xA3, 0xB8);
        Color pillFg = dark ? Color.FromArgb(255, 0xF1, 0xF5, 0xF9) : Color.FromArgb(255, 0x0F, 0x17, 0x2A);
        Color mutedFg = dark ? Color.FromArgb(220, 0x94, 0xA3, 0xB8) : Color.FromArgb(220, 0x47, 0x55, 0x69);

        for (int i = 0; i < HomeBentoLayout.SlotCount; i++)
        {
            SlotEditOverlay overlay = editOverlays[i];
            HomeCardKind card = slotCards[i];
            string cardName = HomeBentoLayout.DisplayName(card);
            HomeSlotSizeClass sizeClass = HomeBentoLayout.SlotSizeClasses[i];
            bool compact = sizeClass == HomeSlotSizeClass.Compact;

            overlay.GripIcon.Foreground = new SolidColorBrush(accent);
            overlay.TitleText.Text = cardName;
            overlay.TitleText.Foreground = new SolidColorBrush(pillFg);
            overlay.TitlePill.Background = new SolidColorBrush(pillBg);
            overlay.TitlePill.BorderBrush = new SolidColorBrush(pillBorder);

            overlay.SlotNumberText.Foreground = new SolidColorBrush(mutedFg);
            overlay.SlotNumberPill.Background = new SolidColorBrush(pillBg);
            overlay.SlotNumberPill.BorderBrush = new SolidColorBrush(pillBorder);

            AutomationProperties.SetName(overlay.Root, $"槽位 {HomeBentoLayout.VisualSlotNumber(i)}：{cardName}，拖动或点击互换位置");

            bool isSelected = selectedSlotIndex == i;
            bool isDragSource = dragActive && dragSourceSlot == i;
            bool isDragTarget = dragActive && dragTargetSlot == i && dragTargetSlot != dragSourceSlot;
            bool isHover = !dragActive && hoveredEditSlot == i;

            slotHosts[i].Opacity = isDragSource ? 0.35 : 0.72;

            if (isDragTarget)
            {
                overlay.Root.Background = new SolidColorBrush(accentTarget);
                overlay.Root.BorderBrush = new SolidColorBrush(accent);
                overlay.DashedFrame.Visibility = Visibility.Collapsed;
                overlay.StatusBadge.Background = new SolidColorBrush(accent);
                overlay.StatusText.Foreground = new SolidColorBrush(Color.FromArgb(255, 0x0B, 0x16, 0x16));
                overlay.StatusText.Text = "松开互换位置";
                overlay.StatusBadge.Visibility = Visibility.Visible;
            }
            else if (isSelected)
            {
                overlay.Root.Background = new SolidColorBrush(accentSoft);
                overlay.Root.BorderBrush = new SolidColorBrush(accent);
                overlay.DashedFrame.Visibility = Visibility.Collapsed;
                overlay.StatusBadge.Background = new SolidColorBrush(accent);
                overlay.StatusText.Foreground = new SolidColorBrush(Color.FromArgb(255, 0x0B, 0x16, 0x16));
                overlay.StatusText.Text = compact ? "已选中 · 点击互换" : "已选中 · 点击目标卡片互换";
                overlay.StatusBadge.Visibility = Visibility.Visible;
            }
            else if (isDragSource)
            {
                overlay.Root.Background = new SolidColorBrush(scrimNormal);
                overlay.Root.BorderBrush = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
                overlay.DashedFrame.Visibility = Visibility.Visible;
                overlay.DashedFrame.Stroke = new SolidColorBrush(Color.FromArgb(145, 0x39, 0xC5, 0xBB));
                overlay.StatusBadge.Visibility = Visibility.Collapsed;
            }
            else if (isHover)
            {
                overlay.Root.Background = new SolidColorBrush(scrimHover);
                overlay.Root.BorderBrush = new SolidColorBrush(Color.FromArgb(200, 0x39, 0xC5, 0xBB));
                overlay.DashedFrame.Visibility = Visibility.Collapsed;

                if (selectedSlotIndex is not null)
                {
                    overlay.StatusBadge.Background = new SolidColorBrush(pillBg);
                    overlay.StatusText.Foreground = new SolidColorBrush(pillFg);
                    overlay.StatusText.Text = "点击互换位置";
                    overlay.StatusBadge.Visibility = Visibility.Visible;
                }
                else
                {
                    overlay.StatusBadge.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                overlay.Root.Background = new SolidColorBrush(scrimNormal);
                overlay.Root.BorderBrush = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
                overlay.DashedFrame.Visibility = Visibility.Visible;
                overlay.DashedFrame.Stroke = new SolidColorBrush(
                    dark ? Color.FromArgb(105, 0x39, 0xC5, 0xBB) : Color.FromArgb(125, 0x26, 0x9C, 0x94));
                overlay.StatusBadge.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void OnSlotOverlayPointerEntered(int slotIndex)
    {
        if (!isEditing || dragActive) return;
        hoveredEditSlot = slotIndex;
        RefreshEditOverlays();
    }

    private void OnSlotOverlayPointerExited(int slotIndex)
    {
        if (!isEditing || dragActive) return;
        if (hoveredEditSlot == slotIndex)
        {
            hoveredEditSlot = null;
            RefreshEditOverlays();
        }
    }

    private void OnSlotOverlayPointerPressed(int slotIndex, PointerRoutedEventArgs e)
    {
        if (!isEditing || dragPointerId is not null) return;

        var point = e.GetCurrentPoint(HomeRoot);
        if (point.Properties.IsRightButtonPressed || point.Properties.IsMiddleButtonPressed
            || !(point.Properties.IsLeftButtonPressed || point.IsInContact))
            return;

        if (!editOverlays[slotIndex].Root.CapturePointer(e.Pointer)) return;

        dragSourceSlot = slotIndex;
        dragTargetSlot = slotIndex;
        dragActive = false;
        dragPointerId = e.Pointer.PointerId;
        dragCapturedPointer = e.Pointer;
        dragPressPoint = point.Position;
        e.Handled = true;
    }

    private void OnSlotOverlayPointerMoved(PointerRoutedEventArgs e)
    {
        if (!isEditing || dragPointerId != e.Pointer.PointerId || dragSourceSlot is not int src) return;

        Point current = e.GetCurrentPoint(HomeRoot).Position;
        if (!dragActive)
        {
            double dx = current.X - dragPressPoint.X;
            double dy = current.Y - dragPressPoint.Y;
            if (dx * dx + dy * dy <= DragStartThresholdSquared) return;

            dragActive = true;
            selectedSlotIndex = null;
            CreateDragGhost(src, current);
            dragTargetSlot = FindSlotAtPoint(current);
            RefreshEditOverlays();
        }
        else
        {
            PositionDragGhost(current);
            int? hitSlot = FindSlotAtPoint(current);
            if (hitSlot != dragTargetSlot)
            {
                dragTargetSlot = hitSlot;
                RefreshEditOverlays();
            }
        }

        e.Handled = true;
    }

    private void OnSlotOverlayPointerReleased(PointerRoutedEventArgs e)
    {
        if (dragPointerId != e.Pointer.PointerId || dragSourceSlot is not int src) return;

        bool wasDrag = dragActive;
        int? target = dragTargetSlot;
        e.Handled = true;

        CleanupDragState();

        if (wasDrag)
        {
            if (target is int dst && dst != src)
                SwapSlots(src, dst);
            else
                RefreshEditOverlays();
            return;
        }

        if (selectedSlotIndex is null)
        {
            selectedSlotIndex = src;
            RefreshEditOverlays();
        }
        else if (selectedSlotIndex == src)
        {
            selectedSlotIndex = null;
            RefreshEditOverlays();
        }
        else
        {
            int first = selectedSlotIndex.Value;
            selectedSlotIndex = null;
            SwapSlots(first, src);
        }
    }

    private void OnSlotOverlayPointerCanceled(PointerRoutedEventArgs e)
    {
        if (dragPointerId != e.Pointer.PointerId) return;
        CleanupDragState();
        RefreshEditOverlays();
    }

    private void CreateDragGhost(int sourceSlot, Point pointerInRoot)
    {
        RemoveDragGhost();

        bool dark = ActualTheme != ElementTheme.Light;
        double sourceW = slotBorders[sourceSlot].ActualWidth;
        double sourceH = slotBorders[sourceSlot].ActualHeight;
        dragGhostWidth = Math.Clamp(sourceW * 0.78, 168, 248);
        dragGhostHeight = Math.Clamp(sourceH * 0.56, 60, 96);

        var grip = new FontIcon
        {
            Glyph = "\uE700",
            FontSize = 14,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0x39, 0xC5, 0xBB)),
            VerticalAlignment = VerticalAlignment.Center
        };
        var title = new TextBlock
        {
            Text = HomeBentoLayout.DisplayName(slotCards[sourceSlot]),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(dark
                ? Color.FromArgb(255, 0xF8, 0xFA, 0xFC)
                : Color.FromArgb(255, 0x0F, 0x17, 0x2A)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center
        };
        var hint = new TextBlock
        {
            Text = "拖到目标卡片松开互换",
            FontSize = 11,
            Foreground = new SolidColorBrush(dark
                ? Color.FromArgb(200, 0x94, 0xA3, 0xB8)
                : Color.FromArgb(210, 0x47, 0x55, 0x69)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };

        var headerRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        headerRow.Children.Add(grip);
        headerRow.Children.Add(title);

        var content = new StackPanel
        {
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };
        content.Children.Add(headerRow);
        content.Children.Add(hint);

        dragGhost = new Border
        {
            Width = dragGhostWidth,
            Height = dragGhostHeight,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 10, 14, 10),
            BorderThickness = new Thickness(2),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x39, 0xC5, 0xBB)),
            Background = new SolidColorBrush(dark
                ? Color.FromArgb(236, 0x1A, 0x24, 0x28)
                : Color.FromArgb(242, 0xF4, 0xFC, 0xFB)),
            Opacity = 0.94,
            IsHitTestVisible = false,
            Child = content
        };

        DragOverlayCanvas.Children.Add(dragGhost);
        PositionDragGhost(pointerInRoot);
    }

    private void PositionDragGhost(Point pointerInRoot)
    {
        if (dragGhost is null) return;
        Canvas.SetLeft(dragGhost, pointerInRoot.X - dragGhostWidth * 0.5);
        Canvas.SetTop(dragGhost, pointerInRoot.Y - dragGhostHeight * 0.5);
    }

    private void RemoveDragGhost()
    {
        if (dragGhost is null) return;
        DragOverlayCanvas.Children.Remove(dragGhost);
        dragGhost = null;
    }

    private void CleanupDragState()
    {
        int? sourceToRelease = dragSourceSlot;
        Pointer? pointerToRelease = dragCapturedPointer;

        dragPointerId = null;
        dragCapturedPointer = null;
        dragSourceSlot = null;
        dragTargetSlot = null;
        dragActive = false;

        RemoveDragGhost();

        if (sourceToRelease is int idx && pointerToRelease is not null)
        {
            try
            {
                editOverlays[idx].Root.ReleasePointerCapture(pointerToRelease);
            }
            catch
            {
                // Ignore if capture was already released by the framework.
            }
        }
    }

    private int? FindSlotAtPoint(Point pointInRoot)
    {
        for (int i = 0; i < HomeBentoLayout.SlotCount; i++)
        {
            Border slot = slotBorders[i];
            if (slot.ActualWidth < 1 || slot.ActualHeight < 1) continue;
            Rect bounds = slot.TransformToVisual(HomeRoot)
                .TransformBounds(new Rect(0, 0, slot.ActualWidth, slot.ActualHeight));
            if (bounds.Contains(pointInRoot)) return i;
        }
        return null;
    }

    private void SwapSlots(int firstIndex, int secondIndex)
    {
        if (firstIndex == secondIndex
            || firstIndex < 0 || firstIndex >= HomeBentoLayout.SlotCount
            || secondIndex < 0 || secondIndex >= HomeBentoLayout.SlotCount)
            return;

        (slotCards[firstIndex], slotCards[secondIndex]) = (slotCards[secondIndex], slotCards[firstIndex]);

        // Detach both before re-attaching so no UIElement is ever double-parented.
        slotHosts[firstIndex].Children.Clear();
        slotHosts[secondIndex].Children.Clear();

        HomeCardKind firstCard = slotCards[firstIndex];
        HomeCardKind secondCard = slotCards[secondIndex];

        slotHosts[firstIndex].Children.Add(cardElements[firstCard]);
        slotHosts[secondIndex].Children.Add(cardElements[secondCard]);

        ApplyCardSlotLayout(firstCard, HomeBentoLayout.SlotSizeClasses[firstIndex]);
        ApplyCardSlotLayout(secondCard, HomeBentoLayout.SlotSizeClasses[secondIndex]);

        ApplySlotChromeTheme();
        if (firstCard == HomeCardKind.SingingPreview || secondCard == HomeCardKind.SingingPreview)
            DispatcherQueue?.TryEnqueue(UpdateStageClipSize);

        RefreshEditOverlays();
        LayoutOrderChanged?.Invoke();
    }
}
