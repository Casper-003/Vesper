using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace Vesper.Core;

public readonly struct AppSemanticVersion : IComparable<AppSemanticVersion>, IEquatable<AppSemanticVersion>
{
    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }
    public string Prerelease { get; }
    public string BuildMetadata { get; }

    public bool IsPrerelease => !string.IsNullOrEmpty(Prerelease);
    public string NormalizedVersion => IsPrerelease
        ? $"{Major}.{Minor}.{Patch}-{Prerelease}"
        : $"{Major}.{Minor}.{Patch}";
    public string NormalizedTag => "v" + NormalizedVersion;

    public AppSemanticVersion(int major, int minor, int patch, string? prerelease = null, string? buildMetadata = null)
    {
        if (major < 0) throw new ArgumentOutOfRangeException(nameof(major));
        if (minor < 0) throw new ArgumentOutOfRangeException(nameof(minor));
        if (patch < 0) throw new ArgumentOutOfRangeException(nameof(patch));
        Major = major;
        Minor = minor;
        Patch = patch;
        Prerelease = prerelease ?? "";
        BuildMetadata = buildMetadata ?? "";
    }

    public static bool TryParse(string? raw, out AppSemanticVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string s = raw.Trim();
        if (s.Length > 0 && (s[0] == 'v' || s[0] == 'V'))
            s = s[1..];
        if (s.Length == 0)
            return false;

        string build = "";
        int plusIndex = s.IndexOf('+');
        if (plusIndex >= 0)
        {
            build = s[(plusIndex + 1)..];
            s = s[..plusIndex];
            if (!IsValidDotSeparatedIdentifiers(build, allowLeadingZeroNumeric: true))
                return false;
        }

        string prerelease = "";
        int dashIndex = s.IndexOf('-');
        if (dashIndex >= 0)
        {
            prerelease = s[(dashIndex + 1)..];
            s = s[..dashIndex];
            if (!IsValidDotSeparatedIdentifiers(prerelease, allowLeadingZeroNumeric: false))
                return false;
        }

        string[] coreParts = s.Split('.');
        if (coreParts.Length != 3)
            return false;

        if (!TryParseCoreComponent(coreParts[0], out int major)
            || !TryParseCoreComponent(coreParts[1], out int minor)
            || !TryParseCoreComponent(coreParts[2], out int patch))
        {
            return false;
        }

        version = new AppSemanticVersion(major, minor, patch, prerelease, build);
        return true;
    }

    public static AppSemanticVersion Parse(string raw)
    {
        if (!TryParse(raw, out var parsed))
            throw new FormatException($"Invalid semantic version: '{raw}'.");
        return parsed;
    }

    public static AppSemanticVersion FromAssemblyVersion(string? informationalVersion, Version? assemblyVersion)
    {
        if (TryParse(informationalVersion, out var parsed))
            return parsed;

        if (assemblyVersion is not null)
        {
            return new AppSemanticVersion(
                Math.Max(0, assemblyVersion.Major),
                Math.Max(0, assemblyVersion.Minor),
                Math.Max(0, assemblyVersion.Build));
        }

        return new AppSemanticVersion(0, 1, 0);
    }

    public static bool AreSameVersion(string? leftRaw, string? rightRaw)
    {
        if (TryParse(leftRaw, out var left) && TryParse(rightRaw, out var right))
            return left.Equals(right);

        return false;
    }

    public int CompareTo(AppSemanticVersion other)
    {
        int c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;

        if (!IsPrerelease && !other.IsPrerelease) return 0;
        if (!IsPrerelease) return 1;
        if (!other.IsPrerelease) return -1;

        string[] leftParts = Prerelease.Split('.');
        string[] rightParts = other.Prerelease.Split('.');
        int minLen = Math.Min(leftParts.Length, rightParts.Length);
        for (int i = 0; i < minLen; i++)
        {
            string l = leftParts[i];
            string r = rightParts[i];
            if (string.Equals(l, r, StringComparison.Ordinal))
                continue;

            bool lNum = IsAllAsciiDigits(l);
            bool rNum = IsAllAsciiDigits(r);
            if (lNum && rNum)
            {
                int cmp = CompareNumericStrings(l, r);
                if (cmp != 0) return cmp;
            }
            else if (lNum != rNum)
            {
                return lNum ? -1 : 1;
            }
            else
            {
                int cmp = string.CompareOrdinal(l, r);
                if (cmp != 0) return cmp;
            }
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    public bool Equals(AppSemanticVersion other) => CompareTo(other) == 0;

    public override bool Equals(object? obj) => obj is AppSemanticVersion other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch, Prerelease);

    public override string ToString() => NormalizedTag;

    public static bool operator ==(AppSemanticVersion left, AppSemanticVersion right) => left.Equals(right);
    public static bool operator !=(AppSemanticVersion left, AppSemanticVersion right) => !left.Equals(right);
    public static bool operator <(AppSemanticVersion left, AppSemanticVersion right) => left.CompareTo(right) < 0;
    public static bool operator >(AppSemanticVersion left, AppSemanticVersion right) => left.CompareTo(right) > 0;
    public static bool operator <=(AppSemanticVersion left, AppSemanticVersion right) => left.CompareTo(right) <= 0;
    public static bool operator >=(AppSemanticVersion left, AppSemanticVersion right) => left.CompareTo(right) >= 0;

    private static bool TryParseCoreComponent(string text, out int value)
    {
        value = 0;
        if (text.Length == 0 || !IsAllAsciiDigits(text))
            return false;
        if (text.Length > 1 && text[0] == '0')
            return false;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool IsValidDotSeparatedIdentifiers(string text, bool allowLeadingZeroNumeric)
    {
        if (text.Length == 0)
            return false;

        string[] parts = text.Split('.');
        foreach (string part in parts)
        {
            if (part.Length == 0)
                return false;

            bool allDigits = true;
            for (int i = 0; i < part.Length; i++)
            {
                char ch = part[i];
                bool isDigit = ch is >= '0' and <= '9';
                bool isValid = isDigit || ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '-';
                if (!isValid)
                    return false;
                if (!isDigit)
                    allDigits = false;
            }

            if (!allowLeadingZeroNumeric && allDigits && part.Length > 1 && part[0] == '0')
                return false;
        }

        return true;
    }

    private static bool IsAllAsciiDigits(string text)
    {
        if (text.Length == 0) return false;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] is < '0' or > '9')
                return false;
        }
        return true;
    }

    private static int CompareNumericStrings(string left, string right)
    {
        string l = left.TrimStart('0');
        string r = right.TrimStart('0');
        int lenCmp = l.Length.CompareTo(r.Length);
        return lenCmp != 0 ? lenCmp : string.CompareOrdinal(l, r);
    }
}

