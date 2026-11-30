namespace Vesper.Core;

public readonly record struct NormalizedRect(double Left, double Top, double Right, double Bottom)
{
    public double Width => Math.Max(0, Right - Left);
    public double Height => Math.Max(0, Bottom - Top);
    public double CenterX => (Left + Right) * 0.5;
    public double CenterY => (Top + Bottom) * 0.5;
    public bool IsValid => Width > 0.001 && Height > 0.001;

    public NormalizedRect Clamp()
    {
        double l = Math.Clamp(Left, 0, 1);
        double t = Math.Clamp(Top, 0, 1);
        double r = Math.Clamp(Right, l, 1);
        double b = Math.Clamp(Bottom, t, 1);
        return new(l, t, r, b);
    }
}

public readonly record struct BannerSubject(NormalizedRect SubjectBox, NormalizedRect AnchorBox, bool HasFaces);

public readonly record struct BannerFramingLayout(double DrawWidth, double DrawHeight, double OffsetLeft, double OffsetTop, bool UseAmbientFill);

public static class BannerSubjectAnalyzer
{
    private static readonly BannerSubject DefaultSubject = new(
        new NormalizedRect(0.15, 0.20, 0.85, 0.75),
        new NormalizedRect(0.20, 0.20, 0.80, 0.55),
        false);

    public static BannerSubject FromFaces(IReadOnlyList<NormalizedRect> faces, BannerSubject? saliencyFallback = null)
    {
        if (faces is null || faces.Count == 0)
            return saliencyFallback ?? DefaultSubject;

        double maxArea = 0;
        foreach (var face in faces)
        {
            if (!face.IsValid) continue;
            maxArea = Math.Max(maxArea, face.Width * face.Height);
        }
        if (maxArea <= 0) return saliencyFallback ?? DefaultSubject;

        double minArea = maxArea * 0.12;
        double fL = 1, fT = 1, fR = 0, fB = 0;
        double sumH = 0;
        int count = 0;
        foreach (var face in faces)
        {
            if (!face.IsValid || face.Width * face.Height < minArea) continue;
            var c = face.Clamp();
            fL = Math.Min(fL, c.Left);
            fT = Math.Min(fT, c.Top);
            fR = Math.Max(fR, c.Right);
            fB = Math.Max(fB, c.Bottom);
            sumH += c.Height;
            count++;
        }
        if (count == 0) return saliencyFallback ?? DefaultSubject;

        double avgH = sumH / count;
        var anchor = new NormalizedRect(
            fL - avgH * 0.60,
            fT - avgH * 0.65,
            fR + avgH * 0.60,
            fB + avgH * 0.75).Clamp();

        double subjL = fL - avgH * 1.10;
        double subjT = fT - avgH * 0.75;
        double subjR = fR + avgH * 1.10;
        double subjB = fB + avgH * 2.50;

        if (saliencyFallback is { } sal && sal.SubjectBox.IsValid)
        {
            double overlapTop = Math.Max(subjT, sal.SubjectBox.Top);
            double overlapBottom = Math.Min(subjB, sal.SubjectBox.Bottom);
            if (overlapBottom > overlapTop)
            {
                subjL = Math.Min(subjL, sal.SubjectBox.Left);
                subjR = Math.Max(subjR, sal.SubjectBox.Right);
            }
        }

        var subject = new NormalizedRect(subjL, subjT, subjR, subjB).Clamp();
        return new(subject, anchor, true);
    }

