using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vesper.Core;

public static partial class GitHubReleaseParser
{
    public static bool TryParseLatestRelease(
        string json,
        string architectureRid,
        out AppUpdateReleaseInfo? release,
        out bool skippedDraftOrPrerelease)
    {
        release = null;
        skippedDraftOrPrerelease = false;
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            bool isDraft = root.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True;
            bool isPrerelease = root.TryGetProperty("prerelease", out var preProp) && preProp.ValueKind == JsonValueKind.True;
            if (isDraft || isPrerelease)
            {
                skippedDraftOrPrerelease = true;
                return false;
            }

            string tagName = root.TryGetProperty("tag_name", out var tagProp) && tagProp.ValueKind == JsonValueKind.String
                ? tagProp.GetString()?.Trim() ?? ""
                : "";
            if (!AppSemanticVersion.TryParse(tagName, out var version))
                return false;

            if (version.IsPrerelease)
            {
                skippedDraftOrPrerelease = true;
                return false;
            }

            string releaseName = root.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                ? nameProp.GetString()?.Trim() ?? ""
                : "";
            if (string.IsNullOrWhiteSpace(releaseName))
                releaseName = version.NormalizedTag;

            string body = root.TryGetProperty("body", out var bodyProp) && bodyProp.ValueKind == JsonValueKind.String
                ? bodyProp.GetString() ?? ""
                : "";
            string htmlUrl = root.TryGetProperty("html_url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String
                ? urlProp.GetString()?.Trim() ?? ""
                : "";
            if (!Uri.TryCreate(htmlUrl, UriKind.Absolute, out var parsedPageUri) || parsedPageUri.Scheme != Uri.UriSchemeHttps)
                htmlUrl = $"{AppUpdateConstants.ReleasesPageUrl}/tag/{Uri.EscapeDataString(tagName)}";

            DateTimeOffset? publishedAt = null;
            if (root.TryGetProperty("published_at", out var pubProp)
                && pubProp.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(pubProp.GetString(), out var parsedPub))
            {
                publishedAt = parsedPub;
            }

            var assets = new List<AppUpdateAsset>();
            if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in assetsProp.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string assetName = item.TryGetProperty("name", out var aName) && aName.ValueKind == JsonValueKind.String
                        ? aName.GetString()?.Trim() ?? ""
                        : "";
                    string downloadUrl = item.TryGetProperty("browser_download_url", out var aUrl) && aUrl.ValueKind == JsonValueKind.String
                        ? aUrl.GetString()?.Trim() ?? ""
                        : "";
                    long size = item.TryGetProperty("size", out var aSize) && aSize.TryGetInt64(out long s) && s >= 0 ? s : 0;
                    if (!string.IsNullOrWhiteSpace(assetName)
                        && Uri.TryCreate(downloadUrl, UriKind.Absolute, out var parsedAssetUri)
                        && parsedAssetUri.Scheme == Uri.UriSchemeHttps)
                    {
                        assets.Add(new AppUpdateAsset(assetName, downloadUrl, size));
                    }
                }
            }

            var (packageAsset, checksumAsset) = MatchPortableAssets(assets, version, architectureRid);
            string summary = SummarizeReleaseNotes(body);

            release = new AppUpdateReleaseInfo(
                Version: version,
                TagName: tagName,
                ReleaseName: releaseName,
                ReleaseNotesSummary: summary,
                ReleaseNotesMarkdown: body,
                ReleasePageUrl: htmlUrl,
                PublishedAt: publishedAt,
                Channel: AppUpdateChannel.PortableGitHub,
                ArchitectureRid: architectureRid,
                PackageAsset: packageAsset,
                ChecksumAsset: checksumAsset);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static (AppUpdateAsset? PackageAsset, AppUpdateAsset? ChecksumAsset) MatchPortableAssets(
        IReadOnlyList<AppUpdateAsset> assets,
        AppSemanticVersion version,
        string architectureRid)
    {
        if (assets.Count == 0 || string.IsNullOrWhiteSpace(architectureRid))
            return (null, null);

        string rid = architectureRid.Trim().ToLowerInvariant();
        string ver = version.NormalizedVersion;
        string exactPrefix = $"Vesper-v{ver}-{rid}";
        string altPrefix = $"Vesper-{ver}-{rid}";
        string exactZip = exactPrefix + ".zip";
        string altZip = altPrefix + ".zip";

        AppUpdateAsset? packageAsset =
            assets.FirstOrDefault(a => string.Equals(a.Name, exactZip, StringComparison.OrdinalIgnoreCase))
            ?? assets.FirstOrDefault(a => string.Equals(a.Name, altZip, StringComparison.OrdinalIgnoreCase))
            ?? assets.FirstOrDefault(a =>
                a.Name.EndsWith($"-{rid}.zip", StringComparison.OrdinalIgnoreCase)
                && a.Name.StartsWith("Vesper", StringComparison.OrdinalIgnoreCase));

        if (packageAsset is null)
            return (null, null);

        string zipBaseName = packageAsset.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? packageAsset.Name[..^4]
            : packageAsset.Name;

        string[] exactChecksumCandidates =
        [
            exactPrefix + ".sha256.txt",
            zipBaseName + ".sha256.txt",
            packageAsset.Name + ".sha256.txt",
            packageAsset.Name + ".sha256",
            zipBaseName + ".sha256"
        ];

        AppUpdateAsset? checksumAsset = null;
        foreach (string candidate in exactChecksumCandidates)
        {
            checksumAsset = assets.FirstOrDefault(a => string.Equals(a.Name, candidate, StringComparison.OrdinalIgnoreCase));
            if (checksumAsset is not null)
                break;
        }

        if (checksumAsset is null)
        {
            string otherRid = rid == "win-x64" ? "win-arm64" : rid == "win-arm64" ? "win-x64" : "";
            checksumAsset = assets.FirstOrDefault(a =>
                (a.Name.EndsWith(".sha256.txt", StringComparison.OrdinalIgnoreCase)
                 || a.Name.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(a.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(a.Name, "SHA256SUMS", StringComparison.OrdinalIgnoreCase))
                && (string.IsNullOrEmpty(otherRid) || !a.Name.Contains(otherRid, StringComparison.OrdinalIgnoreCase)));
        }

        return (packageAsset, checksumAsset);
    }

    public static string SummarizeReleaseNotes(string? markdown, int maxLength = 120)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return "包含功能改进与问题修复，支持一键原地更新并保留个人曲库与设置。";

        var lines = new List<string>();
        using var reader = new StringReader(markdown);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("```", StringComparison.Ordinal)) continue;
            if (line.StartsWith("---", StringComparison.Ordinal) || line.StartsWith("***", StringComparison.Ordinal)) continue;
            if (line.StartsWith("![", StringComparison.Ordinal)) continue;

