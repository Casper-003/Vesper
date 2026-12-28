using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private bool queueSidebarVisible = true, queueSidebarAnimating;
    private Storyboard? queueSidebarAnimation;
    private readonly RectangleGeometry queueSidebarClip = new();

    private double shellSeam;

    private void OnShellRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => RefreshShellSeam(sender);

    private void RefreshShellSeam(XamlRoot root)
    {
        double seam = Core.ShellMetrics.Seam(root.RasterizationScale);
        if (closed || Math.Abs(seam - shellSeam) < .0001) return;
        shellSeam = seam;
        ResetQueueRailPeek();
        singingPanelPeekChrome = queuePanelPeekChrome = null;
        // NavigationView caches its template resources. Update the realized host too.
        var bottom = new Thickness(0, 0, 0, seam);
        Navigation.Resources["NavigationViewContentMargin"] = bottom;
        for (DependencyObject? node = BrowserCards; node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is Grid { Name: "ContentGrid" } content)
            {
                content.Margin = bottom;
                break;
            }
        SingingShell.Margin = QueueShell.Margin = new Thickness(seam, 0, 0, 0);
        QueueShellGap.Height = new GridLength(seam);
        SingingOpenButton.Width = QueueOpenButton.Width = 34 + seam;
        SingingOpenButton.Margin = QueueOpenButton.Margin = new Thickness(-seam, 0, 0, 0);
        float toggleShift = (float)(seam * 0.5);
        SingingToggleContent.Translation = QueueToggleContent.Translation = new System.Numerics.Vector3(toggleShift, 0, 0);
        if (queueSidebarAnimating) StopQueueSidebarTransition();
        if (queueLayoutAnimating) StopQueueLayoutTransition();
        SettleQueueSidebar();
        if (activityFlyoutOpen) ShowActivityFlyout();
    }

    private Thickness DefaultBrowserHostMargin => queueSidebarVisible ? new Thickness(0) : new Thickness(0, 0, QueueCardGutter, 0);

    private void SetQueueSidebarVisible(bool visible)
    {
        if (queueSidebarVisible == visible) return;
        ResetBrowserCardTransition();
        ResetQueueRailHint();
        if (!ready || BrowserCards.ActualWidth <= 0)
        {
            StopQueueSidebarTransition();
            StopQueueLayoutTransition();
            ResetRailPreviews();
            queueSidebarVisible = visible;
            singingPanelOpen = visible && singingPanelPinned;
            queuePanelOpen = false;
            SyncQueueAvailabilityTimer();
            ClearQueueDrag();
            UpdateQueueToggle();
            Grid.SetColumnSpan(BrowserCardHost, 1);
            BrowserCardHost.Margin = DefaultBrowserHostMargin;
            QueueSidebarSlot.Opacity = visible ? 1 : 0;
            SettleQueueSidebar();
            return;
        }

        double from = QueueSidebarSlot.Visibility == Visibility.Visible ? QueueSidebarSlot.ActualWidth : QueueCardGutter;
        double fromOpacity = QueueSidebarSlot.Visibility == Visibility.Visible ? QueueSidebarSlot.Opacity : 0;
        if (queuePanelOpen && FindChild<ScrollViewer>(QueueSongs) is { } viewer) queueScrollOffset = viewer.VerticalOffset;
        QueueSidebarSlot.Width = from;
        QueueSidebarSlot.Opacity = fromOpacity;
        StopQueueSidebarTransition();
        StopQueueLayoutTransition();
        ResetRailPreviews();
        queueSidebarVisible = visible;
        singingPanelOpen = false;
        queuePanelOpen = false;
        SyncQueueAvailabilityTimer();
        ClearQueueDrag();
        UpdateQueueToggle();
        Grid.SetColumnSpan(BrowserCardHost, 1);
        BrowserCardHost.Margin = new Thickness(0);
        SingingShell.IsHitTestVisible = false;
        QueueShell.IsHitTestVisible = false;
        QueueSidebarSlot.Visibility = Visibility.Visible;
        queueSidebarAnimating = true;
        ApplyQueueSidebarWidth(from, QueueSidebarSlot.ActualHeight);

        double target = visible ? QueueSidebarWidth + QueueCardGutter : QueueCardGutter;
        double targetOpacity = visible ? 1 : 0;
        var storyboard = new Storyboard();
        var width = CreateQueueWidthAnimation(from, target);
        Storyboard.SetTarget(width, QueueSidebarSlot);
        Storyboard.SetTargetProperty(width, nameof(FrameworkElement.Width));
        storyboard.Children.Add(width);
        var fade = new DoubleAnimation
        {
            From = fromOpacity,
            To = targetOpacity,
            Duration = TimeSpan.FromMilliseconds(220),
            EnableDependentAnimation = true,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(fade, QueueSidebarSlot);
        Storyboard.SetTargetProperty(fade, nameof(UIElement.Opacity));
        storyboard.Children.Add(fade);
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(queueSidebarAnimation, storyboard)) return;
            QueueSidebarSlot.Width = target;
            QueueSidebarSlot.Opacity = targetOpacity;
            StopQueueSidebarTransition();
            if (!closed) SettleQueueSidebar();
        };
        queueSidebarAnimation = storyboard;
        storyboard.Begin();
    }

    private void StopQueueSidebarTransition()
    {
        var animation = queueSidebarAnimation;
        queueSidebarAnimation = null;
        queueSidebarAnimating = false;
        animation?.Stop();
    }

    private void OnQueueSidebarSizeChanged(object sender, SizeChangedEventArgs args)
    {
        UpdateRightSidebarFixedHeights();
        if (queueSidebarAnimating) ApplyQueueSidebarWidth(args.NewSize.Width, args.NewSize.Height);
    }

    private void ApplyQueueSidebarWidth(double width, double height)
    {
        double shellWidth = Math.Max(QueueSidebarWidth, width - QueueCardGutter);
        if (SingingShell.Width != shellWidth) SingingShell.Width = shellWidth;
        if (QueueShell.Width != shellWidth) QueueShell.Width = shellWidth;
        double contentWidth = shellWidth > QueueSidebarWidth + .5 ? Math.Max(0, shellWidth - 2) : 0;
        if (SingingCardHost.Width != contentWidth) SingingCardHost.Width = contentWidth;
        if (QueueCardHost.Width != contentWidth) QueueCardHost.Width = contentWidth;
        SingingCardHost.Opacity = contentWidth > 0 ? 1 : 0;
        QueueCardHost.Opacity = contentWidth > 0 ? 1 : 0;
        SingingCardHost.Visibility = contentWidth > 0 ? Visibility.Visible : Visibility.Collapsed;
        QueueCardHost.Visibility = contentWidth > 0 ? Visibility.Visible : Visibility.Collapsed;
        PositionSingingCard();
        UpdateSingingHostClip();
        PositionQueueCard();
        UpdateQueueHostClip();
        queueSidebarClip.Rect = new Rect(0, 0, Math.Max(0, width), Math.Max(0, height));
        QueueSidebarSlot.Clip = queueSidebarClip;
    }

    private void SettleQueueSidebar()
    {
        SingingShell.Width = double.NaN;
        QueueShell.Width = double.NaN;
        QueueSidebarSlot.Width = queueSidebarVisible ? double.NaN : 0;
        QueueSidebarSlot.Opacity = queueSidebarVisible ? 1 : 0;
        QueueSidebarSlot.Visibility = queueSidebarVisible ? Visibility.Visible : Visibility.Collapsed;
        QueueSidebarSlot.Clip = null;
        SingingShell.IsHitTestVisible = queueSidebarVisible;
        QueueShell.IsHitTestVisible = queueSidebarVisible;
        SettleQueueLayout(focusToggle: false);
        if (queueSidebarVisible && singingPanelPinned && !singingPanelOpen && ready)
            SetRightPanelsOpen(true, false);
    }
}