    public static BannerSubject AnalyzeSaliency(ReadOnlySpan<byte> bgra, int width, int height)
    {
        if (width < 4 || height < 4 || bgra.Length < width * height * 4)
            return DefaultSubject;

        // Estimate sky/backdrop color from top border and upper-corner margins.
        double bgB = 0, bgG = 0, bgR = 0;
        int bgCount = 0;
        int topRows = Math.Max(1, height / 12);
        int sideCols = Math.Max(1, width / 12);
        for (int y = 0; y < height; y++)
        {
            bool inTop = y < topRows;
            bool inUpperSides = y < height / 2;
            if (!inTop && !inUpperSides) continue;
            for (int x = 0; x < width; x++)
            {
                if (!inTop && x >= sideCols && x < width - sideCols) continue;
                int idx = (y * width + x) * 4;
                bgB += bgra[idx];
                bgG += bgra[idx + 1];
                bgR += bgra[idx + 2];
                bgCount++;
            }
        }
        if (bgCount > 0)
        {
            bgB /= bgCount;
            bgG /= bgCount;
            bgR /= bgCount;
        }

        double[] rowEnergy = new double[height];
        double[] rowSkin = new double[height];
        double[] rowSpread = new double[height];
        double[] colMap = new double[width * height];
        double totalVariance = 0;

        for (int y = 0; y < height; y++)
        {
            int activeCols = 0;
            double minActiveX = width, maxActiveX = -1;
            double rowSum = 0;
            double skinSum = 0;

            for (int x = 0; x < width; x++)
            {
                int idx = (y * width + x) * 4;
                double b = bgra[idx];
                double g = bgra[idx + 1];
                double r = bgra[idx + 2];

                double lum = 0.114 * b + 0.587 * g + 0.299 * r;
                double grad = 0;
                if (x + 1 < width)
                {
                    int n = idx + 4;
                    double lumR = 0.114 * bgra[n] + 0.587 * bgra[n + 1] + 0.299 * bgra[n + 2];
                    grad += Math.Abs(lum - lumR);
                }
                if (y + 1 < height)
                {
                    int n = idx + width * 4;
                    double lumD = 0.114 * bgra[n] + 0.587 * bgra[n + 1] + 0.299 * bgra[n + 2];
                    grad += Math.Abs(lum - lumD);
                }

                double colorDiff = (Math.Abs(r - bgR) + Math.Abs(g - bgG) + Math.Abs(b - bgB)) / 3.0;
                totalVariance += colorDiff;

                // YCbCr skin-tone likelihood
                double yCb = 128 - 0.168736 * r - 0.331264 * g + 0.5 * b;
                double yCr = 128 + 0.5 * r - 0.418688 * g - 0.081312 * b;
                double skin = 0;
                if (lum >= 45 && lum <= 245 && yCb >= 77 && yCb <= 127 && yCr >= 133 && yCr <= 173)
                {
                    double dist = Math.Abs(yCb - 102) / 25.0 + Math.Abs(yCr - 153) / 20.0;
                    skin = Math.Max(0, 1.0 - dist * 0.45);
                }

                // Weight skin heavily; combine edge detail and backdrop contrast.
                double score = grad * 0.45 + colorDiff * 0.55 + skin * 85.0;
                colMap[y * width + x] = score;
                rowSum += score;
                skinSum += skin;
                if (score > 28.0)
                {
                    activeCols++;
                    if (x < minActiveX) minActiveX = x;
                    if (x > maxActiveX) maxActiveX = x;
                }
            }

            double span = maxActiveX >= minActiveX ? (maxActiveX - minActiveX + 1.0) / width : 0;
            double density = (double)activeCols / width;
            // Band members side-by-side yield wide horizontal span + skin presence.
            rowSpread[y] = span * (0.4 + 0.6 * density);
            rowSkin[y] = skinSum / width;
            rowEnergy[y] = (rowSum / width) * (0.65 + 0.85 * rowSpread[y]) + rowSkin[y] * 95.0;
        }

        if (totalVariance / (width * height) < 3.5)
            return DefaultSubject;

        // Smooth row energy (radius ~3% height)
        int smoothR = Math.Max(1, height / 32);
        double[] smooth = new double[height];
        double maxSmooth = 0;
        int peakY = height / 2;
        for (int y = 0; y < height; y++)
        {
            double sum = 0;
            int cnt = 0;
            for (int dy = -smoothR; dy <= smoothR; dy++)
            {
                int yy = Math.Clamp(y + dy, 0, height - 1);
                sum += rowEnergy[yy];
                cnt++;
            }
            smooth[y] = sum / cnt;
            if (smooth[y] > maxSmooth)
            {
                maxSmooth = smooth[y];
                peakY = y;
            }
        }

        if (maxSmooth <= 1e-3) return DefaultSubject;

        // Expand continuous vertical interval around peakY above threshold.
        double threshold = maxSmooth * 0.42;
        int topY = peakY, bottomY = peakY;
        while (topY > 0 && smooth[topY - 1] >= threshold) topY--;
        while (bottomY + 1 < height && smooth[bottomY + 1] >= threshold) bottomY++;

        // Ensure a reasonable vertical span when peak is very narrow.
        if (bottomY - topY < Math.Max(2, height / 6))
        {
            int pad = Math.Max(1, height / 10);
            topY = Math.Max(0, topY - pad);
            bottomY = Math.Min(height - 1, bottomY + pad);
        }

        // Compute horizontal bounds within [topY, bottomY].
        double[] colProfile = new double[width];
        double maxCol = 0;
        for (int x = 0; x < width; x++)
        {
            double sum = 0;
            for (int y = topY; y <= bottomY; y++) sum += colMap[y * width + x];
            colProfile[x] = sum / (bottomY - topY + 1);
            if (colProfile[x] > maxCol) maxCol = colProfile[x];
        }

        int leftX = 0, rightX = width - 1;
        if (maxCol > 1e-3)
        {
            double colThresh = maxCol * 0.25;
            while (leftX < width - 1 && colProfile[leftX] < colThresh) leftX++;
            while (rightX > leftX && colProfile[rightX] < colThresh) rightX--;
        }

        double nL = Math.Max(0, (double)leftX / width - 0.03);
        double nR = Math.Min(1, (double)(rightX + 1) / width + 0.03);
        double nT = Math.Max(0, (double)topY / height - 0.04);
        double nB = Math.Min(1, (double)(bottomY + 1) / height + 0.04);

        var subjectBox = new NormalizedRect(nL, nT, nR, nB).Clamp();
        double anchorB = Math.Min(subjectBox.Bottom, subjectBox.Top + subjectBox.Height * 0.55);
        var anchorBox = new NormalizedRect(subjectBox.Left, subjectBox.Top, subjectBox.Right, anchorB).Clamp();
        return new(subjectBox, anchorBox, false);
    }

