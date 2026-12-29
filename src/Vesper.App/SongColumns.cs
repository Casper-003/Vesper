using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Vesper.Core;

namespace Vesper.App;

public sealed partial class MainWindow
{
    internal SongColumnPreferences ColumnPreferences { get; private set; } = new();
    internal event Action? ColumnPreferencesChanged;

    internal void ChangeColumns(SongColumnPreferences value, bool save)
    {
        if (ColumnPreferences != value)
        {
            ColumnPreferences = value;
            ColumnPreferencesChanged?.Invoke();
        }
        if (save && ready) SavePreferences();
    }

    private void InitializeColumns(ShellPreferences preferences)
    {
        ColumnPreferences = preferences.SongColumns ?? new();
        ShowComposerSwitch.IsOn = ColumnPreferences.ShowComposer;
        ShowYearSwitch.IsOn = ColumnPreferences.ShowYear;
        ShowComposerSwitch.RegisterPropertyChangedCallback(ToggleSwitch.IsOnProperty, ToggleColumn);
        ShowYearSwitch.RegisterPropertyChangedCallback(ToggleSwitch.IsOnProperty, ToggleColumn);
        ResetColumnWidths.Click += (_, _) => ChangeColumns(ColumnPreferences.ResetWidths(), true);

        void ToggleColumn(DependencyObject sender, DependencyProperty property) =>
            ChangeColumns(ColumnPreferences with { ShowComposer = ShowComposerSwitch.IsOn, ShowYear = ShowYearSwitch.IsOn }, true);
    }
}

internal sealed class SongColumns
{
    private readonly MainWindow host;
    private readonly Grid header;
    private readonly ListView list;
    private readonly SongTableKind kind;
    private readonly HashSet<SongRowSurface> rows = [];
    private SongColumnLayout layout;
    private bool renumberPending;
    private const double NumberWidth = 40, ActionWidth = 36, StarWidth = 26, Padding = 12;
    internal MainWindow Host => host;

    internal SongColumns(MainWindow host, ListView list, Grid header, SongTableKind kind = SongTableKind.Catalog)
    {
        this.host = host;
        this.list = list;
        this.header = header;
        this.kind = kind;
        list.Tag = this;
        string[] names = ["#", "歌曲", "艺人", "专辑", "作曲家", "年份", "时长"];
        for (int i = 0; i < names.Length; i++)
        {
            var label = new TextBlock
            {
                Text = names[i], TextAlignment = i == 0 ? TextAlignment.Center : i == names.Length - 1 ? TextAlignment.Right : TextAlignment.Left,
                Style = (Style)Application.Current.Resources["SongColumnLabelStyle"]
            };
            Grid.SetColumn(label, i + 1);
            header.Children.Add(label);
        }
        for (int i = 0; i < SongColumnLayout.Duration; i++)
        {
            var boundary = new Boundary(this, i);
            Grid.SetColumn(boundary, i + 2);
            header.Children.Add(boundary);
        }
        layout = Measure();
        Apply(header);
        list.SizeChanged += (_, _) => Refresh();
        list.Loaded += (_, _) =>
        {
            host.ColumnPreferencesChanged -= Refresh;
            host.ColumnPreferencesChanged += Refresh;
            Refresh();
        };
        // Reparenting a cached page can deliver its earlier Unloaded after the next Loaded.
        list.Unloaded += (_, _) => { if (!list.IsLoaded) host.ColumnPreferencesChanged -= Refresh; };
        list.Items.VectorChanged += (_, _) =>
        {
            if (renumberPending || !list.IsLoaded) return;
            renumberPending = true;
            list.DispatcherQueue.TryEnqueue(() =>
            {
                renumberPending = false;
                foreach (var row in rows) Number(row);
            });
        };
    }

    private SongColumnLayout Measure() => new(host.ColumnPreferences, kind,
        list.ActualWidth - 2 * Padding - StarWidth - NumberWidth - ActionWidth);

    private void Refresh()
    {
        layout = Measure();
        Apply(header);
        foreach (var row in rows) Apply(row);
    }

    private void Apply(Grid grid)
    {
        var columns = grid.ColumnDefinitions;
        if (columns.Count == 0)
        {
            foreach (double width in new double[] { StarWidth, NumberWidth, 0, 0, 0, 0, 0, 0, ActionWidth })
                columns.Add(new ColumnDefinition { Width = new GridLength(width) });
        }
        for (int i = 0; i < layout.Widths.Length; i++)
        {
            var width = layout.Widths[i] > 0 ? new GridLength(layout.Widths[i], GridUnitType.Star) : new GridLength(0);
            if (columns[i + 2].Width != width) columns[i + 2].Width = width;
        }
        foreach (FrameworkElement child in grid.Children)
        {
            int column = Grid.GetColumn(child);
            if (column is >= 2 and <= 7 && Grid.GetColumnSpan(child) == 1)
                child.Visibility = layout.Widths[column - 2] > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    internal static void AttachRow(object sender, RoutedEventArgs args)
    {
        var row = (SongRowSurface)sender;
        ListViewItem? item = null;
        for (DependencyObject? node = row; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ListViewItem container) item = container;
            if (node is not ListView list) continue;
            if (item is not null && list.Tag is SongColumns table)
            {
                table.rows.Add(row);
                row.Attach(table, item);
                table.Configure(row);
            }
            break;
        }
    }

    internal void Detach(SongRowSurface row) => rows.Remove(row);

    internal void Configure(SongRowSurface row)
    {
        Apply(row);
        Number(row);
    }

    private void Number(SongRowSurface row)
    {
        if (row.Container is not { } item) return;
        int index = list.IndexFromContainer(item);
        if (index >= 0 && index < list.Items.Count)
            row.SetNumber(list.Items[index] as EntitySongRow, index);
    }

    private sealed class Boundary : Grid
    {
        private readonly Border guide = new() { Width = 1, Margin = new Thickness(0, 5, 0, 5), Opacity = 0 };
        private SongColumnLayout? start;
        private double origin;
        private uint pointer;

        internal Boundary(SongColumns owner, int left)
        {
            Width = 10;
            HorizontalAlignment = HorizontalAlignment.Right;
            Margin = new Thickness(0, 0, -5, 0);
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            guide.Background = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
            Children.Add(guide);
            ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
            PointerEntered += (_, _) => guide.Opacity = 1;
            PointerExited += (_, _) => { if (start is null) guide.Opacity = 0; };
            PointerPressed += (_, e) =>
            {
                var point = e.GetCurrentPoint(owner.header);
                if (start is not null || !point.Properties.IsLeftButtonPressed || !CapturePointer(e.Pointer)) return;
                pointer = e.Pointer.PointerId;
                origin = point.Position.X;
                start = owner.layout;
                e.Handled = true;
            };
            PointerMoved += (_, e) =>
            {
                if (start is null || pointer != e.Pointer.PointerId) return;
                owner.host.ChangeColumns(start.Drag(left, e.GetCurrentPoint(owner.header).Position.X - origin), false);
                e.Handled = true;
            };
            PointerReleased += End;
            PointerCanceled += End;
            PointerCaptureLost += End;
            Unloaded += (_, _) => Finish();

            void End(object sender, PointerRoutedEventArgs args)
            {
                if (start is null || pointer != args.Pointer.PointerId) return;
                Finish();
                ReleasePointerCapture(args.Pointer);
                args.Handled = true;
            }
            void Finish()
            {
                guide.Opacity = 0;
                if (start is null) return;
                start = null;
                owner.host.ChangeColumns(owner.host.ColumnPreferences, true);
            }
        }
    }
}
