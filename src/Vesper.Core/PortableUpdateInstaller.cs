using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Vesper.Core;

public static class PortableUpdateInstaller
{
    private static readonly JsonSerializerOptions JsonWriteOptions = new()
    {
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions JsonReadOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);

    public static bool TryNormalizeRelativePath(string? rawPath, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(rawPath))
            return false;

        string s = rawPath.Trim().Replace('\\', '/');
        if (s.Length == 0 || s[0] == '/' || s.Contains(':') || s.Contains('\0'))
            return false;

        if (Path.IsPathRooted(rawPath))
            return false;

        string[] segments = s.Split('/');
        var clean = new List<string>(segments.Length);
        foreach (string seg in segments)
        {
            if (seg.Length == 0 || seg == "." || seg == "..")
                return false;
            clean.Add(seg);
        }

        if (clean.Count == 0)
            return false;

        string joined = string.Join('/', clean);
        if (string.Equals(joined, AppUpdateManifest.FileName, StringComparison.OrdinalIgnoreCase))
            return false;

        normalized = joined;
        return true;
    }

    public static AppUpdateManifest BuildManifestForDirectory(string rootDirectory, string versionTag, string architectureRid)
    {
        string fullRoot = Path.GetFullPath(rootDirectory);
        var files = new List<string>();
        foreach (string filePath in Directory.EnumerateFiles(fullRoot, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(fullRoot, filePath);
            if (TryNormalizeRelativePath(rel, out string normalized))
                files.Add(normalized);
        }

        files.Sort(StringComparer.OrdinalIgnoreCase);
        return new AppUpdateManifest(
            SchemaVersion: AppUpdateManifest.CurrentSchemaVersion,
            Version: versionTag,
            Architecture: architectureRid,
            GeneratedUtc: DateTimeOffset.UtcNow,
            Files: files);
    }

    public static bool TryLoadManifest(string appDirectory, out AppUpdateManifest? manifest)
    {
        manifest = null;
        string path = Path.Combine(appDirectory, AppUpdateManifest.FileName);
        if (!File.Exists(path))
            return false;

        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<AppUpdateManifest>(json, JsonReadOptions);
            if (parsed is null || parsed.Files is null)
                return false;

            var sanitized = new List<string>(parsed.Files.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in parsed.Files)
            {
                if (TryNormalizeRelativePath(raw, out string norm) && seen.Add(norm))
                    sanitized.Add(norm);
            }

            sanitized.Sort(StringComparer.OrdinalIgnoreCase);
            manifest = parsed with { Files = sanitized };
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    public static void WriteManifestAtomic(string appDirectory, AppUpdateManifest manifest)
    {
        string targetPath = Path.Combine(appDirectory, AppUpdateManifest.FileName);
        string tempPath = targetPath + ".tmp";
        string json = JsonSerializer.Serialize(manifest, JsonWriteOptions);
        File.WriteAllText(tempPath, json, Utf8NoBom);
        File.Move(tempPath, targetPath, overwrite: true);
    }

    public static IReadOnlyList<string> ComputeObsoleteFiles(
        AppUpdateManifest? oldManifest,
        IEnumerable<string> newRelativeFiles)
    {
        if (oldManifest is null || oldManifest.Files.Count == 0)
            return [];

        var newSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in newRelativeFiles)
        {
            if (TryNormalizeRelativePath(raw, out string norm))
                newSet.Add(norm);
        }

        var obsolete = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in oldManifest.Files)
        {
            if (TryNormalizeRelativePath(raw, out string norm)
                && !newSet.Contains(norm)
                && seen.Add(norm))
            {
                obsolete.Add(norm);
            }
        }

        obsolete.Sort(StringComparer.OrdinalIgnoreCase);
        return obsolete;
    }

    public static bool ProbeAppDirectoryWritable(string appDirectory, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(appDirectory) || !Directory.Exists(appDirectory))
        {
            errorMessage = "当前程序目录不可访问，无法执行原地更新。请前往下载页手动下载覆盖。";
            return false;
        }

        string probePath = Path.Combine(appDirectory, $".vesper-write-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.WriteByte((byte)'v');
                fs.Flush();
            }
            File.Delete(probePath);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            TryDeleteFileBestEffort(probePath);
            errorMessage = "当前程序目录没有写入权限（可能位于只读或系统受保护目录），无法执行一键原地更新。请前往下载页手动下载新版覆盖。";
            return false;
        }
    }

    public static void ExtractZipSafely(string zipPath, string destinationDirectory)
    {
        string fullDest = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(fullDest);
        string fullDestWithSep = fullDest.EndsWith(Path.DirectorySeparatorChar)
            ? fullDest
            : fullDest + Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName))
                continue;

            string entryDest = Path.GetFullPath(Path.Combine(fullDest, entry.FullName));
            if (!entryDest.StartsWith(fullDestWithSep, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"更新包包含非法路径条目：{entry.FullName}");

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(entryDest);
                continue;
            }

            string? parentDir = Path.GetDirectoryName(entryDest);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            entry.ExtractToFile(entryDest, overwrite: true);
        }
    }

    public static string? ResolveExtractedPayloadRoot(
        string extractDirectory,
        string expectedExeName = AppUpdateConstants.PrimaryExecutableName)
    {
        if (string.IsNullOrWhiteSpace(extractDirectory) || !Directory.Exists(extractDirectory))
            return null;

        string directExe = Path.Combine(extractDirectory, expectedExeName);
        if (File.Exists(directExe))
            return Path.GetFullPath(extractDirectory);

        string[] rootFiles = Directory.GetFiles(extractDirectory);
        string[] rootDirs = Directory.GetDirectories(extractDirectory);
        if (rootFiles.Length == 0 && rootDirs.Length == 1)
        {
            string nestedExe = Path.Combine(rootDirs[0], expectedExeName);
            if (File.Exists(nestedExe))
                return Path.GetFullPath(rootDirs[0]);
        }

        return null;
    }

    /// <summary>
    /// Reference in-process implementation of manifest-based diff-only apply with backup/rollback.
    /// Used directly by automated tests and mirrors the exact behavior of the external updater helper script.
    /// </summary>
    public static PortableUpdateApplyResult ApplyZipPackage(
        string appDirectory,
        string zipPath,
        string expectedSha256,
        string targetVersion,
        string architectureRid,
        string stagingDirectory,
        string backupDirectory,
        string? errorLogPath = null,
        string? releasePageUrl = null,
        string expectedExeName = AppUpdateConstants.PrimaryExecutableName,
        Action<string>? beforeCopyRelativeFileHook = null)
    {
        string fullAppDir = Path.GetFullPath(appDirectory);
        if (!File.Exists(zipPath))
            return FailWithoutChanges("找不到已下载的更新压缩包。", errorLogPath, targetVersion, releasePageUrl);

        if (!AppUpdateChecksumVerifier.IsValidSha256Hex(expectedSha256))
            return FailWithoutChanges("缺少有效的 SHA-256 校验值，已中止覆盖。", errorLogPath, targetVersion, releasePageUrl);

        string actualSha;
        using (var fs = File.OpenRead(zipPath))
            actualSha = Convert.ToHexStringLower(SHA256.HashData(fs));

        if (!string.Equals(actualSha, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            TryDeleteFileBestEffort(zipPath);
            return FailWithoutChanges("安装包 SHA-256 校验不匹配，已中止更新并清理损坏包。", errorLogPath, targetVersion, releasePageUrl);
        }

        try
        {
            if (Directory.Exists(stagingDirectory))
                Directory.Delete(stagingDirectory, recursive: true);
            ExtractZipSafely(zipPath, stagingDirectory);
        }
        catch (Exception ex)
        {
            return FailWithoutChanges($"解压更新包失败：{ex.Message}", errorLogPath, targetVersion, releasePageUrl);
        }

        string? payloadRoot = ResolveExtractedPayloadRoot(stagingDirectory, expectedExeName);
        if (payloadRoot is null)
            return FailWithoutChanges($"更新包目录结构异常（未找到 {expectedExeName}）。", errorLogPath, targetVersion, releasePageUrl);

        var newManifest = BuildManifestForDirectory(payloadRoot, targetVersion, architectureRid);
        var newFiles = newManifest.Files;
        bool hadPreviousManifest = TryLoadManifest(fullAppDir, out var oldManifest);
        var obsoleteFiles = ComputeObsoleteFiles(oldManifest, newFiles);

        if (Directory.Exists(backupDirectory))
            Directory.Delete(backupDirectory, recursive: true);
        Directory.CreateDirectory(backupDirectory);

        var backedUpRelativePaths = new List<string>();
        var createdRelativePaths = new List<string>();
        bool backedUpManifest = false;

        try
        {
            // Backup existing manifest if present.
            string manifestPath = Path.Combine(fullAppDir, AppUpdateManifest.FileName);
            if (File.Exists(manifestPath))
            {
                File.Copy(manifestPath, Path.Combine(backupDirectory, AppUpdateManifest.FileName), overwrite: true);
                backedUpManifest = true;
            }

            // Backup obsolete files and files that will be overwritten.
            var toBackup = new HashSet<string>(obsoleteFiles, StringComparer.OrdinalIgnoreCase);
            foreach (string rel in newFiles)
                toBackup.Add(rel);

            foreach (string rel in toBackup)
            {
                string srcPath = ResolveInsideRoot(fullAppDir, rel);
                if (File.Exists(srcPath))
                {
                    string dstBackup = ResolveInsideRoot(backupDirectory, rel);
                    string? dstParent = Path.GetDirectoryName(dstBackup);
                    if (!string.IsNullOrEmpty(dstParent))
                        Directory.CreateDirectory(dstParent);
                    File.Copy(srcPath, dstBackup, overwrite: true);
                    backedUpRelativePaths.Add(rel);
                }
            }

            // 1. Delete ONLY obsolete files from the old manifest.
            foreach (string rel in obsoleteFiles)
            {
                string target = ResolveInsideRoot(fullAppDir, rel);
                if (File.Exists(target))
                {
                    File.Delete(target);
                    PruneEmptyParentDirectories(Path.GetDirectoryName(target), fullAppDir);
                }
            }

            // 2. Copy new / updated app files into place.
            foreach (string rel in newFiles)
            {
                beforeCopyRelativeFileHook?.Invoke(rel);
                string src = ResolveInsideRoot(payloadRoot, rel);
                string dst = ResolveInsideRoot(fullAppDir, rel);
                bool existedBefore = File.Exists(dst);
                string? dstParent = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(dstParent))
                    Directory.CreateDirectory(dstParent);
                File.Copy(src, dst, overwrite: true);
                if (!existedBefore)
                    createdRelativePaths.Add(rel);
            }

            // 3. Persist updated manifest atomically.
            WriteManifestAtomic(fullAppDir, newManifest);

            if (!string.IsNullOrWhiteSpace(errorLogPath))
                TryDeleteFileBestEffort(errorLogPath);

            return new PortableUpdateApplyResult(
                Succeeded: true,
                OverwrittenOrAddedFileCount: newFiles.Count,
                DeletedObsoleteFileCount: obsoleteFiles.Count,
                HadPreviousManifest: hadPreviousManifest,
                RolledBack: false);
        }
        catch (Exception ex)
        {
            bool rolledBack = BestEffortRollback(fullAppDir, backupDirectory, backedUpRelativePaths, createdRelativePaths, backedUpManifest);
            string err = $"应用更新文件失败：{ex.Message}";
            WriteErrorRecordBestEffort(errorLogPath, targetVersion, err, rolledBack, releasePageUrl ?? AppUpdateConstants.ReleasesPageUrl);
            return new PortableUpdateApplyResult(
                Succeeded: false,
                OverwrittenOrAddedFileCount: 0,
                DeletedObsoleteFileCount: 0,
                HadPreviousManifest: hadPreviousManifest,
                RolledBack: rolledBack,
                ErrorMessage: err);
        }
    }

    public static (string ScriptPath, string ConfigPath) StageExternalUpdaterHelper(
        string updatesRootDirectory,
        PortableUpdateJobConfig jobConfig)
    {
        string updatesRoot = Path.GetFullPath(updatesRootDirectory);
        Directory.CreateDirectory(updatesRoot);

        string token = Guid.NewGuid().ToString("N")[..12];
        string configPath = Path.Combine(updatesRoot, $"apply-job-{token}.json");
        string scriptPath = Path.Combine(updatesRoot, $"apply-update-{token}.ps1");

        string configJson = JsonSerializer.Serialize(jobConfig, JsonWriteOptions);
        File.WriteAllText(configPath, configJson, Utf8NoBom);
        File.WriteAllText(scriptPath, BuildPowerShellUpdaterScript(), Utf8WithBom);

        return (scriptPath, configPath);
    }

    public static ProcessStartInfo BuildExternalUpdaterStartInfo(
        string updatesRootDirectory,
        string scriptPath,
        string configPath)
    {
        string sysRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string psExe = Path.Combine(sysRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(psExe))
            psExe = "powershell.exe";

        var psi = new ProcessStartInfo
        {
            FileName = psExe,
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\" -ConfigPath \"{configPath}\"",
            WorkingDirectory = Path.GetFullPath(updatesRootDirectory),
            UseShellExecute = false,
            CreateNoWindow = true
        };

        // Prevent inherited PowerShell 7 (pwsh) PSModulePath from shadowing Windows PowerShell 5.1
        // built-in modules (e.g. Microsoft.PowerShell.Utility) when launched from pwsh or CI.
        string ps51SystemModules = Path.Combine(sysRoot, "System32", "WindowsPowerShell", "v1.0", "Modules");
        if (Directory.Exists(ps51SystemModules))
            psi.Environment["PSModulePath"] = ps51SystemModules;
        else
            psi.Environment.Remove("PSModulePath");

        return psi;
    }

    public static AppUpdateErrorRecord? TryConsumeLastUpdateError(string updatesRootDirectory)
    {
        if (string.IsNullOrWhiteSpace(updatesRootDirectory))
            return null;

        string path = Path.Combine(updatesRootDirectory, AppUpdateErrorRecord.FileName);
        if (!File.Exists(path))
            return null;

        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            var record = JsonSerializer.Deserialize<AppUpdateErrorRecord>(json, JsonReadOptions);
            TryDeleteFileBestEffort(path);
            return record;
        }
        catch
        {
            TryDeleteFileBestEffort(path);
            return null;
        }
    }

    public static void CleanupStaleUpdateArtifacts(string updatesRootDirectory, TimeSpan? minAge = null)
    {
        if (string.IsNullOrWhiteSpace(updatesRootDirectory) || !Directory.Exists(updatesRootDirectory))
            return;

        DateTime cutoffUtc = DateTime.UtcNow - (minAge ?? TimeSpan.FromMinutes(10));
        try
        {
            foreach (string file in Directory.EnumerateFiles(updatesRootDirectory))
            {
                string name = Path.GetFileName(file);
                if (name.StartsWith("apply-update-", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("apply-job-", StringComparison.OrdinalIgnoreCase))
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoffUtc)
                        TryDeleteFileBestEffort(file);
                }
            }

            foreach (string dir in Directory.EnumerateDirectories(updatesRootDirectory))
            {
                string name = Path.GetFileName(dir);
                if (name.StartsWith("staging-", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("backup-", StringComparison.OrdinalIgnoreCase))
                {
                    if (Directory.GetLastWriteTimeUtc(dir) < cutoffUtc)
                    {
                        try { Directory.Delete(dir, recursive: true); }
                        catch { /* Best effort cleanup. */ }
                    }
                }
                else if (AppSemanticVersion.TryParse(name, out _)
                    && Directory.GetLastWriteTimeUtc(dir) < cutoffUtc
                    && !Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    try { Directory.Delete(dir, recursive: false); }
                    catch { /* Best effort cleanup of empty version folder. */ }
                }
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    public static string BuildPowerShellUpdaterScript() =>
        """
        param(
            [Parameter(Mandatory = $true)]
            [string]$ConfigPath
        )

        $ErrorActionPreference = 'Stop'
        Add-Type -AssemblyName System.IO.Compression.FileSystem

        $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
        $manifestName = '.vesper-update-manifest.json'

        function Write-UpdateErrorLog([string]$ErrorLogPath, [string]$TargetVersion, [string]$Message, [bool]$RolledBack, [string]$ReleasePageUrl) {
            if ([string]::IsNullOrWhiteSpace($ErrorLogPath)) { return }
            try {
                $parent = [System.IO.Path]::GetDirectoryName($ErrorLogPath)
                if (-not [string]::IsNullOrWhiteSpace($parent) -and -not [System.IO.Directory]::Exists($parent)) {
                    [System.IO.Directory]::CreateDirectory($parent) | Out-Null
                }
                $obj = [ordered]@{
                    targetVersion  = $TargetVersion
                    timestampUtc   = [DateTimeOffset]::UtcNow.ToString('o', [System.Globalization.CultureInfo]::InvariantCulture)
                    message        = $Message
                    rolledBack     = $RolledBack
                    releasePageUrl = $ReleasePageUrl
                }
                $json = $obj | ConvertTo-Json -Depth 4
                [System.IO.File]::WriteAllText($ErrorLogPath, $json, $utf8NoBom)
            }
            catch { }
        }

        function Test-SafeRelativePath([string]$RawPath) {
            if ([string]::IsNullOrWhiteSpace($RawPath)) { return $null }
            $s = $RawPath.Trim().Replace('\', '/')
            if ($s.Length -eq 0 -or $s.StartsWith('/') -or $s.Contains(':') -or $s.Contains([char]0)) { return $null }
            if ([System.IO.Path]::IsPathRooted($RawPath)) { return $null }
            $parts = $s.Split('/')
            foreach ($p in $parts) {
                if ([string]::IsNullOrEmpty($p) -or $p -eq '.' -or $p -eq '..') { return $null }
            }
            $joined = ($parts -join '/')
            if ($joined.Equals($manifestName, [System.StringComparison]::OrdinalIgnoreCase)) { return $null }
            return $joined
        }

        function Resolve-InsideRoot([string]$RootDir, [string]$RelPath) {
            $fullRoot = [System.IO.Path]::GetFullPath($RootDir)
            $rootSep = if ($fullRoot.EndsWith([System.IO.Path]::DirectorySeparatorChar)) { $fullRoot } else { $fullRoot + [System.IO.Path]::DirectorySeparatorChar }
            $combined = [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($fullRoot, $RelPath.Replace('/', [System.IO.Path]::DirectorySeparatorChar)))
            if (-not $combined.StartsWith($rootSep, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "Unsafe relative path outside target directory: $RelPath"
            }
            return $combined
        }

        function Remove-EmptyParents([string]$DirPath, [string]$StopRoot) {
            $stopFull = [System.IO.Path]::GetFullPath($StopRoot).TrimEnd([System.IO.Path]::DirectorySeparatorChar)
            $cur = $DirPath
            while (-not [string]::IsNullOrWhiteSpace($cur)) {
                $curFull = [System.IO.Path]::GetFullPath($cur).TrimEnd([System.IO.Path]::DirectorySeparatorChar)
                if ($curFull.Equals($stopFull, [System.StringComparison]::OrdinalIgnoreCase)) { break }
                if (-not $curFull.StartsWith($stopFull + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)) { break }
                if (-not [System.IO.Directory]::Exists($curFull)) { break }
                $entries = [System.IO.Directory]::GetFileSystemEntries($curFull)
                if ($entries.Length -gt 0) { break }
                try { [System.IO.Directory]::Delete($curFull, $false) } catch { break }
                $cur = [System.IO.Path]::GetDirectoryName($curFull)
            }
        }

        function Invoke-WithRetry([scriptblock]$Action, [int]$MaxAttempts = 40, [int]$DelayMs = 250) {
            for ($attempt = 1; $attempt -le $MaxAttempts; $attempt++) {
                try {
                    & $Action
                    return
                }
                catch {
                    if ($attempt -ge $MaxAttempts) { throw }
                    [System.Threading.Thread]::Sleep($DelayMs)
                }
            }
        }

        function Test-DirectoryProcessesAlive([string]$AppDir, [string]$ExeName) {
            $baseName = [System.IO.Path]::GetFileNameWithoutExtension($ExeName)
            $normRoot = [System.IO.Path]::GetFullPath($AppDir).TrimEnd([System.IO.Path]::DirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
            $procs = @([System.Diagnostics.Process]::GetProcessesByName($baseName))
            foreach ($p in $procs) {
                try {
                    if ($p.HasExited) { continue }
                    $path = $null
                    try { $path = $p.MainModule.FileName } catch { }
                    if (-not [string]::IsNullOrWhiteSpace($path)) {
                        $full = [System.IO.Path]::GetFullPath($path)
                        if ($full.StartsWith($normRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
                            return $true
                        }
                    }
                }
                catch { }
                finally { $p.Dispose() }
            }
            return $false
        }

        function Test-ProcessAlive([int]$ProcessId) {
            if ($ProcessId -le 0) { return $false }
            try {
                $p = [System.Diagnostics.Process]::GetProcessById($ProcessId)
                try { return (-not $p.HasExited) } finally { $p.Dispose() }
            }
            catch {
                return $false
            }
        }

        function Get-Sha256Hex([string]$FilePath) {
            $sha = [System.Security.Cryptography.SHA256]::Create()
            $fs = [System.IO.File]::OpenRead($FilePath)
            try {
                $hashBytes = $sha.ComputeHash($fs)
                return [System.BitConverter]::ToString($hashBytes).Replace('-', '').ToLowerInvariant()
            }
            finally {
                $fs.Dispose()
                $sha.Dispose()
            }
        }

        function Start-VesperApp([string]$AppDir, [string]$ExeName, [bool]$SkipRelaunch) {
            if ($SkipRelaunch) { return }
            $exePath = [System.IO.Path]::Combine($AppDir, $ExeName)
            if ([System.IO.File]::Exists($exePath)) {
                try {
                    $startInfo = [System.Diagnostics.ProcessStartInfo]::new($exePath)
                    $startInfo.WorkingDirectory = $AppDir
                    $startInfo.UseShellExecute = $true
                    [System.Diagnostics.Process]::Start($startInfo) | Out-Null
                }
                catch { }
            }
        }

        $config = $null
        try {
            $rawConfig = [System.IO.File]::ReadAllText($ConfigPath, [System.Text.Encoding]::UTF8)
            $config = $rawConfig | ConvertFrom-Json
        }
        catch {
            exit 2
        }

        $targetPid = [int]$config.targetPid
        $appDir = [System.IO.Path]::GetFullPath([string]$config.appDirectory)
        $zipPath = [System.IO.Path]::GetFullPath([string]$config.zipPath)
        $expectedSha = ([string]$config.expectedSha256).Trim().ToLowerInvariant()
        $targetVersion = [string]$config.targetVersion
        $archRid = [string]$config.architectureRid
        $stagingDir = [System.IO.Path]::GetFullPath([string]$config.stagingDirectory)
        $backupDir = [System.IO.Path]::GetFullPath([string]$config.backupDirectory)
        $errorLogPath = [string]$config.errorLogPath
        $relaunchExe = if ([string]::IsNullOrWhiteSpace([string]$config.relaunchExeName)) { 'Vesper.App.exe' } else { [string]$config.relaunchExeName }
        $releasePageUrl = if ([string]::IsNullOrWhiteSpace([string]$config.releasePageUrl)) { 'https://github.com/Casper-003/Vesper/releases' } else { [string]$config.releasePageUrl }
        $skipRelaunch = [bool]$config.skipRelaunch

        $backedUpFiles = [System.Collections.Generic.List[string]]::new()
        $createdFiles = [System.Collections.Generic.List[string]]::new()
        $backedUpManifest = $false
        $applyStarted = $false

        try {
            # 1. Wait for original Vesper.App.exe and any same-directory child workers (e.g. separation worker) to exit cleanly.
            $waitDeadline = [DateTime]::UtcNow.AddSeconds(30)
            while ([DateTime]::UtcNow -lt $waitDeadline) {
                $pidAlive = ($targetPid -gt 0) -and (Test-ProcessAlive $targetPid)
                $dirAlive = Test-DirectoryProcessesAlive $appDir $relaunchExe
                if (-not $pidAlive -and -not $dirAlive) { break }
                [System.Threading.Thread]::Sleep(250)
            }
            if (($targetPid -gt 0 -and (Test-ProcessAlive $targetPid)) -or (Test-DirectoryProcessesAlive $appDir $relaunchExe)) {
                throw '等待旧版程序及后台子进程退出超时（30 秒），已中止更新以避免文件占用冲突。'
            }
            [System.Threading.Thread]::Sleep(350)

            # Verify primary exe file handle is released before modifying app directory.
            $primaryExePath = [System.IO.Path]::Combine($appDir, $relaunchExe)
            if ([System.IO.File]::Exists($primaryExePath)) {
                Invoke-WithRetry -MaxAttempts 40 -DelayMs 250 -Action {
                    $fs = [System.IO.File]::Open($primaryExePath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
                    $fs.Dispose()
                }
            }

            # 2. Re-verify SHA-256 of the downloaded ZIP (defense in depth).
            if (-not [System.IO.File]::Exists($zipPath)) {
                throw '找不到已下载的更新安装包。'
            }
            $actualSha = Get-Sha256Hex $zipPath
            if ([string]::IsNullOrWhiteSpace($expectedSha) -or -not $actualSha.Equals($expectedSha, [System.StringComparison]::OrdinalIgnoreCase)) {
                try { [System.IO.File]::Delete($zipPath) } catch { }
                throw '更新安装包 SHA-256 二次校验不匹配，已删除损坏文件并中止更新。'
            }

            # 3. Extract ZIP safely into staging directory with Zip-Slip protection.
            if ([System.IO.Directory]::Exists($stagingDir)) {
                [System.IO.Directory]::Delete($stagingDir, $true)
            }
            [System.IO.Directory]::CreateDirectory($stagingDir) | Out-Null
            $stagingSep = if ($stagingDir.EndsWith([System.IO.Path]::DirectorySeparatorChar)) { $stagingDir } else { $stagingDir + [System.IO.Path]::DirectorySeparatorChar }

            $archive = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
            try {
                foreach ($entry in $archive.Entries) {
                    if ([string]::IsNullOrEmpty($entry.FullName)) { continue }
                    $dest = [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($stagingDir, $entry.FullName))
                    if (-not $dest.StartsWith($stagingSep, [System.StringComparison]::OrdinalIgnoreCase)) {
                        throw "更新包包含非法路径条目：$($entry.FullName)"
                    }
                    if ($entry.FullName.EndsWith('/') -or $entry.FullName.EndsWith('\')) {
                        [System.IO.Directory]::CreateDirectory($dest) | Out-Null
                        continue
                    }
                    $parent = [System.IO.Path]::GetDirectoryName($dest)
                    if (-not [string]::IsNullOrWhiteSpace($parent) -and -not [System.IO.Directory]::Exists($parent)) {
                        [System.IO.Directory]::CreateDirectory($parent) | Out-Null
                    }
                    [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $dest, $true)
                }
            }
            finally {
                $archive.Dispose()
            }

            # 4. Resolve payload root (unwrapping Vesper-v<ver>-win-<arch>/ wrapper directory).
            $payloadRoot = $null
            if ([System.IO.File]::Exists([System.IO.Path]::Combine($stagingDir, $relaunchExe))) {
                $payloadRoot = $stagingDir
            }
            else {
                $rootFiles = [System.IO.Directory]::GetFiles($stagingDir)
                $rootDirs = [System.IO.Directory]::GetDirectories($stagingDir)
                if ($rootFiles.Length -eq 0 -and $rootDirs.Length -eq 1) {
                    if ([System.IO.File]::Exists([System.IO.Path]::Combine($rootDirs[0], $relaunchExe))) {
                        $payloadRoot = $rootDirs[0]
                    }
                }
            }
            if ([string]::IsNullOrWhiteSpace($payloadRoot)) {
                throw "更新包目录结构异常（未找到 $relaunchExe）。"
            }

            # Enumerate new files relative to payload root.
            $newFiles = [System.Collections.Generic.List[string]]::new()
            $newFileSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
            $payloadPrefix = if ($payloadRoot.EndsWith([System.IO.Path]::DirectorySeparatorChar)) { $payloadRoot } else { $payloadRoot + [System.IO.Path]::DirectorySeparatorChar }
            foreach ($absFile in [System.IO.Directory]::EnumerateFiles($payloadRoot, '*', [System.IO.SearchOption]::AllDirectories)) {
                $relRaw = $absFile.Substring($payloadPrefix.Length)
                $norm = Test-SafeRelativePath $relRaw
                if ($null -ne $norm -and $newFileSet.Add($norm)) {
                    $newFiles.Add($norm)
                }
            }
            $newFiles.Sort([System.StringComparer]::OrdinalIgnoreCase)

            # 5. Load existing manifest (if present) and compute obsolete files ONLY from old manifest.
            $obsoleteFiles = [System.Collections.Generic.List[string]]::new()
            $manifestPath = [System.IO.Path]::Combine($appDir, $manifestName)
            if ([System.IO.File]::Exists($manifestPath)) {
                try {
                    $oldManifestObj = ([System.IO.File]::ReadAllText($manifestPath, [System.Text.Encoding]::UTF8)) | ConvertFrom-Json
                    if ($null -ne $oldManifestObj -and $null -ne $oldManifestObj.files) {
                        $seenObsolete = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
                        foreach ($oldEntry in @($oldManifestObj.files)) {
                            $normOld = Test-SafeRelativePath ([string]$oldEntry)
                            if ($null -ne $normOld -and -not $newFileSet.Contains($normOld) -and $seenObsolete.Add($normOld)) {
                                $obsoleteFiles.Add($normOld)
                            }
                        }
                    }
                }
                catch {
                    # Corrupt manifest: fall back to safe no-delete overwrite mode.
                    $obsoleteFiles.Clear()
                }
            }

            # 6. Create backup of manifest, obsolete files, and overwritten files.
            if ([System.IO.Directory]::Exists($backupDir)) {
                [System.IO.Directory]::Delete($backupDir, $true)
            }
            [System.IO.Directory]::CreateDirectory($backupDir) | Out-Null

            if ([System.IO.File]::Exists($manifestPath)) {
                [System.IO.File]::Copy($manifestPath, [System.IO.Path]::Combine($backupDir, $manifestName), $true)
                $backedUpManifest = $true
            }

            $toBackup = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
            foreach ($r in $obsoleteFiles) { $toBackup.Add($r) | Out-Null }
            foreach ($r in $newFiles) { $toBackup.Add($r) | Out-Null }

            foreach ($rel in $toBackup) {
                $existingPath = Resolve-InsideRoot $appDir $rel
                if ([System.IO.File]::Exists($existingPath)) {
                    $bakPath = Resolve-InsideRoot $backupDir $rel
                    $bakParent = [System.IO.Path]::GetDirectoryName($bakPath)
                    if (-not [string]::IsNullOrWhiteSpace($bakParent) -and -not [System.IO.Directory]::Exists($bakParent)) {
                        [System.IO.Directory]::CreateDirectory($bakParent) | Out-Null
                    }
                    [System.IO.File]::Copy($existingPath, $bakPath, $true)
                    $backedUpFiles.Add($rel)
                }
            }

            # 7. Apply diff-only delete and in-place copy with retry.
            $applyStarted = $true

            foreach ($rel in $obsoleteFiles) {
                $targetPath = Resolve-InsideRoot $appDir $rel
                if ([System.IO.File]::Exists($targetPath)) {
                    Invoke-WithRetry -MaxAttempts 20 -DelayMs 200 -Action {
                        [System.IO.File]::Delete($targetPath)
                    }
                    Remove-EmptyParents ([System.IO.Path]::GetDirectoryName($targetPath)) $appDir
                }
            }

            foreach ($rel in $newFiles) {
                $srcPath = Resolve-InsideRoot $payloadRoot $rel
                $dstPath = Resolve-InsideRoot $appDir $rel
                $existedBefore = [System.IO.File]::Exists($dstPath)
                $dstParent = [System.IO.Path]::GetDirectoryName($dstPath)
                if (-not [string]::IsNullOrWhiteSpace($dstParent) -and -not [System.IO.Directory]::Exists($dstParent)) {
                    [System.IO.Directory]::CreateDirectory($dstParent) | Out-Null
                }
                Invoke-WithRetry -MaxAttempts 40 -DelayMs 250 -Action {
                    [System.IO.File]::Copy($srcPath, $dstPath, $true)
                }
                if (-not $existedBefore) {
                    $createdFiles.Add($rel)
                }
            }

            # Write new manifest atomically.
            $newManifestObj = [ordered]@{
                schemaVersion = 1
                version       = $targetVersion
                architecture  = $archRid
                generatedUtc  = [DateTimeOffset]::UtcNow.ToString('o', [System.Globalization.CultureInfo]::InvariantCulture)
                files         = @($newFiles)
            }
            $manifestJson = $newManifestObj | ConvertTo-Json -Depth 4
            $manifestTmp = $manifestPath + '.tmp'
            [System.IO.File]::WriteAllText($manifestTmp, $manifestJson, $utf8NoBom)
            Invoke-WithRetry -MaxAttempts 10 -DelayMs 150 -Action {
                if ([System.IO.File]::Exists($manifestPath)) { [System.IO.File]::Delete($manifestPath) }
                [System.IO.File]::Move($manifestTmp, $manifestPath)
            }

            # Success cleanup.
            if (-not [string]::IsNullOrWhiteSpace($errorLogPath) -and [System.IO.File]::Exists($errorLogPath)) {
                try { [System.IO.File]::Delete($errorLogPath) } catch { }
            }
            $updatesRoot = [System.IO.Path]::GetDirectoryName([System.IO.Path]::GetFullPath($ConfigPath))
            try {
                [System.IO.File]::Delete($zipPath)
                if (-not [string]::IsNullOrWhiteSpace($updatesRoot)) {
                    Remove-EmptyParents ([System.IO.Path]::GetDirectoryName($zipPath)) $updatesRoot
                }
            } catch { }
            try { if ([System.IO.Directory]::Exists($stagingDir)) { [System.IO.Directory]::Delete($stagingDir, $true) } } catch { }
            try { if ([System.IO.Directory]::Exists($backupDir)) { [System.IO.Directory]::Delete($backupDir, $true) } } catch { }
            try { if ([System.IO.File]::Exists($ConfigPath)) { [System.IO.File]::Delete($ConfigPath) } } catch { }

            Start-VesperApp $appDir $relaunchExe $skipRelaunch
            try { if (-not [string]::IsNullOrWhiteSpace($PSCommandPath) -and [System.IO.File]::Exists($PSCommandPath)) { [System.IO.File]::Delete($PSCommandPath) } } catch { }
            exit 0
        }
        catch {
            $errMsg = $_.Exception.Message
            $rolledBack = $false
            if ($applyStarted) {
                $rolledBack = $true
                foreach ($rel in $createdFiles) {
                    try {
                        $p = Resolve-InsideRoot $appDir $rel
                        if ([System.IO.File]::Exists($p)) {
                            [System.IO.File]::Delete($p)
                            Remove-EmptyParents ([System.IO.Path]::GetDirectoryName($p)) $appDir
                        }
                    }
                    catch { $rolledBack = $false }
                }
                foreach ($rel in $backedUpFiles) {
                    try {
                        $bak = Resolve-InsideRoot $backupDir $rel
                        $dst = Resolve-InsideRoot $appDir $rel
                        if ([System.IO.File]::Exists($bak)) {
                            $dp = [System.IO.Path]::GetDirectoryName($dst)
                            if (-not [string]::IsNullOrWhiteSpace($dp) -and -not [System.IO.Directory]::Exists($dp)) {
                                [System.IO.Directory]::CreateDirectory($dp) | Out-Null
                            }
                            [System.IO.File]::Copy($bak, $dst, $true)
                        }
                    }
                    catch { $rolledBack = $false }
                }
                if ($backedUpManifest) {
                    try {
                        $bakM = [System.IO.Path]::Combine($backupDir, $manifestName)
                        $dstM = [System.IO.Path]::Combine($appDir, $manifestName)
                        if ([System.IO.File]::Exists($bakM)) {
                            [System.IO.File]::Copy($bakM, $dstM, $true)
                        }
                    }
                    catch { $rolledBack = $false }
                }
            }

            Write-UpdateErrorLog $errorLogPath $targetVersion $errMsg $rolledBack $releasePageUrl
            try { if ([System.IO.Directory]::Exists($stagingDir)) { [System.IO.Directory]::Delete($stagingDir, $true) } } catch { }
            try { if ([System.IO.Directory]::Exists($backupDir)) { [System.IO.Directory]::Delete($backupDir, $true) } } catch { }
            try { if ([System.IO.File]::Exists($ConfigPath)) { [System.IO.File]::Delete($ConfigPath) } } catch { }
            Start-VesperApp $appDir $relaunchExe $skipRelaunch
            try { if (-not [string]::IsNullOrWhiteSpace($PSCommandPath) -and [System.IO.File]::Exists($PSCommandPath)) { [System.IO.File]::Delete($PSCommandPath) } } catch { }
            exit 1
        }
        """;

    private static PortableUpdateApplyResult FailWithoutChanges(
        string message,
        string? errorLogPath,
        string targetVersion,
        string? releasePageUrl)
    {
        WriteErrorRecordBestEffort(errorLogPath, targetVersion, message, rolledBack: false, releasePageUrl ?? AppUpdateConstants.ReleasesPageUrl);
        return new PortableUpdateApplyResult(
            Succeeded: false,
            OverwrittenOrAddedFileCount: 0,
            DeletedObsoleteFileCount: 0,
            HadPreviousManifest: false,
            RolledBack: false,
            ErrorMessage: message);
    }

    private static bool BestEffortRollback(
        string appDirectory,
        string backupDirectory,
        List<string> backedUpRelativePaths,
        List<string> createdRelativePaths,
        bool backedUpManifest)
    {
        bool ok = true;
        foreach (string rel in createdRelativePaths)
        {
            try
            {
                string path = ResolveInsideRoot(appDirectory, rel);
                if (File.Exists(path))
                {
                    File.Delete(path);
                    PruneEmptyParentDirectories(Path.GetDirectoryName(path), appDirectory);
                }
            }
            catch
            {
                ok = false;
            }
        }

        foreach (string rel in backedUpRelativePaths)
        {
            try
            {
                string src = ResolveInsideRoot(backupDirectory, rel);
                string dst = ResolveInsideRoot(appDirectory, rel);
                if (File.Exists(src))
                {
                    string? parent = Path.GetDirectoryName(dst);
                    if (!string.IsNullOrEmpty(parent))
                        Directory.CreateDirectory(parent);
                    File.Copy(src, dst, overwrite: true);
                }
            }
            catch
            {
                ok = false;
            }
        }

        if (backedUpManifest)
        {
            try
            {
                string bakManifest = Path.Combine(backupDirectory, AppUpdateManifest.FileName);
                string dstManifest = Path.Combine(appDirectory, AppUpdateManifest.FileName);
                if (File.Exists(bakManifest))
                    File.Copy(bakManifest, dstManifest, overwrite: true);
            }
            catch
            {
                ok = false;
            }
        }

        return ok;
    }

    private static string ResolveInsideRoot(string rootDirectory, string normalizedRelativePath)
    {
        string fullRoot = Path.GetFullPath(rootDirectory);
        string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        string combined = Path.GetFullPath(Path.Combine(fullRoot, normalizedRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Path escapes target root: '{normalizedRelativePath}'.");
        return combined;
    }

    private static void PruneEmptyParentDirectories(string? directoryPath, string stopRootDirectory)
    {
        string stopFull = Path.GetFullPath(stopRootDirectory).TrimEnd(Path.DirectorySeparatorChar);
        string? current = directoryPath;
        while (!string.IsNullOrWhiteSpace(current))
        {
            string currentFull = Path.GetFullPath(current).TrimEnd(Path.DirectorySeparatorChar);
            if (string.Equals(currentFull, stopFull, StringComparison.OrdinalIgnoreCase))
                break;
            if (!currentFull.StartsWith(stopFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                break;
            if (!Directory.Exists(currentFull))
                break;
            if (Directory.EnumerateFileSystemEntries(currentFull).Any())
                break;

            try
            {
                Directory.Delete(currentFull, recursive: false);
            }
            catch
            {
                break;
            }

            current = Path.GetDirectoryName(currentFull);
        }
    }

    private static void WriteErrorRecordBestEffort(
        string? errorLogPath,
        string targetVersion,
        string message,
        bool rolledBack,
        string releasePageUrl)
    {
        if (string.IsNullOrWhiteSpace(errorLogPath))
            return;

        try
        {
            string? parent = Path.GetDirectoryName(errorLogPath);
            if (!string.IsNullOrWhiteSpace(parent))
                Directory.CreateDirectory(parent);
            var record = new AppUpdateErrorRecord(targetVersion, DateTimeOffset.UtcNow, message, rolledBack, releasePageUrl);
            File.WriteAllText(errorLogPath, JsonSerializer.Serialize(record, JsonWriteOptions), Utf8NoBom);
        }
        catch
        {
            // Ignore best-effort error log write failure.
        }
    }

    private static void TryDeleteFileBestEffort(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore best-effort delete failure.
        }
    }
}
