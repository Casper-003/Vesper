using Vesper.Core;

namespace Vesper.Core.Checks;

internal static class StoragePathChecks
{
    public static void Run(Action<bool, string> check)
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
                StringComparison.OrdinalIgnoreCase),
            "非打包便携态日志、AI 模型与默认伴奏缓存目录保持 %LocalAppData%\\Vesper\\ 子目录");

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
                StringComparison.OrdinalIgnoreCase),
            "MSIX 商店打包态崩溃日志、AI 模型与伴奏缓存目录全部隔离至 LocalCacheFolder，卸载自动清空不留残渣");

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
    }
}
