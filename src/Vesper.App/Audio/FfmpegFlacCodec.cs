using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using Vesper.Core;

namespace Vesper.App.Audio;

internal static unsafe class FfmpegFlacCodec
{
    public static (float[] Left, float[] Right) DecodeAllTo44k1StereoFloat32(
        string mediaPath,
        int? preferredStreamIndex = null,
        CancellationToken ct = default,
        Action<double>? onProgress = null,
        TimeSpan? maxDuration = null,
        Func<bool>? shouldYield = null)
    {
        ct.ThrowIfCancellationRequested();
        TimeSpan effectiveMax = maxDuration ?? SeparationCacheLimits.MaxSeparationDuration;
        if (effectiveMax <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maxDuration), "最大允许分离时长必须大于零。");

        long maxFrames = Math.Clamp(
            (long)Math.Ceiling(effectiveMax.TotalSeconds * MdxStftProcessor.TargetSampleRate),
            1L,
            Array.MaxLength);

        using var decoder = new FfmpegAudioDecoder(Path.GetFullPath(mediaPath));
        if (decoder.Tracks.Count == 0)
            throw new InvalidOperationException("媒体文件不含可解码的音频流。");

        TimeSpan tolerance = effectiveMax >= TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(1) : TimeSpan.Zero;
        if (decoder.Duration > effectiveMax + tolerance)
            throw new InvalidOperationException(FormatDurationExceededMessage(decoder.Duration, effectiveMax));

        int streamIndex = preferredStreamIndex is { } pref && decoder.Tracks.Any(t => t.StreamIndex == pref)
            ? pref
            : (decoder.Tracks.FirstOrDefault(t => t.IsDefault) ?? decoder.Tracks[0]).StreamIndex;

        decoder.OpenTrack(streamIndex, MdxStftProcessor.TargetSampleRate);

        long estimatedFrames = decoder.Duration > TimeSpan.Zero
            ? Math.Max(4096L, (long)Math.Ceiling(decoder.Duration.TotalSeconds * MdxStftProcessor.TargetSampleRate))
            : 44100L * 180;

        int initialCapacity = decoder.Duration > TimeSpan.Zero
            ? (int)Math.Min(maxFrames, Math.Max(8192L, (long)Math.Ceiling(decoder.Duration.TotalSeconds * MdxStftProcessor.TargetSampleRate) + 4096L))
            : (int)Math.Min(maxFrames, 44100L * 180);

        float[] left = new float[initialCapacity];
        float[] right = new float[initialCapacity];
        int totalFrames = 0;

        const int ChunkFrames = 8192;
        float[] interleaved = new float[ChunkFrames * 2];
        long lastProgressTick = 0;
        double lastReportedFrac = -1.0;
        int decodeChunks = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int read = decoder.ReadStereoFrames(interleaved);
            if (read <= 0) break;

            if ((long)totalFrames + read > maxFrames)
            {
                throw new InvalidOperationException(FormatDurationExceededMessage(
                    TimeSpan.FromSeconds((totalFrames + read) / (double)MdxStftProcessor.TargetSampleRate),
                    effectiveMax));
            }

            if (totalFrames + read > left.Length)
            {
                int nextCapacity = (int)Math.Min(maxFrames, Math.Max((long)left.Length * 2, (long)totalFrames + read));
                Array.Resize(ref left, nextCapacity);
                Array.Resize(ref right, nextCapacity);
            }

            for (int i = 0; i < read; i++)
            {
                left[totalFrames + i] = interleaved[i * 2];
                right[totalFrames + i] = interleaved[i * 2 + 1];
            }

            totalFrames += read;
            decodeChunks++;

            if (estimatedFrames > 0 && onProgress is not null)
            {
                double frac = Math.Clamp((double)totalFrames / estimatedFrames, 0.0, 0.99);
                long nowTick = Environment.TickCount64;
                if (nowTick - lastProgressTick >= 100 || frac - lastReportedFrac >= 0.05)
                {
                    lastProgressTick = nowTick;
                    lastReportedFrac = frac;
                    onProgress(frac);
                }
            }

