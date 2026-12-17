using global::Android.Content;
using System.Globalization;
using SVL.Core.Platform.Services;

namespace SVL.Android;

internal static class AndroidPcSession
{
    public static string ProfilePath(string files) => Path.Combine(files, "settings", "pc-touch.json");

    public static string[] InstalledGames(string files)
    {
        var root = Path.Combine(files, "games");
        SteamMobileDepotInstallPaths.EnsureRegularDirectoryOrMissing(root);
        if (!Directory.Exists(root)) return [];
        return Directory.EnumerateDirectories(root, "game-steam-*")
            .Where(path => IsSteamGame(files, path))
            .Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal).ToArray();
    }

    public static bool IsSteamGame(string files, string path)
    {
        const string prefix = "game-steam-";
        var name = Path.GetFileName(path);
        return name.StartsWith(prefix, StringComparison.Ordinal) &&
               ulong.TryParse(name[prefix.Length..].Split('-')[0], NumberStyles.None, CultureInfo.InvariantCulture,
                   out var id) && id > 0 &&
               SteamMobileDepotInstallPaths.Resolve(files, id) == path &&
               SteamMobileDepotInstallPaths.HasGameLayout(path);
    }

    public static void Start(string files, string id, bool smapi = false, bool debug = true, string? version = null)
    {
        var activity = MainActivity.Current ?? throw new InvalidOperationException("请返回启动器后重试。");
        if (id != Path.GetFileName(id) || !IsSteamGame(files, Path.Combine(files, "games", id)))
            throw new IOException("该 Steam 版本已移动或未安装完整。");
        using var intent = new Intent(activity, typeof(PcGameHostProbeActivity));
        intent.PutExtra(PcGameHostProbeActivity.ExtraGameDirectory, id);
        intent.PutExtra(PcGameHostProbeActivity.ExtraTryGameRunner, true);
        intent.PutExtra(PcGameHostProbeActivity.ExtraDebug, debug);
        intent.PutExtra(PcGameHostProbeActivity.ExtraSmapi, smapi);
        if (smapi) intent.PutExtra(PcGameHostProbeActivity.ExtraVersion, version);
        MobileLaunchTheme.Attach(intent);
        activity.StartActivity(intent);
    }
}
