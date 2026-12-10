namespace Vesper.Core;

/// <summary>
/// Single-precision reusable-buffer MDX-Net STFT / iSTFT / Overlap-Add processor.
/// Decoupled from ONNX Runtime so Vesper.Core remains pure managed.
/// </summary>
public sealed class MdxStftProcessor
{
    public const int TargetSampleRate = 44100;

    private readonly SeparationModelSpec spec;
    private readonly MixedRadixFft fft;
    private readonly float[] hannWindow;
    private readonly float[] inputFlat;
    private readonly float[] outputFlat;
    private readonly float[] fftRe;
    private readonly float[] fftIm;
    private readonly float[] chunkTimeL;
    private readonly float[] chunkTimeR;
    private readonly float[] chunkWindowSum;
    private readonly float[] chunkEnvelope;

    public MdxStftProcessor(SeparationModelSpec spec)
    {
        this.spec = spec;
        fft = new MixedRadixFft(spec.NFft);
        hannWindow = MixedRadixFft.BuildPeriodicHannWindow(spec.NFft);

        int tensorLen = 4 * spec.DimF * spec.DimT;
        inputFlat = new float[tensorLen];
        outputFlat = new float[tensorLen];
        fftRe = new float[spec.NFft];
        fftIm = new float[spec.NFft];

        int localLen = (spec.DimT - 1) * spec.HopLength + spec.NFft;
        chunkTimeL = new float[localLen];
        chunkTimeR = new float[localLen];
        chunkWindowSum = new float[localLen];
        chunkEnvelope = MixedRadixFft.BuildChunkEnvelope(localLen);
    }

