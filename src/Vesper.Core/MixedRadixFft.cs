namespace Vesper.Core;

/// <summary>
/// Zero-allocation Stockham mixed-radix single-precision FFT supporting N = 2^a * 3^b * 5^c
/// (including 5120, 6144, 7680, and powers of 2). Matches PyTorch torch.stft / torch.istft scaling:
/// Forward = unscaled, Inverse = 1 / N.
/// </summary>
public sealed class MixedRadixFft
{
    private readonly int length;
    private readonly int[] radices;
    private readonly float[] twiddleRe;
    private readonly float[] twiddleIm;
    private readonly int[] stageOffsets;
    private readonly float[] scratchRe;
    private readonly float[] scratchIm;

    public int Length => length;

    public MixedRadixFft(int length)
    {
        if (length <= 0) throw new ArgumentOutOfRangeException(nameof(length));
        this.length = length;

        var factors = new List<int>();
        int remaining = length;
        while (remaining % 4 == 0) { factors.Add(4); remaining /= 4; }
        while (remaining % 2 == 0) { factors.Add(2); remaining /= 2; }
        while (remaining % 3 == 0) { factors.Add(3); remaining /= 3; }
        while (remaining % 5 == 0) { factors.Add(5); remaining /= 5; }
        if (remaining != 1)
            throw new NotSupportedException($"FFT length {length} contains unsupported prime factor {remaining}; only 2, 3, 5 factors are supported.");

        radices = factors.ToArray();
        scratchRe = new float[length];
        scratchIm = new float[length];

        // Precompute twiddle factors for every stage.
        // At stage s with radix r and stride m (product of prior radices), we need (r - 1) * m twiddle factors.
        stageOffsets = new int[radices.Length];
        int totalTwiddles = 0;
        int m = 1;
        for (int s = 0; s < radices.Length; s++)
        {
            stageOffsets[s] = totalTwiddles;
            int r = radices[s];
            totalTwiddles += (r - 1) * m;
            m *= r;
        }

        twiddleRe = new float[totalTwiddles];
        twiddleIm = new float[totalTwiddles];

        m = 1;
        for (int s = 0; s < radices.Length; s++)
        {
            int r = radices[s];
            int offset = stageOffsets[s];
            double baseAngle = -2.0 * Math.PI / (r * m);
            for (int k = 0; k < m; k++)
            {
                for (int d = 1; d < r; d++)
                {
                    double angle = baseAngle * k * d;
                    int idx = offset + k * (r - 1) + (d - 1);
                    twiddleRe[idx] = (float)Math.Cos(angle);
                    twiddleIm[idx] = (float)Math.Sin(angle);
                }
            }
            m *= r;
        }
    }

    public void Forward(float[] re, float[] im)
    {
        if (re.Length != length || im.Length != length)
            throw new ArgumentException($"Buffers must have exact length {length}.");

        float[] srcRe = re;
        float[] srcIm = im;
        float[] dstRe = scratchRe;
        float[] dstIm = scratchIm;

        int m = 1;
        for (int s = 0; s < radices.Length; s++)
        {
            int r = radices[s];
            int p = length / (r * m);
            int twOffset = stageOffsets[s];

            switch (r)
            {
                case 2:
                    StockhamRadix2(srcRe, srcIm, dstRe, dstIm, m, p, twOffset);
                    break;
                case 4:
                    StockhamRadix4(srcRe, srcIm, dstRe, dstIm, m, p, twOffset);
                    break;
                case 3:
                    StockhamRadix3(srcRe, srcIm, dstRe, dstIm, m, p, twOffset);
                    break;
                case 5:
                    StockhamRadix5(srcRe, srcIm, dstRe, dstIm, m, p, twOffset);
                    break;
            }

            (srcRe, dstRe) = (dstRe, srcRe);
            (srcIm, dstIm) = (dstIm, srcIm);
            m *= r;
        }

        if (!ReferenceEquals(srcRe, re))
        {
            srcRe.AsSpan().CopyTo(re);
            srcIm.AsSpan().CopyTo(im);
        }
    }

    public void Inverse(float[] re, float[] im)
    {
        if (re.Length != length || im.Length != length)
            throw new ArgumentException($"Buffers must have exact length {length}.");

        for (int i = 0; i < length; i++)
            im[i] = -im[i];

        Forward(re, im);

        float invN = 1.0f / length;
        for (int i = 0; i < length; i++)
        {
            re[i] *= invN;
            im[i] = -im[i] * invN;
        }
    }

