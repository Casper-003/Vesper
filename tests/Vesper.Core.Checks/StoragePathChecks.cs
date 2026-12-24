using Vesper.Core;

namespace Vesper.Core.Checks;

internal static class StoragePathChecks
{
    public static void Run(string tempRoot, Action<bool, string> check)
    {
        string fakeLocalAppData = Path.Combine("C:\\", "Users", "TestUser", "AppData", "Local");
        string fakePackageCache = Path.Combine(fakeLocalAppData, "Packages", "Casper-3.VesperKTV_mb1njj4gbx4a6", "LocalCache");

        // Unpackaged (Portable): always resolves under %LocalAppData%\Vesper\ even if a package cache path is passed.
        check(
            string.Equals(
                VesperStoragePathResolver.ResolveWebView2UserDataDirectory(false, fakePackageCache, fakeLocalAppData),
                Path.GetFullPath(Path.Combine(fakeLocalAppData, "Vesper", "WebView2")),
                StringComparison.OrdinalIgnoreCase),
            "非打包便携态 WebView2 用户数据目录保持 %LocalAppData%\\Vesper\\WebView2");

        check(
            string.Equals(
                VesperStoragePathResolver.ResolveLogsDirectory(false, fakePackageCache, fakeLocalAppData),
                Path.GetFullPath(Path.Combine(fakeLocalAppData, "Vesper", "logs")),
                StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                VesperStoragePathResolver.ResolveModelsDirectory(false, fakePackageCache, fakeLocalAppData),
                Path.GetFullPath(Path.Combine(fakeLocalAppData, "Vesper", "Models")),
                StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                VesperStoragePathResolver.ResolveDefaultSeparatedCacheDirectory(false, fakePackageCache, fakeLocalAppData),
                Path.GetFullPath(Path.Combine(fakeLocalAppData, "Vesper", "SeparatedCache")),
                StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                VesperStoragePathResolver.ResolveArtworkCacheDirectory(false, fakePackageCache, fakeLocalAppData),
                Path.GetFullPath(Path.Combine(fakeLocalAppData, "Vesper", "Artwork")),
                StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                VesperStoragePathResolver.ResolveUpdatesDirectory(false, fakePackageCache, fakeLocalAppData),
                Path.GetFullPath(Path.Combine(fakeLocalAppData, "Vesper", "Updates")),
                StringComparison.OrdinalIgnoreCase),
            "非打包便携态日志、AI 模型、伴奏缓存、封面与更新目录均保持 %LocalAppData%\\Vesper\\ 子目录");

        // Packaged (MSIX / Microsoft Store): explicitly resolves inside ApplicationData.Current.LocalCacheFolder.
        check(
            string.Equals(
                VesperStoragePathResolver.ResolveWebView2UserDataDirectory(true, fakePackageCache, fakeLocalAppData),
                Path.GetFullPath(Path.Combine(fakePackageCache, "WebView2")),
                StringComparison.OrdinalIgnoreCase),
            "MSIX 商店打包态 WebView2 用户数据目录显式切至 LocalCacheFolder\\WebView2");

        check(
            string.Equals(
                VesperStoragePathResolver.ResolveLogsDirectory(true, fakePackageCache, fakeLocalAppData),
                Path.GetFullPath(Path.Combine(fakePackageCache, "logs")),
                StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                VesperStoragePathResolver.ResolveModelsDirectory(true, fakePackageCache, fakeLocalAppData),
                Path.GetFullPath(Path.Combine(fakePackageCache, "Models")),
                StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                VesperStoragePathResolver.ResolveDefaultSeparatedCacheDirectory(true, fakePackageCache, fakeLocalAppData),
                Path.GetFullPath(Path.Combine(fakePackageCache, "SeparatedCache")),
                StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                VesperStoragePathResolver.ResolveArtworkCacheDirectory(true, fakePackageCache, fakeLocalAppData),
                Path.GetFullPath(Path.Combine(fakePackageCache, "Artwork")),
                StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                VesperStoragePathResolver.ResolveUpdatesDirectory(true, fakePackageCache, fakeLocalAppData),
                Path.GetFullPath(Path.Combine(fakePackageCache, "Updates")),
                StringComparison.OrdinalIgnoreCase),
            "MSIX 商店打包态崩溃日志、AI 模型、伴奏缓存、封面与更新目录全部显式隔离至 LocalCacheFolder");

        // Defensive fallback if package context unexpectedly yields empty LocalCacheFolder.
        check(
            string.Equals(
                VesperStoragePathResolver.ResolveWebView2UserDataDirectory(true, null, fakeLocalAppData),
                Path.GetFullPath(Path.Combine(fakeLocalAppData, "Vesper", "WebView2")),
                StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                VesperStoragePathResolver.ResolveLogsDirectory(true, "   ", fakeLocalAppData),
                Path.GetFullPath(Path.Combine(fakeLocalAppData, "Vesper", "logs")),
                StringComparison.OrdinalIgnoreCase),
            "打包上下文异常缺失 LocalCacheFolder 时安全回退至标准 LocalAppData 路径不抛异常");

        // Real filesystem checks for MSIX LocalFolder library.json & shell-preferences.json isolation + one-time seeding.
        string cleanMachineLocal = Path.Combine(tempRoot, "msix-clean-local");
        string cleanMachineState = Path.Combine(tempRoot, "msix-clean-pkg-state");
        Directory.CreateDirectory(cleanMachineLocal);
        Directory.CreateDirectory(cleanMachineState);
        string cleanLib = VesperStoragePathResolver.ResolveLibraryPath(true, cleanMachineState, cleanMachineLocal);
        string cleanPrefs = VesperStoragePathResolver.ResolveShellPreferencesPath(true, cleanMachineState, cleanMachineLocal);
        check(
            string.Equals(cleanLib, Path.GetFullPath(Path.Combine(cleanMachineState, "library.json")), StringComparison.OrdinalIgnoreCase)
            && string.Equals(cleanPrefs, Path.GetFullPath(Path.Combine(cleanMachineState, "shell-preferences.json")), StringComparison.OrdinalIgnoreCase)
            && !Directory.Exists(Path.Combine(cleanMachineLocal, "Vesper")),
            "全新电脑安装商店版时曲库与偏好显式落在包内 LocalFolder，绝不创建宿主 AppData\\Local\\Vesper 目录");

        string upgradeMachineLocal = Path.Combine(tempRoot, "msix-upgrade-local");
        string upgradeMachineState = Path.Combine(tempRoot, "msix-upgrade-pkg-state");
        string portableDir = Path.Combine(upgradeMachineLocal, "Vesper");
        Directory.CreateDirectory(portableDir);
        Directory.CreateDirectory(upgradeMachineState);
        string portableLib = Path.Combine(portableDir, "library.json");
        string portablePrefs = Path.Combine(portableDir, "shell-preferences.json");
        File.WriteAllText(portableLib, "{\"Directories\":[\"D:\\\\Music\"],\"Songs\":[]}");
        File.WriteAllText(portablePrefs, "{\"PaneOpen\":false}");
        DateTime fixedStamp = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(portableLib, fixedStamp);
        File.SetLastWriteTimeUtc(portablePrefs, fixedStamp);

        string seededLib = VesperStoragePathResolver.ResolveLibraryPath(true, upgradeMachineState, upgradeMachineLocal);
        string seededPrefs = VesperStoragePathResolver.ResolveShellPreferencesPath(true, upgradeMachineState, upgradeMachineLocal);
        check(
            File.Exists(seededLib) && File.ReadAllText(seededLib).Contains("D:\\\\Music", StringComparison.Ordinal)
            && File.Exists(seededPrefs) && File.ReadAllText(seededPrefs).Contains("\"PaneOpen\":false", StringComparison.Ordinal)
            && File.GetLastWriteTimeUtc(portableLib) == fixedStamp
            && File.GetLastWriteTimeUtc(portablePrefs) == fixedStamp,
            "已有便携版数据的机器首次运行商店版时单向复制继承曲库与偏好进包内 LocalFolder，不改写宿主文件");

        // Subsequent writes in Store sandbox never touch host, and host edits never overwrite Store sandbox.
        File.WriteAllText(seededLib, "{\"Directories\":[\"E:\\\\StoreOnly\"],\"Songs\":[]}");
        File.WriteAllText(portableLib, "{\"Directories\":[\"D:\\\\PortableEdited\"],\"Songs\":[]}");
        string secondResolve = VesperStoragePathResolver.ResolveLibraryPath(true, upgradeMachineState, upgradeMachineLocal);
        check(
            File.ReadAllText(secondResolve).Contains("StoreOnly", StringComparison.Ordinal)
            && File.ReadAllText(portableLib).Contains("PortableEdited", StringComparison.Ordinal),
            "继承完成后商店沙盒与便携版曲库完全隔离、互不覆盖串写");
    }
}
