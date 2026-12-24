namespace Vesper.Core;

/// <summary>
/// Resolves per-mode storage directories so MSIX packaged installs keep ALL app state and caches
/// explicitly inside the MSIX package sandbox (ApplicationData.LocalFolder for library & preferences,
/// ApplicationData.LocalCacheFolder for Artwork, WebView2, Models, SeparatedCache, logs, and Updates)
/// — guaranteeing 100% clean zero-residue uninstall on Windows 10/11 without relying on OS VFS write
/// redirection — while unpackaged portable installs continue using %LocalAppData%\Vesper\.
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

    /// <summary>
    /// Resolves library.json path. In MSIX packaged mode, stores inside packageLocalStatePath
    /// (ApplicationData.Current.LocalFolder) and performs a one-time read-only seed copy from
    /// an existing portable %LocalAppData%\Vesper\library.json if present; never writes back to host.
    /// </summary>
    public static string ResolveLibraryPath(
        bool isPackaged,
        string? packageLocalStatePath,
        string? localAppDataRoot = null)
    {
        if (isPackaged && !string.IsNullOrWhiteSpace(packageLocalStatePath))
        {
            string target = Path.GetFullPath(Path.Combine(packageLocalStatePath.Trim(), "library.json"));
            if (!File.Exists(target))
            {
                string portableRoot = ResolveAppDataRoot(localAppDataRoot);
                string portablePrimary = Path.Combine(portableRoot, "library.json");
                string portableLegacy = Path.Combine(portableRoot, "Prototype", "library.json");
                string? seedSource = File.Exists(portablePrimary)
                    ? portablePrimary
                    : File.Exists(portableLegacy) ? portableLegacy : null;
                if (seedSource is not null)
                    TrySeedFileOnce(seedSource, target);
            }
            return target;
        }

        return LibraryStore.ResolveDefaultPath(localAppDataRoot);
    }

    /// <summary>
    /// Resolves shell-preferences.json path. In MSIX packaged mode, stores inside packageLocalStatePath
    /// (ApplicationData.Current.LocalFolder) and performs a one-time read-only seed copy from
    /// an existing portable %LocalAppData%\Vesper\shell-preferences.json if present; never writes back to host.
    /// </summary>
    public static string ResolveShellPreferencesPath(
        bool isPackaged,
        string? packageLocalStatePath,
        string? localAppDataRoot = null)
    {
        if (isPackaged && !string.IsNullOrWhiteSpace(packageLocalStatePath))
        {
            string target = Path.GetFullPath(Path.Combine(packageLocalStatePath.Trim(), "shell-preferences.json"));
            if (!File.Exists(target))
            {
                string portableSource = Path.Combine(ResolveAppDataRoot(localAppDataRoot), "shell-preferences.json");
                if (File.Exists(portableSource))
                    TrySeedFileOnce(portableSource, target);
            }
            return target;
        }

        return Path.GetFullPath(Path.Combine(ResolveAppDataRoot(localAppDataRoot), "shell-preferences.json"));
    }

    public static string ResolveArtworkCacheDirectory(
        bool isPackaged,
        string? packageLocalCachePath,
        string? localAppDataRoot = null) =>
        ResolveSandboxedSubdirectory("Artwork", isPackaged, packageLocalCachePath, localAppDataRoot);

    public static string ResolveUpdatesDirectory(
        bool isPackaged,
        string? packageLocalCachePath,
        string? localAppDataRoot = null) =>
        ResolveSandboxedSubdirectory("Updates", isPackaged, packageLocalCachePath, localAppDataRoot);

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

    private static void TrySeedFileOnce(string sourcePath, string targetPath)
    {
        string tempPath = targetPath + ".seeding";
        try
        {
            string? parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(parent))
                Directory.CreateDirectory(parent);
            File.Copy(sourcePath, tempPath, overwrite: true);
            File.Move(tempPath, targetPath, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException) { }
        }
    }
}
