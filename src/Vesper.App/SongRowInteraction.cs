using System.ComponentModel;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Windows.UI.Text;
using Microsoft.UI.Xaml.Input;
using Vesper.Core;

namespace Vesper.App;

public sealed class SongActionButton : Button
{
    public SongActionButton()
    {
        SizeChanged += (_, args) => CenterPoint = new Vector3((float)args.NewSize.Width / 2, (float)args.NewSize.Height / 2, 0);
        ScaleTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(95) };
        RegisterPropertyChangedCallback(IsPressedProperty, (_, _) => SetPressed(IsPressed));
        AddHandler(PointerCanceledEvent, new PointerEventHandler(Reset), true);
        AddHandler(PointerCaptureLostEvent, new PointerEventHandler(Reset), true);
        Unloaded += (_, _) => SetPressed(false);
    }

    private void Reset(object sender, PointerRoutedEventArgs e) => SetPressed(false);
    internal void SetPressed(bool pressed) => Scale = pressed ? new Vector3(.88f, .88f, 1) : Vector3.One;
}

public sealed partial class SongRowSurface
{
    internal ListViewItem? Container { get; private set; }
    private SongColumns? table;
    private LibrarySongItem? current;
    private EntitySongRow? membership;
    private TextBlock? number;
    private SongActionButton? star;
    private TextBlock[]? cells;
    private bool over, focused;

    internal void Attach(SongColumns owner, ListViewItem item)
    {
        if (Container == item && table == owner) return;
        if (table is not null) Detach();
        table = owner;
        Container = item;
        number = (TextBlock)FindName("RowNumber");
        star = (SongActionButton)FindName("StarButton");
        cells ??= Children.OfType<TextBlock>().Where(cell => GetColumn(cell) is >= 3 and <= 5).ToArray();
        item.PointerEntered += Enter;
        item.PointerExited += Exit;
        item.PointerCanceled += Exit;
        ActualThemeChanged += ThemeChanged;
        item.GotFocus += FocusIn;
        item.LostFocus += FocusOut;
        focused = item.FocusState == FocusState.Keyboard;
        BindSong();
    }

    internal void SetNumber(EntitySongRow? entity, int index)
    {
        if (number is null) return;
        if (membership != entity)
        {
            if (membership is not null) membership.PropertyChanged -= MembershipChanged;
            membership = entity;
            if (entity is not null) entity.PropertyChanged += MembershipChanged;
        }
        number.Text = entity?.Number ?? (index + 1).ToString();
    }

    private void MembershipChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EntitySongRow.Number) && number is not null) number.Text = membership?.Number ?? "";
    }

    private void Detach()
    {
        if (Container is not { } item) return;
        item.PointerEntered -= Enter;
        item.PointerExited -= Exit;
        item.PointerCanceled -= Exit;
        ActualThemeChanged -= ThemeChanged;
        item.GotFocus -= FocusIn;
        item.LostFocus -= FocusOut;
        if (current is not null) current.PropertyChanged -= SongChanged;
        if (membership is not null) membership.PropertyChanged -= MembershipChanged;
        table?.Detach(this);
        table = null;
        current = null;
        Container = null;
        membership = null;
        over = focused = false;
    }

    private void Enter(object sender, PointerRoutedEventArgs e) { over = true; UpdateStar(); }
    private void Exit(object sender, PointerRoutedEventArgs e) { over = false; UpdateStar(); }
    private void FocusIn(object sender, RoutedEventArgs e)
    {
        focused = e.OriginalSource is Control { FocusState: FocusState.Keyboard } or Hyperlink { FocusState: FocusState.Keyboard };
        UpdateStar();
    }
    private void FocusOut(object sender, RoutedEventArgs e) { focused = false; UpdateStar(); }
    private void UpdateStar()
    {
        if (star is null) return;
        star.Opacity = over || focused ? 1 : current?.IsFavorite == true ? .85 : 0;
        star.IsHitTestVisible = star.Opacity > 0;
    }

    private void BindSong()
    {
        if (table is null) return;
        var next = DataContext as LibrarySongItem ?? (DataContext as SearchResultRow)?.Song;
        if (current is not null) current.PropertyChanged -= SongChanged;
        current = next;
        if (current is not null) current.PropertyChanged += SongChanged;
        UpdateStar();
        RefreshLinks();
    }

    private void SongChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LibrarySongItem.IsFavorite)) UpdateStar();
        if (e.PropertyName is nameof(LibrarySongItem.Credits) or nameof(LibrarySongItem.Album) or nameof(LibrarySongItem.Artist))
            RefreshLinks();
    }

    private void ThemeChanged(FrameworkElement sender, object args) => RefreshLinks();

    private void RefreshLinks()
    {
        if (cells is null) return;
        foreach (var cell in cells)
        {
            cell.Inlines.Clear();
            cell.PointerMoved -= LinkHover;
            cell.PointerExited -= LinkExit;
            cell.PointerCanceled -= LinkExit;
            string role = GetColumn(cell) switch { 3 => "performer", 4 => "album", _ => "composer" };
            if (current is { } song)
            {
                if (role == "album" && song.HasAlbum) Add(song.AlbumDisplay, null);
                else foreach (var credit in song.Credits.Where(c => c.Role == role)) Add(credit.Name, credit);
            }
            if (cell.Inlines.Count == 0)
                cell.Inlines.Add(new Run { Text = role == "performer" ? current?.Artist ?? "未知艺人" : "—" });
            else
            {
                cell.PointerMoved += LinkHover;
                cell.PointerExited += LinkExit;
                cell.PointerCanceled += LinkExit;
            }

            void Add(string name, MusicArtistCredit? credit)
            {
                if (cell.Inlines.Count > 0) cell.Inlines.Add(new Run { Text = " / " });
                if (!MainWindow.HasKnownSongEntityName(name, role == "album"))
                {
                    cell.Inlines.Add(new Run { Text = name });
                    return;
                }
                var link = new Hyperlink { IsTabStop = true, UnderlineStyle = UnderlineStyle.None, Foreground = cell.Foreground };
                link.Inlines.Add(new Run { Text = name });
                link.Click += (_, _) =>
                {
                    if (table is not null && current is not null) table.Host.OpenColumnLink(current, credit, name);
                };
                cell.Inlines.Add(link);
            }
        }
    }

    private static void LinkHover(object sender, PointerRoutedEventArgs e)
    {
        var cell = (TextBlock)sender;
        double x = e.GetCurrentPoint(cell).Position.X;
        foreach (var link in cell.Inlines.OfType<Hyperlink>())
        {
            double a = link.ContentStart.GetCharacterRect(LogicalDirection.Forward).X;
            double b = link.ContentEnd.GetCharacterRect(LogicalDirection.Backward).X;
            link.UnderlineStyle = x >= Math.Min(a, b) && x < Math.Max(a, b) ? UnderlineStyle.Single : UnderlineStyle.None;
        }
    }

    private static void LinkExit(object sender, PointerRoutedEventArgs e)
    {
        foreach (var link in ((TextBlock)sender).Inlines.OfType<Hyperlink>()) link.UnderlineStyle = UnderlineStyle.None;
    }
}
