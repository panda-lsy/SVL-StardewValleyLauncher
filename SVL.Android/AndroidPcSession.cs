using global::Android.Content;
using System.Globalization;
using SVL.Core.Platform.Services;

namespace SVL.Android;

internal static class AndroidPcSession
{
    public static string ProfilePath(string root) => Path.Combine(root, "pc-touch.json");
    public static string DisplayOptionsPath(string root) => Path.Combine(root, "pc-display.json");

    public static string[] InstalledGames(string root)
    {
        var games = Path.Combine(root, "games");
        SteamMobileDepotInstallPaths.EnsureRegularDirectoryOrMissing(games);
        if (!Directory.Exists(games)) return [];
        return Directory.EnumerateDirectories(games, "game-steam-*")
            .Where(path => IsSteamGame(root, path))
            .Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal).ToArray();
    }

    public static bool IsSteamGame(string root, string path)
    {
        const string prefix = "game-steam-";
        var name = Path.GetFileName(path);
        return name.StartsWith(prefix, StringComparison.Ordinal) &&
               ulong.TryParse(name[prefix.Length..].Split('-')[0], NumberStyles.None, CultureInfo.InvariantCulture,
                   out var id) && id > 0 &&
               SteamMobileDepotInstallPaths.Resolve(root, id) == path &&
               SteamMobileDepotInstallPaths.HasGameLayout(path);
    }

    public static void Start(string root, string id, bool smapi = false, bool debug = true, string? version = null, Guid? trial = null)
    {
        var activity = LauncherActivity.Current ?? throw new InvalidOperationException("请返回启动器后重试。");
        if (!AndroidSvlStorage.HasAllFilesAccess())
            throw new IOException("请先授予 SVL「所有文件访问权限」，才能读取 /storage/emulated/0/SVL。");
        if (id != Path.GetFileName(id) || !IsSteamGame(root, Path.Combine(root, "games", id)))
            throw new IOException("该 Steam 版本已移动或未安装完整。");
        using var intent = new Intent(activity, typeof(PcGameHostProbeActivity));
        intent.PutExtra(PcGameHostProbeActivity.ExtraGameDirectory, id);
        intent.PutExtra(PcGameHostProbeActivity.ExtraTryGameRunner, true);
        intent.PutExtra(PcGameHostProbeActivity.ExtraDebug, debug);
        intent.PutExtra(PcGameHostProbeActivity.ExtraSmapi, smapi);
        if (smapi) intent.PutExtra(PcGameHostProbeActivity.ExtraVersion, version);
        if (trial.HasValue) intent.PutExtra(PcGameHostProbeActivity.ExtraTrial, trial.Value.ToString("N"));
        MobileLaunchTheme.Attach(intent);
        global::SVL.Avalonia.Services.DebugConsoleService.Instance.Append(
            smapi ? $"准备启动 PC SMAPI 实例：{version}" : "准备启动 Steam PC 原版");
        activity.StartActivity(intent);
    }
}
