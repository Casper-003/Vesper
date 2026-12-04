using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace Vesper.App.Audio;

/// <summary>
/// Resamples 4-channel interleaved float32 [origL, origR, instL, instR] from 44100 Hz
/// to the active output device sample rate in a single SwrContext so both stems share
/// 100% identical filter phase and zero sample drift.
/// </summary>
internal sealed unsafe class DualStemResampler : IDisposable
{
    private SwrContext* swrCtx;
    private int inputRate;
    private int outputRate;
    private bool disposed;

    public DualStemResampler(int inputSampleRate, int outputSampleRate)
    {
        inputRate = Math.Max(8000, inputSampleRate);
        outputRate = Math.Max(8000, outputSampleRate);
        Rebuild();
    }

    public void UpdateOutputRate(int newOutputSampleRate)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        int clamped = Math.Max(8000, newOutputSampleRate);
        if (clamped == outputRate && swrCtx is not null) return;
        outputRate = clamped;
        Rebuild();
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (swrCtx is not null) ffmpeg.swr_init(swrCtx);
    }

    public int Convert(ReadOnlySpan<float> interleavedQuadIn, int inputFrames, Span<float> interleavedQuadOut)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (swrCtx is null || inputFrames <= 0) return 0;
        int outCapFrames = interleavedQuadOut.Length / 4;
        if (outCapFrames <= 0) return 0;

        fixed (float* inPtr = interleavedQuadIn)
        fixed (float* outPtr = interleavedQuadOut)
        {
            byte* inBytes = (byte*)inPtr;
            byte* outBytes = (byte*)outPtr;
            int converted = ffmpeg.swr_convert(swrCtx, &outBytes, outCapFrames, &inBytes, inputFrames);
            return converted > 0 ? converted : 0;
        }
    }

    public int Flush(Span<float> interleavedQuadOut)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (swrCtx is null) return 0;
        int outCapFrames = interleavedQuadOut.Length / 4;
        if (outCapFrames <= 0) return 0;

        fixed (float* outPtr = interleavedQuadOut)
        {
            byte* outBytes = (byte*)outPtr;
            int converted = ffmpeg.swr_convert(swrCtx, &outBytes, outCapFrames, null, 0);
            return converted > 0 ? converted : 0;
        }
    }

    private void Rebuild()
    {
        if (swrCtx is not null)
        {
            fixed (SwrContext** p = &swrCtx) ffmpeg.swr_free(p);
            swrCtx = null;
        }

        AVChannelLayout layout = default;
        try
        {
            ffmpeg.av_channel_layout_default(&layout, 4);
            SwrContext* created = null;
            int ret = ffmpeg.swr_alloc_set_opts2(
                &created,
                &layout,
                AVSampleFormat.AV_SAMPLE_FMT_FLT,
                outputRate,
                &layout,
                AVSampleFormat.AV_SAMPLE_FMT_FLT,
                inputRate,
                0,
                null);
            if (ret < 0 || created is null)
                throw new InvalidOperationException($"无法创建双轨协同重采样器 ({FormatError(ret)})");

            ret = ffmpeg.swr_init(created);
            if (ret < 0)
            {
                ffmpeg.swr_free(&created);
                throw new InvalidOperationException($"无法初始化双轨协同重采样器 ({FormatError(ret)})");
            }
            swrCtx = created;
        }
        finally
        {
            ffmpeg.av_channel_layout_uninit(&layout);
        }
    }

    private static string FormatError(int errnum)
    {
        byte* buf = stackalloc byte[256];
        ffmpeg.av_strerror(errnum, buf, 256);
        return Marshal.PtrToStringUTF8((nint)buf) ?? $"0x{errnum:X8}";
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (swrCtx is not null)
        {
            fixed (SwrContext** p = &swrCtx) ffmpeg.swr_free(p);
            swrCtx = null;
        }
    }
}