            // Strip heading prefixes and bullet markers.
            line = line.TrimStart('#', ' ', '\t');
            if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal) || line.StartsWith("• ", StringComparison.Ordinal))
                line = line[2..].Trim();

            // Replace [label](url) with label and strip inline markdown tokens.
            line = MarkdownLinkRegex().Replace(line, "$1");
            line = line.Replace("**", "", StringComparison.Ordinal)
                       .Replace("__", "", StringComparison.Ordinal)
                       .Replace("`", "", StringComparison.Ordinal)
                       .Trim();

            if (line.Length == 0) continue;
            // Skip pure boilerplate headings like "更新日志" / "Changelog" if there are better lines ahead.
            if (lines.Count == 0 && (line.Equals("更新日志", StringComparison.OrdinalIgnoreCase)
                || line.Equals("更新说明", StringComparison.OrdinalIgnoreCase)
                || line.Equals("Changelog", StringComparison.OrdinalIgnoreCase)
                || line.Equals("What's Changed", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            lines.Add(line);
            if (lines.Count >= 2)
                break;
        }

        if (lines.Count == 0)
            return "包含功能改进与问题修复，支持一键原地更新并保留个人曲库与设置。";

        string combined = string.Join("；", lines);
        if (combined.Length > maxLength)
            combined = combined[..Math.Max(1, maxLength - 1)].TrimEnd() + "…";
        return combined;
    }

    [GeneratedRegex(@"\[([^\]]+)\]\([^)]+\)")]
    private static partial Regex MarkdownLinkRegex();
}

public static class AppUpdateChecksumVerifier
{
    public static bool TryExtractExpectedSha256(string? checksumContent, string expectedAssetName, out string sha256Hex)
    {
        sha256Hex = "";
        if (string.IsNullOrWhiteSpace(checksumContent) || string.IsNullOrWhiteSpace(expectedAssetName))
            return false;

        string targetName = Path.GetFileName(expectedAssetName.Trim());
        var nonEmptyLines = new List<string>();
        using (var reader = new StringReader(checksumContent))
        {
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                    continue;
                nonEmptyLines.Add(trimmed);
            }
        }

        if (nonEmptyLines.Count == 0)
            return false;

        // Pass 1: match lines that explicitly name the target archive file.
        foreach (string line in nonEmptyLines)
        {
            if (TryParseHashAndFileName(line, out string hash, out string? fileName)
                && !string.IsNullOrWhiteSpace(fileName))
            {
                string normalizedFile = Path.GetFileName(fileName.Trim().TrimStart('*').Replace('\\', '/'));
                if (string.Equals(normalizedFile, targetName, StringComparison.OrdinalIgnoreCase))
                {
                    sha256Hex = hash.ToLowerInvariant();
                    return true;
                }
            }
        }

        // Pass 2: tolerate a single-line bare SHA-256 digest without filename (per-asset .sha256.txt).
        if (nonEmptyLines.Count == 1
            && TryParseHashAndFileName(nonEmptyLines[0], out string singleHash, out string? singleFile)
            && string.IsNullOrWhiteSpace(singleFile))
        {
            sha256Hex = singleHash.ToLowerInvariant();
            return true;
        }

        return false;
    }

    public static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken ct = default)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    public static async Task<(bool Matched, string ActualSha256)> VerifyFileSha256Async(
        string filePath,
        string expectedSha256Hex,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256Hex) || !IsValidSha256Hex(expectedSha256Hex))
            return (false, "");

        string actual = await ComputeFileSha256Async(filePath, ct).ConfigureAwait(false);
        bool matched = string.Equals(actual, expectedSha256Hex.Trim(), StringComparison.OrdinalIgnoreCase);
        return (matched, actual);
    }

    public static bool IsValidSha256Hex(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        string s = value.Trim();
        if (s.Length != 64)
            return false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            bool hex = c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');
            if (!hex) return false;
        }
        return true;
    }

    private static bool TryParseHashAndFileName(string line, out string hash, out string? fileName)
    {
        hash = "";
        fileName = null;

        int sep = -1;
        for (int i = 0; i < line.Length; i++)
        {
            if (char.IsWhiteSpace(line[i]))
            {
                sep = i;
                break;
            }
        }

        if (sep < 0)
        {
            if (IsValidSha256Hex(line))
            {
                hash = line;
                return true;
            }
            return false;
        }

        string firstToken = line[..sep];
        string rest = line[sep..].Trim();
        if (IsValidSha256Hex(firstToken))
        {
            hash = firstToken;
            fileName = rest.Length > 0 ? rest : null;
            return true;
        }

        // Also tolerate "SHA256 (filename) = <hash>" BSD format.
        int eq = line.LastIndexOf('=');
        if (eq > 0)
        {
            string right = line[(eq + 1)..].Trim();
            if (IsValidSha256Hex(right))
            {
                int openParen = line.IndexOf('(');
                int closeParen = line.LastIndexOf(')', eq);
                if (openParen >= 0 && closeParen > openParen)
                {
                    hash = right;
                    fileName = line[(openParen + 1)..closeParen].Trim();
                    return true;
                }
            }
        }

        return false;
    }
}