    public static BannerFramingLayout ComputeLayout(double bannerW, double bannerH, int imageW, int imageH, BannerSubject? subject)
    {
        double safeW = Math.Max(1, bannerW);
        double safeH = Math.Max(1, bannerH);
        if (imageW <= 0 || imageH <= 0)
            return new(safeW, safeH, 0, 0, false);

        var subj = subject is { SubjectBox.IsValid: true, AnchorBox.IsValid: true } s ? s : DefaultSubject;
        double imgAspect = (double)imageW / imageH;
        double minCoverScale = Math.Max(safeW / imageW, safeH / imageH);

        double subjectW = Math.Max(1, subj.SubjectBox.Width * imageW);
        double subjectH = Math.Max(1, subj.SubjectBox.Height * imageH);
        double anchorH = Math.Max(1, subj.AnchorBox.Height * imageH);

        bool preferAmbient = imgAspect < 1.45
            ? subjectH * minCoverScale > safeH * 1.18
            : anchorH * minCoverScale > safeH * 0.90;

        if (preferAmbient)
        {
            double idealScale = (safeH * 0.94) / subjectH;
            double minScale = Math.Max(safeH / imageH, Math.Min(minCoverScale, (safeW * 0.48) / imageW));
            double scale = Math.Clamp(Math.Max(idealScale, minScale), safeH / imageH, minCoverScale);
            if (scale < minCoverScale * 0.96)
            {
                double drawW = Math.Ceiling(imageW * scale);
                double drawH = Math.Ceiling(imageH * scale);
                double desiredLeft = safeW * 0.55 - drawW * 0.5;
                double left = Math.Round(Math.Clamp(desiredLeft, 0, Math.Max(0, safeW - drawW)));
                double top = ComputeVerticalOffset(safeH, drawH, subj);
                return new(drawW, drawH, left, top, true);
            }
        }

        // Mode A: Full-bleed cover crop
        double fullScale = minCoverScale;
        if (subjectH * fullScale < safeH * 0.58 && subjectW * fullScale < safeW * 0.62)
        {
            double zoomCap = Math.Min(minCoverScale * 1.45,
                Math.Min((safeH * 0.72) / subjectH, (safeW * 0.72) / subjectW));
            if (zoomCap > fullScale) fullScale = zoomCap;
        }

        double fullDrawW = Math.Ceiling(imageW * fullScale);
        double fullDrawH = Math.Ceiling(imageH * fullScale);
        double fullLeft = Math.Round(Math.Clamp(safeW * 0.5 - subj.SubjectBox.CenterX * fullDrawW,
            Math.Min(0, safeW - fullDrawW), 0));
        double fullTop = ComputeVerticalOffset(safeH, fullDrawH, subj);
        return new(fullDrawW, fullDrawH, fullLeft, fullTop, false);
    }

    private static double ComputeVerticalOffset(double bannerH, double drawH, BannerSubject subj)
    {
        if (drawH <= bannerH) return 0;
        double minTop = bannerH - drawH;
        double top = bannerH * 0.5 - subj.SubjectBox.CenterY * drawH;
        double anchorTopInBanner = subj.AnchorBox.Top * drawH + top;
        double minHeadClearance = bannerH * 0.08;
        if (anchorTopInBanner < minHeadClearance)
        {
            double shifted = minHeadClearance - subj.AnchorBox.Top * drawH;
            // If pushing down to protect head cuts off the bottom of the anchor box, compromise by centering anchor.
            if (subj.AnchorBox.Bottom * drawH + shifted > bannerH * 0.95)
                shifted = bannerH * 0.48 - subj.AnchorBox.CenterY * drawH;
            top = shifted;
        }
        return Math.Round(Math.Clamp(top, minTop, 0));
    }

