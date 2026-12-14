using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace Vesper.App.Audio;

internal sealed record FfmpegAudioTrackInfo(
    int StreamIndex,
    int TrackNumber,
    string Language,
    string Title,
    string CodecName,
    int Channels,
    int SampleRate,
    bool IsDefault)
{
    public string DisplayName
    {
        get
        {
            var parts = new List<string> { $"音轨 {TrackNumber}" };
            if (!string.IsNullOrWhiteSpace(Title)) parts.Add(Title.Trim());
            else if (!string.IsNullOrWhiteSpace(Language) && !string.Equals(Language, "und", StringComparison.OrdinalIgnoreCase))
                parts.Add(FormatLanguage(Language));
            if (!string.IsNullOrWhiteSpace(CodecName)) parts.Add(CodecName.ToUpperInvariant());
            if (Channels > 0) parts.Add(Channels == 1 ? "单声道" : Channels == 2 ? "立体声" : $"{Channels} 声道");
            return string.Join(" · ", parts);
        }
    }

    private static string FormatLanguage(string code) => code.Trim().ToLowerInvariant() switch
    {
        "zho" or "chi" or "zh" or "cmn" or "yue" => "中文",
        "eng" or "en" => "英语",
        "jpn" or "ja" => "日语",
        "kor" or "ko" => "韩语",
        _ => code.Trim().ToUpperInvariant()
    };
}

internal sealed unsafe class FfmpegAudioDecoder : IDisposable
{
    private AVFormatContext* fmtCtx;
    private AVCodecContext* codecCtx;
    private SwrContext* swrCtx;
    private AVPacket* packet;
    private AVFrame* frame;

    private int activeStreamIndex = -1;
    private int targetSampleRate;
    private bool eofReached;
    private bool codecFlushed;
    private bool swrFlushed;
    private bool disposed;

    private float[] scratchOut = new float[8192 * 2];
    private float[] leftover = new float[8192 * 2];
    private int leftoverFrames;
    private int leftoverOffsetFrames;

    public IReadOnlyList<FfmpegAudioTrackInfo> Tracks { get; }
    public bool HasVideo { get; }
    public uint VideoWidth { get; }
    public uint VideoHeight { get; }
    public TimeSpan Duration { get; }
    public int ActiveTrackIndex => activeStreamIndex;
    public double FirstAudioPtsSeconds { get; private set; }

