using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using Microsoft.UI;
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
    private bool overviewDark = true;
    private HeroPaletteColors? appliedHeroPalette;

    internal static byte HeroTopAlpha(bool dark) => 0xFF;
    internal static byte HeroMiddleAlpha(bool dark) => 0x99;

    internal static Windows.UI.Color HeroColor(uint argb) => Windows.UI.Color.FromArgb(
        (byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    internal static Windows.UI.Color HeroStopColor(uint argb, byte alpha) => Windows.UI.Color.FromArgb(
        alpha, (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    private Brush GetOverviewHeroBrush(ListView list) => entityOverviews.TryGetValue(list, out var entity)
        ? entity.HeroBackground : (Brush)Root.Resources["OverviewNeutralBrush"];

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
            foreach (var title in new[]
            {
                LibraryTitleBold, LibraryTitleExpanded, LibraryTitleCompact,
                FavoriteTitleBold, FavoriteTitleExpanded, FavoriteTitleCompact,
                CreationTitleBold, CreationTitleExpanded, CreationTitleCompact
            })
                title.Foreground = titleBrush;
            HomeSections.ApplyHeroTheme(brush, titleBrush);
        }
        foreach (var entity in entityOverviews.Values.Distinct()) entity.ApplyHeroPalette(dark, entity.ArtworkColor);
        if (overviewBackdropList is { } list) OverviewBackdrop.Background = GetOverviewHeroBrush(list);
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
