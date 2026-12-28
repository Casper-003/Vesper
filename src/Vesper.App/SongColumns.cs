using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Vesper.App;

internal enum SongTableKind { Catalog, Artist, Album }

// One layout per ListView. Only a breakpoint crossing changes existing column definitions.
internal sealed class SongColumns
{
    private readonly Grid header;
    private readonly SongTableKind kind;
    private bool narrow;

    internal SongColumns(ListView list, Grid header, SongTableKind kind = SongTableKind.Catalog)
    {
        this.header = header;
        this.kind = kind;
        list.Tag = this;
        if (kind == SongTableKind.Album) AddLabel("#", 0, TextAlignment.Center);
        AddLabel("歌曲", 1);
        AddLabel("艺人", 2);
        AddLabel("专辑", 3);
        AddLabel("时长", 4, TextAlignment.Right);
        Configure(header, isHeader: true);
        if (kind == SongTableKind.Catalog)
            list.SizeChanged += OnSizeChanged;
    }

    private void AddLabel(string text, int column, TextAlignment alignment = TextAlignment.Left)
    {
        var label = new TextBlock
        {
            Text = text, TextAlignment = alignment,
            Style = (Style)Application.Current.Resources["SongColumnLabelStyle"]
        };
        Grid.SetColumn(label, column);
        header.Children.Add(label);
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.NewSize.Width <= 0) return;
        bool next = args.NewSize.Width < 760;
        if (next == narrow) return;
        narrow = next;
        Configure(header, isHeader: true);
        if (((ListView)sender).ItemsPanelRoot is Panel panel)
            foreach (var item in panel.Children.OfType<ListViewItem>())
                if (item.ContentTemplateRoot is SongRowSurface row) Configure(row);
    }

    internal static void AttachRow(object sender, RoutedEventArgs args)
    {
        var row = (SongRowSurface)sender;
        for (DependencyObject? node = row; node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is ListView { Tag: SongColumns layout })
            {
                layout.Configure(row);
                break;
            }
    }

    internal void Configure(Grid grid, bool isHeader = false)
    {
        if (grid is SongRowSurface row)
        {
            if (row.Table == this && row.Narrow == narrow) return;
            row.Table = this;
            row.Narrow = narrow;
            if (kind != SongTableKind.Catalog)
                row.BorderThickness = new Thickness(0);
        }
        var columns = grid.ColumnDefinitions;
        if (columns.Count == 0)
        {
            // Album track numbers live beside the shared song template, below any Disc heading.
            foreach (var width in new GridLength[] { new(isHeader && kind == SongTableKind.Album ? 44 : 0),
                new(2, GridUnitType.Star), new(1, GridUnitType.Auto), new(1, GridUnitType.Auto), new(64), new(76) })
                columns.Add(new ColumnDefinition { Width = width });
        }
        SetColumn(2, kind != SongTableKind.Artist);
        SetColumn(3, kind != SongTableKind.Album && !narrow);

        void SetColumn(int index, bool show)
        {
            var width = show ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            if (columns[index].Width == width) return;
            columns[index].Width = width;
            foreach (FrameworkElement child in grid.Children)
                if (Grid.GetColumn(child) == index) child.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
