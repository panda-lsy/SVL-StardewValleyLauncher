using global::Android.Content;
using global::Android.Content.PM;
using global::Android.Provider;
using global::Android.Widget;

namespace SVL.Android;

internal readonly record struct FileManagerOption(string PackageName, string Label);

/// <summary>
/// 发现已安装的文件管理器（兼顾系统文档管理器与 MT 管理器等无 directory Intent 的应用），
/// 并以安全的 content:// DocumentsContract URI 或剪贴板 + 启动方式打开目标目录。
/// </summary>
internal static class AndroidFileManagerLauncher
{
    private static readonly string[] KnownFileManagers =
    [
        "bin.mt.plus",
        "bin.mt.plus.canary",
        "com.android.filemanager",
        "com.android.documentsui",
        "com.google.android.documentsui",
        "ru.zdevs.zarchiver",
        "ru.zdevs.zarchiver.pro",
        "pl.solidexplorer2",
        "com.mixplorer",
        "com.mixplorer.silver",
        "nextapp.fx",
        "me.zhanghai.android.files",
        "com.mi.android.globalFileexplorer",
        "com.coloros.filemanager",
        "com.oneplus.filemanager",
        "com.huawei.filemanager",
        "com.sec.android.app.myfiles",
        "com.estrongs.android.pop"
    ];

    public static IReadOnlyList<FileManagerOption> Discover(Context context)
    {
        var pm = context.PackageManager;
        if (pm is null) return [];

        var found = new Dictionary<string, FileManagerOption>(StringComparer.Ordinal);
        void AddPackage(string? packageName, ResolveInfo? resolveInfo = null)
        {
            if (string.IsNullOrWhiteSpace(packageName) || found.ContainsKey(packageName)) return;
            if (string.Equals(packageName, context.PackageName, StringComparison.Ordinal)) return;

            try
            {
                string? label = null;
                if (resolveInfo is not null)
                {
                    label = resolveInfo.LoadLabel(pm);
                }
                if (string.IsNullOrWhiteSpace(label))
                {
                    var appInfo = pm.GetApplicationInfo(packageName, 0);
                    label = pm.GetApplicationLabel(appInfo);
                }
                if (string.IsNullOrWhiteSpace(label)) label = packageName;
                found[packageName] = new FileManagerOption(packageName, label);
            }
            catch
            {
            }
        }

        // 1. 声明了目录浏览 Intent 的应用
        foreach (var mime in new[] { "vnd.android.document/directory", "resource/folder" })
        {
            try
            {
                using var probe = new Intent(Intent.ActionView);
                probe.SetType(mime);
                var matches = pm.QueryIntentActivities(probe, PackageInfoFlags.MatchDefaultOnly);
                if (matches is null) continue;
                foreach (var info in matches)
                {
                    AddPackage(info.ActivityInfo?.PackageName, info);
                }
            }
            catch
            {
            }
        }

        // 2. 常见文件管理器（例如 MT 管理器、vivo 文件管理等）
        foreach (var packageName in KnownFileManagers)
        {
            if (found.ContainsKey(packageName)) continue;
            try
            {
                using var launch = pm.GetLaunchIntentForPackage(packageName);
                if (launch is not null)
                {
                    AddPackage(packageName);
                }
            }
            catch
            {
            }
        }

        return found.Values
            .OrderBy(item => GetSortPriority(item.PackageName))
            .ThenBy(item => item.Label, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    private static int GetSortPriority(string packageName) => packageName switch
    {
        "bin.mt.plus" => 0,
        "bin.mt.plus.canary" => 1,
        "com.android.filemanager" => 2,
        "com.android.documentsui" or "com.google.android.documentsui" => 3,
        _ => 10
    };

    public static bool TryOpenFolder(Context context, FileManagerOption option, string folderPath)
    {
        var fullPath = Path.GetFullPath(folderPath);

        // 1. MT 管理器不声明 vnd.android.document/directory，改用 FileProvider content:// URI
        //    指向其导出的 OpenFileActivity（避免 Android 7+ FileUriExposedException）。
        if (option.PackageName is "bin.mt.plus" or "bin.mt.plus.canary")
        {
            if (TryOpenMtManager(context, option, fullPath))
                return true;
        }

        var documentUri = TryBuildPrimaryDocumentUri(fullPath);

        // 2. 优先尝试标准 DocumentsContract content:// URI（系统“文件”可直接精确定位目录）
        if (documentUri is not null)
        {
            foreach (var mime in new[] { "vnd.android.document/directory", "resource/folder" })
            {
                try
                {
                    using var intent = new Intent(Intent.ActionView);
                    intent.SetDataAndType(documentUri, mime);
                    intent.SetPackage(option.PackageName);
                    intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission);
                    if (intent.ResolveActivity(context.PackageManager!) is not null)
                    {
                        context.StartActivity(intent);
                        return true;
                    }
                }
                catch
                {
                }
            }
        }

        // 3. 回退到直接启动目标文件管理器，并把路径复制到剪贴板方便一键跳转
        try
        {
            using var launch = context.PackageManager?.GetLaunchIntentForPackage(option.PackageName);
            if (launch is null) return false;
            launch.PutExtra("path", fullPath);
            launch.PutExtra("initial_path", fullPath);
            launch.AddFlags(ActivityFlags.NewTask);
            CopyPathToClipboard(context, fullPath);
            context.StartActivity(launch);
            Toast.MakeText(context, $"已打开 {option.Label}，路径已复制：{fullPath}", ToastLength.Long)?.Show();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryOpenMtManager(Context context, FileManagerOption option, string fullPath)
    {
        try
        {
            using var javaFile = new Java.IO.File(fullPath);
            var authority = context.PackageName + ".fileprovider";
            var contentUri = AndroidX.Core.Content.FileProvider.GetUriForFile(context, authority, javaFile);
            if (contentUri is null) return false;

            using var intent = new Intent(Intent.ActionView);
            intent.SetComponent(new ComponentName(option.PackageName, "bin.mt.plus.OpenFileActivity"));
            intent.SetDataAndType(contentUri, "application/octet-stream");
            intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission);
            if (intent.ResolveActivity(context.PackageManager!) is null)
                return false;

            context.GrantUriPermission(option.PackageName, contentUri,
                ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission);
            context.StartActivity(intent);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static global::Android.Net.Uri? TryBuildPrimaryDocumentUri(string fullPath)
    {
        var normalized = fullPath.Replace('\\', '/');
        string? relative = null;
        foreach (var prefix in new[] { "/storage/emulated/0", "/sdcard" })
        {
            if (string.Equals(normalized, prefix, StringComparison.Ordinal))
            {
                relative = string.Empty;
                break;
            }
            if (normalized.StartsWith(prefix + "/", StringComparison.Ordinal))
            {
                relative = normalized[(prefix.Length + 1)..];
                break;
            }
        }

        if (relative is null) return null;
        var documentId = string.IsNullOrEmpty(relative) ? "primary:" : "primary:" + relative;
        return DocumentsContract.BuildDocumentUri("com.android.externalstorage.documents", documentId);
    }

    private static void CopyPathToClipboard(Context context, string path)
    {
        try
        {
            var clipboard = context.GetSystemService(Context.ClipboardService) as ClipboardManager;
            clipboard?.PrimaryClip = ClipData.NewPlainText("SVL 文件夹路径", path);
        }
        catch
        {
        }
    }
}
