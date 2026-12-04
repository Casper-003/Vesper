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

    public static string GetFixedModelsDirectory()
    {
        if (IsPackaged())
        {
            try
            {
                return Path.Combine(ApplicationData.Current.LocalCacheFolder.Path, "Models");
            }
            catch
            {
                // Fall back to standard LocalAppData if package context is unavailable.
            }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vesper", "Models");
    }

    public static string GetDefaultSeparatedCacheDirectory()
    {
        if (IsPackaged())
        {
            try
            {
                return Path.Combine(ApplicationData.Current.LocalCacheFolder.Path, "SeparatedCache");
            }
            catch
            {
                // Fall back to standard LocalAppData if package context is unavailable.
            }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vesper", "SeparatedCache");
    }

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