public sealed class GitHubPortableUpdateService : IAppUpdateService, IDisposable
{
    private const int MaxRedirects = 8;
    private const int MaxChecksumBytes = 256 * 1024;
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(15);

    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly string latestReleaseApiUrl;
    private readonly string userAgent;

    public bool IsPackaged => false;
    public AppUpdateChannel Channel => AppUpdateChannel.PortableGitHub;
    public AppSemanticVersion CurrentVersion { get; }
    public string ArchitectureRid { get; }

    public GitHubPortableUpdateService(
        AppSemanticVersion currentVersion,
        string? architectureRid = null,
        HttpClient? httpClient = null,
        string? latestReleaseApiUrl = null)
    {
        CurrentVersion = currentVersion;
        ArchitectureRid = string.IsNullOrWhiteSpace(architectureRid)
            ? AppUpdateConstants.GetCurrentProcessArchitectureRid()
            : architectureRid.Trim().ToLowerInvariant();
        this.latestReleaseApiUrl = string.IsNullOrWhiteSpace(latestReleaseApiUrl)
            ? AppUpdateConstants.LatestReleaseApiUrl
            : latestReleaseApiUrl.Trim();
        userAgent = $"Vesper/{currentVersion.NormalizedVersion} (+https://github.com/Casper-003/Vesper)";

        ownsHttp = httpClient is null;
        http = httpClient ?? new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        {
            Timeout = TimeSpan.FromMinutes(20)
        };
    }

