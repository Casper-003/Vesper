using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vesper.Core;

namespace Vesper.Core.Checks;

internal static class AppUpdateChecks
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        RunSemVerChecks(check);
        RunParserAndAssetMatchingChecks(check);
        await RunServiceAndDownloadChecksAsync(root, check);
        await RunManifestAndInstallerChecksAsync(root, check);
        if (OperatingSystem.IsWindows())
            await RunExternalPowerShellHelperCheckAsync(root, check);
    }

    private static void RunSemVerChecks(Action<bool, string> check)
    {
        check(
            AppSemanticVersion.TryParse("v0.1.4", out var v014)
            && AppSemanticVersion.TryParse("0.1.3", out var v013)
            && v014 > v013
            && v014.NormalizedTag == "v0.1.4"
            && v014.NormalizedVersion == "0.1.4",
            "语义版本号严格解析并比较正式版本（v0.1.4 > 0.1.3）");

        check(
            AppSemanticVersion.TryParse("0.1.4-rc.1", out var rc1)
            && AppSemanticVersion.TryParse("0.1.4-beta.10", out var beta10)
            && AppSemanticVersion.TryParse("0.1.4-beta.2", out var beta2)
            && AppSemanticVersion.TryParse("0.1.4-1", out var preNum)
            && AppSemanticVersion.TryParse("0.1.4-alpha", out var preAlpha)
            && v014 > rc1
            && rc1 > beta10
            && beta10 > beta2
            && preAlpha > preNum
            && rc1.IsPrerelease
            && !v014.IsPrerelease,
            "语义版本号遵循 SemVer 2.0 预发布优先级规则（正式版 > 预发布、数字段按数值比较）");

        check(
            AppSemanticVersion.TryParse("0.1.4+build.1", out var b1)
            && AppSemanticVersion.TryParse("v0.1.4+commit.abcd", out var b2)
            && b1 == b2
            && AppSemanticVersion.AreSameVersion("v0.1.4", "0.1.4+meta"),
            "语义版本号比较与忽略版本匹配自动忽略构建元数据与前导 v");

        string[] invalidVersions = ["", "   ", "latest", "v1.2", "1.2.3.4", "01.2.3", "1.-2.3", "1.2.3-", "1.2.3+", "1.2.3-alpha..1"];
        check(
            invalidVersions.All(s => !AppSemanticVersion.TryParse(s, out _)),
            "非法语义版本号字符串被严格拒绝");
    }

    private static void RunParserAndAssetMatchingChecks(Action<bool, string> check)
    {
        string draftJson = """
        {
          "tag_name": "v0.1.5",
          "name": "Vesper v0.1.5",
          "draft": true,
          "prerelease": false,
          "html_url": "https://github.com/Casper-003/Vesper/releases/tag/v0.1.5",
          "assets": []
        }
        """;
        check(
            !GitHubReleaseParser.TryParseLatestRelease(draftJson, "win-x64", out _, out bool skippedDraft)
            && skippedDraft,
            "GitHub Release 解析器跳过草稿（draft）版本");

        string prereleaseJson = """
        {
          "tag_name": "v0.1.5-beta.1",
          "name": "Vesper v0.1.5 Beta 1",
          "draft": false,
          "prerelease": true,
          "html_url": "https://github.com/Casper-003/Vesper/releases/tag/v0.1.5-beta.1",
          "assets": []
        }
        """;
        check(
            !GitHubReleaseParser.TryParseLatestRelease(prereleaseJson, "win-x64", out _, out bool skippedPre)
            && skippedPre,
            "GitHub Release 解析器跳过预发布（prerelease）版本");

        string semverPreTagJson = """
        {
          "tag_name": "v0.1.5-rc.1",
          "draft": false,
          "prerelease": false,
          "assets": []
        }
        """;
        check(
            !GitHubReleaseParser.TryParseLatestRelease(semverPreTagJson, "win-x64", out _, out bool skippedTagPre)
            && skippedTagPre,
            "即使接口未标 prerelease，带预发布后缀的 SemVer 标签仍被跳过");

        // Exact package-github.ps1 naming: Vesper-v<ver>-win-<arch>.zip + Vesper-v<ver>-win-<arch>.sha256.txt
        string releaseJson = """
        {
          "tag_name": "v0.1.4",
          "name": "Vesper v0.1.4",
          "draft": false,
          "prerelease": false,
          "html_url": "https://github.com/Casper-003/Vesper/releases/tag/v0.1.4",
          "published_at": "2026-12-15T12:00:00Z",
          "body": "## 更新日志\n- 重构曲库封面加载管线并支持离线模式\n- 新增便携版应用内检查更新与一键原地覆盖更新\n- 详见 [文档](https://github.com/Casper-003/Vesper)",
          "assets": [
            { "name": "Vesper-v0.1.4-win-x64.zip", "browser_download_url": "https://github.com/Casper-003/Vesper/releases/download/v0.1.4/Vesper-v0.1.4-win-x64.zip", "size": 95000000 },
            { "name": "Vesper-v0.1.4-win-x64.sha256.txt", "browser_download_url": "https://github.com/Casper-003/Vesper/releases/download/v0.1.4/Vesper-v0.1.4-win-x64.sha256.txt", "size": 96 },
            { "name": "Vesper-v0.1.4-win-arm64.zip", "browser_download_url": "https://github.com/Casper-003/Vesper/releases/download/v0.1.4/Vesper-v0.1.4-win-arm64.zip", "size": 92000000 },
            { "name": "Vesper-v0.1.4-win-arm64.sha256.txt", "browser_download_url": "https://github.com/Casper-003/Vesper/releases/download/v0.1.4/Vesper-v0.1.4-win-arm64.sha256.txt", "size": 98 }
          ]
        }
        """;

        check(
            GitHubReleaseParser.TryParseLatestRelease(releaseJson, AppUpdateConstants.MapArchitectureRid(Architecture.X64), out var x64Rel, out _)
            && x64Rel is not null
            && x64Rel.CanInPlaceUpdate
            && x64Rel.PackageAsset?.Name == "Vesper-v0.1.4-win-x64.zip"
            && x64Rel.ChecksumAsset?.Name == "Vesper-v0.1.4-win-x64.sha256.txt"
            && x64Rel.ReleaseNotesSummary.Contains("重构曲库封面加载管线", StringComparison.Ordinal)
            && !x64Rel.ReleaseNotesSummary.Contains("##", StringComparison.Ordinal),
            "x64 架构精确匹配 package-github.ps1 产出的 win-x64 ZIP 与 .sha256.txt 并提取简洁摘要");

        check(
            GitHubReleaseParser.TryParseLatestRelease(releaseJson, AppUpdateConstants.MapArchitectureRid(Architecture.Arm64), out var armRel, out _)
            && armRel is not null
            && armRel.CanInPlaceUpdate
            && armRel.PackageAsset?.Name == "Vesper-v0.1.4-win-arm64.zip"
            && armRel.ChecksumAsset?.Name == "Vesper-v0.1.4-win-arm64.sha256.txt",
            "arm64 架构精确匹配 win-arm64 ZIP 与 .sha256.txt，不与 x64 混淆");

        // Tolerate .zip.sha256.txt and combined SHA256SUMS.txt, while refusing cross-arch checksum fallback.
        var ver = AppSemanticVersion.Parse("0.1.4");
        var altAssets = new[]
        {
            new AppUpdateAsset("Vesper-v0.1.4-win-x64.zip", "https://example.com/x64.zip", 100),
            new AppUpdateAsset("Vesper-v0.1.4-win-x64.zip.sha256.txt", "https://example.com/x64.zip.sha256.txt", 90)
        };
        var altMatch = GitHubReleaseParser.MatchPortableAssets(altAssets, ver, "win-x64");
        check(
            altMatch.PackageAsset?.Name == "Vesper-v0.1.4-win-x64.zip"
            && altMatch.ChecksumAsset?.Name == "Vesper-v0.1.4-win-x64.zip.sha256.txt",
            "兼容 .zip.sha256.txt 校验文件命名格式");

        var combinedAssets = new[]
        {
            new AppUpdateAsset("Vesper-v0.1.4-win-arm64.zip", "https://example.com/arm64.zip", 100),
            new AppUpdateAsset("SHA256SUMS.txt", "https://example.com/SHA256SUMS.txt", 200)
        };
        var combinedMatch = GitHubReleaseParser.MatchPortableAssets(combinedAssets, ver, "win-arm64");
        check(
            combinedMatch.ChecksumAsset?.Name == "SHA256SUMS.txt",
            "兼容合并式 SHA256SUMS.txt 校验文件匹配");

        var crossArchOnlyChecksum = new[]
        {
            new AppUpdateAsset("Vesper-v0.1.4-win-x64.zip", "https://example.com/x64.zip", 100),
            new AppUpdateAsset("Vesper-v0.1.4-win-arm64.sha256.txt", "https://example.com/arm64.sha256.txt", 90)
        };
        var crossMatch = GitHubReleaseParser.MatchPortableAssets(crossArchOnlyChecksum, ver, "win-x64");
        check(
            crossMatch.PackageAsset is not null && crossMatch.ChecksumAsset is null,
            "缺少本架构校验文件时绝不误匹配其他架构的 .sha256.txt");

        // Multi-line combined checksum parser extracts the exact matching file's hash.
        string hashX64 = new string('a', 64);
        string hashArm64 = new string('b', 64);
        string combinedChecksumText = $"{hashX64}  Vesper-v0.1.4-win-x64.zip\n{hashArm64}  Vesper-v0.1.4-win-arm64.zip\n";
        check(
            AppUpdateChecksumVerifier.TryExtractExpectedSha256(combinedChecksumText, "Vesper-v0.1.4-win-arm64.zip", out string extractedArm)
            && extractedArm == hashArm64
            && !AppUpdateChecksumVerifier.TryExtractExpectedSha256(combinedChecksumText, "Vesper-v0.1.4-win-x86.zip", out _),
            "合并校验文本按文件名精确提取对应 SHA-256，不存在对应条目时返回失败");
    }

    private static async Task RunServiceAndDownloadChecksAsync(string root, Action<bool, string> check)
    {
        string testDir = Path.Combine(root, "updater-service");
        Directory.CreateDirectory(testDir);

        byte[] zipBytes = Encoding.UTF8.GetBytes("synthetic-vesper-portable-zip-payload-v0.1.4");
        string goodSha = Convert.ToHexStringLower(SHA256.HashData(zipBytes));
        string badSha = new string('0', 64);
        string zipUrl = "https://github.com/Casper-003/Vesper/releases/download/v0.1.4/Vesper-v0.1.4-win-x64.zip";
        string shaUrl = "https://github.com/Casper-003/Vesper/releases/download/v0.1.4/Vesper-v0.1.4-win-x64.sha256.txt";

        string latestJson = $$"""
        {
          "tag_name": "v0.1.4",
          "name": "Vesper v0.1.4",
          "draft": false,
          "prerelease": false,
          "html_url": "https://github.com/Casper-003/Vesper/releases/tag/v0.1.4",
          "body": "- 便携版应用内检查更新",
          "assets": [
            { "name": "Vesper-v0.1.4-win-x64.zip", "browser_download_url": "{{zipUrl}}", "size": {{zipBytes.Length}} },
            { "name": "Vesper-v0.1.4-win-x64.sha256.txt", "browser_download_url": "{{shaUrl}}", "size": 96 }
          ]
        }
        """;

        int requestCount = 0;
        int zipRequestCount = 0;
        bool returnCorruptHash = false;

        using var handler = new StubHttpHandler(req =>
        {
            requestCount++;
            string url = req.RequestUri!.AbsoluteUri;
            if (url == AppUpdateConstants.LatestReleaseApiUrl)
            {
                if (!req.Headers.UserAgent.Any())
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(latestJson, Encoding.UTF8, "application/json")
                };
            }
            if (url == shaUrl)
            {
                string hashLine = returnCorruptHash
                    ? $"{badSha}  Vesper-v0.1.4-win-x64.zip\n"
                    : $"{goodSha}  Vesper-v0.1.4-win-x64.zip\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(hashLine, Encoding.UTF8, "text/plain")
                };
            }
            if (url == zipUrl)
            {
                zipRequestCount++;
                var content = new ByteArrayContent(zipBytes);
                content.Headers.ContentLength = zipBytes.Length;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var service = new GitHubPortableUpdateService(
            AppSemanticVersion.Parse("0.1.3"),
            architectureRid: "win-x64",
            httpClient: http);

        // Offline mode must make ZERO network requests.
        var offlineRes = await service.CheckForUpdatesAsync(isOfflineMode: true, ignoredVersion: null, respectIgnoredVersion: true);
        check(
            offlineRes.Status == AppUpdateCheckStatus.SkippedOffline
            && offlineRes.Message == AppUpdateConstants.OfflineModeBlockedMessage
            && requestCount == 0,
            "离线模式拦截更新检查且零网络请求");

        // Ignored version suppressed on startup check, still visible on manual check.
        var ignoredRes = await service.CheckForUpdatesAsync(isOfflineMode: false, ignoredVersion: "0.1.4", respectIgnoredVersion: true);
        check(
            ignoredRes.Status == AppUpdateCheckStatus.Ignored && !ignoredRes.HasActionableUpdate,
            "已忽略版本在启动自动检查时静默抑制不重复提醒");

        var manualRes = await service.CheckForUpdatesAsync(isOfflineMode: false, ignoredVersion: "0.1.4", respectIgnoredVersion: false);
        check(
            manualRes.Status == AppUpdateCheckStatus.UpdateAvailable
            && manualRes.HasActionableUpdate
            && manualRes.Release is not null
            && manualRes.Release.Version == AppSemanticVersion.Parse("0.1.4"),
            "手动检查更新可正常发现严格更新版本并携带 User-Agent 头");

        // Same version reports up-to-date.
        using var sameVerService = new GitHubPortableUpdateService(
            AppSemanticVersion.Parse("0.1.4"),
            architectureRid: "win-x64",
            httpClient: http);
        var upToDateRes = await sameVerService.CheckForUpdatesAsync(isOfflineMode: false, ignoredVersion: null, respectIgnoredVersion: true);
        check(
            upToDateRes.Status == AppUpdateCheckStatus.UpToDate && !upToDateRes.HasActionableUpdate,
            "远端版本与当前版本一致时判定为已是最新版本");

        // Dual-mode factory for packaged Store edition.
        var storeService = AppUpdateServiceFactory.Create(isPackaged: true, AppSemanticVersion.Parse("0.1.3"), "win-x64");
        var storeRes = await storeService.CheckForUpdatesAsync(isOfflineMode: false, ignoredVersion: null, respectIgnoredVersion: false);
        check(
            storeService.IsPackaged
            && storeService.Channel == AppUpdateChannel.MicrosoftStore
            && storeRes.Status == AppUpdateCheckStatus.UnsupportedInCurrentMode,
            "IsPackaged=true 双模式工厂路由至商店渠道占位实现");

        // Download + SHA-256 verification PASS.
        string updatesPassDir = Path.Combine(testDir, "updates-pass");
        var stagesSeen = new List<AppUpdateDownloadStage>();
        var progress = new SyncProgress<AppUpdateDownloadProgress>(p => stagesSeen.Add(p.Stage));
        var passDl = await service.DownloadAndVerifyPackageAsync(manualRes.Release!, updatesPassDir, progress);
        check(
            passDl.Succeeded
            && !passDl.Canceled
            && passDl.PackagePath is not null
            && File.Exists(passDl.PackagePath)
            && string.Equals(passDl.ActualSha256, goodSha, StringComparison.OrdinalIgnoreCase)
            && stagesSeen.Contains(AppUpdateDownloadStage.Downloading)
            && stagesSeen.Contains(AppUpdateDownloadStage.Verifying)
            && stagesSeen.Contains(AppUpdateDownloadStage.ReadyToInstall),
            "便携更新包流式下载并通过强制 SHA-256 校验，完整上报下载与校验阶段");

        // Download + SHA-256 verification MISMATCH must delete corrupted package immediately.
        returnCorruptHash = true;
        string updatesMismatchDir = Path.Combine(testDir, "updates-mismatch");
        var badDl = await service.DownloadAndVerifyPackageAsync(manualRes.Release!, updatesMismatchDir);
        string expectedBadZip = Path.Combine(updatesMismatchDir, "v0.1.4", "Vesper-v0.1.4-win-x64.zip");
        check(
            !badDl.Succeeded
            && badDl.SuggestManualDownloadPage
            && !File.Exists(expectedBadZip)
            && !File.Exists(expectedBadZip + ".part"),
            "SHA-256 校验不匹配时立即中止、删除损坏临时包并提示前往下载页");

        // Missing checksum asset must abort before touching ZIP URL.
        int zipCountBeforeMissing = zipRequestCount;
        var releaseNoChecksum = manualRes.Release! with { ChecksumAsset = null };
        var missingShaDl = await service.DownloadAndVerifyPackageAsync(releaseNoChecksum, Path.Combine(testDir, "updates-nosha"));
        check(
            !missingShaDl.Succeeded
            && missingShaDl.SuggestManualDownloadPage
            && zipRequestCount == zipCountBeforeMissing,
            "缺少 SHA-256 校验文件时立即拒绝下载并提示手动前往下载页");
    }

    private static async Task RunManifestAndInstallerChecksAsync(string root, Action<bool, string> check)
    {
        string workDir = Path.Combine(root, "installer-checks");
        Directory.CreateDirectory(workDir);

        // Build realistic wrapped ZIP (ZipFile.CreateFromDirectory(..., includeBaseDirectory: true)) matching package-github.ps1.
        string newBuildStage = Path.Combine(workDir, "Vesper-v0.1.4-win-x64");
        Directory.CreateDirectory(Path.Combine(newBuildStage, "Assets"));
        Directory.CreateDirectory(Path.Combine(newBuildStage, "ffmpeg"));
        await File.WriteAllTextAsync(Path.Combine(newBuildStage, "Vesper.App.exe"), "NEW_EXE_v0.1.4");
        await File.WriteAllTextAsync(Path.Combine(newBuildStage, "Assets", "Vesper.ico"), "NEW_ICON_v0.1.4");
        await File.WriteAllTextAsync(Path.Combine(newBuildStage, "ffmpeg", "avcodec-62.dll"), "NEW_FFMPEG");
        await File.WriteAllTextAsync(Path.Combine(newBuildStage, "Vesper.NewFeature.dll"), "NEW_FEATURE");
        var packagedManifest = PortableUpdateInstaller.BuildManifestForDirectory(newBuildStage, "v0.1.4", "win-x64");
        PortableUpdateInstaller.WriteManifestAtomic(newBuildStage, packagedManifest);

        string wrappedZipPath = Path.Combine(workDir, "Vesper-v0.1.4-win-x64.zip");
        ZipFile.CreateFromDirectory(newBuildStage, wrappedZipPath, CompressionLevel.Optimal, includeBaseDirectory: true);
        string wrappedZipSha = await AppUpdateChecksumVerifier.ComputeFileSha256Async(wrappedZipPath);

        // Scenario A: Manifest-based diff upgrade preserves user files and deletes ONLY obsolete app files.
        string appDirA = Path.Combine(workDir, "app-manifest");
        Directory.CreateDirectory(Path.Combine(appDirA, "Assets"));
        Directory.CreateDirectory(Path.Combine(appDirA, "old-subdir"));
        Directory.CreateDirectory(Path.Combine(appDirA, "MyPersonalSongs"));
        await File.WriteAllTextAsync(Path.Combine(appDirA, "Vesper.App.exe"), "OLD_EXE_v0.1.3");
        await File.WriteAllTextAsync(Path.Combine(appDirA, "Assets", "Vesper.ico"), "OLD_ICON");
        await File.WriteAllTextAsync(Path.Combine(appDirA, "old-obsolete.dll"), "OLD_OBSOLETE");
        await File.WriteAllTextAsync(Path.Combine(appDirA, "old-subdir", "removed.dat"), "OLD_NESTED");
        // User-created personal files (both at root, in custom folder, and even inside Assets/)
        await File.WriteAllTextAsync(Path.Combine(appDirA, "用户自建歌单.txt"), "MY_PERSONAL_NOTES");
        await File.WriteAllTextAsync(Path.Combine(appDirA, "MyPersonalSongs", "favorite.lrc"), "MY_LYRICS");
        await File.WriteAllTextAsync(Path.Combine(appDirA, "Assets", "user-custom.png"), "MY_CUSTOM_IMAGE");

        var oldManifest = new AppUpdateManifest(
            AppUpdateManifest.CurrentSchemaVersion,
            "v0.1.3",
            "win-x64",
            DateTimeOffset.UtcNow,
            ["Vesper.App.exe", "Assets/Vesper.ico", "old-obsolete.dll", "old-subdir/removed.dat"]);
        PortableUpdateInstaller.WriteManifestAtomic(appDirA, oldManifest);

        var applyA = PortableUpdateInstaller.ApplyZipPackage(
            appDirectory: appDirA,
            zipPath: wrappedZipPath,
            expectedSha256: wrappedZipSha,
            targetVersion: "v0.1.4",
            architectureRid: "win-x64",
            stagingDirectory: Path.Combine(workDir, "stage-a"),
            backupDirectory: Path.Combine(workDir, "bak-a"));

        check(
            applyA.Succeeded
            && applyA.HadPreviousManifest
            && applyA.DeletedObsoleteFileCount == 2
            && await File.ReadAllTextAsync(Path.Combine(appDirA, "Vesper.App.exe")) == "NEW_EXE_v0.1.4"
            && File.Exists(Path.Combine(appDirA, "Vesper.NewFeature.dll"))
            && !File.Exists(Path.Combine(appDirA, "old-obsolete.dll"))
            && !File.Exists(Path.Combine(appDirA, "old-subdir", "removed.dat"))
            && !Directory.Exists(Path.Combine(appDirA, "old-subdir"))
            && await File.ReadAllTextAsync(Path.Combine(appDirA, "用户自建歌单.txt")) == "MY_PERSONAL_NOTES"
            && await File.ReadAllTextAsync(Path.Combine(appDirA, "MyPersonalSongs", "favorite.lrc")) == "MY_LYRICS"
            && await File.ReadAllTextAsync(Path.Combine(appDirA, "Assets", "user-custom.png")) == "MY_CUSTOM_IMAGE"
            && PortableUpdateInstaller.TryLoadManifest(appDirA, out var updatedManifestA)
            && updatedManifestA is not null
            && updatedManifestA.Version == "v0.1.4"
            && updatedManifestA.Files.Contains("Vesper.NewFeature.dll", StringComparer.OrdinalIgnoreCase)
            && !updatedManifestA.Files.Contains("用户自建歌单.txt", StringComparer.OrdinalIgnoreCase),
            "Manifest 差量覆盖正确解包顶层目录、仅删除旧清单过期程序文件、完整保留全部用户自建文件与目录并更新清单");

        // Scenario B: Legacy upgrade (NO existing manifest) deletes NOTHING unknown and writes new manifest.
        string appDirB = Path.Combine(workDir, "app-legacy");
        Directory.CreateDirectory(appDirB);
        await File.WriteAllTextAsync(Path.Combine(appDirB, "Vesper.App.exe"), "LEGACY_EXE_v0.1.2");
        await File.WriteAllTextAsync(Path.Combine(appDirB, "legacy-unknown.dll"), "UNKNOWN_KEEP");
        await File.WriteAllTextAsync(Path.Combine(appDirB, "user-config.ini"), "USER_DATA");

        var applyB = PortableUpdateInstaller.ApplyZipPackage(
            appDirectory: appDirB,
            zipPath: wrappedZipPath,
            expectedSha256: wrappedZipSha,
            targetVersion: "v0.1.4",
            architectureRid: "win-x64",
            stagingDirectory: Path.Combine(workDir, "stage-b"),
            backupDirectory: Path.Combine(workDir, "bak-b"));

        check(
            applyB.Succeeded
            && !applyB.HadPreviousManifest
            && applyB.DeletedObsoleteFileCount == 0
            && await File.ReadAllTextAsync(Path.Combine(appDirB, "Vesper.App.exe")) == "NEW_EXE_v0.1.4"
            && await File.ReadAllTextAsync(Path.Combine(appDirB, "legacy-unknown.dll")) == "UNKNOWN_KEEP"
            && await File.ReadAllTextAsync(Path.Combine(appDirB, "user-config.ini")) == "USER_DATA"
            && PortableUpdateInstaller.TryLoadManifest(appDirB, out var newManifestB)
            && newManifestB is not null
            && newManifestB.Version == "v0.1.4",
            "无清单老版本升级仅覆盖同名程序文件、不删除任何未知文件并写入新清单");

        // Scenario C: Mid-apply copy failure rolls back cleanly and records startup error log.
        string appDirC = Path.Combine(workDir, "app-rollback");
        Directory.CreateDirectory(Path.Combine(appDirC, "Assets"));
        await File.WriteAllTextAsync(Path.Combine(appDirC, "Vesper.App.exe"), "ORIGINAL_EXE");
        await File.WriteAllTextAsync(Path.Combine(appDirC, "Assets", "Vesper.ico"), "ORIGINAL_ICON");
        await File.WriteAllTextAsync(Path.Combine(appDirC, "old-obsolete.dll"), "ORIGINAL_OBSOLETE");
        await File.WriteAllTextAsync(Path.Combine(appDirC, "personal.txt"), "DO_NOT_TOUCH");
        PortableUpdateInstaller.WriteManifestAtomic(appDirC, new AppUpdateManifest(
            1, "v0.1.3", "win-x64", DateTimeOffset.UtcNow,
            ["Vesper.App.exe", "Assets/Vesper.ico", "old-obsolete.dll"]));

        string errDir = Path.Combine(workDir, "err-logs");
        string errLogPath = Path.Combine(errDir, AppUpdateErrorRecord.FileName);
        var applyC = PortableUpdateInstaller.ApplyZipPackage(
            appDirectory: appDirC,
            zipPath: wrappedZipPath,
            expectedSha256: wrappedZipSha,
            targetVersion: "v0.1.4",
            architectureRid: "win-x64",
            stagingDirectory: Path.Combine(workDir, "stage-c"),
            backupDirectory: Path.Combine(workDir, "bak-c"),
            errorLogPath: errLogPath,
            releasePageUrl: "https://github.com/Casper-003/Vesper/releases/tag/v0.1.4",
            beforeCopyRelativeFileHook: rel =>
            {
                if (rel.Equals("Vesper.NewFeature.dll", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("模拟写入磁盘中断");
            });

        var consumedErr = PortableUpdateInstaller.TryConsumeLastUpdateError(errDir);
        check(
            !applyC.Succeeded
            && applyC.RolledBack
            && await File.ReadAllTextAsync(Path.Combine(appDirC, "Vesper.App.exe")) == "ORIGINAL_EXE"
            && await File.ReadAllTextAsync(Path.Combine(appDirC, "old-obsolete.dll")) == "ORIGINAL_OBSOLETE"
            && !File.Exists(Path.Combine(appDirC, "Vesper.NewFeature.dll"))
            && await File.ReadAllTextAsync(Path.Combine(appDirC, "personal.txt")) == "DO_NOT_TOUCH"
            && consumedErr is { RolledBack: true, TargetVersion: "v0.1.4" }
            && PortableUpdateInstaller.TryConsumeLastUpdateError(errDir) is null,
            "覆盖中途失败时尽力回滚旧文件与旧清单、保留用户文件并落盘启动错误日志（读取后自动清理）");

        // Scenario D: Zip-Slip traversal rejected.
        string zipSlipPath = Path.Combine(workDir, "zip-slip.zip");
        using (var z = ZipFile.Open(zipSlipPath, ZipArchiveMode.Create))
        {
            var e = z.CreateEntry("../../escaped.txt");
            using var w = new StreamWriter(e.Open(), Encoding.UTF8);
            w.Write("evil");
        }
        bool zipSlipRejected = false;
        try { PortableUpdateInstaller.ExtractZipSafely(zipSlipPath, Path.Combine(workDir, "stage-slip")); }
        catch (InvalidDataException) { zipSlipRejected = true; }
        check(zipSlipRejected, "更新包解压拦截 Zip-Slip 路径穿越条目");

        // Scenario E: Write-permission probe and relative path safety rules.
        check(
            PortableUpdateInstaller.ProbeAppDirectoryWritable(appDirA, out _)
            && !Directory.EnumerateFiles(appDirA, ".vesper-write-probe-*.tmp").Any()
            && !PortableUpdateInstaller.ProbeAppDirectoryWritable(Path.Combine(workDir, "nonexistent-dir"), out string? noDirErr)
            && !string.IsNullOrWhiteSpace(noDirErr),
            "程序目录写权限探测可写目录无残留临时文件、不可写/不存在目录返回清晰提示");

        check(
            !PortableUpdateInstaller.TryNormalizeRelativePath("../outside.dll", out _)
            && !PortableUpdateInstaller.TryNormalizeRelativePath("/abs.dll", out _)
            && !PortableUpdateInstaller.TryNormalizeRelativePath(@"C:\win\a.dll", out _)
            && !PortableUpdateInstaller.TryNormalizeRelativePath(AppUpdateManifest.FileName, out _)
            && PortableUpdateInstaller.TryNormalizeRelativePath(@"Assets\Vesper.ico", out string normOk)
            && normOk == "Assets/Vesper.ico",
            "Manifest 路径归一化拒绝越权路径与自身清单文件并统一正斜杠");
    }

    private static async Task RunExternalPowerShellHelperCheckAsync(string root, Action<bool, string> check)
    {
        string psWorkDir = Path.Combine(root, "ps-helper-e2e");
        string updatesRoot = Path.Combine(psWorkDir, "Updates");
        // Include Chinese chars, spaces, and square brackets to prove PowerShell 5.1 literal/UTF-8 path safety!
        string appDir = Path.Combine(psWorkDir, "Vesper 便携 [测试]");
        Directory.CreateDirectory(updatesRoot);
        Directory.CreateDirectory(Path.Combine(appDir, "Assets"));
        Directory.CreateDirectory(Path.Combine(appDir, "obsolete-dir"));
        Directory.CreateDirectory(Path.Combine(appDir, "用户自建目录"));

        await File.WriteAllTextAsync(Path.Combine(appDir, "Vesper.App.exe"), "PS_OLD_EXE");
        await File.WriteAllTextAsync(Path.Combine(appDir, "Assets", "Vesper.ico"), "PS_OLD_ICO");
        await File.WriteAllTextAsync(Path.Combine(appDir, "obsolete-dir", "old.dll"), "PS_OLD_OBSOLETE");
        await File.WriteAllTextAsync(Path.Combine(appDir, "用户自建目录", "自建文件 [1].txt"), "KEEP_USER_FILE");

        PortableUpdateInstaller.WriteManifestAtomic(appDir, new AppUpdateManifest(
            1, "v0.1.3", "win-x64", DateTimeOffset.UtcNow,
            ["Vesper.App.exe", "Assets/Vesper.ico", "obsolete-dir/old.dll"]));

        string payloadStage = Path.Combine(psWorkDir, "Vesper-v0.1.4-win-x64");
        Directory.CreateDirectory(Path.Combine(payloadStage, "Assets"));
        await File.WriteAllTextAsync(Path.Combine(payloadStage, "Vesper.App.exe"), "PS_NEW_EXE_v0.1.4");
        await File.WriteAllTextAsync(Path.Combine(payloadStage, "Assets", "Vesper.ico"), "PS_NEW_ICO_v0.1.4");
        await File.WriteAllTextAsync(Path.Combine(payloadStage, "added.dll"), "PS_ADDED_DLL");

        string versionZipDir = Path.Combine(updatesRoot, "v0.1.4");
        Directory.CreateDirectory(versionZipDir);
        string zipPath = Path.Combine(versionZipDir, "Vesper-v0.1.4-win-x64.zip");
        ZipFile.CreateFromDirectory(payloadStage, zipPath, CompressionLevel.Optimal, includeBaseDirectory: true);
        string zipSha = await AppUpdateChecksumVerifier.ComputeFileSha256Async(zipPath);

        string stagingDir = Path.Combine(updatesRoot, "staging-e2e");
        string backupDir = Path.Combine(updatesRoot, "backup-e2e");
        string errorLog = Path.Combine(updatesRoot, AppUpdateErrorRecord.FileName);

        var job = new PortableUpdateJobConfig(
            TargetPid: 0,
            AppDirectory: appDir,
            ZipPath: zipPath,
            ExpectedSha256: zipSha,
            TargetVersion: "v0.1.4",
            ArchitectureRid: "win-x64",
            StagingDirectory: stagingDir,
            BackupDirectory: backupDir,
            ErrorLogPath: errorLog,
            RelaunchExeName: "Vesper.App.exe",
            ReleasePageUrl: "https://github.com/Casper-003/Vesper/releases/tag/v0.1.4",
            SkipRelaunch: true);

        var (scriptPath, configPath) = PortableUpdateInstaller.StageExternalUpdaterHelper(updatesRoot, job);
        var psi = PortableUpdateInstaller.BuildExternalUpdaterStartInfo(updatesRoot, scriptPath, configPath);
        psi.RedirectStandardError = true;
        psi.RedirectStandardOutput = true;

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start PowerShell updater helper.");
        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync();
        await Task.WhenAll(stdoutTask, stderrTask, proc.WaitForExitAsync());
        string stdout = await stdoutTask;
        string stderr = await stderrTask;

        string exeContent = File.Exists(Path.Combine(appDir, "Vesper.App.exe"))
            ? await File.ReadAllTextAsync(Path.Combine(appDir, "Vesper.App.exe"))
            : "<missing>";
        string addedContent = File.Exists(Path.Combine(appDir, "added.dll"))
            ? await File.ReadAllTextAsync(Path.Combine(appDir, "added.dll"))
            : "<missing>";
        string userFileContent = File.Exists(Path.Combine(appDir, "用户自建目录", "自建文件 [1].txt"))
            ? await File.ReadAllTextAsync(Path.Combine(appDir, "用户自建目录", "自建文件 [1].txt"))
            : "<missing>";
        bool manifestLoaded = PortableUpdateInstaller.TryLoadManifest(appDir, out var psManifest);

        var psFailures = new List<string>();
        if (proc.ExitCode != 0) psFailures.Add($"ExitCode={proc.ExitCode}");
        if (!string.IsNullOrWhiteSpace(stderr)) psFailures.Add($"Stderr={stderr.Trim()}");
        if (exeContent != "PS_NEW_EXE_v0.1.4") psFailures.Add($"Exe={exeContent}");
        if (addedContent != "PS_ADDED_DLL") psFailures.Add($"Added={addedContent}");
        if (File.Exists(Path.Combine(appDir, "obsolete-dir", "old.dll"))) psFailures.Add("ObsoleteFileStillExists");
        if (Directory.Exists(Path.Combine(appDir, "obsolete-dir"))) psFailures.Add("ObsoleteDirStillExists");
        if (userFileContent != "KEEP_USER_FILE") psFailures.Add($"UserFile={userFileContent}");
        if (!manifestLoaded || psManifest is not { Version: "v0.1.4" }) psFailures.Add($"Manifest={psManifest?.Version ?? "<null>"}");
        if (Directory.Exists(stagingDir)) psFailures.Add("StagingDirStillExists");
        if (Directory.Exists(backupDir)) psFailures.Add("BackupDirStillExists");
        if (File.Exists(zipPath)) psFailures.Add("ZipStillExists");
        if (Directory.Exists(versionZipDir)) psFailures.Add("VersionZipDirStillExists");
        if (!Directory.Exists(updatesRoot)) psFailures.Add("UpdatesRootDeleted");
        if (File.Exists(configPath)) psFailures.Add("ConfigStillExists");
        if (File.Exists(scriptPath)) psFailures.Add("ScriptStillExists");
        if (psFailures.Count > 0 && File.Exists(errorLog))
            psFailures.Add("ErrorLog=" + await File.ReadAllTextAsync(errorLog));
        if (psFailures.Count > 0 && !string.IsNullOrWhiteSpace(stdout))
            psFailures.Add("Stdout=" + stdout.Trim());

        check(
            psFailures.Count == 0,
            psFailures.Count == 0
                ? "外部 PowerShell 5.1 更新助手端到端实测通过（含中文/空格/方括号路径、SHA-256 复验、差量清理、保留用户文件与空版本目录自清理）"
                : $"外部 PowerShell 5.1 更新助手端到端实测失败：{string.Join(" | ", psFailures)}");

        // Verify CleanupStaleUpdateArtifacts prunes stale empty version dirs while keeping non-empty ones.
        string emptyStaleVerDir = Path.Combine(updatesRoot, "v0.1.2");
        string nonEmptyStaleVerDir = Path.Combine(updatesRoot, "v0.1.3");
        Directory.CreateDirectory(emptyStaleVerDir);
        Directory.CreateDirectory(nonEmptyStaleVerDir);
        await File.WriteAllTextAsync(Path.Combine(nonEmptyStaleVerDir, "keep.zip"), "data");
        Directory.SetLastWriteTimeUtc(emptyStaleVerDir, DateTime.UtcNow.AddHours(-1));
        Directory.SetLastWriteTimeUtc(nonEmptyStaleVerDir, DateTime.UtcNow.AddHours(-1));
        PortableUpdateInstaller.CleanupStaleUpdateArtifacts(updatesRoot, TimeSpan.FromMinutes(10));
        check(
            !Directory.Exists(emptyStaleVerDir) && Directory.Exists(nonEmptyStaleVerDir),
            "过期更新产物清理回收空版本目录同时保留非空版本目录");
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
