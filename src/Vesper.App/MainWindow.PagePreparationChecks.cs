using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Vesper.Core;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Vesper.App;

public sealed partial class MainWindow
{
    // Uses generated disk images and existence-only media; checks zero-blocking
    // immediate route commits, progressive detail upgrade, and async hydration.
    private async Task RunPagePreparationChecksAsync(string reportPath)
    {
        canSave = false;
        EndStartupLoadingHint();
        var timer = Stopwatch.StartNew();
        var checks = new List<object>();
        var failures = new List<string>();
        var diagnostics = new List<object>();
        string? storePath = SearchCheckStorePath();
        int libraryCommits = 0, albumCommits = 0;
        LibrarySongItem[] fixtureSongs = [];
        string? albumKey = null;
        void Check(bool condition, string description)
        {
            checks.Add(new { Description = description, Passed = condition });
            if (!condition) failures.Add(description);
        }
        string CurrentKey() => (ContentFrame.Content as ShellPage)?.PageKey ?? "";
        async Task WaitFor(Func<bool> condition, string description)
        {
            for (int turn = 0; turn < 300; turn++)
            {
                Root.UpdateLayout();
                if (condition()) return;
                await Task.Delay(20);
            }
            throw new TimeoutException(description);
        }
        void OnPreparedNavigation(object sender, NavigationEventArgs args)
        {
            if (args.Parameter is not ShellNavigationRequest request) return;
            if (request.Key == "曲库") libraryCommits++;
            if (request.Key == albumKey) albumCommits++;
        }
        async Task WritePng(Uri url, byte red, byte green, byte blue)
        {
            string path = artworkCache.GetCachePath(url);
            string reportDirectory = Path.GetDirectoryName(Path.GetFullPath(reportPath))! + Path.DirectorySeparatorChar;
            if (!Path.GetFullPath(path).StartsWith(reportDirectory, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Page checks require their own artwork directory beside the report.");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            byte[] pixels = new byte[32 * 32 * 4];
            for (int offset = 0; offset < pixels.Length; offset += 4)
            { pixels[offset] = blue; pixels[offset + 1] = green; pixels[offset + 2] = red; pixels[offset + 3] = 255; }
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, 32, 32, 96, 96, pixels);
            await encoder.FlushAsync();
            stream.Seek(0);
            using var input = stream.AsStreamForRead();
            await using var output = File.Create(path);
            await input.CopyToAsync(output);
        }

        ContentFrame.Navigated += OnPreparedNavigation;
        try
        {
            if (storePath is null || Environment.GetEnvironmentVariable("VESPER_PAGE_CHECK_PATH") is not { Length: > 0 })
                throw new InvalidOperationException("Page checks require an isolated store and their report environment.");
            var cover = new Uri("https://cdn-images.dzcdn.net/vesper-page-check-cover.png");
            var alternative = new Uri("https://cdn-images.dzcdn.net/vesper-page-check-alternative.png");
            await WritePng(cover, 40, 170, 85);
            await WritePng(alternative, 45, 80, 210);
            string mediaDirectory = Path.Combine(Path.GetDirectoryName(storePath)!, "media");
            Directory.CreateDirectory(mediaDirectory);
            var state = new LibraryState { Directories = [mediaDirectory] };
            AlbumTrackPosition[] positions = [new(1, 2), new(2, 1), new(2, null), new(null, null)];
            for (int index = 0; index < positions.Length; index++)
            {
                string path = Path.Combine(mediaDirectory, $"page-probe-{index:D3}.mp4");
                await File.WriteAllTextAsync(path, "Native page readiness probe " + new string('x', index));
                string id = $"page-ready-{index:D3}";
                var metadata = new SongMetadata($"Page track {index:D3}", "Prepared Artist", "Prepared Album",
                    Year: "2026", Lyrics: "Cached fixture lyrics")
                { AlbumArtist = "Prepared Artist", DiscNumber = positions[index].DiscNumber, TrackNumber = positions[index].TrackNumber };
                var details = new SongDetails(Local: metadata, Online: metadata with { CoverUrl = cover.AbsoluteUri });
                var input = new SongLookupInput(Path.GetFileName(path), details);
                state.Songs.Add(new(id, metadata.Title, [path]));
                state.Details[id] = details with
                { Lookup = new(input.Key, DateTimeOffset.UtcNow, LookupOutcome.Matched, LookupOutcome.Matched) };
            }
            await viewModel.Store.SaveAsync(state);
            await viewModel.InitializeAsync(deferBackgroundScan: true).WaitAsync(TimeSpan.FromSeconds(15));
            fixtureSongs = viewModel.Results.ToArray();
            foreach (var song in fixtureSongs) song.MetadataLoaded = true;
            var catalog = viewModel.GetCatalogSnapshot();
            var album = catalog.Albums.Single(value => value.Name == "Prepared Album");
            var tracks = catalog.GetAlbumTracks(album.Id);
            albumKey = "专辑:" + album.Id;
            libraryPrepared.TrySetResult();
            Check(fixtureSongs.Length == 4 && fixtureSongs.All(song => song.ListCover is null)
                && album.CoverUrl == cover.AbsoluteUri,
                "The fixture starts with complete local metadata and one authoritative album cover, but no decoded first screen.");

            int held = 0;
            try
            {
                for (int i = 0; i < 6; i++) { await localThumbDecodeSlots.WaitAsync(); held++; }
                var obsoleteSearch = searchRequests.BeginEdit();
                pendingSearch = obsoleteSearch;
                NavigateShell(new ShellNavigationRequest("曲库", this));
                Check(CurrentKey() == "曲库" && libraryCommits == 1
                    && PageLoading.Visibility == Visibility.Collapsed && ContentFrame.IsHitTestVisible,
                    "Navigating to the library commits immediately without a blocking overlay or input lock, even while thumbnail decoding is held.");
                Check(!searchRequests.CanPublish(obsoleteSearch),
                    "A non-search navigation intent retires an older search immediately.");
                localThumbDecodeSlots.Release(held); held = 0;
            }
            finally { if (held > 0) localThumbDecodeSlots.Release(held); }
            await WaitFor(() => LibrarySongs.IsLoaded && fixtureSongs.All(song => song.ListCover is BitmapImage),
                "The library did not hydrate its thumbnails asynchronously after immediate entry.");
            Check(PageLoading.Visibility == Visibility.Collapsed && ContentFrame.IsHitTestVisible,
                "After asynchronous hydration, the library remains non-blocking with no loading overlay.");

            await viewModel.ToggleFavoriteAsync(fixtureSongs[0]);
            held = 0;
            try
            {
                for (int i = 0; i < 6; i++) { await localThumbDecodeSlots.WaitAsync(); held++; }
                Navigation.SelectedItem = Navigation.MenuItems.OfType<NavigationViewItem>().Single(item => item.Tag as string == "收藏");
                Check(CurrentKey() == "收藏" && PageLoading.Visibility == Visibility.Collapsed && ContentFrame.IsHitTestVisible,
                    "Selecting Favorites navigates immediately without waiting for thumbnails.");
                Navigation.SelectedItem = Navigation.MenuItems.OfType<NavigationViewItem>().Single(item => item.Tag as string == "曲库");
                Check(CurrentKey() == "曲库" && PageLoading.Visibility == Visibility.Collapsed && ContentFrame.IsHitTestVisible,
                    "Returning to Library from the sidebar commits immediately without blocking.");
                localThumbDecodeSlots.Release(held); held = 0;
            }
            finally { if (held > 0) localThumbDecodeSlots.Release(held); }

            int backBeforeAlbum = ContentFrame.BackStack.Count;
            held = 0;
            try
            {
                for (int i = 0; i < 2; i++) { await highResArtworkSlots.WaitAsync(); held++; }
                NavigateShell(new ShellNavigationRequest(albumKey, this, EntityId: album.Id, IsAlbum: true));
                Check(CurrentKey() == albumKey && albumCommits == 1
                    && PageLoading.Visibility == Visibility.Collapsed && ContentFrame.IsHitTestVisible
                    && ContentFrame.BackStack.Count == backBeforeAlbum + 1,
                    "Opening an album commits immediately without blocking while its high-resolution hero image is still queued.");
                highResArtworkSlots.Release(held); held = 0;
                await EnsureAlbumArtworkAsync(album, tracks).WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally { if (held > 0) highResArtworkSlots.Release(held); }

            await WaitFor(() => pageContent.GetValueOrDefault(albumKey) is EntityDetailsView { IsLoaded: true },
                "The album did not attach its native view.");
            var entity = (EntityDetailsView)pageContent[albumKey];
            await WaitFor(() => entity.FindName("EntityCover") is Image { Source: BitmapImage, Visibility: Visibility.Visible },
                "The album hero image did not arrive asynchronously after immediate entry.");
            var rows = entity.SongList.Items.OfType<EntitySongRow>().ToArray();
            Check(albumCommits == 1 && rows.Length == 4 && rows.Select(row => row.Number).SequenceEqual(["2", "1", "—", "—"]),
                "The album keeps its four real song rows and displays actual track positions rather than local row indices.");
            Check(rows.Select(row => row.DiscHeading).SequenceEqual(["Disc 1", "Disc 2", "", "未标注盘号"]),
                "Disc 1, Disc 2 and unknown-disc labels begin their corresponding song sections without fake playable header rows.");
            Check(entity.FindName("EntityColumns") is Grid { Visibility: Visibility.Visible } columnHeader
                && columnHeader.Children.OfType<TextBlock>().Where(label => label.Visibility == Visibility.Visible)
                    .Select(label => label.Text).SequenceEqual(entity.SongList.ActualWidth >= 622
                        ? new[] { "#", "歌曲", "艺人", "作曲家", "时长" } : ["#", "歌曲", "艺人", "时长"]),
                "The album header starts with #, shows artist and duration, and omits the repeated album.");
            Root.UpdateLayout();
            if (entity.SongList.ContainerFromIndex(0) is ListViewItem first && first.ContentTemplateRoot is Grid root
                && FindChild<SongRowSurface>(root) is { } songRow && songRow.FindName("RowNumber") is TextBlock position)
                Check(position.Text == "2", "The number beside the star must use the first real track number.");
            else failures.Add("Album track label was not realized.");
            await WaitFor(() => entity.HeroTitle.ActualHeight > 0 && entity.HeroSubtitle.ActualHeight > 0,
                "Album hero text did not complete native layout.");
            var subtitle = (TextBlock)entity.HeroSubtitle;
            var titleBounds = entity.HeroTitle.TransformToVisual(entity.HeroLayer)
                .TransformBounds(new Windows.Foundation.Rect(0, 0, entity.HeroTitle.ActualWidth, entity.HeroTitle.ActualHeight));
            var subtitleBounds = subtitle.TransformToVisual(entity.HeroLayer)
                .TransformBounds(new Windows.Foundation.Rect(0, 0, subtitle.ActualWidth, subtitle.ActualHeight));
            float expandedTitleY = 0, nativeTitleHeight = 0;
            bool metricsReady = overviewMotions.TryGetValue(entity.SongList, out var motion)
                && motion.Metrics.TryGetScalar("ExpandedTitleY", out expandedTitleY) == Microsoft.UI.Composition.CompositionGetValueStatus.Succeeded
                && motion.Metrics.TryGetScalar("TitleHeight", out nativeTitleHeight) == Microsoft.UI.Composition.CompositionGetValueStatus.Succeeded;
            double lineGap = subtitle.Margin.Top - expandedTitleY - nativeTitleHeight;
            Check(subtitle.TextAlignment == TextAlignment.Left && subtitle.HorizontalAlignment == HorizontalAlignment.Left
                && Math.Abs(titleBounds.Left - subtitleBounds.Left) <= 1 && metricsReady && Math.Abs(lineGap - 16) <= 1,
                "The album artist line is left-aligned with the title and sits 16 pixels below its composed line box.");
            diagnostics.Add(new { TitleBounds = titleBounds, SubtitleBounds = subtitleBounds,
                ExpandedTitleY = expandedTitleY, NativeTitleHeight = nativeTitleHeight, LineGap = lineGap,
                Rows = rows.Select(row => new { row.Number, row.DiscNumber, row.TrackNumber, row.DiscHeading }).ToArray() });

            var hero = (Image)entity.FindName("EntityCover");
            var stableImage = hero.Source;
            Check(entity.ArtworkColor == 0xFF28AA55 && ReferenceEquals(OverviewBackdrop.Background, entity.HeroBackground)
                && entity.HeroBackground.GradientStops[0].Color == HeroStopColor(HeroPalette.Create(overviewDark, 0xFF28AA55).Top, HeroTopAlpha(overviewDark)),
                "The decoded album image supplies its stable tint asynchronously, and the backdrop shares that exact gradient.");
            var firstSong = rows[0].Song;
            using (var oldDetailOwner = new CancellationTokenSource())
            {
                held = 0;
                try
                {
                    for (int i = 0; i < 2; i++) { await highResArtworkSlots.WaitAsync(); held++; }
                    firstSong.Cover = null;
                    var oldDetailRead = LoadCoverAsync(firstSong, oldDetailOwner.Token);
                    oldDetailOwner.Cancel();
                    var currentDetailRead = LoadCoverAsync(firstSong);
                    highResArtworkSlots.Release(held); held = 0;
                    try { await oldDetailRead.WaitAsync(TimeSpan.FromSeconds(5)); } catch (OperationCanceledException) { }
                    await currentDetailRead.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(firstSong.Cover is BitmapImage,
                        "A canceled detail-image owner releases its queued work and a newer owner still receives the full cover.");
                }
                finally { if (held > 0) highResArtworkSlots.Release(held); }
            }
            await using (var stream = File.OpenRead(artworkCache.GetCachePath(alternative)))
            {
                using var source = stream.AsRandomAccessStream();
                var unrelated = new BitmapImage { DecodePixelWidth = 128, DecodePixelHeight = 128 };
                await unrelated.SetSourceAsync(source);
                firstSong.Cover = unrelated;
            }
            RefreshCurrentEntityDetails();
            Check(stableImage is BitmapImage && ReferenceEquals(hero.Source, stableImage)
                && !ReferenceEquals(hero.Source, firstSong.Cover),
                "Loading or changing a song's own full-size cover does not replace an already-painted album hero.");

            var detailSong = fixtureSongs[1];
            detailSong.Cover = null;
            held = 0;
            try
            {
                for (int i = 0; i < 2; i++) { await highResArtworkSlots.WaitAsync(); held++; }
                NavigateShell(new ShellNavigationRequest("歌曲详情:" + detailSong.Song.Id, this, detailSong.Song.Id));
                await WaitFor(() => pageContent.GetValueOrDefault("歌曲详情:" + detailSong.Song.Id) is SongDetailsView { IsLoaded: true },
                    "Song details view did not load immediately.");
                Check(detailSong.Thumbnail is BitmapImage && ReferenceEquals(detailSong.DetailCover, detailSong.Thumbnail)
                    && detailSong.Cover is null && PageLoading.Visibility == Visibility.Collapsed && ContentFrame.IsHitTestVisible,
                    "Song details opens immediately and shows the in-memory 128px thumbnail while the 1200px cover is still queued.");
                highResArtworkSlots.Release(held); held = 0;
            }
            finally { if (held > 0) highResArtworkSlots.Release(held); }
            await WaitFor(() => detailSong.Cover is BitmapImage && ReferenceEquals(detailSong.DetailCover, detailSong.Cover),
                "Song details did not seamlessly upgrade from 128px thumbnail to 1200px cover.");

            Check(GoShellBack() && CurrentKey() == albumKey && GoShellBack() && CurrentKey() == "曲库",
                "Back navigation along native history executes immediately without blocking.");
            NavigateShell(new ShellNavigationRequest("设置", this));
            Check(CurrentKey() == "设置" && GoShellBack() && CurrentKey() == "曲库",
                "Back from Settings leaves immediately.");
            Check(GoShellForward() && CurrentKey() == "设置" && PageLoading.Visibility == Visibility.Collapsed && ContentFrame.IsHitTestVisible,
                "Forward executes immediately without a loading overlay.");
            NavigateShell(new ShellNavigationRequest(albumKey, this, EntityId: album.Id, IsAlbum: true));
            await WaitFor(() => CurrentKey() == albumKey, "Album route did not activate.");
            Check(ReferenceEquals(hero.Source, stableImage), "Re-entering the album reuses the exact same album bitmap.");
            Check(automaticLookup is null && libraryEnrichment is null && videoLookups.Count == 0,
                "The isolated zero-blocking navigation and album checks start no metadata, lyrics or video provider.");
        }
        catch (Exception ex) { failures.Add(ex.ToString()); }
        finally
        {
            ContentFrame.Navigated -= OnPreparedNavigation;
            try
            {
                string path = Path.GetFullPath(reportPath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
                {
                    Passed = failures.Count == 0, CheckCount = checks.Count, Checks = checks, Failures = failures,
                    LibraryCommits = libraryCommits, AlbumCommits = albumCommits, Diagnostics = diagnostics, StorePath = storePath,
                    ElapsedMilliseconds = Math.Round(timer.Elapsed.TotalMilliseconds, 1),
                    Limitations = "Isolated generated images and synthetic file-existence probes; checks native route commit timing, progress ownership, album bindings and text geometry. This does not measure real-provider coverage, physical input, cold-storage latency or animation acceptance."
                }, new JsonSerializerOptions { WriteIndented = true }));
            }
            finally { queueCloseApproved = true; Close(); }
        }
    }
}
