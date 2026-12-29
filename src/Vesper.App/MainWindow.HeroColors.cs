using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Vesper.Core;
using Windows.Graphics.Imaging;
using Windows.Media.FaceAnalysis;
using Windows.Storage.Streams;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private sealed class ArtworkSwatch(uint color, int pixelWidth, int pixelHeight,
        BannerSubject? subject = null, ImageSource? ambientBackdrop = null, ImageSource? featheredForeground = null)
    {
        internal readonly uint Color = color;
        internal readonly int PixelWidth = pixelWidth;
        internal readonly int PixelHeight = pixelHeight;
        internal readonly BannerSubject? Subject = subject;
        internal readonly ImageSource? AmbientBackdrop = ambientBackdrop;
        internal readonly ImageSource? FeatheredForeground = featheredForeground;
    }

    private readonly record struct ArtistArtworkAnalysis(
        uint Swatch,
        int PixelWidth,
        int PixelHeight,
        BannerSubject Subject,
        byte[]? AmbientBgra,
        int AmbientWidth,
        int AmbientHeight,
        byte[]? FeatheredBgra,
        int FeatheredWidth,
        int FeatheredHeight);

    private sealed record CachedArtistArtworkAnalysis(
        int Version,
        long SourceLength,
        uint Swatch,
        int PixelWidth,
        int PixelHeight,
        BannerSubject Subject);
    private readonly ConditionalWeakTable<BitmapImage, ArtworkSwatch> artworkSwatches = new();
    private readonly Dictionary<string, uint> songCoverSwatches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, uint> thumbnailSwatchCache = new(StringComparer.Ordinal);
    private readonly Queue<string> thumbnailSwatchOrder = new();
    private const int ThumbnailSwatchCacheCapacity = 512;
    private CatalogAmbientColors? appliedLibraryAmbient;
    private CatalogAmbientColors? appliedFavoriteAmbient;
    private CatalogSwatchPair libraryCatalogSwatches;
    private CatalogSwatchPair favoriteCatalogSwatches;
    private readonly DispatcherTimer catalogAmbientTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private bool catalogAmbientTimerInitialized;
    private bool catalogAmbientRefreshPending;
    private bool catalogAmbientDiskWarmupStarted;
    private bool overviewDark = true;
    private HeroPaletteColors? appliedHeroPalette;

    internal static byte HeroTopAlpha(bool dark) => 0xFF;
    internal static byte HeroMiddleAlpha(bool dark) => 0x99;

    internal static Windows.UI.Color HeroColor(uint argb) => Windows.UI.Color.FromArgb(
        (byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    internal static Windows.UI.Color HeroStopColor(uint argb, byte alpha) => Windows.UI.Color.FromArgb(
        alpha, (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    private Brush GetOverviewHeroBrush(ListView list) =>
        list == LibrarySongs ? LibraryAmbientBrush
        : list == FavoriteSongs ? FavoriteAmbientBrush
        : entityOverviews.TryGetValue(list, out var entity) ? entity.HeroBackground
        : (Brush)Root.Resources["OverviewNeutralBrush"];

    private void ApplyHeroColors(bool dark)
    {
        overviewDark = dark;
        var palette = HeroPalette.Create(dark);
        if (appliedHeroPalette != palette)
        {
            appliedHeroPalette = palette;
            var brush = (LinearGradientBrush)Root.Resources["OverviewNeutralBrush"];
            brush.GradientStops[0].Color = HeroStopColor(palette.Top, HeroTopAlpha(dark));
            brush.GradientStops[1].Color = HeroStopColor(palette.Middle, HeroMiddleAlpha(dark));
            brush.GradientStops[2].Color = HeroStopColor(palette.Bottom, 0x00);
            PageArea.Background = new SolidColorBrush(Colors.Transparent);
            var titleBrush = new SolidColorBrush(HeroColor(palette.Foreground));
            HomeSections.ApplyHeroTheme(brush, titleBrush);
        }
        ApplyCatalogAmbientPalettes(force: true);
        foreach (var entity in entityOverviews.Values.Distinct()) entity.ApplyHeroPalette(dark, entity.ArtworkColor);
        if (overviewBackdropList is { } list) OverviewBackdrop.Background = GetOverviewHeroBrush(list);
    }

    internal void RecordSongCoverSwatch(LibrarySongItem song, uint color)
    {
        song.CoverColor = color;
        if ((color >> 24) < 128) return;
        string songId = song.Song.Id;
        if (songCoverSwatches.TryGetValue(songId, out uint existing) && existing == color) return;
        songCoverSwatches[songId] = color;
        ScheduleCatalogAmbientRefresh();
    }

    private void RememberThumbnailSwatch(string sourceKey, uint color)
    {
        if (sourceKey.Length == 0 || (color >> 24) < 128) return;
        if (!thumbnailSwatchCache.ContainsKey(sourceKey))
        {
            while (thumbnailSwatchCache.Count >= ThumbnailSwatchCacheCapacity && thumbnailSwatchOrder.Count > 0)
            {
                string oldest = thumbnailSwatchOrder.Dequeue();
                thumbnailSwatchCache.Remove(oldest);
            }
            thumbnailSwatchOrder.Enqueue(sourceKey);
        }
        thumbnailSwatchCache[sourceKey] = color;
    }

    private void ScheduleCatalogAmbientRefresh()
    {
        if (closed) return;
        catalogAmbientRefreshPending = true;
        if (overviewScrolling) return;
        if (!catalogAmbientTimerInitialized)
        {
            catalogAmbientTimerInitialized = true;
            catalogAmbientTimer.Tick += (_, _) =>
            {
                catalogAmbientTimer.Stop();
                if (closed) return;
                if (overviewScrolling) return;
                RefreshCatalogAmbientPalettes();
            };
        }
        catalogAmbientTimer.Start();
    }

    private void FlushPendingCatalogAmbientRefresh()
    {
        if (closed || !catalogAmbientRefreshPending || overviewScrolling) return;
        ScheduleCatalogAmbientRefresh();
    }

    private void RefreshCatalogAmbientPalettes(bool force = false)
    {
        catalogAmbientRefreshPending = false;
        libraryCatalogSwatches = SynthesizeSwatchesForList(viewModel.Results, maxPerArtwork: 2);
        var favSwatches = SynthesizeSwatchesForList(viewModel.FavoriteResults, maxPerArtwork: 3);
        favoriteCatalogSwatches = favSwatches.Primary is not null ? favSwatches : libraryCatalogSwatches;
        ApplyCatalogAmbientPalettes(force);
    }

    private CatalogSwatchPair SynthesizeSwatchesForList(IEnumerable<LibrarySongItem> songs, int maxPerArtwork)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var samples = new List<uint>();
        foreach (var song in songs)
        {
            if (!songCoverSwatches.TryGetValue(song.Song.Id, out uint swatch)) continue;
            string identity = song.ArtworkIdentity;
            int seen = counts.GetValueOrDefault(identity);
            if (seen >= maxPerArtwork) continue;
            counts[identity] = seen + 1;
            samples.Add(swatch);
        }
        return CoverPalette.SynthesizeCatalogSwatches(samples);
    }

    private void ApplyCatalogAmbientPalettes(bool force = false)
    {
        var libraryAmbient = HeroPalette.CreateCatalogAmbient(overviewDark, libraryCatalogSwatches);
        if (force || appliedLibraryAmbient != libraryAmbient)
        {
            appliedLibraryAmbient = libraryAmbient;
            ApplyAmbientStops(LibraryAmbientBrush, libraryAmbient);
        }

        var favoriteAmbient = HeroPalette.CreateCatalogAmbient(overviewDark, favoriteCatalogSwatches);
        if (force || appliedFavoriteAmbient != favoriteAmbient)
        {
            appliedFavoriteAmbient = favoriteAmbient;
            ApplyAmbientStops(FavoriteAmbientBrush, favoriteAmbient);
        }

        if (overviewBackdropList is { } list && (list == LibrarySongs || list == FavoriteSongs))
            OverviewBackdrop.Background = GetOverviewHeroBrush(list);
    }

    private static void ApplyAmbientStops(LinearGradientBrush brush, CatalogAmbientColors colors)
    {
        brush.GradientStops[0].Color = HeroStopColor(colors.Top, colors.TopAlpha);
        brush.GradientStops[1].Color = HeroStopColor(colors.Middle, colors.MiddleAlpha);
        brush.GradientStops[2].Color = HeroStopColor(colors.Bottom, colors.BottomAlpha);
    }

    private async Task SampleAndRecordThumbnailSwatchAsync(
        string sourceKey, byte[] bytes, IReadOnlyList<LibrarySongItem> targets, CancellationToken token)
    {
        if (closed || overviewFastScrolling || bytes.Length == 0) return;
        uint? swatch = thumbnailSwatchCache.TryGetValue(sourceKey, out uint cached)
            ? cached
            : await ExtractThumbnailSwatchOffUiAsync(bytes, token);
        if (closed || swatch is not { } color) return;
        RememberThumbnailSwatch(sourceKey, color);
        foreach (var song in targets)
            RecordSongCoverSwatch(song, color);
    }

    private static Task<uint?> ExtractThumbnailSwatchOffUiAsync(byte[] bytes, CancellationToken token) => Task.Run(async () =>
    {
        try
        {
            using var stream = new MemoryStream(bytes).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);
            var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                new BitmapTransform { ScaledWidth = 32, ScaledHeight = 32 }, ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(token).ConfigureAwait(false);
            return (uint?)CoverPalette.DominantArgb(pixels.DetachPixelData());
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception) { return null; }
    }, token);

    private async Task StartCatalogSwatchDiskWarmupAsync()
    {
        if (catalogAmbientDiskWarmupStarted || closed || IsIsolatedUiCheck()) return;
        catalogAmbientDiskWarmupStarted = true;
        var token = metadataCancellation.Token;

        static IEnumerable<LibrarySongItem> StratifiedSample(IReadOnlyList<LibrarySongItem> source, int limit)
        {
            if (source.Count <= limit) return source.ToArray();
            var picked = new List<LibrarySongItem>(limit);
            double step = (double)source.Count / limit;
            for (int i = 0; i < limit; i++)
                picked.Add(source[Math.Min(source.Count - 1, (int)(i * step))]);
            return picked;
        }

        var candidates = new List<(string SongId, string SourceKey, Uri? RemoteUri, string? LocalAudioPath)>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        void Collect(LibrarySongItem song)
        {
            if (songCoverSwatches.ContainsKey(song.Song.Id)) return;
            if (!TryGetNormalizedThumbnailKey(song, out string sourceKey, out Uri? remoteUri, out string? localAudioPath))
                return;
            if (thumbnailSwatchCache.TryGetValue(sourceKey, out uint cachedSwatch))
            {
                songCoverSwatches[song.Song.Id] = cachedSwatch;
                return;
            }
            if (seenKeys.Add(sourceKey))
                candidates.Add((song.Song.Id, sourceKey, remoteUri, localAudioPath));
        }

        foreach (var song in StratifiedSample(viewModel.FavoriteResults, 24)) Collect(song);
        foreach (var song in StratifiedSample(viewModel.Results, 36)) Collect(song);
        if (candidates.Count == 0)
        {
            if (songCoverSwatches.Count > 0) RefreshCatalogAmbientPalettes();
            return;
        }

        var extracted = await Task.Run(async () =>
        {
            var results = new List<(string SourceKey, uint Color)>(candidates.Count);
            foreach (var (_, sourceKey, remoteUri, localAudioPath) in candidates)
            {
                if (token.IsCancellationRequested) break;
                string? path = null;
                if (remoteUri is not null)
                {
                    string thumbPath = artworkCache.GetThumbnailCachePath(remoteUri);
                    if (ArtworkDiskCache.IsCachedPath(thumbPath)) path = thumbPath;
                    else
                    {
                        string rawPath = artworkCache.GetCachePath(remoteUri);
                        if (ArtworkDiskCache.IsCachedPath(rawPath)) path = rawPath;
                    }
                }
                else if (localAudioPath is not null)
                {
                    try
                    {
                        var info = new FileInfo(localAudioPath);
                        if (info.Exists && artworkCache.TryGetCachedLocalThumbnailPath(localAudioPath, info.Length, info.LastWriteTimeUtc.Ticks, out string localThumb))
                            path = localThumb;
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                if (path is null) continue;
                try
                {
                    byte[] bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
                    if (bytes.Length == 0) continue;
                    using var stream = new MemoryStream(bytes).AsRandomAccessStream();
                    var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);
                    var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                        new BitmapTransform { ScaledWidth = 32, ScaledHeight = 32 }, ExifOrientationMode.IgnoreExifOrientation,
                        ColorManagementMode.DoNotColorManage).AsTask(token).ConfigureAwait(false);
                    uint color = CoverPalette.DominantArgb(pixels.DetachPixelData());
                    if ((color >> 24) >= 128) results.Add((sourceKey, color));
                }
                catch (OperationCanceledException) { break; }
                catch (Exception) { }
            }
            return results;
        }, token);

        if (closed || token.IsCancellationRequested || extracted.Count == 0) return;
        foreach (var (sourceKey, color) in extracted)
            RememberThumbnailSwatch(sourceKey, color);

        foreach (var song in viewModel.FavoriteResults.Concat(viewModel.Results))
        {
            if (songCoverSwatches.ContainsKey(song.Song.Id)) continue;
            if (TryGetNormalizedThumbnailKey(song, out string key, out _, out _)
                && thumbnailSwatchCache.TryGetValue(key, out uint swatch))
            {
                songCoverSwatches[song.Song.Id] = swatch;
                song.CoverColor = swatch;
            }
        }
        RefreshCatalogAmbientPalettes();
    }

    private void CloseCatalogAmbientPresentation()
    {
        catalogAmbientTimer.Stop();
        catalogAmbientRefreshPending = false;
    }

    internal void UpdateEntityHeroColors(EntityDetailsView view, object? cover)
    {
        uint? color = cover is BitmapImage bitmap && artworkSwatches.TryGetValue(bitmap, out var swatch) ? swatch.Color : null;
        view.ApplyHeroPalette(overviewDark, color);
        if (ReferenceEquals(overviewBackdropList, view.SongList)) OverviewBackdrop.Background = view.HeroBackground;
    }

    private void RememberArtworkSwatch(BitmapImage image, uint color, int pixelWidth = 0, int pixelHeight = 0,
        BannerSubject? subject = null, ImageSource? ambientBackdrop = null, ImageSource? featheredForeground = null)
    {
        if (!artworkSwatches.TryGetValue(image, out _))
            artworkSwatches.Add(image, new(color, pixelWidth, pixelHeight, subject, ambientBackdrop, featheredForeground));
    }

    internal bool TryGetArtworkSize(object? cover, out int width, out int height)
    {
        if (cover is BitmapImage bitmap && artworkSwatches.TryGetValue(bitmap, out var swatch)
            && swatch.PixelWidth > 0 && swatch.PixelHeight > 0)
        {
            width = swatch.PixelWidth;
            height = swatch.PixelHeight;
            return true;
        }
        width = 0;
        height = 0;
        return false;
    }

    internal bool TryGetArtworkFraming(object? cover, out int width, out int height,
        out BannerSubject? subject, out ImageSource? ambientBackdrop, out ImageSource? featheredForeground)
    {
        if (cover is BitmapImage bitmap && artworkSwatches.TryGetValue(bitmap, out var swatch)
            && swatch.PixelWidth > 0 && swatch.PixelHeight > 0)
        {
            width = swatch.PixelWidth;
            height = swatch.PixelHeight;
            subject = swatch.Subject;
            ambientBackdrop = swatch.AmbientBackdrop;
            featheredForeground = swatch.FeatheredForeground;
            return true;
        }
        width = 0;
        height = 0;
        subject = null;
        ambientBackdrop = null;
        featheredForeground = null;
        return false;
    }

    private static WriteableBitmap CreateWriteableBitmap(byte[] premultipliedBgra, int width, int height)
    {
        var bitmap = new WriteableBitmap(width, height);
        using var stream = bitmap.PixelBuffer.AsStream();
        stream.Write(premultipliedBgra, 0, Math.Min(premultipliedBgra.Length, width * height * 4));
        return bitmap;
    }

    private static Task<(uint Color, int PixelWidth, int PixelHeight)> ReadArtworkSwatchAsync(byte[] bytes, CancellationToken token) => Task.Run(async () =>
    {
        using var stream = new MemoryStream(bytes).AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token);
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform { ScaledWidth = 64, ScaledHeight = 64 }, ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask(token);
        return (CoverPalette.DominantArgb(pixels.DetachPixelData()),
            (int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight);
    }, token);

    private Task<ArtistArtworkAnalysis> AnalyzeArtistArtworkAsync(byte[] bytes, string? analysisCachePath, CancellationToken token) => Task.Run(async () =>
    {
        CachedArtistArtworkAnalysis? cached = null;
        if (!string.IsNullOrEmpty(analysisCachePath) && File.Exists(analysisCachePath))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<CachedArtistArtworkAnalysis>(
                    await File.ReadAllTextAsync(analysisCachePath, token).ConfigureAwait(false));
                if (parsed is { Version: 1, PixelWidth: > 0, PixelHeight: > 0 } && parsed.SourceLength == bytes.Length)
                    cached = parsed;
            }
            catch (Exception) when (!token.IsCancellationRequested) { }
        }

        using var stream = new MemoryStream(bytes).AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token);
        int pixelWidth = (int)decoder.OrientedPixelWidth;
        int pixelHeight = (int)decoder.OrientedPixelHeight;

        uint swatch;
        if (cached is not null)
        {
            swatch = cached.Swatch;
        }
        else
        {
            var swatchPixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                new BitmapTransform { ScaledWidth = 64, ScaledHeight = 64 }, ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(token);
            swatch = CoverPalette.DominantArgb(swatchPixels.DetachPixelData());
        }

        int maxDim = Math.Max(1, Math.Max(pixelWidth, pixelHeight));
        double analysisScale = Math.Min(1.0, 128.0 / maxDim);
        int analysisW = Math.Max(1, (int)Math.Round(pixelWidth * analysisScale));
        int analysisH = Math.Max(1, (int)Math.Round(pixelHeight * analysisScale));
        var analysisTransform = ScaledOrientedTransform(decoder, analysisW, analysisH);
        var analysisPixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            analysisTransform, ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask(token);
        byte[] analysisBgra = analysisPixels.DetachPixelData();

        byte[]? ambientBgra = BannerSubjectAnalyzer.GenerateBlurredAmbientBgra(analysisBgra, analysisW, analysisH, radius: 8);
        if (ambientBgra.Length == 0) ambientBgra = null;

        BannerSubject subject;
        if (cached is not null)
        {
            subject = cached.Subject;
        }
        else
        {
            var saliency = BannerSubjectAnalyzer.AnalyzeSaliency(analysisBgra, analysisW, analysisH);
            subject = saliency;
            try
            {
                if (FaceDetector.IsSupported)
                {
                    double faceScale = Math.Min(1.0, 800.0 / maxDim);
                    int faceW = Math.Max(1, (int)Math.Round(pixelWidth * faceScale));
                    int faceH = Math.Max(1, (int)Math.Round(pixelHeight * faceScale));
                    using var rawBitmap = await decoder.GetSoftwareBitmapAsync(
                        BitmapPixelFormat.Bgra8,
                        BitmapAlphaMode.Premultiplied,
                        ScaledOrientedTransform(decoder, faceW, faceH),
                        ExifOrientationMode.RespectExifOrientation,
                        ColorManagementMode.DoNotColorManage).AsTask(token);
                    using var grayBitmap = SoftwareBitmap.Convert(rawBitmap, BitmapPixelFormat.Gray8);
                    var detector = await FaceDetector.CreateAsync().AsTask(token);
                    detector.MinDetectableFaceSize = new BitmapSize { Width = 16, Height = 16 };
                    var faces = await detector.DetectFacesAsync(grayBitmap).AsTask(token);
                    if (faces is { Count: > 0 })
                    {
                        var normalizedFaces = new List<NormalizedRect>(faces.Count);
                        foreach (var face in faces)
                        {
                            var box = face.FaceBox;
                            normalizedFaces.Add(new NormalizedRect(
                                (double)box.X / faceW,
                                (double)box.Y / faceH,
                                (double)(box.X + box.Width) / faceW,
                                (double)(box.Y + box.Height) / faceH));
                        }
                        subject = BannerSubjectAnalyzer.FromFaces(normalizedFaces, saliency);
                    }
                }
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                subject = saliency;
            }

            if (!string.IsNullOrEmpty(analysisCachePath))
            {
                try
                {
                    var snapshot = new CachedArtistArtworkAnalysis(1, bytes.Length, swatch, pixelWidth, pixelHeight, subject);
                    byte[] encoded = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(snapshot));
                    await artworkCache.WriteFileAtomicallyAsync(analysisCachePath, encoded, token).ConfigureAwait(false);
                }
                catch (Exception) when (!token.IsCancellationRequested) { }
            }
        }

        byte[]? featheredBgra = null;
        int featheredW = 0, featheredH = 0;
        if (pixelHeight > 0 && (double)pixelWidth / pixelHeight < 1.45)
        {
            double featherScale = Math.Min(1.0, 1000.0 / maxDim);
            featheredW = Math.Max(4, (int)Math.Round(pixelWidth * featherScale));
            featheredH = Math.Max(4, (int)Math.Round(pixelHeight * featherScale));
            var featherPixels = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                ScaledOrientedTransform(decoder, featheredW, featheredH),
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(token);
            featheredBgra = featherPixels.DetachPixelData();
            BannerSubjectAnalyzer.ApplyHorizontalFeatherBgra(featheredBgra, featheredW, featheredH);
        }

        return new ArtistArtworkAnalysis(
            swatch,
            pixelWidth,
            pixelHeight,
            subject,
            ambientBgra,
            analysisW,
            analysisH,
            featheredBgra,
            featheredW,
            featheredH);
    }, token);

    private static BitmapTransform ScaledOrientedTransform(BitmapDecoder decoder, int orientedWidth, int orientedHeight)
    {
        bool swapped = decoder.OrientedPixelWidth != decoder.PixelWidth;
        return new BitmapTransform
        {
            ScaledWidth = (uint)Math.Max(1, swapped ? orientedHeight : orientedWidth),
            ScaledHeight = (uint)Math.Max(1, swapped ? orientedWidth : orientedHeight),
            InterpolationMode = BitmapInterpolationMode.Fant
        };
    }
}
