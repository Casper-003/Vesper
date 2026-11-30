using Vesper.Core;

internal static class ArtistBannerFramingChecks
{
    public static void Run(Action<bool, string> check)
    {
        // 1. Saliency test: sky + central mast in upper half, 5 figures in lower half.
        const int w = 128, h = 128;
        byte[] bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int idx = (y * w + x) * 4;
                // Sky blue background
                byte b = 235, g = 185, r = 135;
                if (y < 60 && x >= 52 && x <= 76)
                {
                    // Central grey ship mast
                    b = 195; g = 190; r = 185;
                }
                else if (y >= 84 && y <= 122)
                {
                    // 5 band members spaced horizontally across lower half
                    int[] centers = [20, 42, 64, 86, 108];
                    foreach (int cx in centers)
                    {
                        if (Math.Abs(x - cx) <= 6)
                        {
                            if (y <= 94) { b = 130; g = 165; r = 225; } // skin tone head
                            else { b = 248; g = 246; r = 244; } // white outfits
                        }
                    }
                }
                bgra[idx] = b;
                bgra[idx + 1] = g;
                bgra[idx + 2] = r;
                bgra[idx + 3] = 255;
            }
        }
        var saliency = BannerSubjectAnalyzer.AnalyzeSaliency(bgra, w, h);
        check(!saliency.HasFaces && saliency.SubjectBox.CenterY > 0.55 && saliency.SubjectBox.Bottom > 0.80,
            "显著性定位能在无显式人脸框时避开上方背景建筑并聚焦下半部多人主体区域");

        // 2. FromFaces filters out tiny false positives and expands to band width when overlapping saliency.
        var faces = new NormalizedRect[]
        {
            new(0.18, 0.72, 0.24, 0.78),
            new(0.47, 0.70, 0.53, 0.77),
            new(0.75, 0.72, 0.81, 0.78),
            new(0.01, 0.01, 0.015, 0.015) // tiny noise < 12% max area
        };
        var fromFaces = BannerSubjectAnalyzer.FromFaces(faces, saliency);
        check(fromFaces.HasFaces
            && fromFaces.SubjectBox.Top > 0.55
            && fromFaces.AnchorBox.Top < 0.70
            && fromFaces.SubjectBox.Left <= saliency.SubjectBox.Left + 0.01
            && fromFaces.SubjectBox.Right >= saliency.SubjectBox.Right - 0.01,
            "人脸聚合过滤极小误检框、留出头部安全边距并结合显著性保留全队横向跨度");

        // 3. Layout for square 1000x1000 lower-band photo on wide 1500x360 banner -> Ambient fill mode.
        var squareLayout = BannerSubjectAnalyzer.ComputeLayout(1500, 360, 1000, 1000, fromFaces);
        double anchorTopInBanner = fromFaces.AnchorBox.Top * squareLayout.DrawHeight + squareLayout.OffsetTop;
        double anchorBottomInBanner = fromFaces.AnchorBox.Bottom * squareLayout.DrawHeight + squareLayout.OffsetTop;
        check(squareLayout.UseAmbientFill
            && squareLayout.DrawHeight >= 360
            && squareLayout.DrawWidth < 1500
            && squareLayout.OffsetLeft > 0
            && anchorTopInBanner >= 0
            && anchorBottomInBanner <= 360,
            "方图乐队照在宽屏横栏上自动缩放到合适比例并居中微偏右，启用背景延展填充且完整保住人物不切头");

        // 4. Layout for wide 1600x900 photo on 1500x360 banner -> Full-bleed crop aligned to faces.
        var wideFaces = BannerSubjectAnalyzer.FromFaces([new(0.35, 0.25, 0.42, 0.37), new(0.55, 0.24, 0.62, 0.36)]);
        var wideLayout = BannerSubjectAnalyzer.ComputeLayout(1500, 360, 1600, 900, wideFaces);
        double wideAnchorTop = wideFaces.AnchorBox.Top * wideLayout.DrawHeight + wideLayout.OffsetTop;
        double wideAnchorBottom = wideFaces.AnchorBox.Bottom * wideLayout.DrawHeight + wideLayout.OffsetTop;
        check(!wideLayout.UseAmbientFill
            && wideLayout.DrawWidth >= 1500
            && wideLayout.DrawHeight >= 360
            && wideAnchorTop >= 0
            && wideAnchorBottom <= 360,
            "高清宽幅合照保持纯全幅铺满并自动垂直平移对准人脸头部，不触发两侧填充");

        // 5. Blur & horizontal feather checks
        byte[] blurred = BannerSubjectAnalyzer.GenerateBlurredAmbientBgra(bgra, w, h, radius: 8);
        check(blurred.Length == w * h * 4 && blurred[3] == 255 && blurred[(w * h - 1) * 4 + 3] == 255,
            "虚化延展背景生成完整不透明 BGRA8 缓冲");

        byte[] feather = new byte[100 * 10 * 4];
        for (int i = 0; i < feather.Length; i++) feather[i] = 200;
        BannerSubjectAnalyzer.ApplyHorizontalFeatherBgra(feather, 100, 10, featherFraction: 0.12);
        check(feather[3] == 0
            && feather[(99) * 4 + 3] == 0
            && feather[(50) * 4 + 3] == 200
            && feather[(5) * 4 + 3] is > 0 and < 200,
            "左右边缘羽化平滑过渡至透明且中央主体保持完全不透明");
    }
}