    public static byte[] GenerateBlurredAmbientBgra(ReadOnlySpan<byte> bgra, int width, int height, int radius = 8)
    {
        int length = width * height * 4;
        if (width <= 0 || height <= 0 || bgra.Length < length) return [];
        byte[] current = new byte[length];
        bgra[..length].CopyTo(current);
        byte[] scratch = new byte[length];

        int r = Math.Clamp(radius, 1, Math.Max(1, Math.Min(width, height) / 2));
        for (int pass = 0; pass < 3; pass++)
        {
            BoxBlurHorizontal(current, scratch, width, height, r);
            BoxBlurVertical(scratch, current, width, height, r);
        }
        for (int i = 3; i < length; i += 4) current[i] = 255;
        return current;
    }

    private static void BoxBlurHorizontal(byte[] src, byte[] dst, int width, int height, int radius)
    {
        int window = radius * 2 + 1;
        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            int sumB = 0, sumG = 0, sumR = 0;
            for (int k = -radius; k <= radius; k++)
            {
                int x = Math.Clamp(k, 0, width - 1);
                int idx = (row + x) * 4;
                sumB += src[idx];
                sumG += src[idx + 1];
                sumR += src[idx + 2];
            }
            for (int x = 0; x < width; x++)
            {
                int dstIdx = (row + x) * 4;
                dst[dstIdx] = (byte)(sumB / window);
                dst[dstIdx + 1] = (byte)(sumG / window);
                dst[dstIdx + 2] = (byte)(sumR / window);
                dst[dstIdx + 3] = 255;

                int xSub = Math.Clamp(x - radius, 0, width - 1);
                int xAdd = Math.Clamp(x + radius + 1, 0, width - 1);
                int subIdx = (row + xSub) * 4;
                int addIdx = (row + xAdd) * 4;
                sumB += src[addIdx] - src[subIdx];
                sumG += src[addIdx + 1] - src[subIdx + 1];
                sumR += src[addIdx + 2] - src[subIdx + 2];
            }
        }
    }

    private static void BoxBlurVertical(byte[] src, byte[] dst, int width, int height, int radius)
    {
        int window = radius * 2 + 1;
        for (int x = 0; x < width; x++)
        {
            int sumB = 0, sumG = 0, sumR = 0;
            for (int k = -radius; k <= radius; k++)
            {
                int y = Math.Clamp(k, 0, height - 1);
                int idx = (y * width + x) * 4;
                sumB += src[idx];
                sumG += src[idx + 1];
                sumR += src[idx + 2];
            }
            for (int y = 0; y < height; y++)
            {
                int dstIdx = (y * width + x) * 4;
                dst[dstIdx] = (byte)(sumB / window);
                dst[dstIdx + 1] = (byte)(sumG / window);
                dst[dstIdx + 2] = (byte)(sumR / window);
                dst[dstIdx + 3] = 255;

                int ySub = Math.Clamp(y - radius, 0, height - 1);
                int yAdd = Math.Clamp(y + radius + 1, 0, height - 1);
                int subIdx = (ySub * width + x) * 4;
                int addIdx = (yAdd * width + x) * 4;
                sumB += src[addIdx] - src[subIdx];
                sumG += src[addIdx + 1] - src[subIdx + 1];
                sumR += src[addIdx + 2] - src[subIdx + 2];
            }
        }
    }

    public static void ApplyHorizontalFeatherBgra(byte[] premultipliedBgra, int width, int height, double featherFraction = 0.12)
    {
        if (width < 4 || height <= 0 || premultipliedBgra.Length < width * height * 4) return;
        int featherPx = Math.Clamp((int)Math.Round(width * featherFraction), 2, width / 2);
        double[] factors = new double[width];
        for (int x = 0; x < width; x++)
        {
            int edgeDist = Math.Min(x, width - 1 - x);
            if (edgeDist >= featherPx) factors[x] = 1.0;
            else
            {
                double t = (double)edgeDist / Math.Max(1, featherPx - 1);
                factors[x] = 0.5 - 0.5 * Math.Cos(Math.PI * t);
            }
        }

        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                double f = factors[x];
                if (f >= 0.9999) continue;
                int idx = (row + x) * 4;
                premultipliedBgra[idx] = (byte)Math.Round(premultipliedBgra[idx] * f);
                premultipliedBgra[idx + 1] = (byte)Math.Round(premultipliedBgra[idx + 1] * f);
                premultipliedBgra[idx + 2] = (byte)Math.Round(premultipliedBgra[idx + 2] * f);
                premultipliedBgra[idx + 3] = (byte)Math.Round(premultipliedBgra[idx + 3] * f);
            }
        }
    }
}