    public FfmpegAudioDecoder(string filePath)
    {
        if (!FfmpegRuntime.EnsureInitialized())
            throw new InvalidOperationException(FfmpegRuntime.DiagnosticMessage);

        string fullPath = Path.GetFullPath(filePath);
        AVFormatContext* opened = null;
        AVDictionary* openOpts = null;
        int ret;
        try
        {
            ffmpeg.av_dict_set(&openOpts, "protocol_whitelist", "file", 0);
            ffmpeg.av_dict_set(&openOpts, "probesize", "10000000", 0);
            ffmpeg.av_dict_set(&openOpts, "analyzeduration", "5000000", 0);
            ret = ffmpeg.avformat_open_input(&opened, fullPath, null, &openOpts);
        }
        finally
        {
            if (openOpts is not null)
                ffmpeg.av_dict_free(&openOpts);
        }
        if (ret < 0 || opened is null)
            throw new InvalidOperationException($"无法打开媒体文件 ({FormatError(ret)})");

        fmtCtx = opened;
        try
        {
            ret = ffmpeg.avformat_find_stream_info(fmtCtx, null);
            if (ret < 0)
                throw new InvalidOperationException($"无法解析媒体流信息 ({FormatError(ret)})");

            var tracks = new List<FfmpegAudioTrackInfo>();
            int trackNum = 0;
            bool hasVideo = false;
            uint videoWidth = 0, videoHeight = 0;

            for (uint i = 0; i < fmtCtx->nb_streams; i++)
            {
                AVStream* stream = fmtCtx->streams[i];
                AVCodecParameters* codecpar = stream->codecpar;
                if (codecpar is null) continue;

                if (codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
                {
                    // Embedded album artwork has AV_DISPOSITION_ATTACHED_PIC and must NOT count as MV video.
                    if ((stream->disposition & ffmpeg.AV_DISPOSITION_ATTACHED_PIC) == 0 && codecpar->width > 0 && codecpar->height > 0)
                    {
                        hasVideo = true;
                        if (videoWidth == 0)
                        {
                            videoWidth = (uint)codecpar->width;
                            videoHeight = (uint)codecpar->height;
                        }
                    }
                }
                else if (codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO)
                {
                    trackNum++;
                    string lang = ReadMetadata(stream->metadata, "language");
                    string title = ReadMetadata(stream->metadata, "title");
                    string codecName = ffmpeg.avcodec_get_name(codecpar->codec_id) ?? "";
                    int channels = codecpar->ch_layout.nb_channels;
                    int sampleRate = codecpar->sample_rate;
                    bool isDefault = (stream->disposition & ffmpeg.AV_DISPOSITION_DEFAULT) != 0;
                    tracks.Add(new FfmpegAudioTrackInfo((int)i, trackNum, lang, title, codecName, channels, sampleRate, isDefault));
                }
            }

            Tracks = tracks;
            HasVideo = hasVideo;
            VideoWidth = videoWidth;
            VideoHeight = videoHeight;

            if (fmtCtx->duration != ffmpeg.AV_NOPTS_VALUE && fmtCtx->duration > 0)
            {
                Duration = TimeSpan.FromSeconds(fmtCtx->duration / (double)ffmpeg.AV_TIME_BASE);
            }
            else if (tracks.Count > 0)
            {
                AVStream* firstAudio = fmtCtx->streams[tracks[0].StreamIndex];
                if (firstAudio->duration != ffmpeg.AV_NOPTS_VALUE && firstAudio->duration > 0)
                {
                    double sec = firstAudio->duration * ffmpeg.av_q2d(firstAudio->time_base);
                    Duration = sec > 0 ? TimeSpan.FromSeconds(sec) : TimeSpan.Zero;
                }
            }

            packet = ffmpeg.av_packet_alloc();
            frame = ffmpeg.av_frame_alloc();
            if (packet is null || frame is null)
                throw new OutOfMemoryException("无法分配 FFmpeg 解码缓冲。");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void OpenTrack(int streamIndex, int outputSampleRate)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Tracks.All(t => t.StreamIndex != streamIndex))
            throw new ArgumentOutOfRangeException(nameof(streamIndex), "无效的音频轨索引。");

        CloseCodecAndResampler();
        activeStreamIndex = streamIndex;
        targetSampleRate = Math.Max(8000, outputSampleRate);
        eofReached = false;
        codecFlushed = false;
        swrFlushed = false;
        leftoverFrames = 0;
        leftoverOffsetFrames = 0;

        AVStream* stream = fmtCtx->streams[streamIndex];
        FirstAudioPtsSeconds = stream->start_time != ffmpeg.AV_NOPTS_VALUE
            ? Math.Max(0.0, stream->start_time * ffmpeg.av_q2d(stream->time_base))
            : 0.0;
        AVCodec* decoder = ffmpeg.avcodec_find_decoder(stream->codecpar->codec_id);
        if (decoder is null)
            throw new NotSupportedException($"暂不支持该音频编码：{ffmpeg.avcodec_get_name(stream->codecpar->codec_id)}");

        codecCtx = ffmpeg.avcodec_alloc_context3(decoder);
        if (codecCtx is null)
            throw new OutOfMemoryException("无法分配音频解码上下文。");

        int ret = ffmpeg.avcodec_parameters_to_context(codecCtx, stream->codecpar);
        if (ret < 0)
            throw new InvalidOperationException($"无法应用音频流参数 ({FormatError(ret)})");

        codecCtx->pkt_timebase = stream->time_base;
        ret = ffmpeg.avcodec_open2(codecCtx, decoder, null);
        if (ret < 0)
            throw new InvalidOperationException($"无法打开音频解码器 ({FormatError(ret)})");

        BuildResampler(targetSampleRate);
    }

    public void UpdateOutputSampleRate(int newOutputSampleRate)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        int clamped = Math.Max(8000, newOutputSampleRate);
        if (clamped == targetSampleRate && swrCtx is not null) return;
        targetSampleRate = clamped;
        leftoverFrames = 0;
        leftoverOffsetFrames = 0;
        if (codecCtx is not null) BuildResampler(targetSampleRate);
    }