    public async Task<AppUpdateCheckResult> CheckForUpdatesAsync(
        bool isOfflineMode,
        string? ignoredVersion,
        bool respectIgnoredVersion,
        CancellationToken ct = default)
    {
        if (isOfflineMode)
        {
            return new AppUpdateCheckResult(
                AppUpdateCheckStatus.SkippedOffline,
                CurrentVersion,
                Message: AppUpdateConstants.OfflineModeBlockedMessage);
        }

        if (!IsSafeHttpsUri(latestReleaseApiUrl, out var apiUri))
        {
            return new AppUpdateCheckResult(
                AppUpdateCheckStatus.Failed,
                CurrentVersion,
                Message: "更新检查地址无效。",
                ErrorDetail: "Invalid update endpoint URL.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(CheckTimeout);

        try
        {
            using var response = await SendGetWithSafeRedirectsAsync(apiUri, acceptGitHubJson: true, timeoutCts.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new AppUpdateCheckResult(
                    AppUpdateCheckStatus.UpToDate,
                    CurrentVersion,
                    Message: $"已是最新版本（{CurrentVersion.NormalizedTag}）");
            }

            if (response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == (HttpStatusCode)429)
            {
                return new AppUpdateCheckResult(
                    AppUpdateCheckStatus.Failed,
                    CurrentVersion,
                    Message: "GitHub 接口请求频率受限，请稍后再试。",
                    ErrorDetail: $"HTTP {(int)response.StatusCode}");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new AppUpdateCheckResult(
                    AppUpdateCheckStatus.Failed,
                    CurrentVersion,
                    Message: $"更新服务器返回异常（HTTP {(int)response.StatusCode}）。",
                    ErrorDetail: $"HTTP {(int)response.StatusCode}");
            }

            string json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            if (!GitHubReleaseParser.TryParseLatestRelease(json, ArchitectureRid, out var release, out bool skippedDraftOrPrerelease))
            {
                if (skippedDraftOrPrerelease)
                {
                    return new AppUpdateCheckResult(
                        AppUpdateCheckStatus.UpToDate,
                        CurrentVersion,
                        Message: $"已是最新版本（{CurrentVersion.NormalizedTag}）");
                }

                return new AppUpdateCheckResult(
                    AppUpdateCheckStatus.Failed,
                    CurrentVersion,
                    Message: "无法解析最新版本信息，请稍后重试。",
                    ErrorDetail: "Malformed GitHub release payload.");
            }

            if (release!.Version <= CurrentVersion)
            {
                return new AppUpdateCheckResult(
                    AppUpdateCheckStatus.UpToDate,
                    CurrentVersion,
                    Release: release,
                    Message: $"已是最新版本（{CurrentVersion.NormalizedTag}）");
            }

            if (respectIgnoredVersion && AppSemanticVersion.AreSameVersion(ignoredVersion, release.Version.NormalizedVersion))
            {
                return new AppUpdateCheckResult(
                    AppUpdateCheckStatus.Ignored,
                    CurrentVersion,
                    Release: release,
                    Message: $"已忽略版本 {release.Version.NormalizedTag}");
            }

            return new AppUpdateCheckResult(
                AppUpdateCheckStatus.UpdateAvailable,
                CurrentVersion,
                Release: release,
                Message: $"发现新版本 {release.Version.NormalizedTag}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new AppUpdateCheckResult(
                AppUpdateCheckStatus.Failed,
                CurrentVersion,
                Message: "连接更新服务器超时，请检查网络后重试。",
                ErrorDetail: "Timeout");
        }
        catch (HttpRequestException ex)
        {
            return new AppUpdateCheckResult(
                AppUpdateCheckStatus.Failed,
                CurrentVersion,
                Message: "网络连接失败，无法检查更新。",
                ErrorDetail: ex.Message);
        }
    }

    public async Task<AppUpdateDownloadResult> DownloadAndVerifyPackageAsync(
        AppUpdateReleaseInfo release,
        string updatesRootDirectory,
        IProgress<AppUpdateDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (string.IsNullOrWhiteSpace(updatesRootDirectory))
            throw new ArgumentException("Updates root directory is required.", nameof(updatesRootDirectory));

        string versionTag = release.Version.NormalizedTag;

        if (release.PackageAsset is null)
        {
            string msg = string.IsNullOrWhiteSpace(ArchitectureRid)
                ? "当前系统架构暂不支持应用内自动更新，请前往下载页手动获取。"
                : $"当前版本未提供适用于 {ArchitectureRid} 的便携安装包，请前往下载页手动更新。";
            ReportFailure(progress, versionTag, msg);
            return new AppUpdateDownloadResult(false, false, null, null, null, msg, SuggestManualDownloadPage: true);
        }

        if (release.ChecksumAsset is null)
        {
            const string msg = "该版本缺少 SHA-256 校验文件，为保障安全已中止自动更新，请前往下载页手动核对更新。";
            ReportFailure(progress, versionTag, msg);
            return new AppUpdateDownloadResult(false, false, null, null, null, msg, SuggestManualDownloadPage: true);
        }

        string safeFileName = Path.GetFileName(release.PackageAsset.Name);
        if (string.IsNullOrWhiteSpace(safeFileName)
            || !string.Equals(safeFileName, release.PackageAsset.Name, StringComparison.Ordinal)
            || safeFileName.Contains("..", StringComparison.Ordinal))
        {
            const string msg = "安装包文件名不安全，已中止下载，请前往下载页手动更新。";
            ReportFailure(progress, versionTag, msg);
            return new AppUpdateDownloadResult(false, false, null, null, null, msg, SuggestManualDownloadPage: true);
        }

        if (!IsSafeHttpsUri(release.ChecksumAsset.DownloadUrl, out var checksumUri)
            || !IsSafeHttpsUri(release.PackageAsset.DownloadUrl, out var packageUri))
        {
            const string msg = "更新包下载地址不符合 HTTPS 安全要求，已中止下载。";
            ReportFailure(progress, versionTag, msg);
            return new AppUpdateDownloadResult(false, false, null, null, null, msg, SuggestManualDownloadPage: true);
        }

        string versionDir = Path.Combine(Path.GetFullPath(updatesRootDirectory), versionTag);
        Directory.CreateDirectory(versionDir);

        string finalZipPath = Path.Combine(versionDir, safeFileName);
        string partZipPath = finalZipPath + ".part";

        try
        {
            progress?.Report(new AppUpdateDownloadProgress(
                versionTag,
                AppUpdateDownloadStage.Downloading,
                0,
                release.PackageAsset.SizeBytes,
                "正在获取 SHA-256 校验信息…"));

            string checksumText = await DownloadSmallTextAsync(checksumUri, MaxChecksumBytes, ct).ConfigureAwait(false);
            if (!AppUpdateChecksumVerifier.TryExtractExpectedSha256(checksumText, safeFileName, out string expectedSha))
            {
                const string msg = "未能从校验文件中解析到对应的 SHA-256 摘要，已中止自动更新，请前往下载页手动更新。";
                ReportFailure(progress, versionTag, msg);
                return new AppUpdateDownloadResult(false, false, null, null, null, msg, SuggestManualDownloadPage: true);
            }

            // Reuse previously downloaded verified archive if its SHA-256 still matches.
            if (File.Exists(finalZipPath))
            {
                progress?.Report(new AppUpdateDownloadProgress(
                    versionTag,
                    AppUpdateDownloadStage.Verifying,
                    release.PackageAsset.SizeBytes,
                    release.PackageAsset.SizeBytes,
                    "正在校验已下载的安装包…"));

                var (alreadyValid, existingSha) = await AppUpdateChecksumVerifier.VerifyFileSha256Async(finalZipPath, expectedSha, ct).ConfigureAwait(false);
                if (alreadyValid)
                {
                    progress?.Report(new AppUpdateDownloadProgress(
                        versionTag,
                        AppUpdateDownloadStage.ReadyToInstall,
                        new FileInfo(finalZipPath).Length,
                        new FileInfo(finalZipPath).Length,
                        "安装包校验通过，准备更新"));
                    return new AppUpdateDownloadResult(true, false, finalZipPath, expectedSha, existingSha, null);
                }

                DeleteFileBestEffort(finalZipPath);
            }

            DeleteFileBestEffort(partZipPath);

            using (var response = await SendGetWithSafeRedirectsAsync(packageUri, acceptGitHubJson: false, ct).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode)
                {
                    string msg = $"下载更新包失败（HTTP {(int)response.StatusCode}），请重试或前往下载页手动下载。";
                    ReportFailure(progress, versionTag, msg);
                    return new AppUpdateDownloadResult(false, false, null, expectedSha, null, msg, SuggestManualDownloadPage: true);
                }

                long totalBytes = response.Content.Headers.ContentLength ?? release.PackageAsset.SizeBytes;
                await using var netStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fileStream = new FileStream(partZipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                byte[] buffer = new byte[81920];
                long downloaded = 0;
                var clock = Stopwatch.StartNew();
                long lastReportMs = -1000;

                progress?.Report(new AppUpdateDownloadProgress(
                    versionTag,
                    AppUpdateDownloadStage.Downloading,
                    0,
                    totalBytes,
                    FormatDownloadDetail(0, totalBytes)));

                while (true)
                {
                    int read = await netStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                    if (read == 0)
                        break;

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    downloaded += read;

                    long nowMs = clock.ElapsedMilliseconds;
                    if (nowMs - lastReportMs >= 80 || (totalBytes > 0 && downloaded >= totalBytes))
                    {
                        lastReportMs = nowMs;
                        progress?.Report(new AppUpdateDownloadProgress(
                            versionTag,
                            AppUpdateDownloadStage.Downloading,
                            downloaded,
                            totalBytes,
                            FormatDownloadDetail(downloaded, totalBytes)));
                    }
                }

                await fileStream.FlushAsync(ct).ConfigureAwait(false);
            }

            progress?.Report(new AppUpdateDownloadProgress(
                versionTag,
                AppUpdateDownloadStage.Verifying,
                release.PackageAsset.SizeBytes,
                release.PackageAsset.SizeBytes,
                "正在校验 SHA-256 完整性…"));

            var (matched, actualSha) = await AppUpdateChecksumVerifier.VerifyFileSha256Async(partZipPath, expectedSha, ct).ConfigureAwait(false);
            if (!matched)
            {
                DeleteFileBestEffort(partZipPath);
                DeleteFileBestEffort(finalZipPath);
                const string msg = "安装包 SHA-256 校验不匹配，已立即中止并删除损坏文件。请重试或前往下载页手动更新。";
                ReportFailure(progress, versionTag, msg);
                return new AppUpdateDownloadResult(false, false, null, expectedSha, actualSha, msg, SuggestManualDownloadPage: true);
            }

            File.Move(partZipPath, finalZipPath, overwrite: true);
            long finalSize = new FileInfo(finalZipPath).Length;
            progress?.Report(new AppUpdateDownloadProgress(
                versionTag,
                AppUpdateDownloadStage.ReadyToInstall,
                finalSize,
                finalSize,
                "校验通过，准备应用更新"));

            return new AppUpdateDownloadResult(true, false, finalZipPath, expectedSha, actualSha, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            DeleteFileBestEffort(partZipPath);
            progress?.Report(new AppUpdateDownloadProgress(
                versionTag,
                AppUpdateDownloadStage.Canceled,
                0,
                0,
                "已取消下载更新"));
            return new AppUpdateDownloadResult(false, true, null, null, null, "已取消下载更新");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            DeleteFileBestEffort(partZipPath);
            string msg = $"下载更新包失败：{ex.Message}";
            ReportFailure(progress, versionTag, msg);
            return new AppUpdateDownloadResult(false, false, null, null, null, msg, SuggestManualDownloadPage: true);
        }
    }

    private async Task<string> DownloadSmallTextAsync(Uri uri, int maxBytes, CancellationToken ct)
    {
        using var response = await SendGetWithSafeRedirectsAsync(uri, acceptGitHubJson: false, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}");

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        byte[] buf = new byte[4096];
        int total = 0;
        while (true)
        {
            int read = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException("SHA-256 校验文件过大。");
            ms.Write(buf, 0, read);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private async Task<HttpResponseMessage> SendGetWithSafeRedirectsAsync(Uri initialUri, bool acceptGitHubJson, CancellationToken ct)
    {
        Uri current = initialUri;
        for (int redirectCount = 0; redirectCount <= MaxRedirects; redirectCount++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.UserAgent.ParseAdd(userAgent);
            if (acceptGitHubJson)
            {
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
            }

            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (IsRedirectStatus(response.StatusCode) && response.Headers.Location is { } location)
            {
                Uri next = location.IsAbsoluteUri ? location : new Uri(current, location);
                response.Dispose();
                if (next.Scheme != Uri.UriSchemeHttps || next.UserInfo.Length != 0)
                    throw new HttpRequestException("更新下载遇到非 HTTPS 重定向，已拦截。");
                current = next;
                continue;
            }

            return response;
        }

        throw new HttpRequestException("更新请求重定向次数过多。");
    }

    private static bool IsRedirectStatus(HttpStatusCode code) =>
        code is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static bool IsSafeHttpsUri(string? raw, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var parsed))
            return false;
        if (parsed.Scheme != Uri.UriSchemeHttps || parsed.UserInfo.Length != 0)
            return false;
        uri = parsed;
        return true;
    }

    private static string FormatDownloadDetail(long downloadedBytes, long totalBytes)
    {
        if (totalBytes > 0)
            return $"{downloadedBytes / 1048576.0:F1} / {totalBytes / 1048576.0:F1} MB";
        if (downloadedBytes > 0)
            return $"已下载 {downloadedBytes / 1048576.0:F1} MB";
        return "正在连接下载服务器…";
    }

    private static void ReportFailure(IProgress<AppUpdateDownloadProgress>? progress, string versionTag, string message)
    {
        progress?.Report(new AppUpdateDownloadProgress(
            versionTag,
            AppUpdateDownloadStage.Failed,
            0,
            0,
            message,
            message));
    }

    private static void DeleteFileBestEffort(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup of corrupted/partial update package.
        }
    }

    public Task<AppStoreInstallResult> InstallDownloadedStoreUpdateAsync(
        IProgress<AppUpdateDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        return Task.FromResult(new AppStoreInstallResult(
            Succeeded: false,
            Canceled: false,
            ErrorMessage: "便携版请通过原地更新流程安装。",
            SuggestStorePage: false));
    }

    public void Dispose()
    {
        if (ownsHttp)
            http.Dispose();
    }
}

/// <summary>
/// Packaged (Microsoft Store / MSIX) updater backed by <see cref="IStorePackageUpdateClient"/>
/// (<c>Windows.Services.Store.StoreContext</c> in <c>Vesper.App</c>).
/// </summary>
public sealed class StoreAppUpdateService : IAppUpdateService
{
    private const int HResultStoreLicenseNotFound = unchecked((int)0x803F6107);
    private const int HResultStoreNotAssociatedAlt = unchecked((int)0x803F6108);
    private const int HResultStoreCatalogNotFound = unchecked((int)0x803FB112);
    private const int HResultFileNotFound = unchecked((int)0x80070002);
    private const int HResultElementNotFound = unchecked((int)0x80070490);
    private const int HResultAppModelNoPackage = unchecked((int)0x80073D54);

    private readonly IStorePackageUpdateClient? storeClient;
    private readonly TimeSpan checkTimeout;

    public bool IsPackaged => true;
    public AppUpdateChannel Channel => AppUpdateChannel.MicrosoftStore;
    public AppSemanticVersion CurrentVersion { get; }
    public string ArchitectureRid { get; }

    public StoreAppUpdateService(
        AppSemanticVersion currentVersion,
        string? architectureRid = null,
        IStorePackageUpdateClient? storeClient = null,
        TimeSpan? checkTimeout = null)
    {
        CurrentVersion = currentVersion;
        ArchitectureRid = string.IsNullOrWhiteSpace(architectureRid)
            ? AppUpdateConstants.GetCurrentProcessArchitectureRid()
            : architectureRid.Trim().ToLowerInvariant();
        this.storeClient = storeClient;
        this.checkTimeout = checkTimeout ?? TimeSpan.FromSeconds(20);
    }

    public async Task<AppUpdateCheckResult> CheckForUpdatesAsync(
        bool isOfflineMode,
        string? ignoredVersion,
        bool respectIgnoredVersion,
        CancellationToken ct = default)
    {
        if (isOfflineMode)
        {
            return new AppUpdateCheckResult(
                AppUpdateCheckStatus.SkippedOffline,
                CurrentVersion,
                Message: AppUpdateConstants.OfflineModeBlockedMessage);
        }

        if (storeClient is null)
        {
            return new AppUpdateCheckResult(
                AppUpdateCheckStatus.UnsupportedInCurrentMode,
                CurrentVersion,
                Message: "当前通过 Microsoft Store 分发与更新。");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(checkTimeout);

        try
        {
            var snapshot = await storeClient.QueryUpdatesAsync(timeoutCts.Token).ConfigureAwait(false);
            if (snapshot.UpdateCount <= 0)
            {
                return new AppUpdateCheckResult(
                    AppUpdateCheckStatus.UpToDate,
                    CurrentVersion,
                    Message: $"已是最新版本（{CurrentVersion.NormalizedTag}）");
            }

            string releaseName = snapshot.HasMandatoryUpdate
                ? "Microsoft Store 重要更新"
                : "Microsoft Store 可用更新";
            string summary = snapshot.HasMandatoryUpdate
                ? "Microsoft Store 有重要更新可用，点击「立即更新」由商店完成增量下载与安装。"
                : "Microsoft Store 有新版本可用，点击「立即更新」由商店完成增量下载与安装。";

            var release = new AppUpdateReleaseInfo(
                Version: CurrentVersion,
                TagName: "",
                ReleaseName: releaseName,
                ReleaseNotesSummary: summary,
                ReleaseNotesMarkdown: "",
                ReleasePageUrl: AppUpdateConstants.MicrosoftStoreAppUri,
                PublishedAt: null,
                Channel: AppUpdateChannel.MicrosoftStore,
                ArchitectureRid: ArchitectureRid,
                PackageAsset: null,
                ChecksumAsset: null)
            {
                HasKnownVersion = false,
                IsMandatory = snapshot.HasMandatoryUpdate,
                StoreUpdatePackageCount = snapshot.UpdateCount
            };

            return new AppUpdateCheckResult(
                AppUpdateCheckStatus.UpdateAvailable,
                CurrentVersion,
                Release: release,
                Message: snapshot.HasMandatoryUpdate
                    ? "Microsoft Store 有重要更新可用"
                    : "Microsoft Store 有新版本可用");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new AppUpdateCheckResult(
                AppUpdateCheckStatus.Failed,
                CurrentVersion,
                Message: "连接 Microsoft Store 超时，请检查网络或稍后重试。",
                ErrorDetail: "Timeout");
        }
        catch (Exception ex) when (IsStoreNotAssociatedError(ex))
        {
            return new AppUpdateCheckResult(
                AppUpdateCheckStatus.UnsupportedInCurrentMode,
                CurrentVersion,
                Message: "当前安装包未关联 Microsoft Store 线上商店（侧载测试版或商店尚未上架），正式从 Microsoft Store 安装后即可在应用内自动检查并增量更新。",
                ErrorDetail: FormatHResult(ex.HResult));
        }
        catch (Exception ex)
        {
            return new AppUpdateCheckResult(
                AppUpdateCheckStatus.Failed,
                CurrentVersion,
                Message: "无法从 Microsoft Store 获取更新信息，请稍后重试或打开 Microsoft Store 查看。",
                ErrorDetail: FormatHResult(ex.HResult));
        }
    }

    public async Task<AppUpdateDownloadResult> DownloadAndVerifyPackageAsync(
        AppUpdateReleaseInfo release,
        string updatesRootDirectory,
        IProgress<AppUpdateDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        string versionLabel = release.DisplayVersionLabel;

        if (storeClient is null)
        {
            const string msg = "当前环境未连接 Microsoft Store 更新服务，请打开 Microsoft Store 更新。";
            ReportStoreProgress(progress, versionLabel, AppUpdateDownloadStage.Failed, 0, 0, msg, errorMessage: msg);
            return new AppUpdateDownloadResult(false, false, null, null, null, msg, SuggestManualDownloadPage: true);
        }

        ReportStoreProgress(progress, versionLabel, AppUpdateDownloadStage.Downloading, 0, 0, "正在请求 Microsoft Store 下载更新…");

        var innerProgress = new RelayProgress<StorePackageUpdateProgressSnapshot>(snap =>
        {
            var mapped = MapStoreProgress(versionLabel, snap, isInstall: false);
            progress?.Report(mapped);
        });

        try
        {
            var result = await storeClient.DownloadUpdatesAsync(innerProgress, ct).ConfigureAwait(false);
            if (result.OverallState == StorePackageUpdateOperationState.Completed)
            {
                ReportStoreProgress(
                    progress,
                    versionLabel,
                    AppUpdateDownloadStage.ReadyToInstall,
                    0,
                    0,
                    "商店更新已下载完成，准备安装",
                    explicitProgress01: 1.0);
                return new AppUpdateDownloadResult(true, false, null, null, null, null);
            }

            if (result.OverallState == StorePackageUpdateOperationState.Canceled)
            {
                const string msg = "已取消商店更新下载";
                ReportStoreProgress(progress, versionLabel, AppUpdateDownloadStage.Canceled, 0, 0, msg);
                return new AppUpdateDownloadResult(false, true, null, null, null, msg);
            }

            string errMsg = FormatStoreOperationError(
                result.OverallState,
                result.ExtendedErrorHResult,
                result.ErrorMessage,
                isInstall: false);
            ReportStoreProgress(progress, versionLabel, AppUpdateDownloadStage.Failed, 0, 0, errMsg, errorMessage: errMsg);
            return new AppUpdateDownloadResult(false, false, null, null, null, errMsg, SuggestManualDownloadPage: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            const string msg = "已取消商店更新下载";
            ReportStoreProgress(progress, versionLabel, AppUpdateDownloadStage.Canceled, 0, 0, msg);
            return new AppUpdateDownloadResult(false, true, null, null, null, msg);
        }
        catch (Exception ex) when (IsStoreNotAssociatedError(ex))
        {
            string msg = $"当前安装包未关联 Microsoft Store 线上商店（{FormatHResult(ex.HResult)}），请打开 Microsoft Store 查看。";
            ReportStoreProgress(progress, versionLabel, AppUpdateDownloadStage.Failed, 0, 0, msg, errorMessage: msg);
            return new AppUpdateDownloadResult(false, false, null, null, null, msg, SuggestManualDownloadPage: true);
        }
        catch (Exception ex)
        {
            string msg = $"请求 Microsoft Store 下载更新失败（{FormatHResult(ex.HResult)}），请稍后重试或打开 Microsoft Store 更新。";
            ReportStoreProgress(progress, versionLabel, AppUpdateDownloadStage.Failed, 0, 0, msg, errorMessage: msg);
            return new AppUpdateDownloadResult(false, false, null, null, null, msg, SuggestManualDownloadPage: true);
        }
    }

    public async Task<AppStoreInstallResult> InstallDownloadedStoreUpdateAsync(
        IProgress<AppUpdateDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        const string versionLabel = "Microsoft Store 更新";
        if (storeClient is null)
        {
            return new AppStoreInstallResult(
                Succeeded: false,
                Canceled: false,
                ErrorMessage: "当前环境未连接 Microsoft Store 更新服务，请打开 Microsoft Store 完成更新。",
                SuggestStorePage: true);
        }

        ReportStoreProgress(progress, versionLabel, AppUpdateDownloadStage.Verifying, 0, 0, "正在交由 Microsoft Store 安装更新…");

        var innerProgress = new RelayProgress<StorePackageUpdateProgressSnapshot>(snap =>
        {
            var mapped = MapStoreProgress(versionLabel, snap, isInstall: true);
            progress?.Report(mapped);
        });

        try
        {
            var result = await storeClient.InstallDownloadedUpdatesAsync(innerProgress, ct).ConfigureAwait(false);
            if (result.OverallState == StorePackageUpdateOperationState.Completed)
            {
                return new AppStoreInstallResult(Succeeded: true, Canceled: false);
            }

            if (result.OverallState == StorePackageUpdateOperationState.Canceled)
            {
                return new AppStoreInstallResult(
                    Succeeded: false,
                    Canceled: true,
                    ErrorMessage: "已取消安装商店更新");
            }

            string errMsg = FormatStoreOperationError(
                result.OverallState,
                result.ExtendedErrorHResult,
                result.ErrorMessage,
                isInstall: true);
            return new AppStoreInstallResult(
                Succeeded: false,
                Canceled: false,
                ErrorMessage: errMsg,
                SuggestStorePage: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new AppStoreInstallResult(
                Succeeded: false,
                Canceled: true,
                ErrorMessage: "已取消安装商店更新");
        }
        catch (Exception ex) when (IsStoreNotAssociatedError(ex))
        {
            return new AppStoreInstallResult(
                Succeeded: false,
                Canceled: false,
                ErrorMessage: $"当前安装包未关联 Microsoft Store 线上商店（{FormatHResult(ex.HResult)}），请打开 Microsoft Store 完成更新。",
                SuggestStorePage: true);
        }
        catch (Exception ex)
        {
            return new AppStoreInstallResult(
                Succeeded: false,
                Canceled: false,
                ErrorMessage: $"Microsoft Store 安装更新失败（{FormatHResult(ex.HResult)}），请打开 Microsoft Store 重试。",
                SuggestStorePage: true);
        }
    }

    public static bool IsStoreNotAssociatedError(Exception ex) =>
        ex is FileNotFoundException || IsStoreNotAssociatedHResult(ex.HResult);

    public static bool IsStoreNotAssociatedHResult(int hResult) =>
        hResult is HResultStoreLicenseNotFound
            or HResultStoreNotAssociatedAlt
            or HResultStoreCatalogNotFound
            or HResultFileNotFound
            or HResultElementNotFound
            or HResultAppModelNoPackage;

    private static AppUpdateDownloadProgress MapStoreProgress(
        string versionLabel,
        StorePackageUpdateProgressSnapshot snap,
        bool isInstall)
    {
        if (isInstall)
        {
            string installText = snap.State switch
            {
                StorePackageUpdateOperationState.Deploying => "正在由 Microsoft Store 部署安装更新…",
                StorePackageUpdateOperationState.Completed => "商店更新安装完成",
                _ => "正在交由 Microsoft Store 安装更新…"
            };
            return new AppUpdateDownloadProgress(
                versionLabel,
                AppUpdateDownloadStage.Verifying,
                0,
                0,
                installText);
        }

        long downloaded = (long)Math.Min(snap.PackageBytesDownloaded, long.MaxValue);
        long total = (long)Math.Min(snap.PackageDownloadSizeInBytes, long.MaxValue);
        double? explicitPct = double.IsFinite(snap.TotalDownloadProgress)
            && snap.TotalDownloadProgress >= 0
            && (snap.TotalDownloadProgress > 0 || snap.State == StorePackageUpdateOperationState.Downloading)
            ? Math.Clamp(snap.TotalDownloadProgress, 0.0, 1.0)
            : null;

        string statusText = snap.State switch
        {
            StorePackageUpdateOperationState.Pending => "正在等待 Microsoft Store 开始下载…",
            StorePackageUpdateOperationState.Deploying => "商店下载完成，正在准备安装…",
            StorePackageUpdateOperationState.Downloading when total > 0 =>
                $"{downloaded / 1048576.0:F1} / {total / 1048576.0:F1} MB",
            StorePackageUpdateOperationState.Downloading when explicitPct.HasValue =>
                $"已下载 {(int)Math.Round(explicitPct.Value * 100)}%",
            StorePackageUpdateOperationState.Downloading => "正在从 Microsoft Store 下载更新…",
            StorePackageUpdateOperationState.Completed => "商店更新已下载完成，准备安装",
            _ => "正在连接 Microsoft Store…"
        };

        return new AppUpdateDownloadProgress(
            versionLabel,
            AppUpdateDownloadStage.Downloading,
            downloaded,
            total,
            statusText,
            ExplicitProgress01: explicitPct);
    }

    private static string FormatStoreOperationError(
        StorePackageUpdateOperationState state,
        int extendedErrorHResult,
        string? errorMessage,
        bool isInstall)
    {
        string action = isInstall ? "安装" : "下载";
        string baseMsg = state switch
        {
            StorePackageUpdateOperationState.ErrorLowBattery =>
                $"设备电量过低，无法{action} Microsoft Store 更新。请连接电源后重试。",
            StorePackageUpdateOperationState.ErrorWiFiRequired =>
                $"当前网络受限（需要 Wi-Fi），无法{action} Microsoft Store 更新。请连接 Wi-Fi 或在商店中手动继续。",
            StorePackageUpdateOperationState.ErrorWiFiRecommended =>
                $"当前处于按流量计费的网络，Microsoft Store 建议连接 Wi-Fi 后再{action}更新。",
            _ when IsStoreNotAssociatedHResult(extendedErrorHResult) =>
                $"当前安装包未关联 Microsoft Store 线上商店（{FormatHResult(extendedErrorHResult)}），请打开 Microsoft Store 查看。",
            _ =>
                $"Microsoft Store {action}更新失败，请稍后重试或打开 Microsoft Store 更新。"
        };

        if (extendedErrorHResult != 0 && !IsStoreNotAssociatedHResult(extendedErrorHResult))
            return $"{baseMsg}（{FormatHResult(extendedErrorHResult)}）";

        if (!string.IsNullOrWhiteSpace(errorMessage)
            && state == StorePackageUpdateOperationState.OtherError
            && extendedErrorHResult == 0)
        {
            return $"{baseMsg}（{errorMessage.Trim()}）";
        }

        return baseMsg;
    }

    private static string FormatHResult(int hr) => $"0x{unchecked((uint)hr):X8}";

    private static void ReportStoreProgress(
        IProgress<AppUpdateDownloadProgress>? progress,
        string versionLabel,
        AppUpdateDownloadStage stage,
        long downloadedBytes,
        long totalBytes,
        string statusText,
        string? errorMessage = null,
        double? explicitProgress01 = null)
    {
        progress?.Report(new AppUpdateDownloadProgress(
            versionLabel,
            stage,
            downloadedBytes,
            totalBytes,
            statusText,
            errorMessage,
            explicitProgress01));
    }

    private sealed class RelayProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}

public static class AppUpdateServiceFactory
{
    public static IAppUpdateService Create(
        bool isPackaged,
        AppSemanticVersion currentVersion,
        string? architectureRid = null,
        HttpClient? httpClient = null,
        string? latestReleaseApiUrl = null,
        IStorePackageUpdateClient? storeClient = null)
    {
        return isPackaged
            ? new StoreAppUpdateService(currentVersion, architectureRid, storeClient)
            : new GitHubPortableUpdateService(currentVersion, architectureRid, httpClient, latestReleaseApiUrl);
    }
}
