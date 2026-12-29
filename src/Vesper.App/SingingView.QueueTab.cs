using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.Text;
using Vesper.Core;

namespace Vesper.App;

internal sealed record SingingQueueRowSnapshot(
    Guid EntryId,
    string SongId,
    int Position,
    string Title,
    string Artist,
    ImageSource? Cover,
    bool IsAvailable,
    QueueAccompanimentState AccompanimentState = default);

internal sealed record SingingQueueSnapshot(
    SingingQueueRowSnapshot? Current,
    string CurrentStatusLabel,
    IReadOnlyList<SingingQueueRowSnapshot> Pending,
    bool CanUndoRemoval,
    QueuePreSeparationHeaderState PreSeparationHeader = default,
    bool CanManageSeparation = true,
    Color AccentColor = default);

internal sealed class DelegateActionCommand(Action execute, Func<bool>? canExecute = null) : ICommand
{
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;
    public void Execute(object? parameter) { if (CanExecute(parameter)) execute(); }
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

internal sealed class SingingQueueDrawerRow : INotifyPropertyChanged
{
    private int position;
    private string title = "";
    private string artist = "";
    private ImageSource? cover;
    private bool isAvailable = true;
    private QueueAccompanimentState accompanimentState = QueueAccompanimentState.Empty;
    private Color accentColor = Color.FromArgb(0xFF, 0x39, 0xC5, 0xBB);
    private SolidColorBrush readyBarBrush = new(Color.FromArgb(0xD8, 0x39, 0xC5, 0xBB));
    private SolidColorBrush progressFillBrush = new(Color.FromArgb(0x2A, 0x39, 0xC5, 0xBB));

    public event PropertyChangedEventHandler? PropertyChanged;

    public Guid EntryId { get; }
    public string SongId { get; private set; }
    public DelegateActionCommand PlayCommand { get; }
    public DelegateActionCommand InsertNextCommand { get; }
    public DelegateActionCommand RemoveCommand { get; }

    public int Position => position;
    public string PositionText => position.ToString();
    public string Title => title;
    public string ArtistLine => isAvailable ? artist : (string.IsNullOrWhiteSpace(artist) ? "文件不可用" : $"{artist} · 文件不可用");
    public ImageSource? Cover => cover;
    public Visibility CoverVisibility => cover is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PlaceholderVisibility => cover is null ? Visibility.Visible : Visibility.Collapsed;
    public bool IsAvailable => isAvailable;
    public bool CanInsertNext => isAvailable && position > 1;
    public Visibility InsertNextVisibility => position > 1 ? Visibility.Visible : Visibility.Collapsed;
    public double RowOpacity => isAvailable ? 1.0 : 0.55;
    public QueueAccompanimentState AccompanimentState => accompanimentState;
    public Visibility ReadyBarVisibility => accompanimentState.IsReady && !accompanimentState.IsSeparating ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SeparatingOverlayVisibility => accompanimentState.IsSeparating ? Visibility.Visible : Visibility.Collapsed;
    public double SeparationFillFraction => accompanimentState.FillFraction;
    public Brush ReadyBarBrush => readyBarBrush;
    public Brush ProgressFillBrush => progressFillBrush;
    public string? AccompanimentTooltip => accompanimentState.TooltipText;

    public SingingQueueDrawerRow(
        SingingQueueRowSnapshot snapshot,
        Color accent,
        Action<Guid> onPlay,
        Action<Guid> onInsertNext,
        Action<Guid> onRemove)
    {
        EntryId = snapshot.EntryId;
        SongId = snapshot.SongId;
        PlayCommand = new DelegateActionCommand(() => onPlay(EntryId), () => isAvailable);
        InsertNextCommand = new DelegateActionCommand(() => onInsertNext(EntryId), () => isAvailable && position > 1);
        RemoveCommand = new DelegateActionCommand(() => onRemove(EntryId));
        Apply(snapshot, accent);
    }

