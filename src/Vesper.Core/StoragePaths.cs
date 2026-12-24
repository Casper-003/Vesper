namespace Vesper.Core;

/// <summary>
/// Resolves per-mode storage directories so MSIX packaged installs keep WebView2 runtime data,
/// crash logs, AI models, and separated audio caches cleanly inside ApplicationData.LocalCacheFolder
/// (wiped automatically on uninstall without touching user music libraries or portable data),
/// while unpackaged portable installs continue using %LocalAppData%\Vesper\.
/// </summary>
public static class VesperStoragePathResolver
{
    public const string AppFolderName = "Vesper";

    public static string ResolveAppDataRoot(string? localAppDataRoot = null)
    {
        string baseDir = string.IsNullOrWhiteSpace(localAppDataRoot)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localAppDataRoot.Trim();
        return Path.GetFullPath(Path.Combine(baseDir, AppFolderName));
    }

    public static string ResolveModelsDirectory(
        bool isPackaged,
        string? packageLocalCachePath,
        string? localAppDataRoot = null) =>
        ResolveSandboxedSubdirectory("Models", isPackaged, packageLocalCachePath, localAppDataRoot);

    public static string ResolveDefaultSeparatedCacheDirectory(
        bool isPackaged,
        string? packageLocalCachePath,
        string? localAppDataRoot = null) =>
        ResolveSandboxedSubdirectory("SeparatedCache", isPackaged, packageLocalCachePath, localAppDataRoot);

    public static string ResolveWebView2UserDataDirectory(
        bool isPackaged,
        string? packageLocalCachePath,
        string? localAppDataRoot = null) =>
        ResolveSandboxedSubdirectory("WebView2", isPackaged, packageLocalCachePath, localAppDataRoot);

    public static string ResolveLogsDirectory(
        bool isPackaged,
        string? packageLocalCachePath,
        string? localAppDataRoot = null) =>
        ResolveSandboxedSubdirectory("logs", isPackaged, packageLocalCachePath, localAppDataRoot);

    private static string ResolveSandboxedSubdirectory(
        string subdirectoryName,
        bool isPackaged,
        string? packageLocalCachePath,
        string? localAppDataRoot)
    {
        if (isPackaged && !string.IsNullOrWhiteSpace(packageLocalCachePath))
            return Path.GetFullPath(Path.Combine(packageLocalCachePath.Trim(), subdirectoryName));

        return Path.GetFullPath(Path.Combine(ResolveAppDataRoot(localAppDataRoot), subdirectoryName));
    }
}
