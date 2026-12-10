namespace Vesper.Core;

public sealed record SeparationModelSpec(
    string Id,
    string FileName,
    string DisplayName,
    string ShortLabel,
    string Description,
    int NFft,
    int HopLength,
    int DimF,
    int DimT,
    float Compensate,
    bool PrimaryIsInstrumental,
    string HuggingFacePath,
    long ExpectedBytes,
    string ExpectedSha256)
{
    public double SizeMb => Math.Round(ExpectedBytes / (1024.0 * 1024.0), 1);
}

public static class SeparationModelCatalog
{
    public static readonly SeparationModelSpec Kara2 = new(
        Id: "kara_2",
        FileName: "UVR_MDXNET_KARA_2.onnx",
        DisplayName: "UVR_MDXNET_KARA_2 (KTV 留和声 · 默认)",
        ShortLabel: "KTV 留和声 (KARA_2)",
        Description: "仅剥离居中主唱，保留副歌背景和声与垫音，适合 KTV 合唱氛围",
        NFft: 5120,
        HopLength: 1024,
        DimF: 2048,
        DimT: 256,
        Compensate: 1.065f,
        PrimaryIsInstrumental: true,
        HuggingFacePath: "seanghay/uvr_models/resolve/main/UVR_MDXNET_KARA_2.onnx",
        ExpectedBytes: 52_786_726L,
        ExpectedSha256: "BF32E15105A09C0F7DDDD2B67346146334D6F3ECB399ED7638EBA2AB07CBF5F4");

    public static readonly SeparationModelSpec InstHq4 = new(
        Id: "inst_hq_4",
        FileName: "UVR-MDX-NET-Inst_HQ_4.onnx",
        DisplayName: "UVR-MDX-NET-Inst_HQ_4 (纯净伴奏)",
        ShortLabel: "纯净伴奏 (Inst_HQ_4)",
        Description: "彻底剥离主唱与和声，产出纯净伴奏轨与人声导唱残差轨",
        NFft: 5120,
        HopLength: 1024,
        DimF: 2560,
        DimT: 256,
        Compensate: 1.019f,
        PrimaryIsInstrumental: true,
        HuggingFacePath: "aaatmy/uvr-mdx-net-onnx/resolve/main/UVR-MDX-NET-Inst_HQ_4.onnx",
        ExpectedBytes: 59_074_342L,
        ExpectedSha256: "3C4B5B9B05090FDF238F38BA5046813982D50E2A652E9CB3324EA79720C3C9C8");

    public static IReadOnlyList<SeparationModelSpec> All { get; } = [Kara2, InstHq4];

    public static SeparationModelSpec Default => Kara2;

    public static SeparationModelSpec GetById(string? id) =>
        All.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Default;

    public static string ResolveFallbackModelAfterDelete(
        string deletedModelId,
        string currentSelectedModelId,
        IEnumerable<string> remainingDownloadedModelIds)
    {
        string normalizedCurrent = GetById(currentSelectedModelId).Id;
        string normalizedDeleted = GetById(deletedModelId).Id;
        if (!string.Equals(normalizedCurrent, normalizedDeleted, StringComparison.OrdinalIgnoreCase))
            return normalizedCurrent;

        var downloadedSet = new HashSet<string>(
            remainingDownloadedModelIds.Where(id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.OrdinalIgnoreCase);

        foreach (var spec in All)
        {
            if (string.Equals(spec.Id, normalizedDeleted, StringComparison.OrdinalIgnoreCase))
                continue;
            if (downloadedSet.Contains(spec.Id))
                return spec.Id;
        }

        return Default.Id;
    }

    public static IReadOnlyList<string> MirrorBaseUrls { get; } =
    [
        "https://hf-mirror.com",
        "https://huggingface.co"
    ];
}

public static class SeparationCacheLimits
{
    public const int DefaultCacheLimitGb = 2;
    public const int DefaultArtworkLimitMb = 512;
    public const int MaxSeparationDurationMinutes = 20;
    public static readonly TimeSpan MaxSeparationDuration = TimeSpan.FromMinutes(MaxSeparationDurationMinutes);

    public static IReadOnlyList<int> ValidCacheLimitGb { get; } = [1, 2, 4, 8, 0];
    public static IReadOnlyList<int> ValidArtworkLimitMb { get; } = [256, 512, 1024, 0];

    public static int NormalizeCacheLimitGb(int gb) =>
        ValidCacheLimitGb.Contains(gb) ? gb : DefaultCacheLimitGb;

    public static int NormalizeArtworkLimitMb(int mb) =>
        ValidArtworkLimitMb.Contains(mb) ? mb : DefaultArtworkLimitMb;

    public static long CacheLimitGbToBytes(int gb)
    {
        int normalized = NormalizeCacheLimitGb(gb);
        return normalized <= 0 ? 0L : normalized * 1024L * 1024L * 1024L;
    }

    public static long ArtworkLimitMbToBytes(int mb)
    {
        int normalized = NormalizeArtworkLimitMb(mb);
        return normalized <= 0 ? 0L : normalized * 1024L * 1024L;
    }
}

public enum SeparationJobStage
{
    Idle = 0,
    Queued = 1,
    DownloadingModel = 2,
    PreparingAudio = 3,
    Separating = 4,
    Encoding = 5,
    Completed = 6,
    Canceled = 7,
    Failed = 8
}

public sealed record SeparationJobProgress(
    string SongId,
    string SongTitle,
    string ModelId,
    SeparationJobStage Stage,
    double Progress01,
    string StatusText,
    bool IsPreSeparation = false,
    string ExecutionProvider = "",
    string ErrorMessage = "")
{
    public bool IsActive => Stage is SeparationJobStage.Queued
        or SeparationJobStage.DownloadingModel
        or SeparationJobStage.PreparingAudio
        or SeparationJobStage.Separating
        or SeparationJobStage.Encoding;
}

public enum ModelDownloadStage
{
    Idle = 0,
    Downloading = 1,
    Verifying = 2,
    Completed = 3,
    Canceled = 4,
    Failed = 5
}

public sealed record ModelDownloadState(
    string ModelId,
    ModelDownloadStage Stage,
    long DownloadedBytes,
    long TotalBytes,
    string MirrorHost,
    string StatusText,
    string ErrorMessage = "")
{
    public bool IsActive => Stage is ModelDownloadStage.Downloading or ModelDownloadStage.Verifying;

    public double Progress01 => Stage switch
    {
        ModelDownloadStage.Completed or ModelDownloadStage.Verifying => 1.0,
        ModelDownloadStage.Downloading when TotalBytes > 0 => Math.Clamp((double)DownloadedBytes / TotalBytes, 0.0, 1.0),
        _ => 0.0
    };
}