            if (shouldYield is not null && (decodeChunks & 7) == 0 && shouldYield())
                ct.WaitHandle.WaitOne(1);
        }

        if (totalFrames != left.Length)
        {
            Array.Resize(ref left, totalFrames);
            Array.Resize(ref right, totalFrames);
        }

        onProgress?.Invoke(1.0);
        return (left, right);
    }

    private static string FormatDurationExceededMessage(TimeSpan actual, TimeSpan limit) =>
        $"曲目时长（{FormatClock(actual)}）超过 AI 伴奏分离上限（{FormatLimit(limit)}），已取消分离以避免过多内存占用。";

    private static string FormatClock(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return "0:00";
        if (duration.TotalHours >= 1.0)
            return $"{(int)duration.TotalHours}:{duration.Minutes:D2}:{duration.Seconds:D2}";
        return $"{(int)duration.TotalMinutes}:{duration.Seconds:D2}";
    }

    private static string FormatLimit(TimeSpan limit)
    {
        if (limit.TotalMinutes >= 1.0 && limit.Seconds == 0 && limit.Milliseconds == 0)
            return $"{(int)limit.TotalMinutes} 分钟";
        if (limit.TotalSeconds >= 1.0 && limit.Milliseconds == 0)
            return $"{(int)limit.TotalSeconds} 秒";
        return $"{limit.TotalSeconds:F1} 秒";
    }

    public static void EncodeStereoFlac16Bit(
        string outputPath,
        float[] left,
        float[] right,
        int sampleRate = MdxStftProcessor.TargetSampleRate,
        CancellationToken ct = default,
        Func<bool>? shouldYield = null)
    {
        if (left.Length != right.Length)
            throw new ArgumentException("左右声道采样长度必须一致。");
        if (!FfmpegRuntime.EnsureInitialized())
            throw new InvalidOperationException(FfmpegRuntime.DiagnosticMessage);

        string fullOutput = Path.GetFullPath(outputPath);
        string dir = Path.GetDirectoryName(fullOutput)!;
        Directory.CreateDirectory(dir);
        string tempPath = fullOutput + "." + Guid.NewGuid().ToString("N") + ".tmp.flac";

        AVFormatContext* fmtCtx = null;
        AVCodecContext* codecCtx = null;
        AVFrame* frame = null;
        AVPacket* pkt = null;
        bool ioOpened = false;

        try
        {
            int ret = ffmpeg.avformat_alloc_output_context2(&fmtCtx, null, "flac", tempPath);
            if (ret < 0 || fmtCtx is null)
                throw new InvalidOperationException($"无法创建 FLAC 输出上下文 ({FormatError(ret)})");

            AVCodec* encoder = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_FLAC);
            if (encoder is null)
                throw new NotSupportedException("内置 FFmpeg 缺少 FLAC 编码器。");

            codecCtx = ffmpeg.avcodec_alloc_context3(encoder);
            if (codecCtx is null)
                throw new OutOfMemoryException("无法分配 FLAC 编码器上下文。");

            codecCtx->sample_fmt = AVSampleFormat.AV_SAMPLE_FMT_S16;
            codecCtx->sample_rate = sampleRate;
            ffmpeg.av_channel_layout_default(&codecCtx->ch_layout, 2);
            codecCtx->time_base = new AVRational { num = 1, den = sampleRate };
            if ((fmtCtx->oformat->flags & ffmpeg.AVFMT_GLOBALHEADER) != 0)
                codecCtx->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;

            if (codecCtx->priv_data is not null)
                ffmpeg.av_opt_set(codecCtx->priv_data, "compression_level", "5", 0);

            ret = ffmpeg.avcodec_open2(codecCtx, encoder, null);
            if (ret < 0)
                throw new InvalidOperationException($"无法打开 FLAC 编码器 ({FormatError(ret)})");

            AVStream* stream = ffmpeg.avformat_new_stream(fmtCtx, null);
            if (stream is null)
                throw new OutOfMemoryException("无法创建 FLAC 输出流。");

            stream->time_base = codecCtx->time_base;
            ret = ffmpeg.avcodec_parameters_from_context(stream->codecpar, codecCtx);
            if (ret < 0)
                throw new InvalidOperationException($"无法写入 FLAC 流参数 ({FormatError(ret)})");

            if ((fmtCtx->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0)
            {
                ret = ffmpeg.avio_open(&fmtCtx->pb, tempPath, ffmpeg.AVIO_FLAG_WRITE);
                if (ret < 0)
                    throw new IOException($"无法打开 FLAC 临时写入文件 ({FormatError(ret)})");
                ioOpened = true;
            }

            ret = ffmpeg.avformat_write_header(fmtCtx, null);
            if (ret < 0)
                throw new InvalidOperationException($"无法写入 FLAC 文件头 ({FormatError(ret)})");

            frame = ffmpeg.av_frame_alloc();
            pkt = ffmpeg.av_packet_alloc();
            if (frame is null || pkt is null)
                throw new OutOfMemoryException("无法分配 FLAC 编码帧缓冲。");

            int frameSize = codecCtx->frame_size > 0 ? codecCtx->frame_size : 4096;
            int total = left.Length;
            int offset = 0;
            long pts = 0;
            int encodeBlocks = 0;

            while (offset < total)
            {
                ct.ThrowIfCancellationRequested();
                int count = Math.Min(frameSize, total - offset);
                frame->format = (int)AVSampleFormat.AV_SAMPLE_FMT_S16;
                frame->sample_rate = sampleRate;
                ret = ffmpeg.av_channel_layout_copy(&frame->ch_layout, &codecCtx->ch_layout);
                if (ret < 0)
                    throw new InvalidOperationException($"无法复制音频声道布局 ({FormatError(ret)})");
                frame->nb_samples = count;
                ret = ffmpeg.av_frame_get_buffer(frame, 0);
                if (ret < 0)
                    throw new InvalidOperationException($"无法分配音频帧缓冲 ({FormatError(ret)})");
                ret = ffmpeg.av_frame_make_writable(frame);
                if (ret < 0)
                    throw new InvalidOperationException($"音频帧不可写 ({FormatError(ret)})");

                short* dst = (short*)frame->data[0];
                for (int i = 0; i < count; i++)
                {
                    int idx = offset + i;
                    float l = Math.Clamp(left[idx], -1.0f, 1.0f);
                    float r = Math.Clamp(right[idx], -1.0f, 1.0f);
                    int sL = (int)MathF.Round(l * 32767.0f);
                    int sR = (int)MathF.Round(r * 32767.0f);
                    dst[i * 2] = (short)Math.Clamp(sL, short.MinValue, short.MaxValue);
                    dst[i * 2 + 1] = (short)Math.Clamp(sR, short.MinValue, short.MaxValue);
                }

                frame->pts = pts;
                pts += count;
                offset += count;
                encodeBlocks++;

                SendAndWriteFrame(fmtCtx, codecCtx, stream, frame, pkt);
                ffmpeg.av_frame_unref(frame);

                if (shouldYield is not null && (encodeBlocks & 15) == 0 && shouldYield())
                    ct.WaitHandle.WaitOne(1);
            }

            // Flush encoder
            SendAndWriteFrame(fmtCtx, codecCtx, stream, null, pkt);

            ret = ffmpeg.av_write_trailer(fmtCtx);
            if (ret < 0)
                throw new InvalidOperationException($"无法写入 FLAC 文件尾 ({FormatError(ret)})");

            if (ioOpened && fmtCtx->pb is not null)
            {
                ffmpeg.avio_closep(&fmtCtx->pb);
                ioOpened = false;
            }

            ct.ThrowIfCancellationRequested();
            File.Move(tempPath, fullOutput, overwrite: true);
        }
        finally
        {
            if (pkt is not null)
                ffmpeg.av_packet_free(&pkt);
            if (frame is not null)
                ffmpeg.av_frame_free(&frame);
            if (codecCtx is not null)
                ffmpeg.avcodec_free_context(&codecCtx);
            if (fmtCtx is not null)
            {
                if (ioOpened && fmtCtx->pb is not null)
                    ffmpeg.avio_closep(&fmtCtx->pb);
                ffmpeg.avformat_free_context(fmtCtx);
            }
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch { /* Best effort cleanup. */ }
        }
    }

    private static void SendAndWriteFrame(
        AVFormatContext* fmtCtx,
        AVCodecContext* codecCtx,
        AVStream* stream,
        AVFrame* frame,
        AVPacket* pkt)
    {
        int ret = ffmpeg.avcodec_send_frame(codecCtx, frame);
        if (ret < 0)
            throw new InvalidOperationException($"FLAC 编码送帧失败 ({FormatError(ret)})");

        while (true)
        {
            ret = ffmpeg.avcodec_receive_packet(codecCtx, pkt);
            if (ret == ffmpeg.AVERROR(ffmpeg.EAGAIN) || ret == ffmpeg.AVERROR_EOF)
                break;
            if (ret < 0)
                throw new InvalidOperationException($"FLAC 编码取包失败 ({FormatError(ret)})");

            ffmpeg.av_packet_rescale_ts(pkt, codecCtx->time_base, stream->time_base);
            pkt->stream_index = stream->index;
            int wr = ffmpeg.av_interleaved_write_frame(fmtCtx, pkt);
            ffmpeg.av_packet_unref(pkt);
            if (wr < 0)
                throw new InvalidOperationException($"FLAC 写入数据包失败 ({FormatError(wr)})");
        }
    }

    private static string FormatError(int errnum)
    {
        byte* buf = stackalloc byte[256];
        ffmpeg.av_strerror(errnum, buf, 256);
        return Marshal.PtrToStringUTF8((nint)buf) ?? $"0x{errnum:X8}";
    }
}
