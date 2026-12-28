using SVL.Avalonia.Services;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>仅检查和启动用户已安装的官方 Android 游戏。</summary>
internal sealed class AndroidInstalledGames : IPlatformInstalledGames
{
    private static string StorageRoot => AndroidSvlStorage.RootPath;

    // 兼容 RootPath 与其 CanonicalPath（例如 /sdcard 与 /storage/emulated/0）。
    private static bool IsSteamBase(string path)
    {
        if (!AndroidSvlStorage.HasAllFilesAccess()) return false;
        var root = StorageRoot;
        var canonical = AndroidSvlStorage.CanonicalRootPath;
        return AndroidPcSession.IsSteamGame(root, path) ||
            (canonical != root && AndroidPcSession.IsSteamGame(canonical, path));
    }

    public bool SupportsPcGame(string path)
    {
        try { return !string.IsNullOrWhiteSpace(path) && IsSteamBase(PcSmapiInstance.BaseOf(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    public Task<string> InstallPcSmapiAsync(string path, string zipPath) => Task.Run(() =>
    {
        var basePath = PcSmapiInstance.BaseOf(path);
        if (!IsSteamBase(basePath)) throw new IOException("请先选择有效的 Steam Base。");
        return PcSmapiInstance.Install(basePath, zipPath);
    });

    public Task<string> InstallNamedPcSmapiAsync(string path, string zipPath, string instanceName,
        CancellationToken cancellationToken) => Task.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var basePath = PcSmapiInstance.BaseOf(path);
        if (!IsSteamBase(basePath)) throw new IOException("请先选择有效的 Steam Base。");
        return PcSmapiInstance.Install(basePath, zipPath, instanceName);
    }, cancellationToken);

    public void LaunchPcTrial(string path, Guid run)
    {
        if (!SupportsPcGame(path) || !PcSmapiInstance.IsInstance(path))
            throw new IOException("请选择 Steam PC SMAPI 实例。");
        AndroidPcSession.Start(StorageRoot, Path.GetFileName(PcSmapiInstance.BaseOf(path)), true, true,
            Path.GetFileName(path), run);
    }

    public void LaunchPcGame(string path, bool smapi, bool debug)
    {
        if (!SupportsPcGame(path)) throw new IOException("请选择 SVL 在手机上安装的 Steam 电脑版。");
        if (smapi != PcSmapiInstance.IsInstance(path)) throw new IOException("启动模式与实例不一致，请重新选择版本。");
        AndroidPcSession.Start(StorageRoot, Path.GetFileName(PcSmapiInstance.BaseOf(path)), smapi, debug,
            smapi ? Path.GetFileName(path) : null);
    }

    public string? GetPcDisplayOptionsFallbackPath() => AndroidPcSession.DisplayOptionsPath(StorageRoot);

    public string? GetPcTouchProfilePath() => AndroidPcSession.ProfilePath(StorageRoot);

    public string? GetModStagingRoot(string packageName)
    {
        var game = GetInstalledGames().FirstOrDefault(item =>
            string.Equals(item.PackageName, packageName, StringComparison.Ordinal));
        var root = global::Android.App.Application.Context.FilesDir?.AbsolutePath;
        if (root is null || game is null || string.IsNullOrWhiteSpace(game.Version) || game.Version == "未知版本")
            return null;
        // 兼容此前版本选择页导入的私有暂存目录。
        return Path.Combine(root, "android-native", "versions",
            InstanceRuntimePathResolver.SanitizeFileNameComponent(game.Version));
    }

    public IReadOnlyList<PlatformInstalledGame> GetInstalledGames()
    {
        var manager = global::Android.App.Application.Context.PackageManager;
        var games = new List<PlatformInstalledGame>();
        foreach (var package in AndroidGameLaunchPlanner.OfficialGamePackages)
        {
            try
            {
                using var intent = manager?.GetLaunchIntentForPackage(package);
                if (intent is null) continue;
                var info = manager?.GetPackageInfo(package, global::Android.Content.PM.PackageInfoFlags.MetaData);
                var name = package.EndsWith("samsung", StringComparison.Ordinal) ? "星露谷物语（Galaxy）" : "星露谷物语";
                games.Add(new PlatformInstalledGame(package, name, info?.VersionName ?? "未知版本"));
            }
            catch (global::Android.Content.PM.PackageManager.NameNotFoundException) { }
        }
        return games;
    }

    public bool TryLaunch(string packageName, out string message)
    {
        if (!AndroidGameLaunchPlanner.OfficialGamePackages.Contains(packageName, StringComparer.Ordinal))
        {
            message = "请选择已检测到的正版 Android 游戏。";
            return false;
        }
        try
        {
            var context = global::Android.App.Application.Context;
            using var intent = context.PackageManager?.GetLaunchIntentForPackage(packageName);
            if (intent is null)
            {
                message = "游戏已卸载或无法启动，请在版本选择中刷新。";
                return false;
            }
            intent.AddFlags(global::Android.Content.ActivityFlags.NewTask);
            context.StartActivity(intent);
            message = "已请求 Android 打开正版游戏。";
            return true;
        }
        catch (Exception ex)
        {
            message = "启动失败：" + ex.Message;
            return false;
        }
    }
}
