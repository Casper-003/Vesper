using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace Vesper.App;

internal sealed class EdgeScrollBinding : IDisposable
{
    internal ScrollViewer Viewer { get; }
    internal Grid Rail { get; }
    internal ScrollBar Bar { get; }
    private readonly Border? divider;
    private readonly Action? dragEnded;
    private readonly DispatcherTimer HideTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer SettleTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private readonly List<(DependencyProperty Property, long Token)> MetricCallbacks = [];
    private readonly Dictionary<RoutedEvent, PointerEventHandler> PointerHandlers = [];
    private bool CanScroll, Hovered, Pressed, Scrolling, Syncing, disposed;
    internal bool Dragging { get; private set; }
    private double LastOffset;

    // Own the lifetime on the target. Cached pages can unload and return many times.
    internal static void Bind(FrameworkElement source, Border? divider = null, Thickness? margin = null)
    {
        if (divider is not null) divider.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(150) };
        var bar = new ScrollBar { Orientation = Orientation.Vertical, IndicatorMode = ScrollingIndicatorMode.None, IsTabStop = false, Margin = new Thickness(1, 0, 1, 0) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(bar, "垂直滚动条");
        var rail = new Grid
        {
            Width = 16, HorizontalAlignment = HorizontalAlignment.Right, Visibility = Visibility.Collapsed,
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Margin = margin ?? new Thickness(0), Tag = source, Children = { bar }
        };
        Grid.SetRow(rail, Grid.GetRow(source));
        Grid.SetColumn(rail, Grid.GetColumn(source));
        EdgeScrollBinding? binding = null;
        void Attach()
        {
            if (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(source) is not Grid host) return;
            if (!host.Children.Contains(rail)) host.Children.Add(rail);
            var viewer = source as ScrollViewer ?? MainWindow.FindChild<ScrollViewer>(source);
            if (viewer is null && source is Control control)
            {
                control.ApplyTemplate();
                viewer = MainWindow.FindChild<ScrollViewer>(source);
            }
            if (viewer is null) return;
            if (binding is not null && ReferenceEquals(binding.Viewer, viewer))
            {
                binding.Sync();
                return;
            }
            binding?.Dispose();
            binding = new(viewer, rail, bar, divider);
        }
        source.Loaded += (_, _) => Attach();
        source.SizeChanged += (_, _) =>
        {
            if (binding is null && source.IsLoaded) Attach();
        };
        // WinUI 3 can dispatch a queued Unloaded from reparenting (e.g. PageStorage -> ShellPage)
        // after the element is already loaded in its new host; ignore stale Unloaded events.
        source.Unloaded += (_, _) =>
        {
            if (source.IsLoaded) return;
            binding?.Dispose();
            binding = null;
        };
        if (source.IsLoaded) Attach();
    }

    internal EdgeScrollBinding(ScrollViewer viewer, Grid rail, ScrollBar bar, Border? divider = null, Action? dragEnded = null)
    {
        (Viewer, Rail, Bar, this.divider, this.dragEnded) = (viewer, rail, bar, divider, dragEnded);
        LastOffset = viewer.VerticalOffset;
        viewer.ViewChanged += OnViewChanged;
        viewer.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        viewer.SizeChanged += OnViewportChanged;
        Bar.Scroll += OnBarScroll;
        Rail.PointerEntered += OnRailEntered;
        Rail.PointerExited += OnRailExited;
        HideTimer.Tick += OnHideTimer;
        SettleTimer.Tick += OnSettleTimer;
        foreach (var property in new[] { ScrollViewer.ExtentHeightProperty, ScrollViewer.ViewportHeightProperty, ScrollViewer.ScrollableHeightProperty })
            MetricCallbacks.Add((property, viewer.RegisterPropertyChangedCallback(property, (_, _) => Sync())));
        TrackRailPointer(UIElement.PointerPressedEvent, OnRailPressed);
        TrackRailPointer(UIElement.PointerReleasedEvent, OnRailReleased);
        TrackRailPointer(UIElement.PointerCanceledEvent, OnRailReleased);
        TrackRailPointer(UIElement.PointerCaptureLostEvent, OnRailReleased);
        Sync();
    }

    private void TrackRailPointer(RoutedEvent routedEvent, PointerEventHandler handler)
    {
        PointerHandlers.Add(routedEvent, handler);
        Rail.AddHandler(routedEvent, handler, true);
    }

