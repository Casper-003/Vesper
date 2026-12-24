using System.Runtime.InteropServices;
using Vesper.Core;
using Windows.Storage;

namespace Vesper.App.Audio;

internal static class AppStoragePaths
{
    private const int AppModelErrorNoPackage = 15700;

    public static bool IsPackaged()
    {
        try
        {
            uint length = 0;
            int result = GetCurrentPackageFullName(ref length, 0);
            return result != AppModelErrorNoPackage;
        }
        catch
        {
            return false;
        }
    }

    private static string? TryGetPackageLocalStatePath()
    {
        if (!IsPackaged()) return null;
        try
        {
            return ApplicationData.Current.LocalFolder.Path;
        }
        catch
        {
            // Fall back to standard LocalAppData if package context is unavailable.
            return null;
        }
    }

    private static string? TryGetPackageLocalCachePath()
    {
        if (!IsPackaged()) return null;
        try
        {
            return ApplicationData.Current.LocalCacheFolder.Path;
        }
        catch
        {
            // Fall back to standard LocalAppData if package context is unavailable.
            return null;
        }
    }

    public static string GetLibraryPath() =>
        VesperStoragePathResolver.ResolveLibraryPath(IsPackaged(), TryGetPackageLocalStatePath());

    public static string GetShellPreferencesPath() =>
        VesperStoragePathResolver.ResolveShellPreferencesPath(IsPackaged(), TryGetPackageLocalStatePath());

    public static string GetArtworkCacheDirectory() =>
        VesperStoragePathResolver.ResolveArtworkCacheDirectory(IsPackaged(), TryGetPackageLocalCachePath());

    public static string GetUpdatesDirectory() =>
        VesperStoragePathResolver.ResolveUpdatesDirectory(IsPackaged(), TryGetPackageLocalCachePath());

    public static string GetFixedModelsDirectory() =>
        VesperStoragePathResolver.ResolveModelsDirectory(IsPackaged(), TryGetPackageLocalCachePath());

    public static string GetDefaultSeparatedCacheDirectory() =>
        VesperStoragePathResolver.ResolveDefaultSeparatedCacheDirectory(IsPackaged(), TryGetPackageLocalCachePath());

    public static string GetWebView2UserDataDirectory() =>
        VesperStoragePathResolver.ResolveWebView2UserDataDirectory(IsPackaged(), TryGetPackageLocalCachePath());

    public static string GetLogsDirectory() =>
        VesperStoragePathResolver.ResolveLogsDirectory(IsPackaged(), TryGetPackageLocalCachePath());

    public static string ResolveSeparatedCacheDirectory(string? customDirectory)
    {
        if (!string.IsNullOrWhiteSpace(customDirectory))
        {
            try
            {
                return SeparatedCacheStore.NormalizeDirectoryPath(customDirectory);
            }
            catch
            {
                // Fall back to default directory if custom path is malformed.
            }
        }
        return SeparatedCacheStore.NormalizeDirectoryPath(GetDefaultSeparatedCacheDirectory());
    }

    public static bool IsCustomSeparatedCacheDirectory(string? customDirectory)
    {
        if (string.IsNullOrWhiteSpace(customDirectory)) return false;
        string resolved = ResolveSeparatedCacheDirectory(customDirectory);
        string def = SeparatedCacheStore.NormalizeDirectoryPath(GetDefaultSeparatedCacheDirectory());
        return !string.Equals(resolved, def, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, nint packageFullName);
}