    public void Apply(SingingQueueRowSnapshot snapshot, Color accent)
    {
        SongId = snapshot.SongId;
        bool posChanged = position != snapshot.Position;
        bool titleChanged = !string.Equals(title, snapshot.Title, StringComparison.Ordinal);
        bool artistChanged = !string.Equals(artist, snapshot.Artist, StringComparison.Ordinal);
        bool coverChanged = !ReferenceEquals(cover, snapshot.Cover);
        bool availChanged = isAvailable != snapshot.IsAvailable;
        bool accompChanged = accompanimentState != snapshot.AccompanimentState;
        Color normalizedAccent = accent.A > 0 ? accent : Color.FromArgb(0xFF, 0x39, 0xC5, 0xBB);
        bool accentChanged = accentColor != normalizedAccent;

        position = snapshot.Position;
        title = snapshot.Title;
        artist = snapshot.Artist;
        cover = snapshot.Cover;
        isAvailable = snapshot.IsAvailable;
        accompanimentState = snapshot.AccompanimentState;

        if (accentChanged)
        {
            accentColor = normalizedAccent;
            readyBarBrush = new SolidColorBrush(Color.FromArgb(0xD8, normalizedAccent.R, normalizedAccent.G, normalizedAccent.B));
            progressFillBrush = new SolidColorBrush(Color.FromArgb(0x2A, normalizedAccent.R, normalizedAccent.G, normalizedAccent.B));
            Notify(nameof(ReadyBarBrush));
            Notify(nameof(ProgressFillBrush));
        }

        if (posChanged)
        {
            Notify(nameof(Position));
            Notify(nameof(PositionText));
            Notify(nameof(CanInsertNext));
            Notify(nameof(InsertNextVisibility));
            InsertNextCommand.RaiseCanExecuteChanged();
        }
        if (titleChanged) Notify(nameof(Title));
        if (artistChanged || availChanged) Notify(nameof(ArtistLine));
        if (coverChanged)
        {
            Notify(nameof(Cover));
            Notify(nameof(CoverVisibility));
            Notify(nameof(PlaceholderVisibility));
        }
        if (availChanged)
        {
            Notify(nameof(IsAvailable));
            Notify(nameof(CanInsertNext));
            Notify(nameof(RowOpacity));
            PlayCommand.RaiseCanExecuteChanged();
            InsertNextCommand.RaiseCanExecuteChanged();
        }
        if (accompChanged)
        {
            Notify(nameof(AccompanimentState));
            Notify(nameof(ReadyBarVisibility));
            Notify(nameof(SeparatingOverlayVisibility));
            Notify(nameof(SeparationFillFraction));
            Notify(nameof(AccompanimentTooltip));
        }
    }