public enum AppUpdateChannel
{
    PortableGitHub = 0,
    MicrosoftStore = 1
}

public enum AppUpdateCheckStatus
{
    UpToDate = 0,
    UpdateAvailable = 1,
    Ignored = 2,
    SkippedOffline = 3,
    UnsupportedInCurrentMode = 4,
    Failed = 5
}

public sealed record AppUpdateAsset(
    string Name,
    string DownloadUrl,
    long SizeBytes);

public enum StorePackageUpdateOperationState
{
    Pending = 0,
    Downloading = 1,
    Deploying = 2,
    Completed = 3,
    Canceled = 4,
    OtherError = 5,
    ErrorLowBattery = 6,
    ErrorWiFiRecommended = 7,
    ErrorWiFiRequired = 8
}

public sealed record StorePackageUpdateCheckSnapshot(
    int UpdateCount,
    bool HasMandatoryUpdate);

public sealed record StorePackageUpdateProgressSnapshot(
    StorePackageUpdateOperationState State,
    double TotalDownloadProgress,
    ulong PackageBytesDownloaded,
    ulong PackageDownloadSizeInBytes);

public sealed record StorePackageUpdateOperationResult(
    StorePackageUpdateOperationState OverallState,
    int ExtendedErrorHResult = 0,
    string? ErrorMessage = null);

