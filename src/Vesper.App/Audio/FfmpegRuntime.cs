using FFmpeg.AutoGen;

namespace Vesper.App.Audio;

internal static class FfmpegRuntime
{
    private static readonly Lock InitLock = new();
    private static bool initialized;
    private static bool available;
    private static string diagnosticMessage = "尚未初始化 FFmpeg 解码器。";

    private static readonly string[] RequiredDlls =
    [
        "avutil-60.dll",
        "swresample-6.dll",
        "avcodec-62.dll",
        "avformat-62.dll"
    ];

    public static bool IsAvailable
    {
        get
        {
            EnsureInitialized();
            return available;
        }
    }

    public static string DiagnosticMessage
    {
        get
        {
            EnsureInitialized();
            return diagnosticMessage;
        }
    }

    public static bool EnsureInitialized()
    {
        if (Volatile.Read(ref initialized)) return Volatile.Read(ref available);

        lock (InitLock)
        {
            if (initialized) return available;

            try
            {
                string ffmpegDir = Path.Combine(AppContext.BaseDirectory, "ffmpeg");
                if (!Directory.Exists(ffmpegDir))
                {
                    diagnosticMessage = $"未找到内置 FFmpeg 目录：{ffmpegDir}";
                    available = false;
                    initialized = true;
                    return false;
                }

                foreach (string dll in RequiredDlls)
                {
                    string path = Path.Combine(ffmpegDir, dll);
                    if (!File.Exists(path))
                    {
                        diagnosticMessage = $"缺少内置 FFmpeg 组件：{dll}";
                        available = false;
                        initialized = true;
                        return false;
                    }
                }

                ffmpeg.RootPath = ffmpegDir;
                uint version = ffmpeg.avutil_version();
                ffmpeg.av_log_set_level(ffmpeg.AV_LOG_ERROR);
                diagnosticMessage = $"FFmpeg 就绪 (avutil {version >> 16}.{(version >> 8) & 0xFF}.{version & 0xFF})";
                available = true;
            }
            catch (Exception ex)
            {
                diagnosticMessage = $"FFmpeg 初始化失败：{ex.Message}";
                available = false;
            }
            finally
            {
                initialized = true;
            }

            return available;
        }
    }
}
