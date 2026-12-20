using global::Android.App;
using global::Android.Content;
using global::Android.Content.PM;
using global::Android.OS;
using global::Android.Provider;

namespace SVL.Android;

/// <summary>
/// SVL 外部共享存储根路径（/storage/emulated/0/SVL），用于存放 Steam PC 游戏版本与键位文件。
/// 登录态、应用设置、修补缓存与游戏存档仍保留在应用私有目录。
/// </summary>
internal static class AndroidSvlStorage
{
    public const int RequestStoragePermissionCode = 4102;

    public static string RootPath
    {
        get
        {
#pragma warning disable CS0618 // ExternalStorageDirectory is the canonical /storage/emulated/0 path for MANAGE_EXTERNAL_STORAGE.
            var external = global::Android.OS.Environment.ExternalStorageDirectory?.AbsolutePath;
#pragma warning restore CS0618
            if (string.IsNullOrWhiteSpace(external)) external = "/storage/emulated/0";
            return Path.GetFullPath(Path.Combine(external, "SVL"));
        }
    }

    public static string CanonicalRootPath
    {
        get
        {
            var root = RootPath;
            try
            {
                using var file = new Java.IO.File(root);
                var canonical = file.CanonicalPath;
                if (!string.IsNullOrWhiteSpace(canonical)) return canonical;
            }
            catch
            {
            }
            return root;
        }
    }

    public static string GamesPath => Path.Combine(RootPath, "games");
    public static string LogsPath => Path.Combine(RootPath, "logs");
    public static string KeymapPath => Path.Combine(RootPath, "pc-touch.json");

    public static bool HasAllFilesAccess()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            return global::Android.OS.Environment.IsExternalStorageManager;
        }

        var context = Application.Context;
        return context.CheckSelfPermission(global::Android.Manifest.Permission.WriteExternalStorage) == Permission.Granted;
    }

    public static void EnsureBaseDirectories()
    {
        if (!HasAllFilesAccess()) return;
        Directory.CreateDirectory(RootPath);
        Directory.CreateDirectory(GamesPath);
    }

    public static bool IsInsideRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var full = Path.GetFullPath(path);
        var root = Path.TrimEndingDirectorySeparator(RootPath);
        if (full.Equals(root, StringComparison.Ordinal) ||
            full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return true;
        }

        var canonical = Path.TrimEndingDirectorySeparator(CanonicalRootPath);
        return !string.Equals(canonical, root, StringComparison.Ordinal) &&
               (full.Equals(canonical, StringComparison.Ordinal) ||
                full.StartsWith(canonical + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    public static void OpenAllFilesAccessSettings(Activity activity)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            try
            {
                using var intent = new Intent(Settings.ActionManageAppAllFilesAccessPermission);
                intent.SetData(global::Android.Net.Uri.Parse("package:" + activity.PackageName));
                activity.StartActivity(intent);
                return;
            }
            catch
            {
                using var fallback = new Intent(Settings.ActionManageAllFilesAccessPermission);
                activity.StartActivity(fallback);
                return;
            }
        }

        activity.RequestPermissions(
            [global::Android.Manifest.Permission.ReadExternalStorage, global::Android.Manifest.Permission.WriteExternalStorage],
            RequestStoragePermissionCode);
    }
}