    public (float[] InstrumentalLeft, float[] InstrumentalRight) Process(
        float[] leftChannel,
        float[] rightChannel,
        Action<float[], float[]> inferChunk,
        Action<int, int>? onChunkProgress = null,
        CancellationToken ct = default,
        Func<int>? getInterChunkDelayMs = null,
        Action<CancellationToken>? waitWhilePaused = null)
    {
        if (leftChannel.Length != rightChannel.Length)
            throw new ArgumentException("左右声道采样帧数必须一致。");

        int totalSamples = leftChannel.Length;
        if (totalSamples == 0)
            return ([], []);

        int nFft = spec.NFft;
        int hop = spec.HopLength;
        int dimF = spec.DimF;
        int dimT = spec.DimT;
        int nBins = nFft / 2 + 1;
        int pad = nFft / 2;
        int chunkSpan = (dimT - 1) * hop;
        int stepSpan = (dimT / 2) * hop;
        int localLen = chunkSpan + nFft;

        int paddedLength = totalSamples + 2 * pad + chunkSpan;
        float[] padL = new float[paddedLength];
        float[] padR = new float[paddedLength];
        Array.Copy(leftChannel, 0, padL, pad, totalSamples);
        Array.Copy(rightChannel, 0, padR, pad, totalSamples);

        float[] accumPrimaryL = new float[paddedLength];
        float[] accumPrimaryR = new float[paddedLength];
        float[] accumWeight = new float[paddedLength];

        var chunkStarts = new List<int>();
        for (int pos = 0; pos < totalSamples + pad; pos += stepSpan)
        {
            chunkStarts.Add(pos);
            if (pos + chunkSpan >= totalSamples + pad)
                break;
        }

        int strideC1 = dimF * dimT;
        int strideC2 = 2 * dimF * dimT;
        int strideC3 = 3 * dimF * dimT;
        int nyquist = nBins - 1;

        for (int idx = 0; idx < chunkStarts.Count; idx++)
        {
            ct.ThrowIfCancellationRequested();
            waitWhilePaused?.Invoke(ct);
            ct.ThrowIfCancellationRequested();
            onChunkProgress?.Invoke(idx + 1, chunkStarts.Count);

            int startSample = chunkStarts[idx];

            // 1. STFT -> assemble [1, 4, dimF, dimT] flat tensor
            for (int t = 0; t < dimT; t++)
            {
                int frameOffset = startSample + t * hop;
                for (int i = 0; i < nFft; i++)
                {
                    int sIdx = frameOffset + i;
                    fftRe[i] = (sIdx < paddedLength ? padL[sIdx] : 0f) * hannWindow[i];
                    fftIm[i] = 0f;
                }
                fft.Forward(fftRe, fftIm);
                for (int f = 0; f < dimF; f++)
                {
                    int baseIdx = f * dimT + t;
                    inputFlat[baseIdx] = fftRe[f];
                    inputFlat[strideC1 + baseIdx] = fftIm[f];
                }

                for (int i = 0; i < nFft; i++)
                {
                    int sIdx = frameOffset + i;
                    fftRe[i] = (sIdx < paddedLength ? padR[sIdx] : 0f) * hannWindow[i];
                    fftIm[i] = 0f;
                }
                fft.Forward(fftRe, fftIm);
                for (int f = 0; f < dimF; f++)
                {
                    int baseIdx = f * dimT + t;
                    inputFlat[strideC2 + baseIdx] = fftRe[f];
                    inputFlat[strideC3 + baseIdx] = fftIm[f];
                }
            }

            // 2. Run inference callback (DirectML / CPU / synthetic identity)
            ct.ThrowIfCancellationRequested();
            inferChunk(inputFlat, outputFlat);
            ct.ThrowIfCancellationRequested();

            // 3. iSTFT -> reconstruct time-domain chunk
            Array.Clear(chunkTimeL);
            Array.Clear(chunkTimeR);
            Array.Clear(chunkWindowSum);

            for (int t = 0; t < dimT; t++)
            {
                int localOffset = t * hop;

                // Left channel iSTFT
                Array.Clear(fftRe);
                Array.Clear(fftIm);
                for (int f = 0; f < dimF; f++)
                {
                    int baseIdx = f * dimT + t;
                    fftRe[f] = outputFlat[baseIdx];
                    fftIm[f] = outputFlat[strideC1 + baseIdx];
                }
                for (int f = 1; f < nyquist; f++)
                {
                    fftRe[nFft - f] = fftRe[f];
                    fftIm[nFft - f] = -fftIm[f];
                }
                fft.Inverse(fftRe, fftIm);
                for (int i = 0; i < nFft; i++)
                {
                    float w = hannWindow[i];
                    chunkTimeL[localOffset + i] += fftRe[i] * w;
                    chunkWindowSum[localOffset + i] += w * w;
                }

                // Right channel iSTFT
                Array.Clear(fftRe);
                Array.Clear(fftIm);
                for (int f = 0; f < dimF; f++)
                {
                    int baseIdx = f * dimT + t;
                    fftRe[f] = outputFlat[strideC2 + baseIdx];
                    fftIm[f] = outputFlat[strideC3 + baseIdx];
                }
                for (int f = 1; f < nyquist; f++)
                {
                    fftRe[nFft - f] = fftRe[f];
                    fftIm[nFft - f] = -fftIm[f];
                }
                fft.Inverse(fftRe, fftIm);
                for (int i = 0; i < nFft; i++)
                    chunkTimeR[localOffset + i] += fftRe[i] * hannWindow[i];
            }

            // 4. Window-squared normalization and trapezoidal overlap-add
            for (int i = 0; i < localLen; i++)
            {
                int globalIdx = startSample + i;
                if (globalIdx >= paddedLength) break;

                float norm = chunkWindowSum[i] > 1e-6f ? (1.0f / chunkWindowSum[i]) : 0f;
                float env = chunkEnvelope[i];
                accumPrimaryL[globalIdx] += chunkTimeL[i] * norm * env;
                accumPrimaryR[globalIdx] += chunkTimeR[i] * norm * env;
                accumWeight[globalIdx] += env;
            }

            if (idx + 1 < chunkStarts.Count && getInterChunkDelayMs is not null)
            {
                int delayMs = getInterChunkDelayMs();
                if (delayMs > 0)
                {
                    if (ct.WaitHandle.WaitOne(Math.Min(delayMs, 2000)))
                        ct.ThrowIfCancellationRequested();
                }
            }
        }

        // 5. Crop back to exact original length and apply compensate
        float[] primaryL = new float[totalSamples];
        float[] primaryR = new float[totalSamples];
        float comp = spec.Compensate;

        for (int i = 0; i < totalSamples; i++)
        {
            int gIdx = pad + i;
            float w = accumWeight[gIdx] > 1e-6f ? (1.0f / accumWeight[gIdx]) : 1.0f;
            primaryL[i] = accumPrimaryL[gIdx] * w * comp;
            primaryR[i] = accumPrimaryR[gIdx] * w * comp;
        }

        if (spec.PrimaryIsInstrumental)
            return (primaryL, primaryR);

        float[] instL = new float[totalSamples];
        float[] instR = new float[totalSamples];
        for (int i = 0; i < totalSamples; i++)
        {
            instL[i] = leftChannel[i] - primaryL[i];
            instR[i] = rightChannel[i] - primaryR[i];
        }
        return (instL, instR);
    }
}