    internal void Sync()
    {
        if (disposed || Syncing) return;
        Syncing = true;
        double maximum = Math.Max(0, Viewer.ScrollableHeight);
        bool canScroll = Viewer.ViewportHeight > .5 && maximum > .5
            && Viewer.ExtentHeight > Viewer.ViewportHeight + .5;
        try
        {
            if (divider is not null)
            {
                double opacity = canScroll && Viewer.VerticalOffset > .5 ? 1 : 0;
                if (divider.Opacity != opacity) divider.Opacity = opacity;
            }
            CanScroll = canScroll;
            var desiredMode = canScroll ? ScrollMode.Enabled : ScrollMode.Disabled;
            if (Viewer.VerticalScrollMode != desiredMode) Viewer.VerticalScrollMode = desiredMode;
            double viewportSize = Math.Max(0, Viewer.ViewportHeight);
            if (Math.Abs(Bar.ViewportSize - viewportSize) > .01) Bar.ViewportSize = viewportSize;
            double largeChange = Math.Max(1, Viewer.ViewportHeight * .9);
            if (Math.Abs(Bar.LargeChange - largeChange) > .01) Bar.LargeChange = largeChange;
            if (Bar.SmallChange != 48) Bar.SmallChange = 48;
            double desiredMax = canScroll ? maximum : 0;
            if (Math.Abs(Bar.Maximum - desiredMax) > .01) Bar.Maximum = desiredMax;
            if (!Dragging)
            {
                double desiredVal = canScroll ? Math.Clamp(Viewer.VerticalOffset, 0, maximum) : 0;
                if (Math.Abs(Bar.Value - desiredVal) > .01) Bar.Value = desiredVal;
            }
            var desiredVisibility = canScroll ? Visibility.Visible : Visibility.Collapsed;
            if (Rail.Visibility != desiredVisibility) Rail.Visibility = desiredVisibility;
            if (!canScroll)
            {
                HideTimer.Stop();
                SettleTimer.Stop();
                Hovered = Pressed = Dragging = Scrolling = false;
                Bar.IndicatorMode = ScrollingIndicatorMode.None;
            }
        }
        finally { Syncing = false; }
        double offset = canScroll ? Math.Clamp(Viewer.VerticalOffset, 0, maximum) : 0;
        if (Math.Abs(offset - Viewer.VerticalOffset) > .01) Viewer.ChangeView(null, offset, null, true);
    }

    private void OnViewportChanged(object sender, SizeChangedEventArgs args)
    { Sync(); }

    private void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        Sync();
        bool moved = Math.Abs(LastOffset - Viewer.VerticalOffset) > .01;
        LastOffset = Viewer.VerticalOffset;
        Scrolling = args.IsIntermediate || Dragging;
        if (moved || Scrolling) Show();
        if (Scrolling && !Dragging)
        {
            SettleTimer.Stop();
            SettleTimer.Start();
        }
        else
        {
            SettleTimer.Stop();
            if (!Scrolling) ScheduleHide();
        }
    }

    private void OnSettleTimer(object? sender, object args)
    {
        SettleTimer.Stop();
        if (disposed || !Rail.IsLoaded) return;
        Settle();
    }

    internal void Settle()
    {
        SettleTimer.Stop();
        if (!Scrolling || Dragging) return;
        Scrolling = false;
        ScheduleHide();
    }

    private void OnBarScroll(object sender, ScrollEventArgs args)
    {
        ApplyScroll(args.ScrollEventType, args.NewValue);
    }

    internal void ApplyScroll(ScrollEventType scrollEventType, double newValue)
    {
        if (!CanScroll || Syncing) return;
        bool wasDragging = Dragging;
        Dragging = scrollEventType == ScrollEventType.ThumbTrack;
        if (scrollEventType is ScrollEventType.EndScroll or ScrollEventType.ThumbPosition) Pressed = false;
        Show();
        double target = Math.Clamp(newValue, 0, Viewer.ScrollableHeight);
        if (Math.Abs(target - Viewer.VerticalOffset) > .01)
            Viewer.ChangeView(null, target, null, true);
        if (!Dragging) { Scrolling = false; ScheduleHide(); }
        if (wasDragging && !Dragging) dragEnded?.Invoke();
    }

    private void OnRailEntered(object sender, PointerRoutedEventArgs args)
    {
        Hovered = true;
        Show();
    }

    private void OnRailExited(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(Rail).Position;
        if (point.X >= 0 && point.Y >= 0 && point.X <= Rail.ActualWidth && point.Y <= Rail.ActualHeight) return;
        Hovered = false;
        ScheduleHide();
    }

    private void OnRailPressed(object sender, PointerRoutedEventArgs args)
    {
        Pressed = true;
        Show();
    }

    private void OnRailReleased(object sender, PointerRoutedEventArgs args)
    {
        bool wasDragging = Dragging;
        Pressed = Dragging = Scrolling = false;
        ScheduleHide();
        if (wasDragging) dragEnded?.Invoke();
    }

    private void Show()
    {
        if (!CanScroll) return;
        HideTimer.Stop();
        Bar.IndicatorMode = ScrollingIndicatorMode.MouseIndicator;
    }

    private void ScheduleHide()
    {
        HideTimer.Stop();
        if (CanScroll && !Hovered && !Pressed && !Dragging && !Scrolling) HideTimer.Start();
    }

    private void OnHideTimer(object? sender, object args)
    {
        HideTimer.Stop();
        if (disposed || !Rail.IsLoaded)
        {
            SettleTimer.Stop();
            return;
        }
        if (!Hovered && !Pressed && !Dragging && !Scrolling)
            Bar.IndicatorMode = ScrollingIndicatorMode.None;
    }

    public void Dispose()
    {
        HideTimer.Stop();
        SettleTimer.Stop();
        disposed = true;
        Viewer.ViewChanged -= OnViewChanged;
        Bar.IndicatorMode = ScrollingIndicatorMode.None;
        HideTimer.Tick -= OnHideTimer;
        SettleTimer.Tick -= OnSettleTimer;
        Viewer.SizeChanged -= OnViewportChanged;
        Bar.Scroll -= OnBarScroll;
        Rail.PointerEntered -= OnRailEntered;
        Rail.PointerExited -= OnRailExited;
        foreach (var (property, token) in MetricCallbacks) Viewer.UnregisterPropertyChangedCallback(property, token);
        foreach (var (routedEvent, handler) in PointerHandlers) Rail.RemoveHandler(routedEvent, handler);
    }

}