    private void StockhamRadix2(float[] srcRe, float[] srcIm, float[] dstRe, float[] dstIm, int m, int p, int twOffset)
    {
        int inStep = p * m;
        int outGroup = 2 * m;
        for (int j = 0; j < p; j++)
        {
            int inBase = j * m;
            int outBase = j * outGroup;
            for (int k = 0; k < m; k++)
            {
                float wRe = twiddleRe[twOffset + k];
                float wIm = twiddleIm[twOffset + k];
                int in0 = inBase + k;
                int in1 = in0 + inStep;

                float x0Re = srcRe[in0];
                float x0Im = srcIm[in0];
                float x1ReRaw = srcRe[in1];
                float x1ImRaw = srcIm[in1];

                float x1Re = x1ReRaw * wRe - x1ImRaw * wIm;
                float x1Im = x1ReRaw * wIm + x1ImRaw * wRe;

                int out0 = outBase + k;
                dstRe[out0] = x0Re + x1Re;
                dstIm[out0] = x0Im + x1Im;
                dstRe[out0 + m] = x0Re - x1Re;
                dstIm[out0 + m] = x0Im - x1Im;
            }
        }
    }

    private void StockhamRadix4(float[] srcRe, float[] srcIm, float[] dstRe, float[] dstIm, int m, int p, int twOffset)
    {
        int inStep = p * m;
        int outGroup = 4 * m;
        int m2 = 2 * m;
        int m3 = 3 * m;
        for (int j = 0; j < p; j++)
        {
            int inBase = j * m;
            int outBase = j * outGroup;
            for (int k = 0; k < m; k++)
            {
                int twIdx = twOffset + k * 3;
                float w1Re = twiddleRe[twIdx], w1Im = twiddleIm[twIdx];
                float w2Re = twiddleRe[twIdx + 1], w2Im = twiddleIm[twIdx + 1];
                float w3Re = twiddleRe[twIdx + 2], w3Im = twiddleIm[twIdx + 2];

                int in0 = inBase + k;
                int in1 = in0 + inStep;
                int in2 = in1 + inStep;
                int in3 = in2 + inStep;

                float a0Re = srcRe[in0], a0Im = srcIm[in0];
                float r1 = srcRe[in1], i1 = srcIm[in1];
                float r2 = srcRe[in2], i2 = srcIm[in2];
                float r3 = srcRe[in3], i3 = srcIm[in3];

                float a1Re = r1 * w1Re - i1 * w1Im, a1Im = r1 * w1Im + i1 * w1Re;
                float a2Re = r2 * w2Re - i2 * w2Im, a2Im = r2 * w2Im + i2 * w2Re;
                float a3Re = r3 * w3Re - i3 * w3Im, a3Im = r3 * w3Im + i3 * w3Re;

                float t0Re = a0Re + a2Re, t0Im = a0Im + a2Im;
                float t1Re = a0Re - a2Re, t1Im = a0Im - a2Im;
                float t2Re = a1Re + a3Re, t2Im = a1Im + a3Im;
                float t3Re = a1Re - a3Re, t3Im = a1Im - a3Im;

                int out0 = outBase + k;
                dstRe[out0] = t0Re + t2Re;
                dstIm[out0] = t0Im + t2Im;
                dstRe[out0 + m] = t1Re + t3Im;
                dstIm[out0 + m] = t1Im - t3Re;
                dstRe[out0 + m2] = t0Re - t2Re;
                dstIm[out0 + m2] = t0Im - t2Im;
                dstRe[out0 + m3] = t1Re - t3Im;
                dstIm[out0 + m3] = t1Im + t3Re;
            }
        }
    }

    private void StockhamRadix3(float[] srcRe, float[] srcIm, float[] dstRe, float[] dstIm, int m, int p, int twOffset)
    {
        const float half = -0.5f;
        const float sin60 = 0.8660254037844386f; // sqrt(3) / 2
        int inStep = p * m;
        int outGroup = 3 * m;
        int m2 = 2 * m;

        for (int j = 0; j < p; j++)
        {
            int inBase = j * m;
            int outBase = j * outGroup;
            for (int k = 0; k < m; k++)
            {
                int twIdx = twOffset + k * 2;
                float w1Re = twiddleRe[twIdx], w1Im = twiddleIm[twIdx];
                float w2Re = twiddleRe[twIdx + 1], w2Im = twiddleIm[twIdx + 1];

                int in0 = inBase + k;
                int in1 = in0 + inStep;
                int in2 = in1 + inStep;

                float a0Re = srcRe[in0], a0Im = srcIm[in0];
                float r1 = srcRe[in1], i1 = srcIm[in1];
                float r2 = srcRe[in2], i2 = srcIm[in2];

                float a1Re = r1 * w1Re - i1 * w1Im, a1Im = r1 * w1Im + i1 * w1Re;
                float a2Re = r2 * w2Re - i2 * w2Im, a2Im = r2 * w2Im + i2 * w2Re;

                float sumRe = a1Re + a2Re, sumIm = a1Im + a2Im;
                float diffRe = a1Re - a2Re, diffIm = a1Im - a2Im;

                float mRe = a0Re + half * sumRe;
                float mIm = a0Im + half * sumIm;
                float bRe = sin60 * diffIm;
                float bIm = -sin60 * diffRe;

                int out0 = outBase + k;
                dstRe[out0] = a0Re + sumRe;
                dstIm[out0] = a0Im + sumIm;
                dstRe[out0 + m] = mRe + bRe;
                dstIm[out0 + m] = mIm + bIm;
                dstRe[out0 + m2] = mRe - bRe;
                dstIm[out0 + m2] = mIm - bIm;
            }
        }
    }