    public void Seek(TimeSpan position) => SeekExact(position.TotalSeconds);

    public void SeekExact(double secondsFromAudioStart)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (codecCtx is null || activeStreamIndex < 0) return;

        double maxSec = Duration > TimeSpan.Zero ? Duration.TotalSeconds : Math.Max(0.0, secondsFromAudioStart);
        double clampedOffset = Math.Clamp(secondsFromAudioStart, 0.0, maxSec);
        double absoluteTargetSec = FirstAudioPtsSeconds + clampedOffset;
        double seekBackSec = clampedOffset <= 0.001 ? FirstAudioPtsSeconds : Math.Max(0.0, absoluteTargetSec - 0.05);

        AVStream* stream = fmtCtx->streams[activeStreamIndex];
        long targetPts = ffmpeg.av_rescale_q(
            (long)Math.Round(seekBackSec * ffmpeg.AV_TIME_BASE),
            new AVRational { num = 1, den = ffmpeg.AV_TIME_BASE },
            stream->time_base);

        ffmpeg.av_seek_frame(fmtCtx, activeStreamIndex, targetPts, ffmpeg.AVSEEK_FLAG_BACKWARD);
        ffmpeg.avcodec_flush_buffers(codecCtx);
        if (swrCtx is not null) ffmpeg.swr_init(swrCtx);

        eofReached = false;
        codecFlushed = false;
        swrFlushed = false;
        leftoverFrames = 0;
        leftoverOffsetFrames = 0;

        if (clampedOffset <= 0.001) return;