public sealed record AppStoreInstallResult(
    bool Succeeded,
    bool Canceled,
    string? ErrorMessage = null,
    bool SuggestStorePage = false);

public interface IStorePackageUpdateClient
{
    Task<StorePackageUpdateCheckSnapshot> QueryUpdatesAsync(CancellationToken ct = default);

    Task<StorePackageUpdateOperationResult> DownloadUpdatesAsync(
        IProgress<StorePackageUpdateProgressSnapshot>? progress = null,
        CancellationToken ct = default);

    Task<StorePackageUpdateOperationResult> InstallDownloadedUpdatesAsync(
        IProgress<StorePackageUpdateProgressSnapshot>? progress = null,
        CancellationToken ct = default);
}

public sealed record AppUpdateReleaseInfo(
    AppSemanticVersion Version,
    string TagName,
    string ReleaseName,
    string ReleaseNotesSummary,
    string ReleaseNotesMarkdown,
    string ReleasePageUrl,
    DateTimeOffset? PublishedAt,
    AppUpdateChannel Channel,
    string ArchitectureRid,
    AppUpdateAsset? PackageAsset,
    AppUpdateAsset? ChecksumAsset)
{
    public bool HasKnownVersion { get; init; } = true;
    public bool IsMandatory { get; init; }
    public int StoreUpdatePackageCount { get; init; }
    public string DisplayVersionLabel => HasKnownVersion ? Version.NormalizedTag : "Microsoft Store 更新";

    public bool CanInPlaceUpdate =>
        (Channel == AppUpdateChannel.PortableGitHub && PackageAsset is not null && ChecksumAsset is not null)
        || (Channel == AppUpdateChannel.MicrosoftStore && StoreUpdatePackageCount > 0);
}

public sealed record AppUpdateCheckResult(
    AppUpdateCheckStatus Status,
    AppSemanticVersion CurrentVersion,
    AppUpdateReleaseInfo? Release = null,
    string? Message = null,
    string? ErrorDetail = null)
{
    public bool HasActionableUpdate => Status == AppUpdateCheckStatus.UpdateAvailable && Release is not null;
}

public enum AppUpdateDownloadStage
{
    Idle = 0,
    Downloading = 1,
    Verifying = 2,
    ReadyToInstall = 3,
    Canceled = 4,
    Failed = 5
}

public sealed record AppUpdateDownloadProgress(
    string VersionTag,
    AppUpdateDownloadStage Stage,
    long DownloadedBytes,
    long TotalBytes,
    string StatusText,
    string? ErrorMessage = null,
    double? ExplicitProgress01 = null)
{
    public bool IsActive => Stage is AppUpdateDownloadStage.Downloading or AppUpdateDownloadStage.Verifying;

    public double? Progress01 => Stage switch
    {
        AppUpdateDownloadStage.Verifying => null,
        AppUpdateDownloadStage.Downloading when ExplicitProgress01.HasValue => Math.Clamp(ExplicitProgress01.Value, 0.0, 1.0),
        AppUpdateDownloadStage.Downloading when TotalBytes > 0 => Math.Clamp((double)DownloadedBytes / TotalBytes, 0.0, 1.0),
        AppUpdateDownloadStage.ReadyToInstall => 1.0,
        _ => null
    };
}

public sealed record AppUpdateDownloadResult(
    bool Succeeded,
    bool Canceled,
    string? PackagePath,
    string? ExpectedSha256,
    string? ActualSha256,
    string? ErrorMessage,
    bool SuggestManualDownloadPage = false);

public sealed record AppUpdateManifest(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("architecture")] string Architecture,
    [property: JsonPropertyName("generatedUtc")] DateTimeOffset GeneratedUtc,
    [property: JsonPropertyName("files")] IReadOnlyList<string> Files)
{
    public const int CurrentSchemaVersion = 1;
    public const string FileName = ".vesper-update-manifest.json";
}

public sealed record AppUpdateErrorRecord(
    [property: JsonPropertyName("targetVersion")] string TargetVersion,
    [property: JsonPropertyName("timestampUtc")] DateTimeOffset TimestampUtc,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("rolledBack")] bool RolledBack,
    [property: JsonPropertyName("releasePageUrl")] string ReleasePageUrl)
{
    public const string FileName = "last-update-error.json";
}

