using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using SVL.Avalonia.Services;
using SVL.Core.Platform.Services;
using PackageInfoFlags = global::Android.Content.PM.PackageInfoFlags;
using PackageManager = global::Android.Content.PM.PackageManager;

namespace SVL.Android;

internal sealed class AndroidSmapiPreparation(AppUserSettingsStore settings) : IAndroidSmapiPreparation
{
    private static readonly FilePickerFileType SmapiZip = new("Android SMAPI ZIP")
    {
        Patterns = ["*.zip"],
        MimeTypes = ["application/zip", "application/x-zip-compressed", "application/octet-stream"]
    };

    public async Task<string> InspectAsync(CancellationToken token)
    {
        var game = FindGame();
        var abi = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64-v8a",
            Architecture.X64 => "x86_64",
            Architecture.Arm => "armeabi-v7a",
            Architecture.X86 => "x86",
            _ => throw new NotSupportedException("当前 Android CPU 架构暂未识别。")
        };
        var report = await InspectGameAsync(game, abi, token);
        var summary = FormatReport(game, report);
        if (!OperatingSystem.IsAndroidVersionAtLeast(28) || abi != "arm64-v8a")
            summary += "\nAndroid SMAPI 运行目标为 Android 9 或更新系统上的 ARM64 进程。";
        else if (report is { IsComplete: true, HasSupportedStore: true })
        {
            var prepared = await Task.Run(() => AndroidSmapiRuntime.Inspect(RuntimeRoot(game), report.ContentAssetCount, token), token);
            VerifyUnchanged(game);
            summary += prepared is null ? "\n此游戏构建尚未准备运行文件，请导入 Android SMAPI ZIP。"
                : "\n" + FormatPrepared(prepared);
        }
        return summary + "\n目前仅准备运行文件，原版启动不会加载 Mod。";
    }

    public async Task<string?> PrepareAsync(CancellationToken token)
    {
        var game = FindGame();
        if (!OperatingSystem.IsAndroidVersionAtLeast(28) || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            throw new NotSupportedException("这一阶段的 Android SMAPI 准备需要 Android 9 或更新系统和 ARM64 进程。");
        var report = await InspectGameAsync(game, "arm64-v8a", token);
        if (!report.IsComplete || !report.HasSupportedStore)
            throw new InvalidDataException(FormatReport(game, report) + "\n需要包含完整 AssemblyStore v2/v3 和 Content 的 Android 游戏。请在商店完成安装或更新后重试。");

        var lifetime = global::Avalonia.Application.Current?.ApplicationLifetime as ISingleViewApplicationLifetime;
        var storage = lifetime?.MainView is { } view ? TopLevel.GetTopLevel(view)?.StorageProvider : null;
        if (storage is null || !storage.CanOpen)
            throw new NotSupportedException("当前设备未提供系统文件选择器。");
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择 Android SMAPI ZIP",
            AllowMultiple = false,
            FileTypeFilter = [SmapiZip]
        });
        var zip = files.FirstOrDefault();
        if (zip is null) return null;
        using (zip)
        {
            token.ThrowIfCancellationRequested();
            VerifyUnchanged(game);
            await using var source = await zip.OpenReadAsync();
            var prepared = await Task.Run(() => AndroidSmapiRuntime.PrepareAsync(source, game.ApkPaths,
                RuntimeRoot(game), () => VerifyUnchanged(game), token), token);
            return $"{game.DisplayName} {game.Version}：{FormatPrepared(prepared)}\n尚未开放 SMAPI 启动，原版游戏不受影响。";
        }
    }

    private static string RuntimeRoot(InstalledGame game) =>
        Path.Combine(global::Android.App.Application.Context.FilesDir?.AbsolutePath
            ?? throw new IOException("Android 应用存储暂不可用。"), "android-native", "smapi", game.PackageName,
            game.BuildCode.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static string FormatPrepared(AndroidSmapiRuntimeInfo prepared) =>
        $"SMAPI {prepared.Version} 和 3 个游戏程序集已准备，检测到 {prepared.ContentCount} 个 XNB 资源。";

    private void VerifyUnchanged(InstalledGame game)
    {
        var current = FindGame();
        if (current.PackageName != game.PackageName || current.BuildCode != game.BuildCode ||
            !current.ApkPaths.SequenceEqual(game.ApkPaths, StringComparer.Ordinal))
            throw new IOException("所选游戏已改变，请重新检查后再导入 SMAPI ZIP。");
    }

    private InstalledGame FindGame()
    {
        var games = PlatformInstalledGames.Current?.GetInstalledGames() ?? [];
        if (games.Count == 0)
            throw new InvalidOperationException("请先从手机应用商店安装并打开一次 Android 版《星露谷物语》。");
        var preferred = settings.Load().AndroidSelectedPackageName;
        var game = games.FirstOrDefault(item => item.PackageName == preferred);
        if (game is null)
        {
            if (!string.IsNullOrWhiteSpace(preferred))
                throw new InvalidOperationException("所选 Android 游戏已卸载，请在版本选择中重新选择。");
            if (games.Count != 1)
                throw new InvalidOperationException("检测到多个 Android 游戏。请先在版本选择页选中要检查的游戏。");
            game = games[0];
        }

        var manager = global::Android.App.Application.Context.PackageManager;
        if (manager is null) throw new IOException("Android 套件管理服务暂不可用。");
        try
        {
            using var package = manager.GetPackageInfo(game.PackageName, PackageInfoFlags.MetaData);
            using var info = package?.ApplicationInfo;
            if (package is null || info is null || string.IsNullOrWhiteSpace(info.SourceDir))
                throw new IOException("未找到所选游戏的 APK。请刷新版本列表。");
            var paths = new[] { info.SourceDir }.Concat(info.SplitSourceDirs ?? [])
                .Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.Ordinal).ToArray();
#pragma warning disable CS0618 // API 26/27 still expose VersionCode instead of LongVersionCode.
            var build = OperatingSystem.IsAndroidVersionAtLeast(28) ? package.LongVersionCode : package.VersionCode;
#pragma warning restore CS0618
            return new(game.DisplayName, game.PackageName, package.VersionName ?? game.Version, build, paths);
        }
        catch (PackageManager.NameNotFoundException ex)
        {
            throw new IOException("所选 Android 游戏已卸载。请刷新版本列表。", ex);
        }
    }

    private static Task<AndroidGameAssemblyStorePreflight> InspectGameAsync(InstalledGame game, string abi,
        CancellationToken token) => Task.Run(() =>
            AndroidGameAssemblyStoreInspector.InspectInstalledArchives(game.ApkPaths, abi, token), token);

    private static string FormatReport(InstalledGame game, AndroidGameAssemblyStorePreflight report)
    {
        var missing = new List<string>();
        if (!report.HasMatchingAbi) missing.Add(report.Abi + " 分包");
        if (!report.HasGameAssembly) missing.Add("游戏主程序集");
        if (!report.HasGameDataAssembly) missing.Add("GameData");
        if (!report.HasMonoGameAssembly) missing.Add("MonoGame");
        if (!report.HasContentAssets) missing.Add("Content 资源");
        var assemblies = report.Layout switch
        {
            AndroidGameAssemblyLayout.AssemblyStoreV2 => "AssemblyStore v2",
            AndroidGameAssemblyLayout.AssemblyStoreV3 => "AssemblyStore v3",
            _ => report.Layout.ToString()
        };
        var result = missing.Count == 0 ? "已找到游戏、GameData、MonoGame 和 Content。"
            : "未找到 " + string.Join("、", missing) + "。";
        return $"{game.DisplayName} {game.Version}（构建 {game.BuildCode}），扫描 {game.ApkPaths.Length} 个 APK。" +
            $"\n{report.Abi} · {assemblies}。{result}";
    }

    private sealed record InstalledGame(string DisplayName, string PackageName, string Version, long BuildCode,
        string[] ApkPaths);
}