        double tbSec = ffmpeg.av_q2d(stream->time_base);
        int codecRate = codecCtx->sample_rate > 0 ? codecCtx->sample_rate : targetSampleRate;
        int discardedPackets = 0;
        while (discardedPackets < 600)
        {
            int rr = ffmpeg.av_read_frame(fmtCtx, packet);
            if (rr < 0)
            {
                if (rr == ffmpeg.AVERROR_EOF) eofReached = true;
                break;
            }

            if (packet->stream_index != activeStreamIndex)
            {
                ffmpeg.av_packet_unref(packet);
                continue;
            }

            discardedPackets++;
            int send = ffmpeg.avcodec_send_packet(codecCtx, packet);
            ffmpeg.av_packet_unref(packet);
            if (send < 0 && send != ffmpeg.AVERROR(ffmpeg.EAGAIN)) break;

            bool reachedTarget = false;
            while (true)
            {
                int recv = ffmpeg.avcodec_receive_frame(codecCtx, frame);
                if (recv == ffmpeg.AVERROR(ffmpeg.EAGAIN) || recv == ffmpeg.AVERROR_EOF) break;
                if (recv < 0) { reachedTarget = true; break; }

                long pts = frame->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE ? frame->best_effort_timestamp : frame->pts;
                double frameStartSec = pts != ffmpeg.AV_NOPTS_VALUE ? pts * tbSec : absoluteTargetSec;
                double frameDurationSec = frame->nb_samples / (double)Math.Max(1, codecRate);
                double frameEndSec = frameStartSec + frameDurationSec;

                if (frameEndSec <= absoluteTargetSec - 0.02)
                {
                    ffmpeg.av_frame_unref(frame);
                }
                else if (frameEndSec <= absoluteTargetSec)
                {
                    // Warm up the resampler across the 20ms pre-roll window without keeping output.
                    _ = ConvertFrameToScratch(frame);
                    ffmpeg.av_frame_unref(frame);
                }
                else
                {
                    int converted = ConvertFrameIntoLeftover(frame);
                    ffmpeg.av_frame_unref(frame);
                    if (converted > 0)
                    {
                        int trimFrames = (int)Math.Round(Math.Max(0.0, absoluteTargetSec - frameStartSec) * targetSampleRate);
                        leftoverOffsetFrames = Math.Clamp(trimFrames, 0, converted);
                        if (leftoverOffsetFrames >= converted)
                        {
                            leftoverFrames = 0;
                            leftoverOffsetFrames = 0;
                            continue;
                        }
                        reachedTarget = true;
                        break;
                    }
                }
            }

            if (reachedTarget) break;
        }
    }

    public int ReadStereoFrames(Span<float> interleavedDst)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (codecCtx is null || swrCtx is null || activeStreamIndex < 0) return 0;

        int maxFrames = interleavedDst.Length / 2;
        if (maxFrames <= 0) return 0;

        int written = 0;

        // 1. Drain any buffered leftover frames first.
        if (leftoverFrames > leftoverOffsetFrames)
        {
            int available = leftoverFrames - leftoverOffsetFrames;
            int take = Math.Min(available, maxFrames);
            leftover.AsSpan(leftoverOffsetFrames * 2, take * 2).CopyTo(interleavedDst[..(take * 2)]);
            leftoverOffsetFrames += take;
            written += take;
            if (leftoverOffsetFrames >= leftoverFrames)
            {
                leftoverFrames = 0;
                leftoverOffsetFrames = 0;
            }
        }

        while (written < maxFrames)
        {
            // Try receiving an already-queued decoded frame before reading a new packet.
            int recv = ffmpeg.avcodec_receive_frame(codecCtx, frame);
            if (recv >= 0)
            {
                int converted = ConvertFrameToScratch(frame);
                ffmpeg.av_frame_unref(frame);
                written += CopyScratchToDstAndLeftover(converted, interleavedDst, written, maxFrames);
                continue;
            }

            if (recv == ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                if (!eofReached)
                {
                    int readResult = ReadNextAudioPacket();
                    if (readResult == 0)
                    {
                        eofReached = true;
                        if (!codecFlushed)
                        {
                            ffmpeg.avcodec_send_packet(codecCtx, null);
                            codecFlushed = true;
                        }
                        continue;
                    }
                    if (readResult < 0) break;

                    int sendResult = ffmpeg.avcodec_send_packet(codecCtx, packet);
                    ffmpeg.av_packet_unref(packet);
                    if (sendResult < 0 && sendResult != ffmpeg.AVERROR(ffmpeg.EAGAIN)) break;
                    continue;
                }
                else if (!codecFlushed)
                {
                    ffmpeg.avcodec_send_packet(codecCtx, null);
                    codecFlushed = true;
                    continue;
                }
            }

            if (recv == ffmpeg.AVERROR_EOF || (eofReached && codecFlushed))
            {
                if (!swrFlushed)
                {
                    swrFlushed = true;
                    int flushed = FlushResamplerToScratch();
                    if (flushed > 0)
                    {
                        written += CopyScratchToDstAndLeftover(flushed, interleavedDst, written, maxFrames);
                        continue;
                    }
                }
                break;
            }

            if (recv < 0) break;
        }

        return written;
    }

    private int ReadNextAudioPacket()
    {
        while (true)
        {
            int ret = ffmpeg.av_read_frame(fmtCtx, packet);
            if (ret == ffmpeg.AVERROR_EOF) return 0;
            if (ret < 0) return -1;
            if (packet->stream_index == activeStreamIndex) return 1;
            ffmpeg.av_packet_unref(packet);
        }
    }

    private int ConvertFrameToScratch(AVFrame* decodedFrame)
    {
        int outCap = Math.Max(decodedFrame->nb_samples * 2, ffmpeg.swr_get_out_samples(swrCtx, decodedFrame->nb_samples) + 64);
        EnsureScratchCapacity(outCap);
        fixed (float* outPtr = scratchOut)
        {
            byte* outBytes = (byte*)outPtr;
            int converted = ffmpeg.swr_convert(swrCtx, &outBytes, outCap, decodedFrame->extended_data, decodedFrame->nb_samples);
            return converted > 0 ? converted : 0;
        }
    }

    private int FlushResamplerToScratch()
    {
        int outCap = Math.Max(1024, ffmpeg.swr_get_out_samples(swrCtx, 0) + 64);
        EnsureScratchCapacity(outCap);
        fixed (float* outPtr = scratchOut)
        {
            byte* outBytes = (byte*)outPtr;
            int converted = ffmpeg.swr_convert(swrCtx, &outBytes, outCap, null, 0);
            return converted > 0 ? converted : 0;
        }
    }

    private int ConvertFrameIntoLeftover(AVFrame* decodedFrame)
    {
        int converted = ConvertFrameToScratch(decodedFrame);
        if (converted <= 0) return 0;
        EnsureLeftoverCapacity(converted);
        scratchOut.AsSpan(0, converted * 2).CopyTo(leftover.AsSpan(0, converted * 2));
        leftoverFrames = converted;
        leftoverOffsetFrames = 0;
        return converted;
    }

    private int CopyScratchToDstAndLeftover(int convertedFrames, Span<float> dst, int dstOffsetFrames, int maxDstFrames)
    {
        if (convertedFrames <= 0) return 0;
        int room = maxDstFrames - dstOffsetFrames;
        int direct = Math.Min(room, convertedFrames);
        if (direct > 0)
        {
            scratchOut.AsSpan(0, direct * 2).CopyTo(dst.Slice(dstOffsetFrames * 2, direct * 2));
        }

        int extra = convertedFrames - direct;
        if (extra > 0)
        {
            EnsureLeftoverCapacity(extra);
            scratchOut.AsSpan(direct * 2, extra * 2).CopyTo(leftover.AsSpan(0, extra * 2));
            leftoverFrames = extra;
            leftoverOffsetFrames = 0;
        }

        return direct;
    }

    private void EnsureScratchCapacity(int frames)
    {
        int required = frames * 2;
        if (scratchOut.Length < required) scratchOut = new float[Math.Max(required, scratchOut.Length * 2)];
    }

    private void EnsureLeftoverCapacity(int frames)
    {
        int required = frames * 2;
        if (leftover.Length < required) leftover = new float[Math.Max(required, leftover.Length * 2)];
    }

    private void BuildResampler(int outputRate)
    {
        if (swrCtx is not null)
        {
            fixed (SwrContext** pSwr = &swrCtx) ffmpeg.swr_free(pSwr);
            swrCtx = null;
        }

        AVChannelLayout outLayout = default;
        AVChannelLayout inLayout = codecCtx->ch_layout;
        bool allocatedFallbackIn = false;

        try
        {
            ffmpeg.av_channel_layout_default(&outLayout, 2);
            if (inLayout.nb_channels <= 0 || inLayout.order == AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC)
            {
                int ch = Math.Max(1, inLayout.nb_channels > 0 ? inLayout.nb_channels : 2);
                inLayout = default;
                ffmpeg.av_channel_layout_default(&inLayout, ch);
                allocatedFallbackIn = true;
            }

            SwrContext* created = null;
            int ret = ffmpeg.swr_alloc_set_opts2(
                &created,
                &outLayout,
                AVSampleFormat.AV_SAMPLE_FMT_FLT,
                outputRate,
                &inLayout,
                codecCtx->sample_fmt,
                codecCtx->sample_rate > 0 ? codecCtx->sample_rate : outputRate,
                0,
                null);
            if (ret < 0 || created is null)
                throw new InvalidOperationException($"无法创建音频重采样器 ({FormatError(ret)})");

            ret = ffmpeg.swr_init(created);
            if (ret < 0)
            {
                ffmpeg.swr_free(&created);
                throw new InvalidOperationException($"无法初始化音频重采样器 ({FormatError(ret)})");
            }

            swrCtx = created;
        }
        finally
        {
            ffmpeg.av_channel_layout_uninit(&outLayout);
            if (allocatedFallbackIn) ffmpeg.av_channel_layout_uninit(&inLayout);
        }
    }

    private void CloseCodecAndResampler()
    {
        if (swrCtx is not null)
        {
            fixed (SwrContext** pSwr = &swrCtx) ffmpeg.swr_free(pSwr);
            swrCtx = null;
        }
        if (codecCtx is not null)
        {
            fixed (AVCodecContext** pCodec = &codecCtx) ffmpeg.avcodec_free_context(pCodec);
            codecCtx = null;
        }
    }

    private static string ReadMetadata(AVDictionary* dict, string key)
    {
        if (dict is null) return string.Empty;
        AVDictionaryEntry* entry = ffmpeg.av_dict_get(dict, key, null, 0);
        if (entry is null || entry->value is null) return string.Empty;
        return Marshal.PtrToStringUTF8((nint)entry->value) ?? string.Empty;
    }

    private static string FormatError(int errnum)
    {
        byte* buf = stackalloc byte[256];
        ffmpeg.av_strerror(errnum, buf, 256);
        return Marshal.PtrToStringUTF8((nint)buf) ?? $"0x{errnum:X8}";
    }

    public static int TryCountAudioTracks(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return 0;
        if (!FfmpegRuntime.EnsureInitialized())
            return 0;

        string fullPath = Path.GetFullPath(filePath);
        AVFormatContext* opened = null;
        AVDictionary* openOpts = null;
        try
        {
            ffmpeg.av_dict_set(&openOpts, "protocol_whitelist", "file", 0);
            ffmpeg.av_dict_set(&openOpts, "probesize", "1048576", 0);
            ffmpeg.av_dict_set(&openOpts, "analyzeduration", "1000000", 0);
            int ret = ffmpeg.avformat_open_input(&opened, fullPath, null, &openOpts);
            if (ret < 0 || opened is null)
                return 0;

            int count = CountAudioStreams(opened);
            if (count == 0)
            {
                if (ffmpeg.avformat_find_stream_info(opened, null) >= 0)
                    count = CountAudioStreams(opened);
            }
            return count;
        }
        catch
        {
            return 0;
        }
        finally
        {
            if (openOpts is not null)
                ffmpeg.av_dict_free(&openOpts);
            if (opened is not null)
                ffmpeg.avformat_close_input(&opened);
        }
    }

    private static int CountAudioStreams(AVFormatContext* ctx)
    {
        int count = 0;
        for (uint i = 0; i < ctx->nb_streams; i++)
        {
            AVStream* stream = ctx->streams[i];
            if (stream is not null && stream->codecpar is not null
                && stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO)
            {
                count++;
            }
        }
        return count;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CloseCodecAndResampler();
        if (frame is not null)
        {
            fixed (AVFrame** pFrame = &frame) ffmpeg.av_frame_free(pFrame);
            frame = null;
        }
        if (packet is not null)
        {
            fixed (AVPacket** pPacket = &packet) ffmpeg.av_packet_free(pPacket);
            packet = null;
        }
        if (fmtCtx is not null)
        {
            fixed (AVFormatContext** pFmt = &fmtCtx) ffmpeg.avformat_close_input(pFmt);
            fmtCtx = null;
        }
    }
}