public sealed record PortableUpdateJobConfig(
    [property: JsonPropertyName("targetPid")] int TargetPid,
    [property: JsonPropertyName("appDirectory")] string AppDirectory,
    [property: JsonPropertyName("zipPath")] string ZipPath,
    [property: JsonPropertyName("expectedSha256")] string ExpectedSha256,
    [property: JsonPropertyName("targetVersion")] string TargetVersion,
    [property: JsonPropertyName("architectureRid")] string ArchitectureRid,
    [property: JsonPropertyName("stagingDirectory")] string StagingDirectory,
    [property: JsonPropertyName("backupDirectory")] string BackupDirectory,
    [property: JsonPropertyName("errorLogPath")] string ErrorLogPath,
    [property: JsonPropertyName("relaunchExeName")] string RelaunchExeName,
    [property: JsonPropertyName("releasePageUrl")] string ReleasePageUrl,
    [property: JsonPropertyName("skipRelaunch")] bool SkipRelaunch = false);

public sealed record PortableUpdateApplyResult(
    bool Succeeded,
    int OverwrittenOrAddedFileCount,
    int DeletedObsoleteFileCount,
    bool HadPreviousManifest,
    bool RolledBack,
    string? ErrorMessage = null);

public interface IAppUpdateService
{
    bool IsPackaged { get; }
    AppUpdateChannel Channel { get; }
    AppSemanticVersion CurrentVersion { get; }
    string ArchitectureRid { get; }

    Task<AppUpdateCheckResult> CheckForUpdatesAsync(
        bool isOfflineMode,
        string? ignoredVersion,
        bool respectIgnoredVersion,
        CancellationToken ct = default);

    Task<AppUpdateDownloadResult> DownloadAndVerifyPackageAsync(
        AppUpdateReleaseInfo release,
        string updatesRootDirectory,
        IProgress<AppUpdateDownloadProgress>? progress = null,
        CancellationToken ct = default);

    Task<AppStoreInstallResult> InstallDownloadedStoreUpdateAsync(
        IProgress<AppUpdateDownloadProgress>? progress = null,
        CancellationToken ct = default);
}

public static class AppUpdateConstants
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/Casper-003/Vesper/releases/latest";
    public const string ReleasesPageUrl = "https://github.com/Casper-003/Vesper/releases";
    public const string MicrosoftStoreProductId = "9NMDTF6BWJFN";
    public const string MicrosoftStoreAppUri = "ms-windows-store://pdp/?productid=9NMDTF6BWJFN";
    public const string MicrosoftStoreWebUrl = "https://apps.microsoft.com/detail/9NMDTF6BWJFN";
    public const string OfflineModeBlockedMessage = "当前处于离线模式，请先在设置中关闭离线模式";
    public const string PrimaryExecutableName = "Vesper.App.exe";

    public static Uri ResolveFallbackExternalUpdateUri(bool isPackaged) =>
        new(isPackaged ? MicrosoftStoreAppUri : ReleasesPageUrl);

    public static bool TryNormalizeAllowedExternalUpdateUri(string? raw, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var parsed))
            return false;

        if (!string.IsNullOrEmpty(parsed.UserInfo))
            return false;

        if (string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            uri = parsed;
            return true;
        }

        if (string.Equals(parsed.Scheme, "ms-windows-store", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(parsed.Host, "pdp", StringComparison.OrdinalIgnoreCase)
                || string.Equals(parsed.Host, "downloadsandupdates", StringComparison.OrdinalIgnoreCase)))
        {
            uri = parsed;
            return true;
        }

        return false;
    }

    public static string MapArchitectureRid(Architecture architecture) => architecture switch
    {
        Architecture.X64 => "win-x64",
        Architecture.Arm64 => "win-arm64",
        _ => ""
    };

    public static string GetCurrentProcessArchitectureRid() =>
        MapArchitectureRid(RuntimeInformation.ProcessArchitecture);
}
