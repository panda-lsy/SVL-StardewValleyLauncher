using System.Diagnostics;
using System.IO.Compression;
using SVL.Core.Platform.Abstractions;

namespace SVL.Core.Platform.Services;

/// <summary>
/// SMAPI 安装服务实现。从 zip 包安装 SMAPI 到隔离实例目录。
/// SMAPI 4.x 安装包结构: "SMAPI x.x.x installer/internal/&lt;platform&gt;/install.dat"
/// install.dat 本质是 zip 文件（.dat 扩展名仅为避免用户混淆），解压后含 StardewModdingAPI.exe 等运行时文件。
/// 本服务采用手动安装方式（解压 install.dat + 复制文件 + 复制 deps.json），不运行交互式 installer。
/// 参考 SMAPI 官方 README 的 Manual install 说明。
/// </summary>
public sealed class SmapiInstallService : ISmapiInstallService
{
    private readonly Func<bool> _isAndroid;

    public SmapiInstallService() : this(OperatingSystem.IsAndroid) { }

    internal SmapiInstallService(Func<bool> isAndroid) => _isAndroid = isAndroid ?? throw new ArgumentNullException(nameof(isAndroid));

    public async Task<SmapiInstallResult> InstallFromZipAsync(
        string zipFilePath,
        string gameBasePath,
        string instanceName,
        CancellationToken cancellationToken = default,
        Action<string>? logger = null,
        Func<string, string, CancellationToken, Task>? zipExtractor = null,
        bool updateExisting = false)
    {
        // Android 不属于 SMAPI 桌面安装包的 Linux 目标平台；在自有兼容宿主
        // 就绪前不得复制 Linux 运行时或清理已有版本目录。
        if (_isAndroid())
        {
            return SmapiInstallResult.Failed("Android 的 SMAPI 运行宿主尚未完成，不能安装桌面版 SMAPI。");
        }

        if (string.IsNullOrWhiteSpace(zipFilePath) || !File.Exists(zipFilePath))
        {
            return SmapiInstallResult.Failed("SMAPI 压缩包不存在");
        }

        if (string.IsNullOrWhiteSpace(gameBasePath) || !Directory.Exists(gameBasePath))
        {
            return SmapiInstallResult.Failed("游戏基础路径无效");
        }

        var safeInstanceName = SanitizeFolderName(instanceName);
        if (string.IsNullOrWhiteSpace(safeInstanceName))
        {
            return SmapiInstallResult.Failed("实例名称无效");
        }

        var versionRoot = Path.Combine(gameBasePath, "versions", safeInstanceName);
        var isUpdate = false;
        if (Directory.Exists(versionRoot))
        {
            if (!updateExisting)
            {
                return SmapiInstallResult.Failed($"实例已存在: {safeInstanceName}");
            }

            isUpdate = true;
        }

        // 新装直接安装到版本文件夹，不再嵌套 /game/ 子目录；
        // 更新旧架构创建的实例（versions/<name>/game 布局）时沿用其原有运行时目录，避免用户 Mods 位置漂移
        var legacyRuntimePath = Path.Combine(versionRoot, "game");
        var runtimePath = isUpdate && IsValidGamePath(legacyRuntimePath)
            ? legacyRuntimePath
            : versionRoot;

        var tempRoot = Path.Combine(
            Path.GetTempPath(),
            "svl-smapi-install",
            Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(versionRoot);
            Directory.CreateDirectory(tempRoot);

            logger?.Invoke($"开始{(isUpdate ? "更新" : "安装")} SMAPI: zip={Path.GetFileName(zipFilePath)}, base={gameBasePath}, instance={safeInstanceName}");

            if (isUpdate)
            {
                // 更新模式：清空旧运行时文件，保留用户 Mods 与启动器元数据（.svl-*），
                // 参考旧架构 SmapiDownloadTask.CleanupVersionDirectoryForUpdate
                logger?.Invoke($"更新模式：清理旧版本目录（保留用户 Mods）: {runtimePath}");
                await Task.Run(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    CleanupRuntimeDirectoryForUpdate(runtimePath, logger);
                }, cancellationToken);
            }

            // 步 1: 复制基础游戏文件到版本目录
            logger?.Invoke("步 1/8: 开始复制基础游戏文件...");
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                CopyBaseGame(gameBasePath, runtimePath, cancellationToken, logger);
            }, cancellationToken);
            logger?.Invoke("步 1/8: 基础游戏文件复制完成");

            // 步 2: 解压 SMAPI 安装包到临时目录
            logger?.Invoke("步 2/8: 解压 SMAPI 安装包...");
            var extractPath = Path.Combine(tempRoot, "extract");
            Directory.CreateDirectory(extractPath);

            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (zipExtractor != null)
                {
                    zipExtractor(zipFilePath, extractPath, cancellationToken).GetAwaiter().GetResult();
                }
                else
                {
                    ZipFile.ExtractToDirectory(zipFilePath, extractPath, true);
                }
            }, cancellationToken);
            logger?.Invoke("步 2/8: 解压完成");

            // 步 3: 定位 install.dat（位于 internal/<platform>/ 目录）
            // 兼容 "double-zipped" 官方安装包：外层 zip 可能只包含一个嵌套的安装包 zip
            //（如 SMAPI-4.5.2-installer-double-zipped.zip 内只有 SMAPI-4.5.2-installer.zip），
            // 需要先把嵌套 zip 解包出来才能找到 install.dat。
            var installDatPath = FindInstallDat(extractPath);
            if (installDatPath == null)
            {
                logger?.Invoke("步 3/8: 未直接找到 install.dat，尝试解包嵌套安装包...");
                var unwrapped = await Task.Run(
                    () => TryUnwrapNestedInstallerZip(extractPath, cancellationToken),
                    cancellationToken);
                if (unwrapped)
                {
                    installDatPath = FindInstallDat(extractPath);
                    logger?.Invoke(installDatPath != null
                        ? $"步 3/8: 已解包嵌套安装包并定位 install.dat: {Path.GetRelativePath(extractPath, installDatPath)}"
                        : "步 3/8: 已解包嵌套安装包，但仍未找到 install.dat");
                }
            }

            if (installDatPath == null)
            {
                logger?.Invoke("步 3/8: 未找到 install.dat");
                // 更新模式下不回滚删除（目录中仍有基础游戏文件与用户 Mods），仅新装时清理避免残留"实例已存在"
                if (!isUpdate)
                {
                    CleanupVersionDirectory(versionRoot, logger);
                }
                return SmapiInstallResult.Failed("未找到 install.dat，请确认下载的是 SMAPI 官方安装包");
            }
            logger?.Invoke($"步 3/8: 定位 install.dat: {Path.GetRelativePath(extractPath, installDatPath)}");

            // 步 4: 解压 install.dat 到临时目录，再复制到游戏目录
            logger?.Invoke("步 4/8: 解压 install.dat...");
            var payloadPath = Path.Combine(tempRoot, "payload");
            Directory.CreateDirectory(payloadPath);

            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                // install.dat 是 zip 格式，优先使用自定义解压器（支持 Deflate64 等）
                if (zipExtractor != null)
                {
                    zipExtractor(installDatPath, payloadPath, cancellationToken).GetAwaiter().GetResult();
                }
                else
                {
                    ZipFile.ExtractToDirectory(installDatPath, payloadPath, true);
                }
            }, cancellationToken);
            logger?.Invoke("步 4/8: 解压完成");

            // 步 5: 复制 payload 文件到游戏目录（覆盖同名文件）
            logger?.Invoke("步 5/8: 复制 SMAPI 运行时文件到游戏目录...");
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                CopyDirectory(payloadPath, runtimePath, overwrite: true, cancellationToken, logger);
            }, cancellationToken);
            logger?.Invoke("步 5/8: 复制完成");

            // 步 6: 复制 Stardew Valley.deps.json → StardewModdingAPI.deps.json（SMAPI 运行需要）
            var gameDepsJson = Path.Combine(runtimePath, "Stardew Valley.deps.json");
            var smapiDepsJson = Path.Combine(runtimePath, "StardewModdingAPI.deps.json");
            if (File.Exists(gameDepsJson) && !File.Exists(smapiDepsJson))
            {
                File.Copy(gameDepsJson, smapiDepsJson, true);
                logger?.Invoke("步 6/8: 已复制 StardewModdingAPI.deps.json");
            }
            else
            {
                logger?.Invoke("步 6/8: deps.json 已存在或游戏 deps.json 缺失，跳过");
            }

            // 步 7: 确保 Mods 目录存在
            Directory.CreateDirectory(Path.Combine(runtimePath, "Mods"));
            logger?.Invoke("步 7/8: Mods 目录已就绪");

            // 步 8: 验证 SMAPI 标记文件
            if (!HasSmapiMarkers(runtimePath))
            {
                logger?.Invoke("步 8/8: 验证失败 - 未检测到 SMAPI 标记文件");
                if (!isUpdate)
                {
                    CleanupVersionDirectory(versionRoot, logger);
                }
                return SmapiInstallResult.Failed("安装后未检测到 SMAPI 可执行文件，请确认安装包与系统平台匹配");
            }
            logger?.Invoke("步 8/8: 验证通过 - 检测到 StardewModdingAPI.exe");

            logger?.Invoke($"SMAPI 安装成功: {runtimePath}");
            return SmapiInstallResult.Success(runtimePath, versionRoot);
        }
        catch (OperationCanceledException)
        {
            if (isUpdate)
            {
                logger?.Invoke("SMAPI 更新已取消，保留实例目录（用户 Mods 未受影响，可重新安装恢复运行时）");
                return SmapiInstallResult.Cancelled("SMAPI 更新已取消，实例目录已保留，请重新安装以恢复完整运行时");
            }

            logger?.Invoke("SMAPI 安装已取消，清理实例目录");
            CleanupVersionDirectory(versionRoot, logger);
            return SmapiInstallResult.Cancelled("SMAPI 安装已取消");
        }
        catch (Exception ex)
        {
            if (isUpdate)
            {
                logger?.Invoke($"SMAPI 更新异常: {ex.Message}（保留实例目录，用户 Mods 未受影响）");
                return SmapiInstallResult.Failed($"SMAPI 更新失败: {ex.Message}，实例目录已保留，请重新安装以恢复完整运行时");
            }

            logger?.Invoke($"SMAPI 安装异常: {ex.Message}");
            CleanupVersionDirectory(versionRoot, logger);
            return SmapiInstallResult.Failed($"SMAPI 安装失败: {ex.Message}");
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    /// <summary>
    /// 查找解压目录中的 install.dat。
    /// SMAPI 4.x 安装包结构: "SMAPI x.x.x installer/internal/&lt;platform&gt;/install.dat"
    /// 优先按当前平台查找，回退到任意平台的 install.dat。
    /// </summary>
    private static string? FindInstallDat(string extractPath)
    {
        var platformDir = OperatingSystem.IsWindows() ? "windows"
            : OperatingSystem.IsMacOS() ? "macOS"
            : "linux";

        // 优先查找 internal/<platform>/install.dat
        var installDat = Directory.EnumerateFiles(extractPath, "install.dat", SearchOption.AllDirectories)
            .FirstOrDefault(p => p.IndexOf(platformDir, StringComparison.OrdinalIgnoreCase) >= 0);

        if (!string.IsNullOrWhiteSpace(installDat) && File.Exists(installDat))
        {
            return installDat;
        }

        // 回退：任意平台的 install.dat
        installDat = Directory.EnumerateFiles(extractPath, "install.dat", SearchOption.AllDirectories)
            .FirstOrDefault();

        return !string.IsNullOrWhiteSpace(installDat) && File.Exists(installDat) ? installDat : null;
    }

    /// <summary>
    /// 处理 "double-zipped" 的 SMAPI 安装包：外层 zip 只含一个嵌套的安装包 zip 时，
    /// 逐个把嵌套 zip 就地解包到 extractPath（FindInstallDat 按 AllDirectories 递归查找，
    /// 因此子目录结构也无需展平），直到找到 install.dat 或没有更多可解包的 zip。
    /// </summary>
    private static bool TryUnwrapNestedInstallerZip(string extractPath, CancellationToken cancellationToken)
    {
        // 最多解包若干层，避免恶意/损坏包导致无限循环
        const int maxDepth = 4;
        for (var depth = 0; depth < maxDepth; depth++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (Directory.EnumerateFiles(extractPath, "install.dat", SearchOption.AllDirectories).Any())
            {
                return true;
            }

            var nestedZip = Directory.EnumerateFiles(extractPath, "*.zip", SearchOption.AllDirectories)
                .FirstOrDefault();
            if (string.IsNullOrWhiteSpace(nestedZip))
            {
                return false;
            }

            try
            {
                ZipFile.ExtractToDirectory(nestedZip, extractPath, true);
                TryDeleteFile(nestedZip);
            }
            catch
            {
                // 单个 zip 解包失败则停止，交由上层报告"未找到 install.dat"
                return false;
            }
        }

        return Directory.EnumerateFiles(extractPath, "install.dat", SearchOption.AllDirectories).Any();
    }

    /// <summary>
    /// 更新模式清理：把旧运行时文件整体移入回收站，保留用户数据。
    /// 参考旧架构 SmapiDownloadTask.CleanupVersionDirectoryForUpdate：
    /// - Mods 目录整体保留，仅移走 SMAPI 附带模组（ConsoleCommands/SaveBackup），安装时会随新版本重新写入
    /// - .svl-* 前缀文件为启动器元数据（如自定义实例图标 .svl-instance-icon.*），保留
    /// - junction/symlink 子目录（如旧架构的 Content 连接）只移除链接本身，避免跟随连接误删源目录
    /// 先把待替换条目移入同卷暂存目录，再整体移入回收站；若回收站失败，会回滚暂存并中止更新。
    /// </summary>
    internal static void CleanupRuntimeDirectoryForUpdate(
        string runtimePath,
        Action<string>? logger,
        Func<string, (bool Success, string Message)>? moveToRecycleBin = null)
    {
        if (string.IsNullOrWhiteSpace(runtimePath) || !Directory.Exists(runtimePath))
        {
            return;
        }

        runtimePath = Path.GetFullPath(runtimePath);
        moveToRecycleBin ??= TryMoveToRecycleBinWithMessage;
        var modsPath = Path.Combine(runtimePath, "Mods");
        var entriesToStage = new List<string>();
        var linkedDirectories = new List<DirectoryInfo>();
        if (Directory.Exists(modsPath) && !IsJunctionOrSymlink(modsPath))
        {
            foreach (var bundledMod in new[] { "ConsoleCommands", "SaveBackup" })
            {
                var bundledPath = Path.Combine(modsPath, bundledMod);
                if (Directory.Exists(bundledPath))
                {
                    if (IsJunctionOrSymlink(bundledPath))
                    {
                        linkedDirectories.Add(new DirectoryInfo(bundledPath));
                    }
                    else
                    {
                        entriesToStage.Add(bundledPath);
                    }
                }
            }
        }

        var dirInfo = new DirectoryInfo(runtimePath);
        foreach (var file in dirInfo.GetFiles())
        {
            if (file.Name.StartsWith(".svl-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            entriesToStage.Add(file.FullName);
        }

        foreach (var dir in dirInfo.GetDirectories())
        {
            if (dir.Name.Equals("Mods", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (IsJunctionOrSymlink(dir.FullName))
            {
                linkedDirectories.Add(dir);
            }
            else
            {
                entriesToStage.Add(dir.FullName);
            }
        }

        // SMAPI 旧布局可能把 Content/game 目录链接到 Base 游戏目录。
        // 这里只拆除链接对象，不会递归触碰链接目标。
        foreach (var linkedDirectory in linkedDirectories)
        {
            try
            {
                RemoveJunction(linkedDirectory.FullName);
                logger?.Invoke($"  已移除旧运行时目录链接（目标内容保留）: {linkedDirectory.Name}");
            }
            catch (Exception ex)
            {
                logger?.Invoke($"  移除旧运行时目录链接失败: {linkedDirectory.Name} ({ex.Message})");
            }
        }

        if (entriesToStage.Count == 0)
        {
            logger?.Invoke("  没有需要回收的旧运行时文件（用户 Mods 与 SVL 元数据已保留）");
            return;
        }

        var parentPath = Directory.GetParent(runtimePath)?.FullName
            ?? throw new IOException($"无法为 SMAPI 更新暂存目录解析父路径: {runtimePath}");
        var stagingRoot = Path.Combine(parentPath, $".svl-smapi-update-{Guid.NewGuid():N}");
        var stagedEntries = new List<(string OriginalPath, string StagedPath, bool IsDirectory)>();

        try
        {
            Directory.CreateDirectory(stagingRoot);
            foreach (var sourcePath in entriesToStage)
            {
                if (!File.Exists(sourcePath) && !Directory.Exists(sourcePath))
                {
                    continue;
                }

                var relativePath = Path.GetRelativePath(runtimePath, sourcePath);
                var stagedPath = Path.Combine(stagingRoot, relativePath);
                var stagedParent = Path.GetDirectoryName(stagedPath);
                if (!string.IsNullOrWhiteSpace(stagedParent))
                {
                    Directory.CreateDirectory(stagedParent);
                }

                var isDirectory = Directory.Exists(sourcePath);
                if (isDirectory)
                {
                    Directory.Move(sourcePath, stagedPath);
                }
                else
                {
                    File.Move(sourcePath, stagedPath);
                }

                stagedEntries.Add((sourcePath, stagedPath, isDirectory));
            }
        }
        catch (Exception ex)
        {
            var restoreErrors = RestoreStagedRuntimeEntries(stagedEntries, stagingRoot);
            var restoreSummary = restoreErrors.Count == 0
                ? "已恢复暂存条目"
                : $"部分条目仍保留在暂存目录 {stagingRoot}: {string.Join("; ", restoreErrors)}";
            throw new IOException($"SMAPI 更新前暂存旧运行时文件失败，已中止更新；{restoreSummary}。", ex);
        }

        if (stagedEntries.Count == 0)
        {
            if (Directory.Exists(stagingRoot))
            {
                Directory.Delete(stagingRoot, recursive: true);
            }

            return;
        }

        (bool Success, string Message) recycleResult;
        try
        {
            recycleResult = moveToRecycleBin(stagingRoot);
        }
        catch (Exception ex)
        {
            recycleResult = (false, ex.Message);
        }

        var stagingStillExists = Directory.Exists(stagingRoot) || File.Exists(stagingRoot);
        if (recycleResult.Success && !stagingStillExists)
        {
            logger?.Invoke("  旧 SMAPI 运行时文件已整体移入回收站（用户 Mods 与 SVL 元数据已保留）");
            return;
        }

        if (!stagingStillExists)
        {
            throw new IOException(
                $"回收站操作报告失败，但旧运行时暂存目录已消失；请检查系统回收站/应用回收目录后再继续更新。原因：{recycleResult.Message}");
        }

        var rollbackErrors = RestoreStagedRuntimeEntries(stagedEntries, stagingRoot);
        if (rollbackErrors.Count == 0)
        {
            throw new IOException($"无法将旧 SMAPI 运行时文件移入回收站，已恢复原文件并中止更新：{recycleResult.Message}");
        }

        throw new IOException(
            $"无法将旧 SMAPI 运行时文件移入回收站，且部分回滚失败；剩余文件保留在 {stagingRoot}。原因：{recycleResult.Message}；回滚错误：{string.Join("; ", rollbackErrors)}");
    }

    private static (bool Success, string Message) TryMoveToRecycleBinWithMessage(string path)
    {
        var success = RecycleBinService.TryMoveToRecycleBin(path, out var message);
        return (success, message);
    }

    private static List<string> RestoreStagedRuntimeEntries(
        IReadOnlyList<(string OriginalPath, string StagedPath, bool IsDirectory)> stagedEntries,
        string stagingRoot)
    {
        var errors = new List<string>();
        for (var index = stagedEntries.Count - 1; index >= 0; index--)
        {
            var entry = stagedEntries[index];
            if (!File.Exists(entry.StagedPath) && !Directory.Exists(entry.StagedPath))
            {
                continue;
            }

            try
            {
                if (File.Exists(entry.OriginalPath) || Directory.Exists(entry.OriginalPath))
                {
                    throw new IOException($"原路径已重新出现: {entry.OriginalPath}");
                }

                var originalParent = Path.GetDirectoryName(entry.OriginalPath);
                if (!string.IsNullOrWhiteSpace(originalParent))
                {
                    Directory.CreateDirectory(originalParent);
                }

                if (entry.IsDirectory)
                {
                    Directory.Move(entry.StagedPath, entry.OriginalPath);
                }
                else
                {
                    File.Move(entry.StagedPath, entry.OriginalPath);
                }
            }
            catch (Exception ex)
            {
                errors.Add($"{entry.OriginalPath}: {ex.Message}");
            }
        }

        if (errors.Count == 0 && Directory.Exists(stagingRoot))
        {
            try
            {
                Directory.Delete(stagingRoot, recursive: true);
            }
            catch (Exception ex)
            {
                errors.Add($"清理空暂存目录失败 {stagingRoot}: {ex.Message}");
            }
        }

        return errors;
    }

    /// <summary>
    /// 清理已创建的版本目录（安装失败/取消时调用），避免重试时报"实例已存在"。
    /// 参考旧架构 SmapiDownloadTask.CleanupVersionDirectory：
    /// 先处理 Content 目录连接（junction），避免 Directory.Delete 跟随连接误删源目录。
    /// </summary>
    internal static bool CleanupVersionDirectory(
        string versionRoot,
        Action<string>? logger = null,
        Func<string, (bool Success, string Message)>? moveToRecycleBin = null)
    {
        if (string.IsNullOrWhiteSpace(versionRoot) || !Directory.Exists(versionRoot))
        {
            return true;
        }

        try
        {
            // 检查 game/Content 是否为 junction/symlink，若是则用 rmdir 移除（不跟随）
            foreach (var contentPath in new[]
                     {
                         Path.Combine(versionRoot, "Content"),
                         Path.Combine(versionRoot, "game", "Content")
                     })
            {
                if (Directory.Exists(contentPath) && IsJunctionOrSymlink(contentPath))
                {
                    RemoveJunction(contentPath);
                }
            }

            moveToRecycleBin ??= TryMoveToRecycleBinWithMessage;
            var recycleResult = moveToRecycleBin(versionRoot);
            var stillExists = Directory.Exists(versionRoot) || File.Exists(versionRoot);
            if (recycleResult.Success && !stillExists)
            {
                logger?.Invoke($"已将失败/取消的 SMAPI 版本目录移入回收站: {versionRoot}");
                return true;
            }

            // 回收站失败时保留目录，不能回退为 Directory.Delete；这样重试时虽然
            // 仍会看到实例已存在，但用户可以从原目录手动处理，避免失败清理丢数据。
            logger?.Invoke(
                $"无法将失败/取消的 SMAPI 版本目录移入回收站，已保留原路径: {versionRoot}。原因：{recycleResult.Message}");
            return false;
        }
        catch (Exception ex)
        {
            // 清理失败不抛异常，避免覆盖原始安装错误；但必须保留目录。
            logger?.Invoke($"清理失败/取消的 SMAPI 版本目录失败，已保留原路径: {versionRoot}。原因：{ex.Message}");
            return false;
        }
    }

    /// <summary>判断路径是否为 junction 或 symbolic link。</summary>
    private static bool IsJunctionOrSymlink(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsValidGamePath(string path)
    {
        if (!Directory.Exists(path))
        {
            return false;
        }

        var markers = new[]
        {
            "Stardew Valley.dll",
            "Stardew Valley.deps.json",
            "Stardew Valley.exe",
            "StardewValley.exe",
            "StardewValley",
            "Stardew Valley",
            "Stardew Valley.app"
        };

        return markers.Any(marker =>
            File.Exists(Path.Combine(path, marker)) ||
            Directory.Exists(Path.Combine(path, marker)));
    }

    /// <summary>移除 junction/symlink 目录（不跟随目标，仅删除链接本身）。</summary>
    private static void RemoveJunction(string junctionPath)
    {
        try
        {
            // 使用 cmd /c rmdir 移除 junction（不会删除 junction 指向的实际内容）
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c rmdir \"{junctionPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var process = Process.Start(psi);
            if (process != null)
            {
                process.StandardOutput.ReadToEnd();
                process.StandardError.ReadToEnd();
                process.WaitForExit(5000);
            }
        }
        catch
        {
            // best-effort
        }
    }

    private static void CopyBaseGame(string sourcePath, string targetPath, CancellationToken cancellationToken, Action<string>? logger = null)
    {
        Directory.CreateDirectory(targetPath);

        // 策略（参考旧架构 InstanceIsolationService.InitializeIsolationDirectories）：
        // - Content 目录：创建 Junction（目录连接）指向源 Content，所有实例共享同一份游戏资源
        //   Junction 不需要管理员权限，同卷内可用；失败回退到复制
        // - 其他文件：直接 File.Copy（不再使用硬链接，避免日志误报"硬链接成功"但实际未生效的问题）
        var sourceContentPath = Path.Combine(sourcePath, "Content");
        var targetContentPath = Path.Combine(targetPath, "Content");
        var contentJunctionCreated = false;

        if (Directory.Exists(sourceContentPath) && !Directory.Exists(targetContentPath))
        {
            contentJunctionCreated = TryCreateDirectoryJunction(sourceContentPath, targetContentPath, logger);
            // Junction 失败时回退到复制 Content 目录（保证功能可用，只是占用更多磁盘空间）
        }

        // 统计需要复制的文件：Junction 成功时排除 Content（已链接），失败时包含 Content（回退复制）
        var skipContent = contentJunctionCreated;
        var allFiles = Directory.EnumerateFiles(sourcePath, "*", SearchOption.AllDirectories)
            .Where(f =>
            {
                var relative = Path.GetRelativePath(sourcePath, f);
                return !ShouldSkipRelativePath(relative) && !ContainsReservedDeviceName(relative) && (!skipContent || !IsUnderContentDirectory(relative));
            })
            .ToList();
        var totalFiles = allFiles.Count;
        var copied = 0;
        logger?.Invoke($"  CopyBaseGame: 共 {totalFiles} 个文件待复制{(contentJunctionCreated ? "（Content 已 Junction 链接）" : "")}");

        // 创建非 Content 的子目录结构（Junction 成功时跳过 Content 子目录）
        foreach (var directory in Directory.EnumerateDirectories(sourcePath, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(sourcePath, directory);
            if (ShouldSkipRelativePath(relative) || ContainsReservedDeviceName(relative))
            {
                continue;
            }
            if (skipContent && IsUnderContentDirectory(relative))
            {
                continue;
            }
            Directory.CreateDirectory(Path.Combine(targetPath, relative));
        }

        foreach (var file in allFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(sourcePath, file);
            var destination = Path.Combine(targetPath, relative);
            var parent = Path.GetDirectoryName(destination);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                Directory.CreateDirectory(parent);
            }
            File.Copy(file, destination, true);
            copied++;

            if (logger != null && (copied % 200 == 0 || copied == totalFiles))
            {
                logger?.Invoke($"  CopyBaseGame 进度: {copied}/{totalFiles} 文件");
            }
        }

        logger?.Invoke($"  CopyBaseGame 完成: 复制={copied} 文件, Content={(contentJunctionCreated ? "Junction 链接" : "未处理")}");
    }

    /// <summary>判断相对路径是否位于 Content 目录下（Content 本身或其子目录内的文件）。</summary>
    private static bool IsUnderContentDirectory(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }
        var firstSegment = relativePath
            .Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault() ?? string.Empty;
        return string.Equals(firstSegment, "Content", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 创建目录 Junction（mklink /J），不需要管理员权限，同卷内可用。
    /// 参考旧架构 InstanceIsolationService：Junction 比 SymbolicLink 更可靠（不需要管理员权限）。
    /// 失败时返回 false，由调用方回退到复制。
    /// </summary>
    private static bool TryCreateDirectoryJunction(string sourcePath, string targetPath, Action<string>? logger)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                // 非 Windows 平台不支持 Junction，回退到复制
                return false;
            }

            if (!Directory.Exists(sourcePath))
            {
                logger?.Invoke($"  Junction 跳过: 源 Content 不存在, source={sourcePath}");
                return false;
            }

            // 使用 cmd /c mklink /J 创建目录 Junction
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{targetPath}\" \"{sourcePath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var process = Process.Start(psi);
            if (process == null)
            {
                logger?.Invoke("  Junction 失败: 无法启动 cmd.exe");
                return false;
            }
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit(5000);

            if (process.ExitCode != 0)
            {
                logger?.Invoke($"  Junction 失败: exitCode={process.ExitCode}, stderr={stderr.Trim()}");
                return false;
            }

            if (!Directory.Exists(targetPath))
            {
                logger?.Invoke("  Junction 失败: mklink 返回成功但目标目录不存在");
                return false;
            }

            logger?.Invoke($"  Junction 成功: {targetPath} -> {sourcePath}");
            return true;
        }
        catch (Exception ex)
        {
            logger?.Invoke($"  Junction 异常: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 尝试创建硬链接（已废弃，保留供未来按需启用）。
    /// 当前策略改为 Content 目录用 Junction，其他文件用 File.Copy，不再对单个文件创建硬链接。
    /// </summary>
    private static bool TryCreateHardLink(string sourcePath, string destinationPath, Action<string>? logger, ref int errorLoggedCount)
    {
        return false;
    }

    private static bool ShouldSkipRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) ||
            string.Equals(relativePath, ".", StringComparison.Ordinal))
        {
            return false;
        }

        var separators = new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
        var firstSegment = relativePath
            .Split(separators, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(firstSegment))
        {
            return false;
        }

        return string.Equals(firstSegment, "versions", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(firstSegment, ".git", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(firstSegment, "Mods", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasSmapiMarkers(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return false;
        }

        var markers = new[]
        {
            "StardewModdingAPI.exe",
            "StardewModdingAPI",
            "StardewModdingAPI.dll"
        };

        return markers.Any(marker => File.Exists(Path.Combine(path, marker)));
    }

    private static void CopyDirectory(string sourceDir, string targetDir, bool overwrite, CancellationToken cancellationToken, Action<string>? logger = null)
    {
        Directory.CreateDirectory(targetDir);

        var allFiles = Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories)
            .Where(f => !ContainsReservedDeviceName(Path.GetRelativePath(sourceDir, f)))
            .ToList();
        var totalFiles = allFiles.Count;
        var copied = 0;
        logger?.Invoke($"  CopyDirectory: 共 {totalFiles} 个文件待复制");

        foreach (var directory in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(sourceDir, directory);
            if (ContainsReservedDeviceName(relative))
            {
                continue;
            }
            Directory.CreateDirectory(Path.Combine(targetDir, relative));
        }

        foreach (var file in allFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(sourceDir, file);
            var targetFile = Path.Combine(targetDir, relative);
            var parent = Path.GetDirectoryName(targetFile);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                Directory.CreateDirectory(parent);
            }

            File.Copy(file, targetFile, overwrite);
            copied++;

            if (logger != null && (copied % 100 == 0 || copied == totalFiles))
            {
                logger?.Invoke($"  CopyDirectory 进度: {copied}/{totalFiles} 文件");
            }
        }
    }

    /// <summary>
    /// 检查相对路径中是否包含 Windows 保留设备名（nul/con/aux/prn/com1-9/lpt1-9）。
    /// 这些名称在 Windows 上被解释为设备而非文件，访问会抛出"参数错误"。
    /// </summary>
    private static bool ContainsReservedDeviceName(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        var separators = new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
        var segments = relativePath.Split(separators, StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            var name = segment;
            // 去除扩展名（nul.txt 也会被 Windows 解释为 nul 设备）
            var dotIndex = name.IndexOf('.');
            if (dotIndex >= 0)
            {
                name = name[..dotIndex];
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (IsReservedDeviceName(name))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsReservedDeviceName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var upper = name.ToUpperInvariant();
        return upper switch
        {
            "CON" or "PRN" or "AUX" or "NUL" => true,
            _ when upper.Length == 4 && (upper.StartsWith("COM") || upper.StartsWith("LPT"))
                   && int.TryParse(upper[3..], out var n) && n >= 1 && n <= 9 => true,
            _ => false
        };
    }

    private static string SanitizeFolderName(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return string.Empty;
        }

        var cleaned = string.Concat(rawName.Trim().Split(GetWindowsInvalidFileNameChars()));
        cleaned = cleaned.Trim().Trim('.');
        return string.IsNullOrWhiteSpace(cleaned) || ContainsReservedDeviceName(cleaned)
            ? string.Empty
            : cleaned;
    }

    private static char[] GetWindowsInvalidFileNameChars()
    {
        return Path.GetInvalidFileNameChars()
            .Concat(new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*' })
            .Distinct()
            .ToArray();
    }

    private static void TryDeleteDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, true);
        }
        catch
        {
            // Keep temp cleanup best-effort.
        }
    }

    private static void TryDeleteFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch
        {
            // Keep temp cleanup best-effort.
        }
    }
}