    private void Notify([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

internal sealed partial class SingingView
{
    private readonly Grid queueTabHost = new() { RowSpacing = 10, Visibility = Visibility.Collapsed };
    private readonly TranslateTransform queueTabTranslate = new();

    private readonly Border drawerCurrentSongCard = new()
    {
        Visibility = Visibility.Collapsed,
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(12, 10, 12, 10),
        BorderThickness = new Thickness(1),
        BorderBrush = new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)),
        Background = new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF))
    };
    private readonly Image drawerCurrentCoverImage = new() { Stretch = Stretch.UniformToFill, Visibility = Visibility.Collapsed };
    private readonly FontIcon drawerCurrentCoverPlaceholder = new() { Glyph = "\uE93C", FontSize = 18, Foreground = new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)) };
    private readonly TextBlock drawerCurrentTitleText = new() { FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Colors.White), TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
    private readonly TextBlock drawerCurrentArtistText = new() { FontSize = 11.5, Foreground = new SolidColorBrush(MixerSecondaryTextColor), TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
    private readonly TextBlock drawerCurrentStatusText = new() { FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Colors.White), VerticalAlignment = VerticalAlignment.Center };

    private readonly TextBlock drawerQueueCountText = new() { Text = "待播 · 0 首", FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(MixerSecondaryTextColor), VerticalAlignment = VerticalAlignment.Center };
    private readonly Button drawerPreSeparateAllButton = new()
    {
        Width = 28,
        Height = 28,
        Padding = new Thickness(0),
        CornerRadius = new CornerRadius(5),
        Visibility = Visibility.Collapsed,
        Content = new FontIcon { Glyph = "\uE945", FontSize = 13 }
    };
    private readonly Button drawerReturnBrowseButton = new() { Content = "去选歌", FontSize = 11.5, Padding = new Thickness(9, 4, 9, 4), MinHeight = 0, CornerRadius = new CornerRadius(5) };

    private readonly ObservableCollection<SingingQueueDrawerRow> drawerQueueItems = [];
    private readonly ListView drawerQueueList = new()
    {
        SelectionMode = ListViewSelectionMode.None,
        CanDragItems = true,
        CanReorderItems = true,
        AllowDrop = true,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch
    };
    private readonly StackPanel drawerQueueEmptyPanel = new()
    {
        Spacing = 8,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Padding = new Thickness(16),
        Visibility = Visibility.Collapsed
    };
    private readonly Button drawerQueueEmptyBrowseButton = new() { Content = "返回选歌点歌", FontSize = 12, Padding = new Thickness(12, 5, 12, 5), CornerRadius = new CornerRadius(6), HorizontalAlignment = HorizontalAlignment.Center };

    private readonly Border drawerQueueUndoBar = new()
    {
        Visibility = Visibility.Collapsed,
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(12, 8, 10, 8),
        BorderThickness = new Thickness(1),
        BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)),
        Background = new SolidColorBrush(Color.FromArgb(0xE8, 0x20, 0x20, 0x26)),
        VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(0, 0, 0, 4)
    };
    private readonly Button drawerQueueUndoButton = new() { Content = "撤销", FontSize = 12, Padding = new Thickness(10, 3, 10, 3), MinHeight = 0, CornerRadius = new CornerRadius(5) };

    private bool syncingQueueTab;
    private Guid? pendingDraggedQueueEntryId;
    private int currentPendingQueueCount;
    private bool drawerCanManageSeparation = true;

    public event Action<Guid>? QueuePlayEntryRequested;
    public event Action<Guid>? QueueInsertNextRequested;
    public event Action<Guid, int>? QueueReorderRequested;
    public event Action<Guid>? QueueRemoveRequested;
    public event Action? QueueUndoRequested;
    public event Action? QueuePreSeparateAllRequested;
    public event Action<string, bool>? QueuePreSeparateSongRequested;
    public event Action<string>? QueueCancelSeparationRequested;

    internal IReadOnlyList<SingingQueueDrawerRow> DrawerQueueRows => drawerQueueItems;

    private void BuildQueueTabContent()
    {
        queueTabHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        queueTabHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        queueTabHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // 0. Currently singing card
        var currentGrid = new Grid { ColumnSpacing = 10 };
        currentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        currentGrid.ColumnDefinitions.Add(new ColumnDefinition());
        currentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var coverBox = new Border
        {
            Width = 40, Height = 40, CornerRadius = new CornerRadius(5),
            Background = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF))
        };
        var coverHost = new Grid();
        coverHost.Children.Add(drawerCurrentCoverPlaceholder);
        coverHost.Children.Add(drawerCurrentCoverImage);
        coverBox.Child = coverHost;
        currentGrid.Children.Add(coverBox);

        var currentInfo = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        currentInfo.Children.Add(drawerCurrentTitleText);
        currentInfo.Children.Add(drawerCurrentArtistText);
        Grid.SetColumn(currentInfo, 1);
        currentGrid.Children.Add(currentInfo);

        Brush accentBrush = Application.Current?.Resources.TryGetValue("AccentFillColorDefaultBrush", out object? ab) == true && ab is Brush b
            ? b
            : new SolidColorBrush(Color.FromArgb(0xFF, 0x39, 0xC5, 0xBB));
        var statusPill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 2),
            Background = accentBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Child = drawerCurrentStatusText
        };
        Grid.SetColumn(statusPill, 2);
        currentGrid.Children.Add(statusPill);
        drawerCurrentSongCard.Child = currentGrid;
        queueTabHost.Children.Add(drawerCurrentSongCard);

        // 1. Pending header row
        Style? subtleStyle = Application.Current?.Resources.TryGetValue("SubtleButtonStyle", out object? sObj) == true ? sObj as Style : null;
        if (subtleStyle is not null)
        {
            drawerPreSeparateAllButton.Style = subtleStyle;
            drawerReturnBrowseButton.Style = subtleStyle;
            drawerQueueEmptyBrowseButton.Style = subtleStyle;
            drawerQueueUndoButton.Style = subtleStyle;
        }
        ToolTipService.SetToolTip(drawerPreSeparateAllButton, "预分离全部");
        AutomationProperties.SetName(drawerPreSeparateAllButton, "预分离全部待播曲目");
        drawerPreSeparateAllButton.Click += (_, _) => { Interact(); QueuePreSeparateAllRequested?.Invoke(); };
        drawerReturnBrowseButton.Click += (_, _) => { Interact(); ReturnRequested?.Invoke(); };
        drawerQueueEmptyBrowseButton.Click += (_, _) => { Interact(); ReturnRequested?.Invoke(); };
        drawerQueueUndoButton.Click += (_, _) => { Interact(); QueueUndoRequested?.Invoke(); };

        var headerRow = new Grid { ColumnSpacing = 6 };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition());
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.Children.Add(drawerQueueCountText);
        Grid.SetColumn(drawerPreSeparateAllButton, 1);
        headerRow.Children.Add(drawerPreSeparateAllButton);
        Grid.SetColumn(drawerReturnBrowseButton, 2);
        headerRow.Children.Add(drawerReturnBrowseButton);
        Grid.SetRow(headerRow, 1);
        queueTabHost.Children.Add(headerRow);

        // 2. Pending list + empty overlay + undo bar
        drawerQueueList.ItemContainerStyle = (Style)XamlReader.Load("""
            <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="ListViewItem">
              <Setter Property="HorizontalContentAlignment" Value="Stretch"/>
              <Setter Property="Padding" Value="0"/>
              <Setter Property="Margin" Value="0,0,0,6"/>
              <Setter Property="MinHeight" Value="0"/>
            </Style>
            """);

        drawerQueueList.ItemTemplate = (DataTemplate)XamlReader.Load("""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <Border CornerRadius="6" Padding="0" Background="#12FFFFFF" BorderBrush="#1AFFFFFF" BorderThickness="1" Opacity="{Binding RowOpacity}" ToolTipService.ToolTip="{Binding AccompanimentTooltip}">
                <Grid>
                  <Border CornerRadius="5" Background="{Binding ProgressFillBrush}" Visibility="{Binding SeparatingOverlayVisibility}" IsHitTestVisible="False" RenderTransformOrigin="0,0.5">
                    <Border.RenderTransform>
                      <ScaleTransform ScaleX="{Binding SeparationFillFraction}"/>
                    </Border.RenderTransform>
                  </Border>
                  <Border Width="3" HorizontalAlignment="Left" Margin="0,7,0,7" CornerRadius="1.5" Background="{Binding ReadyBarBrush}" Visibility="{Binding ReadyBarVisibility}" IsHitTestVisible="False"/>
                  <Grid Padding="8,7" ColumnSpacing="8">
                    <Grid.ColumnDefinitions>
                      <ColumnDefinition Width="18"/>
                      <ColumnDefinition Width="36"/>
                      <ColumnDefinition Width="*"/>
                      <ColumnDefinition Width="Auto"/>
                    </Grid.ColumnDefinitions>
                    <TextBlock Text="{Binding PositionText}" FontSize="11.5" Foreground="#B8FFFFFF" HorizontalAlignment="Center" VerticalAlignment="Center" Typography.NumeralAlignment="Tabular"/>
                    <Border Grid.Column="1" Width="36" Height="36" CornerRadius="4" Background="#20FFFFFF">
                      <Grid>
                        <FontIcon Glyph="&#xE93C;" FontSize="16" Foreground="#78FFFFFF" Visibility="{Binding PlaceholderVisibility}"/>
                        <Image Source="{Binding Cover}" Stretch="UniformToFill" Visibility="{Binding CoverVisibility}"/>
                      </Grid>
                    </Border>
                    <StackPanel Grid.Column="2" Spacing="2" VerticalAlignment="Center">
                      <TextBlock Text="{Binding Title}" FontSize="13" FontWeight="SemiBold" Foreground="White" TextTrimming="CharacterEllipsis" MaxLines="1" ToolTipService.ToolTip="{Binding Title}"/>
                      <TextBlock Text="{Binding ArtistLine}" FontSize="11.5" Foreground="#B8FFFFFF" TextTrimming="CharacterEllipsis" MaxLines="1"/>
                    </StackPanel>
                    <StackPanel Grid.Column="3" Orientation="Horizontal" Spacing="2" VerticalAlignment="Center">
                      <Button Width="28" Height="28" Padding="0" CornerRadius="5" Background="Transparent" BorderThickness="0" Command="{Binding PlayCommand}" IsEnabled="{Binding IsAvailable}" ToolTipService.ToolTip="立即切播" AutomationProperties.Name="立即切播">
                        <FontIcon Glyph="&#xE768;" FontSize="12" Foreground="White"/>
                      </Button>
                      <Button Width="28" Height="28" Padding="0" CornerRadius="5" Background="Transparent" BorderThickness="0" Command="{Binding InsertNextCommand}" Visibility="{Binding InsertNextVisibility}" IsEnabled="{Binding CanInsertNext}" ToolTipService.ToolTip="插播到下一首" AutomationProperties.Name="插播到下一首">
                        <FontIcon Glyph="&#xE74A;" FontSize="12" Foreground="White"/>
                      </Button>
                      <Button Width="26" Height="26" MinWidth="0" MinHeight="0" Padding="0" CornerRadius="5" Background="Transparent" BorderThickness="0" Command="{Binding RemoveCommand}" ToolTipService.ToolTip="移除" AutomationProperties.Name="从待播移除">
                        <FontIcon Glyph="&#xE738;" FontSize="12" Foreground="#D0FFFFFF"/>
                      </Button>
                    </StackPanel>
                  </Grid>
                </Grid>
              </Border>
            </DataTemplate>
            """);

        drawerQueueItems.CollectionChanged += OnDrawerQueueItemsCollectionChanged;
        drawerQueueList.ItemsSource = drawerQueueItems;
        drawerQueueList.ContainerContentChanging += OnDrawerQueueContainerContentChanging;
        drawerQueueList.DragItemsStarting += (_, _) => Interact();
        drawerQueueList.DragItemsCompleted += (_, _) =>
        {
            pendingDraggedQueueEntryId = null;
            Interact();
        };

        drawerQueueEmptyPanel.Children.Add(new FontIcon { Glyph = "\uE93C", FontSize = 26, Foreground = mixerSecondaryTextBrush, HorizontalAlignment = HorizontalAlignment.Center });
        drawerQueueEmptyPanel.Children.Add(new TextBlock { Text = "暂无待播歌曲", FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Colors.White), HorizontalAlignment = HorizontalAlignment.Center });
        drawerQueueEmptyPanel.Children.Add(new TextBlock { Text = "可返回选歌添加歌曲，拖动条目可随时调整演唱顺序", FontSize = 11.5, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Foreground = mixerSecondaryTextBrush });
        drawerQueueEmptyPanel.Children.Add(drawerQueueEmptyBrowseButton);

        var undoGrid = new Grid { ColumnSpacing = 10 };
        undoGrid.ColumnDefinitions.Add(new ColumnDefinition());
        undoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        undoGrid.Children.Add(new TextBlock { Text = "已从待播移除", FontSize = 12, Foreground = new SolidColorBrush(Colors.White), VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(drawerQueueUndoButton, 1);
        undoGrid.Children.Add(drawerQueueUndoButton);
        drawerQueueUndoBar.Child = undoGrid;

        var listArea = new Grid();
        listArea.Children.Add(drawerQueueList);
        listArea.Children.Add(drawerQueueEmptyPanel);
        listArea.Children.Add(drawerQueueUndoBar);
        Grid.SetRow(listArea, 2);
        queueTabHost.Children.Add(listArea);
    }

    private void OnDrawerQueueContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.ItemContainer is not ListViewItem container) return;
        if (container.Tag is not string tagged || tagged != "wired")
        {
            container.Tag = "wired";
            container.DoubleTapped += OnDrawerQueueItemDoubleTapped;
            container.ContextRequested += OnDrawerQueueItemContextRequested;
        }
    }

    private void OnDrawerQueueItemDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is not ListViewItem { Content: SingingQueueDrawerRow { IsAvailable: true } row }) return;
        Interact();
        QueuePlayEntryRequested?.Invoke(row.EntryId);
        e.Handled = true;
    }

    private void OnDrawerQueueItemContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is not ListViewItem { Content: SingingQueueDrawerRow row } element) return;
        Interact();
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };

        var playItem = new MenuFlyoutItem { Text = "立即切播", Icon = new FontIcon { Glyph = "\uE768" }, IsEnabled = row.IsAvailable };
        playItem.Click += (_, _) => { Interact(); QueuePlayEntryRequested?.Invoke(row.EntryId); };
        menu.Items.Add(playItem);

        var insertItem = new MenuFlyoutItem { Text = "插播到下一首", Icon = new FontIcon { Glyph = "\uE74A" }, IsEnabled = row.CanInsertNext };
        insertItem.Click += (_, _) => { Interact(); QueueInsertNextRequested?.Invoke(row.EntryId); };
        menu.Items.Add(insertItem);

        int idx = row.Position - 1;
        var moveUpItem = new MenuFlyoutItem { Text = "上移一位", Icon = new FontIcon { Glyph = "\uE70E" }, IsEnabled = idx > 0 };
        moveUpItem.Click += (_, _) => { Interact(); QueueReorderRequested?.Invoke(row.EntryId, idx - 1); };
        menu.Items.Add(moveUpItem);

        var moveDownItem = new MenuFlyoutItem { Text = "下移一位", Icon = new FontIcon { Glyph = "\uE70D" }, IsEnabled = idx >= 0 && idx + 1 < drawerQueueItems.Count };
        moveDownItem.Click += (_, _) => { Interact(); QueueReorderRequested?.Invoke(row.EntryId, idx + 1); };
        menu.Items.Add(moveDownItem);

        menu.Items.Add(new MenuFlyoutSeparator());

        var sepState = row.AccompanimentState;
        if (sepState.IsSeparating)
        {
            var cancelItem = new MenuFlyoutItem { Text = "取消分离", Icon = new FontIcon { Glyph = "\uE711" } };
            cancelItem.Click += (_, _) => { Interact(); QueueCancelSeparationRequested?.Invoke(row.SongId); };
            menu.Items.Add(cancelItem);
        }
        else if (sepState.CanRegenerateWithCurrentModel)
        {
            var regenItem = new MenuFlyoutItem { Text = "用当前模型重新分离", Icon = new FontIcon { Glyph = "\uE945" }, IsEnabled = row.IsAvailable && drawerCanManageSeparation };
            regenItem.Click += (_, _) => { Interact(); QueuePreSeparateSongRequested?.Invoke(row.SongId, true); };
            menu.Items.Add(regenItem);
        }
        else if (sepState.IsReady)
        {
            var readyItem = new MenuFlyoutItem { Text = sepState.TooltipText ?? "伴奏已就绪", Icon = new FontIcon { Glyph = "\uE73E" }, IsEnabled = false };
            menu.Items.Add(readyItem);
        }
        else
        {
            var preSepItem = new MenuFlyoutItem { Text = "预分离伴奏", Icon = new FontIcon { Glyph = "\uE945" }, IsEnabled = row.IsAvailable && drawerCanManageSeparation };
            preSepItem.Click += (_, _) => { Interact(); QueuePreSeparateSongRequested?.Invoke(row.SongId, false); };
            menu.Items.Add(preSepItem);
        }

        menu.Items.Add(new MenuFlyoutSeparator());

        var removeItem = new MenuFlyoutItem { Text = "移除", Icon = new FontIcon { Glyph = "\uE738" } };
        removeItem.Click += (_, _) => { Interact(); QueueRemoveRequested?.Invoke(row.EntryId); };
        menu.Items.Add(removeItem);

        if (args.TryGetPosition(element, out var point))
            menu.ShowAt(element, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = point });
        else
            menu.ShowAt(element);
        args.Handled = true;
    }

    private void OnDrawerQueueItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (syncingQueueTab) return;

        if (e.Action == NotifyCollectionChangedAction.Move
            && e.NewItems is { Count: 1 }
            && e.NewItems[0] is SingingQueueDrawerRow movedRow
            && e.NewStartingIndex >= 0)
        {
            Interact();
            QueueReorderRequested?.Invoke(movedRow.EntryId, e.NewStartingIndex);
            return;
        }

        if (e.Action == NotifyCollectionChangedAction.Remove
            && e.OldItems is { Count: 1 }
            && e.OldItems[0] is SingingQueueDrawerRow removedRow)
        {
            pendingDraggedQueueEntryId = removedRow.EntryId;
            return;
        }

        if (e.Action == NotifyCollectionChangedAction.Add
            && e.NewItems is { Count: 1 }
            && e.NewItems[0] is SingingQueueDrawerRow addedRow
            && pendingDraggedQueueEntryId == addedRow.EntryId
            && e.NewStartingIndex >= 0)
        {
            pendingDraggedQueueEntryId = null;
            Interact();
            QueueReorderRequested?.Invoke(addedRow.EntryId, e.NewStartingIndex);
        }
    }

    internal void UpdateQueueDrawer(SingingQueueSnapshot snapshot)
    {
        currentPendingQueueCount = snapshot.Pending.Count;
        string queueTip = currentPendingQueueCount > 0 ? $"待播列表（{currentPendingQueueCount} 首）" : "待播列表";
        ToolTipService.SetToolTip(QueueShortcutButton, queueTip);
        AutomationProperties.SetName(QueueShortcutButton, queueTip);

        if (snapshot.Current is { } current)
        {
            drawerCurrentSongCard.Visibility = Visibility.Visible;
            drawerCurrentTitleText.Text = current.Title;
            drawerCurrentArtistText.Text = current.Artist;
            drawerCurrentStatusText.Text = snapshot.CurrentStatusLabel;
            drawerCurrentCoverImage.Source = current.Cover;
            drawerCurrentCoverImage.Visibility = current.Cover is not null ? Visibility.Visible : Visibility.Collapsed;
            drawerCurrentCoverPlaceholder.Visibility = current.Cover is null ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            drawerCurrentSongCard.Visibility = Visibility.Collapsed;
            drawerCurrentCoverImage.Source = null;
        }

        drawerQueueCountText.Text = $"待播 · {snapshot.Pending.Count} 首";
        drawerCanManageSeparation = snapshot.CanManageSeparation;
        bool showPreSepAll = snapshot.Pending.Count > 0;
        drawerPreSeparateAllButton.Visibility = showPreSepAll ? Visibility.Visible : Visibility.Collapsed;
        drawerPreSeparateAllButton.IsEnabled = showPreSepAll && snapshot.CanManageSeparation && snapshot.PreSeparationHeader.CanTriggerPreSeparateAll;
        ToolTipService.SetToolTip(drawerPreSeparateAllButton, snapshot.PreSeparationHeader.TooltipText);
        AutomationProperties.SetName(drawerPreSeparateAllButton, snapshot.PreSeparationHeader.TooltipText);
        drawerQueueEmptyPanel.Visibility = snapshot.Pending.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        drawerQueueUndoBar.Visibility = snapshot.CanUndoRemoval ? Visibility.Visible : Visibility.Collapsed;

        Color accent = snapshot.AccentColor.A > 0 ? snapshot.AccentColor : Color.FromArgb(0xFF, 0x39, 0xC5, 0xBB);
        syncingQueueTab = true;
        try
        {
            var existingById = new Dictionary<Guid, SingingQueueDrawerRow>(drawerQueueItems.Count);
            foreach (var row in drawerQueueItems) existingById[row.EntryId] = row;

            var desiredIds = new HashSet<Guid>(snapshot.Pending.Count);
            foreach (var item in snapshot.Pending) desiredIds.Add(item.EntryId);

            for (int i = drawerQueueItems.Count - 1; i >= 0; i--)
            {
                if (!desiredIds.Contains(drawerQueueItems[i].EntryId))
                    drawerQueueItems.RemoveAt(i);
            }

            for (int i = 0; i < snapshot.Pending.Count; i++)
            {
                var snap = snapshot.Pending[i];
                if (existingById.TryGetValue(snap.EntryId, out var existing))
                {
                    existing.Apply(snap, accent);
                    int currentIndex = drawerQueueItems.IndexOf(existing);
                    if (currentIndex >= 0 && currentIndex != i)
                        drawerQueueItems.Move(currentIndex, i);
                }
                else
                {
                    var created = new SingingQueueDrawerRow(
                        snap,
                        accent,
                        id => { Interact(); QueuePlayEntryRequested?.Invoke(id); },
                        id => { Interact(); QueueInsertNextRequested?.Invoke(id); },
                        id => { Interact(); QueueRemoveRequested?.Invoke(id); });
                    drawerQueueItems.Insert(i, created);
                }
            }
        }
        finally
        {
            syncingQueueTab = false;
        }
    }
}