    private void StockhamRadix5(float[] srcRe, float[] srcIm, float[] dstRe, float[] dstIm, int m, int p, int twOffset)
    {
        const float c1 = 0.3090169943749474f;  // cos(2*pi/5)
        const float s1 = 0.9510565162951535f;  // sin(2*pi/5)
        const float c2 = -0.8090169943749475f; // cos(4*pi/5)
        const float s2 = 0.5877852522924731f;  // sin(4*pi/5)
        int inStep = p * m;
        int outGroup = 5 * m;
        int m2 = 2 * m, m3 = 3 * m, m4 = 4 * m;

        for (int j = 0; j < p; j++)
        {
            int inBase = j * m;
            int outBase = j * outGroup;
            for (int k = 0; k < m; k++)
            {
                int twIdx = twOffset + k * 4;
                float w1Re = twiddleRe[twIdx], w1Im = twiddleIm[twIdx];
                float w2Re = twiddleRe[twIdx + 1], w2Im = twiddleIm[twIdx + 1];
                float w3Re = twiddleRe[twIdx + 2], w3Im = twiddleIm[twIdx + 2];
                float w4Re = twiddleRe[twIdx + 3], w4Im = twiddleIm[twIdx + 3];

                int in0 = inBase + k;
                int in1 = in0 + inStep;
                int in2 = in1 + inStep;
                int in3 = in2 + inStep;
                int in4 = in3 + inStep;

                float a0Re = srcRe[in0], a0Im = srcIm[in0];
                float r1 = srcRe[in1], i1 = srcIm[in1];
                float r2 = srcRe[in2], i2 = srcIm[in2];
                float r3 = srcRe[in3], i3 = srcIm[in3];
                float r4 = srcRe[in4], i4 = srcIm[in4];

                float a1Re = r1 * w1Re - i1 * w1Im, a1Im = r1 * w1Im + i1 * w1Re;
                float a2Re = r2 * w2Re - i2 * w2Im, a2Im = r2 * w2Im + i2 * w2Re;
                float a3Re = r3 * w3Re - i3 * w3Im, a3Im = r3 * w3Im + i3 * w3Re;
                float a4Re = r4 * w4Re - i4 * w4Im, a4Im = r4 * w4Im + i4 * w4Re;

                float t14Re = a1Re + a4Re, t14Im = a1Im + a4Im;
                float d14Re = a1Re - a4Re, d14Im = a1Im - a4Im;
                float t23Re = a2Re + a3Re, t23Im = a2Im + a3Im;
                float d23Re = a2Re - a3Re, d23Im = a2Im - a3Im;

                int out0 = outBase + k;
                dstRe[out0] = a0Re + t14Re + t23Re;
                dstIm[out0] = a0Im + t14Im + t23Im;

                float b1Re = a0Re + c1 * t14Re + c2 * t23Re;
                float b1Im = a0Im + c1 * t14Im + c2 * t23Im;
                float v1Re = s1 * d14Im + s2 * d23Im;
                float v1Im = -(s1 * d14Re + s2 * d23Re);

                dstRe[out0 + m] = b1Re + v1Re;
                dstIm[out0 + m] = b1Im + v1Im;
                dstRe[out0 + m4] = b1Re - v1Re;
                dstIm[out0 + m4] = b1Im - v1Im;

                float b2Re = a0Re + c2 * t14Re + c1 * t23Re;
                float b2Im = a0Im + c2 * t14Im + c1 * t23Im;
                float v2Re = s2 * d14Im - s1 * d23Im;
                float v2Im = -(s2 * d14Re - s1 * d23Re);

                dstRe[out0 + m2] = b2Re + v2Re;
                dstIm[out0 + m2] = b2Im + v2Im;
                dstRe[out0 + m3] = b2Re - v2Re;
                dstIm[out0 + m3] = b2Im - v2Im;
            }
        }
    }

    public static float[] BuildPeriodicHannWindow(int nFft)
    {
        float[] win = new float[nFft];
        double factor = 2.0 * Math.PI / nFft;
        for (int i = 0; i < nFft; i++)
            win[i] = (float)(0.5 * (1.0 - Math.Cos(factor * i)));
        return win;
    }

    public static float[] BuildChunkEnvelope(int length)
    {
        float[] env = new float[length];
        int ramp = Math.Max(1, length / 4);
        for (int i = 0; i < length; i++)
        {
            if (i < ramp)
                env[i] = (float)(i + 1) / ramp;
            else if (i >= length - ramp)
                env[i] = (float)(length - i) / ramp;
            else
                env[i] = 1.0f;
        }
        return env;
    }
}
