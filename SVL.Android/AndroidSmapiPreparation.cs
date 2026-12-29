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
    private readonly SemaphoreSlim _prepareGate = new(1, 1);

    private static readonly FilePickerFileType SmapiZip = new("Android SMAPI ZIP")
    {
        Patterns = ["*.zip"],
        MimeTypes = ["application/zip", "application/x-zip-compressed", "application/octet-stream"]
    };

    public Task<string> ProbeNativeHostAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var activity = LauncherActivity.Current ?? throw new InvalidOperationException("启动器窗口不可用。");
        var target = TargetOf(FindGame());
        var intent = new global::Android.Content.Intent(activity, typeof(AndroidNativeHostProbeActivity));
        intent.PutExtra("svl.native.package", target.PackageName);
        intent.PutExtra("svl.native.build", target.BuildCode);
        intent.PutExtra("svl.native.fingerprint", target.ApkFingerprint);
        activity.StartActivity(intent);
        return Task.FromResult("已打开独立 A6 宿主诊断。仅测试 SVL 自有画面、触控和音频，不启动星露谷或 SMAPI。");
    }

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
            var inspected = await Task.Run(() =>
            {
                var prepared = AndroidSmapiRuntime.InspectInstalled(RuntimeRoot(game), game.ApkPaths, token);
                var dependencies = prepared is null ? null : AndroidSmapiHostDependencyAudit.Inspect(prepared.Directory, token);
                var host = AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetName())
                    .Where(name => name.Name is not null && name.Version is not null)
                    .Select(AndroidSmapiAssemblyReference.FromAssemblyName);
                var plan = dependencies is null ? null : AndroidSmapiHostResolutionPlan.Create(dependencies, report.AssemblyNames, host);
                string? next = null;
                if (prepared is not null && dependencies is not null)
                {
                    using var scratch = new NativeDependencyScratch();
                    var closure = AndroidSmapiApkDependencies.ExtractClosure(game.ApkPaths,
                        dependencies, scratch.Path, token);
                    // Inventory only the launcher's own installed APK set, not arbitrary packages.
                    using var hostInfo = global::Android.App.Application.Context.ApplicationInfo;
                    if (hostInfo is null || string.IsNullOrWhiteSpace(hostInfo.SourceDir))
                        throw new IOException("SVL 宿主 APK 不可用。");
                    var hostPaths = new[] { hostInfo.SourceDir }.Concat(hostInfo.SplitSourceDirs ?? [])
                        .Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.Ordinal).ToArray();
                    var hostPackage = AndroidGameAssemblyStoreInspector.InspectInstalledArchives(hostPaths, abi, token);
                    plan = AndroidSmapiHostResolutionPlan.Create(dependencies, report.AssemblyNames, host, closure.Audit,
                        hostPackage.AssemblyNames);
                    var inputs = new[] { System.IO.Path.Combine(prepared.Directory, "game", "StardewValley.dll"),
                        System.IO.Path.Combine(prepared.Directory, "game", "StardewValley.GameData.dll"),
                        System.IO.Path.Combine(prepared.Directory, "smapi", "StardewModdingAPI.dll") };
                    var framework = typeof(Microsoft.Xna.Framework.Game).Assembly;
                    var monoGame = AndroidNativeMonoGameAudit.Inspect(inputs, framework, token);
                    var signatures = AndroidMonoGameSignatureAudit.Inspect(inputs, framework, token);
                    string contentPatchReport;
                    try
                    {
                        var candidate = SvlAndroidNativeContentPatcher.Prepare(inputs[0], token);
                        contentPatchReport = $"A6 私有 Content/事件 IL 候选：基类/构造、LoadImpl、资源索引、3 个事件调用已验证；{candidate.Image.Length} bytes，SHA256 {candidate.CandidateSha256}，SDK 枚举元数据解析 {candidate.EnumResolutions} 次。仅内存预检，未加载。";
                    }
                    catch (Mono.Cecil.AssemblyResolutionException ex)
                    { contentPatchReport = "A6 私有 Content IL 候选缺少元数据：" + ex.AssemblyReference.FullName; }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException or ArgumentException or BadImageFormatException)
                    { contentPatchReport = "A6 私有 Content IL 候选未通过：" + ex.GetType().Name; }
                    using var content = new AndroidGameContentSource(game.ApkPaths, token);
                    using var manager = new SvlAndroidNativeContentManager(new Microsoft.Xna.Framework.GameServiceContainer(), content);
                    var audioReport = new List<string>();
                    foreach (var name in new[] { "XACT/wavebank.xwb", "XACT/wavebank_14.xwb", "XACT/music.xwb" })
                    {
                        try
                        {
                            var bank = AndroidNativeWaveBank.ReadIndex(content, name, token);
                            audioReport.Add($"{name}: {bank.Tracks.Count} 条音轨，{bank.AssetLength} bytes");
                        }
                        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
                        { audioReport.Add(name + ": 未通过索引预检 (" + ex.GetType().Name + ")"); }
                    }
                    next = closure.ToDiagnosticText() + "\n" + monoGame.ToDiagnosticText() +
                        "\n" + signatures.ToDiagnosticText() + "\n" + contentPatchReport +
                        "\nA6 APK ContentManager 资源流预检（Maps/Farm）："+ (manager.ProbeFarmMap() ? "通过" : "失败") +
                        $"。Content 共 {content.RawAssetCount} 项，其中非 XNB {content.NonXnbAssetCount} 项。未解码地图或启动图形设备。" +
                        "\nA6 Android XWB 有界索引预检（不加载完整波形库）：" + "\n" + string.Join("\n", audioReport);
                }
                return (prepared, dependencies, plan, next);
            }, token);
            VerifyUnchanged(game);
            summary += inspected.prepared is null ? "\n此游戏构建尚未准备运行文件，请导入 Android SMAPI ZIP。"
                : "\n" + FormatPrepared(inspected.prepared) + "\n已核对本机 APK 的 3 个游戏程序集。仅表示文件一致，不代表已获启动授权。\n" + inspected.dependencies!.ToDiagnosticText()
                    + "\n" + AndroidSmapiHostResolutionPlan.ToDiagnosticText(inspected.plan!)
                    + "\n" + inspected.next;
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
            return await PrepareStreamAsync(source, game, token);
        }
    }

    public async Task<AndroidSmapiTarget> GetDownloadTargetAsync(CancellationToken token)
    {
        var game = await Task.Run(FindGame, token);
        await ValidateGameAsync(game, token);
        VerifyUnchanged(game);
        return TargetOf(game);
    }

    public async Task<string> PrepareDownloadedAsync(string zipPath, AndroidSmapiTarget target, CancellationToken token)
    {
        var game = await Task.Run(FindGame, token);
        if (TargetOf(game) != target)
            throw new IOException("下载期间目标 Android 游戏或构建发生变化，请重新选择。");
        await ValidateGameAsync(game, token);
        VerifyUnchanged(game);
        await using var stream = File.OpenRead(zipPath);
        return await PrepareStreamAsync(stream, game, token);
    }

    private async Task ValidateGameAsync(InstalledGame game, CancellationToken token)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(28) || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            throw new NotSupportedException("需要 Android 9 或更新系统和 ARM64 进程。");
        var report = await InspectGameAsync(game, "arm64-v8a", token);
        if (!report.IsComplete || !report.HasSupportedStore)
            throw new InvalidDataException(FormatReport(game, report) + "\n需要完整的 Android 游戏分包。");
    }

    private async Task<string> PrepareStreamAsync(Stream source, InstalledGame game, CancellationToken token)
    {
        await _prepareGate.WaitAsync(token);
        try
        {
            VerifyUnchanged(game);
            var prepared = await Task.Run(() => AndroidSmapiRuntime.PrepareAsync(source, game.ApkPaths,
                RuntimeRoot(game), () => VerifyUnchanged(game), token), token);
            return $"{game.DisplayName} {game.Version}：{FormatPrepared(prepared)}\n尚未开放 SMAPI 启动，原版游戏不受影响。";
        }
        finally { _prepareGate.Release(); }
    }

    private static AndroidSmapiTarget TargetOf(InstalledGame game) => new(game.PackageName, game.BuildCode,
        game.DisplayName, game.Version, Fingerprint(game.ApkPaths));

    private static string Fingerprint(string[] paths) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(string.Join("\\0", paths))));

    internal static string[] ResolveVerifiedApkPaths(string? packageName, long build, string? fingerprint,
        CancellationToken token)
    {
        if (packageName is not ("com.chucklefish.stardewvalley" or "com.chucklefish.stardewvalleysamsung"))
            throw new InvalidDataException("无效的 Android 游戏包名。");
        var manager = global::Android.App.Application.Context.PackageManager
            ?? throw new IOException("Android 包管理服务暂不可用。");
        token.ThrowIfCancellationRequested();
        using var package = manager.GetPackageInfo(packageName, PackageInfoFlags.MetaData);
        using var info = package?.ApplicationInfo;
        if (package is null || info is null || string.IsNullOrWhiteSpace(info.SourceDir))
            throw new IOException("游戏 APK 不可用。");
#pragma warning disable CS0618
        var currentBuild = OperatingSystem.IsAndroidVersionAtLeast(28) ? package.LongVersionCode : package.VersionCode;
#pragma warning restore CS0618
        var paths = new[] { info.SourceDir }.Concat(info.SplitSourceDirs ?? [])
            .Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.Ordinal).ToArray();
        if (currentBuild != build || Fingerprint(paths) != fingerprint)
            throw new IOException("游戏构建已变化，请重新打开诊断。");
        return paths;
    }

    internal static AndroidGameContentSource OpenProbeContent(string? packageName, long build, string? fingerprint,
        CancellationToken token)
    {
        var source = new AndroidGameContentSource(ResolveVerifiedApkPaths(packageName, build, fingerprint, token), token);
        try { ResolveVerifiedApkPaths(packageName, build, fingerprint, token); return source; }
        catch { source.Dispose(); throw; }
    }

    internal static string RuntimeRoot(string packageName, long build) =>
        Path.Combine(global::Android.App.Application.Context.FilesDir?.AbsolutePath
            ?? throw new IOException("Android 应用存储暂不可用。"), "android-native", "smapi", packageName,
            build.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static string RuntimeRoot(InstalledGame game) => RuntimeRoot(game.PackageName, game.BuildCode);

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

    private sealed class NativeDependencyScratch : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("svl-native-deps-");
        public string Path => _directory.FullName;
        public void Dispose() => _directory.Delete(recursive: true);
    }

    private sealed record InstalledGame(string DisplayName, string PackageName, string Version, long BuildCode,
        string[] ApkPaths);
}
