using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SVL.Avalonia.Controls;
using SVL.Avalonia.Models;
using SVL.Avalonia.ViewModels;
using SVL.Core.Platform.Modpack;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Input;
using System.Threading.Tasks;

namespace SVL.Avalonia.Services;

public enum ModpackFailureDialogAction
{
    Close,
    Retry
}

public enum ConflictResolutionDialogAction
{
    Cancel,
    Replace
}

public sealed class DialogService
{
    /// <summary>Android 等单视图宿主的系统对话框桥接；桌面 Window 始终优先使用原对话框。</summary>
    public static IPlatformDialogBridge? PlatformDialogBridge { get; set; }

    private static Window? GetMainWindow()
    {
        if (global::Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            return desktop.MainWindow;
        }

        return null;
    }

    public Task<bool> ShowConfirmAsync(string title, string message) => ShowConfirmAsync(title, message, default);

    public async Task<bool> ShowConfirmAsync(string title, string message, System.Threading.CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var owner = GetMainWindow();
        if (owner is null)
            return PlatformDialogBridge is { } bridge
                ? await bridge.ShowConfirmAsync(title, message, token) : false;

        var dialog = new ConfirmDialog
        {
            DataContext = new ConfirmDialogModel { Title = title, Message = message }
        };
        using var registration = token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (dialog.IsVisible) dialog.Close(false);
        }));
        var result = await dialog.ShowDialog<bool>(owner);
        token.ThrowIfCancellationRequested();
        return result;
    }

    public async Task<ConflictResolutionDialogAction> ShowConflictResolutionDialogAsync(
        string title,
        string message,
        string incomingPath,
        string existingPath,
        string comparisonSummary,
        string openIncomingText = "打开备份文件夹",
        string openExistingText = "打开原有 Mod 文件夹",
        string replaceButtonText = "替换（先备份）")
    {
        var owner = GetMainWindow();
        if (owner == null)
        {
            if (PlatformDialogBridge is not { } bridge) return ConflictResolutionDialogAction.Cancel;
            var confirmed = await bridge.ShowConfirmAsync(title,
                $"{message}\n\n{comparisonSummary}\n\n待安装：{incomingPath}\n当前 Mod：{existingPath}\n\n替换前将先备份原有 Mod。");
            return confirmed ? ConflictResolutionDialogAction.Replace : ConflictResolutionDialogAction.Cancel;
        }

        var dialog = new ConflictResolutionDialog();
        var model = new ConflictResolutionDialogModel
        {
            Title = title,
            Message = message,
            ComparisonSummary = comparisonSummary,
            IncomingPath = incomingPath,
            ExistingPath = existingPath,
            IncomingPathText = $"备份/待安装来源：{incomingPath}",
            ExistingPathText = $"当前原有 Mod：{existingPath}",
            OpenIncomingText = openIncomingText,
            OpenExistingText = openExistingText,
            ReplaceButtonText = replaceButtonText
        };
        model.OpenIncomingCommand = new DelegateCommand(_ => TryOpenExternal(incomingPath));
        model.OpenExistingCommand = new DelegateCommand(_ => TryOpenExternal(existingPath));
        model.CancelCommand = new DelegateCommand(_ => dialog.Close(ConflictResolutionDialogAction.Cancel));
        model.ReplaceCommand = new DelegateCommand(_ => dialog.Close(ConflictResolutionDialogAction.Replace));
        // 命令在绑定建立前注入，避免普通 POCO 模型后续赋值没有触发
        // PropertyChanged，导致按钮显示但点击无效。
        dialog.DataContext = model;

        return await dialog.ShowDialog<ConflictResolutionDialogAction>(owner);
    }

    public async Task<string?> ShowInputAsync(string title, string message, string defaultValue = "")
    {
        var owner = GetMainWindow();
        if (owner is null)
            return PlatformDialogBridge is { } bridge
                ? await bridge.ShowInputAsync(title, message, defaultValue) : null;

        var dialog = new InputDialog
        {
            DataContext = new InputDialogModel { Title = title, Message = message, Value = defaultValue }
        };
        return await dialog.ShowDialog<string?>(owner);
    }

    public async Task ShowMessageAsync(string title, string message)
    {
        var owner = GetMainWindow();
        if (owner is null)
        {
            if (PlatformDialogBridge is { } bridge)
                await bridge.ShowMessageAsync(title, message);
            return;
        }

        var dialog = new SvlMessageBox
        {
            DataContext = new SvlMessageBoxModel { Title = title, Message = message }
        };
        await dialog.ShowDialog(owner);
    }

    public async Task<NexusLoginResult?> ShowNexusLoginAsync(
        string existingApiKey,
        string existingOAuthAccessToken,
        string existingOAuthRefreshToken,
        string existingUserName,
        string existingMembershipType,
        int existingUserId,
        NexusAuthService nexusAuthService,
        NexusOAuthService nexusOAuthService)
    {
        var owner = GetMainWindow();
        var bridge = owner is null ? PlatformDialogBridge : null;
        var model = new NexusLoginDialogViewModel(
            nexusAuthService, nexusOAuthService, existingApiKey,
            existingOAuthAccessToken, existingOAuthRefreshToken,
            existingUserName, existingMembershipType, existingUserId,
            bridge is null ? null : bridge.OpenBrowser);
        if (owner is null)
            return bridge is null ? null : await bridge.ShowNexusLoginAsync(model);

        var dialog = new NexusLoginDialog { DataContext = model };
        return await dialog.ShowDialog<NexusLoginResult?>(owner);
    }

    public async Task<UpdateDialogAction> ShowUpdateDialogAsync(
        Version currentVersion,
        LauncherReleaseInfo releaseInfo,
        string source,
        LauncherUpdateService? updateService = null,
        bool autoDownload = false)
    {
        var owner = GetMainWindow();
        if (owner is null)
        {
            if (PlatformDialogBridge is { } bridge)
                await bridge.ShowMessageAsync("发现新版本", "请通过 Android 安装包更新启动器。");
            return UpdateDialogAction.Later;
        }

        var dialog = new UpdateDialog(currentVersion, releaseInfo, source);

        // 注入更新服务以启用应用内下载
        if (updateService != null)
        {
            dialog.InitializeForDownload(updateService, autoDownload);
        }

        var result = await dialog.ShowDialog<UpdateDialogAction?>(owner);
        return result ?? UpdateDialogAction.Later;
    }

    public async Task<string?> ShowInstanceSelectionDialogAsync(
        IEnumerable<string> instances,
        string title = "选择实例",
        string? selectedInstance = null)
    {
        var owner = GetMainWindow();
        if (owner == null)
        {
            if (PlatformDialogBridge is not { } bridge) return null;
            var options = (instances ?? []).Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase).Select(x => (x, x)).ToArray();
            var selection = await bridge.ShowModInstallTargetDialogAsync(options, title, selectedInstance, null);
            return selection.Action == ModInstallTargetDialogAction.Confirm ? selection.SelectedPath : null;
        }

        var instanceList = (instances ?? [])
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var dialog = new InstanceSelectionDialog
        {
            Title = title,
            Instances = instanceList,
            SelectedInstance = string.IsNullOrWhiteSpace(selectedInstance)
                ? instanceList.FirstOrDefault()
                : selectedInstance
        };

        var host = CreateHostedDialogWindow(title, dialog);
        dialog.ConfirmCommand = new DelegateCommand(_ => host.Close(dialog.SelectedInstance));
        dialog.CancelCommand = new DelegateCommand(_ => host.Close(null));

        return await host.ShowDialog<string?>(owner);
    }

    /// <summary>
    /// 在主页没有选中版本时，为在线 Mod 安装提供 SMAPI 目标选择。
    /// 弹窗同时支持确定安装、另存为和取消，避免用户必须先离开 Mod 页面设置实例。
    /// </summary>
    public async Task<ModInstallTargetDialogResult> ShowModInstallTargetDialogAsync(
        IReadOnlyList<(string DisplayName, string TargetPath)> targets,
        string title = "没有选择游戏版本，请选择",
        string? selectedPath = null,
        string? message = null)
    {
        var owner = GetMainWindow();
        if (owner == null)
        {
            return PlatformDialogBridge is { } bridge
                ? await bridge.ShowModInstallTargetDialogAsync(targets ?? [], title, selectedPath, message)
                : new ModInstallTargetDialogResult(ModInstallTargetDialogAction.Cancel);
        }

        var targetList = (targets ?? [])
            .Where(target => !string.IsNullOrWhiteSpace(target.TargetPath))
            .Select(target => (
                DisplayName: string.IsNullOrWhiteSpace(target.DisplayName)
                    ? "SMAPI 版本"
                    : target.DisplayName.Trim(),
                TargetPath: target.TargetPath.Trim()))
            .ToList();

        var displayNames = targetList
            .Select(target => $"{target.DisplayName}\n{target.TargetPath}")
            .ToList();
        var selectedTargetIndex = targetList.FindIndex(target =>
            !string.IsNullOrWhiteSpace(selectedPath) &&
            string.Equals(target.TargetPath, selectedPath, StringComparison.OrdinalIgnoreCase));
        var dialog = new ModInstallTargetDialog
        {
            Title = title,
            Message = message ?? "请选择一个已有的 SMAPI/Base 版本后继续安装；已存在同名 Mod 时会直接更新。",
            TargetDisplayNames = displayNames,
            SelectedIndex = selectedTargetIndex >= 0
                ? selectedTargetIndex
                : targetList.Count > 0 ? 0 : -1,
            HasTargets = targetList.Count > 0,
            HasNoTargets = targetList.Count == 0
        };

        var host = CreateHostedDialogWindow(title, dialog);
        dialog.ConfirmCommand = new DelegateCommand(_ =>
        {
            var index = dialog.SelectedIndex;
            var selectedPath = index >= 0 && index < targetList.Count
                ? targetList[index].TargetPath
                : null;
            if (!string.IsNullOrWhiteSpace(selectedPath))
            {
                host.Close(new ModInstallTargetDialogResult(
                    ModInstallTargetDialogAction.Confirm,
                    selectedPath));
            }
        });
        dialog.SaveAsCommand = new DelegateCommand(_ =>
            host.Close(new ModInstallTargetDialogResult(ModInstallTargetDialogAction.SaveAs)));
        dialog.CancelCommand = new DelegateCommand(_ =>
            host.Close(new ModInstallTargetDialogResult(ModInstallTargetDialogAction.Cancel)));

        return await host.ShowDialog<ModInstallTargetDialogResult>(owner)
            ?? new ModInstallTargetDialogResult(ModInstallTargetDialogAction.Cancel);
    }

    public async Task<string?> ShowGamePathSelectionDialogAsync(
        string currentPath = "",
        string title = "选择游戏路径",
        string description = "未自动探测到 Stardew Valley，请手动选择游戏目录。")
    {
        var owner = GetMainWindow();
        if (owner == null)
            return PlatformDialogBridge is { } bridge
                ? await bridge.PickGamePathAsync(title, description, currentPath)
                : null;

        var dialog = new GamePathSelectionDialog
        {
            Title = title,
            Description = description,
            SelectedPath = currentPath
        };

        var host = CreateHostedDialogWindow(title, dialog);
        dialog.BrowseCommand = new DelegateCommand(async _ =>
        {
            var selected = await PickFolderPathAsync(owner, "选择游戏目录");
            if (!string.IsNullOrWhiteSpace(selected))
            {
                dialog.SelectedPath = selected;
            }
        });
        dialog.ConfirmCommand = new DelegateCommand(_ => host.Close(dialog.SelectedPath?.Trim()));
        dialog.CancelCommand = new DelegateCommand(_ => host.Close(null));

        return await host.ShowDialog<string?>(owner);
    }

    public async Task<bool> ShowGamePathConfirmDialogAsync(
        string pathToConfirm,
        string title = "确认游戏路径",
        string message = "请确认此目录为 Stardew Valley 游戏安装目录。")
    {
        var owner = GetMainWindow();
        if (owner == null)
            return PlatformDialogBridge is { } bridge &&
                await bridge.ShowConfirmAsync(title, message + "\n" + pathToConfirm);

        var dialog = new GamePathConfirmDialog
        {
            Title = title,
            Message = message,
            PathToConfirm = pathToConfirm
        };

        var host = CreateHostedDialogWindow(title, dialog);
        dialog.ConfirmCommand = new DelegateCommand(_ => host.Close(true));
        dialog.CancelCommand = new DelegateCommand(_ => host.Close(false));

        return await host.ShowDialog<bool>(owner);
    }

    public async Task<string?> ShowInstanceNameDialogAsync(string title, string initialName = "", IReadOnlyList<string>? existingNames = null)
    {
        var owner = GetMainWindow();
        if (owner == null)
        {
            if (PlatformDialogBridge is not { } bridge) return null;
            var value = initialName;
            while (true)
            {
                var name = (await bridge.ShowInputAsync(title, "请输入实例名称", value))?.Trim();
                if (string.IsNullOrEmpty(name)) return null;
                var (valid, error) = InstanceNameValidator.Validate(name);
                if (valid && !(existingNames ?? []).Any(x =>
                        string.Equals(x, name, StringComparison.OrdinalIgnoreCase)))
                    return name;
                await bridge.ShowMessageAsync(title, valid ? "实例名称已存在：" + name : error);
                value = name;
            }
        }

        var dialog = new InstanceNameDialog
        {
            Title = title,
            InstanceName = initialName
        };

        var host = CreateHostedDialogWindow(title, dialog);
        dialog.ConfirmCommand = new DelegateCommand(_ =>
        {
            var name = dialog.InstanceName?.Trim() ?? string.Empty;
            var (isValid, error) = InstanceNameValidator.Validate(name);
            if (!isValid)
            {
                // 错误消息显示在正文（TextBox 下方），不污染标题
                dialog.HasError = true;
                dialog.ErrorMessage = error;
                return;
            }

            // 重名检测：防止创建同名实例导致目录冲突
            if (existingNames != null && existingNames.Count > 0)
            {
                foreach (var existing in existingNames)
                {
                    if (string.Equals(existing, name, StringComparison.OrdinalIgnoreCase))
                    {
                        dialog.HasError = true;
                        dialog.ErrorMessage = $"实例名称已存在: {name}";
                        return;
                    }
                }
            }

            host.Close(name);
        });
        dialog.CancelCommand = new DelegateCommand(_ => host.Close(null));

        return await host.ShowDialog<string?>(owner);
    }

    public async Task<bool> ShowDependencyEnableDialogAsync(
        IEnumerable<string> dependencies,
        string title = "启用依赖",
        string message = "检测到当前资源依赖以下模组，建议一并启用。")
    {
        var owner = GetMainWindow();
        if (owner == null)
            return PlatformDialogBridge is { } bridge && await bridge.ShowConfirmAsync(title,
                message + "\n" + string.Join("\n", dependencies ?? []));

        var dependencyList = (dependencies ?? [])
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var dialog = new DependencyEnableDialog
        {
            Title = title,
            Message = message,
            Dependencies = dependencyList
        };

        var host = CreateHostedDialogWindow(title, dialog);
        dialog.EnableCommand = new DelegateCommand(_ => host.Close(true));
        dialog.CancelCommand = new DelegateCommand(_ => host.Close(false));

        return await host.ShowDialog<bool>(owner);
    }

    public async Task<bool> ShowModUpdateConfirmDialogAsync(
        IEnumerable<string> updateItems,
        string title = "确认更新 Mod",
        string summary = "以下 Mod 将执行更新。")
    {
        var owner = GetMainWindow();
        if (owner == null)
            return PlatformDialogBridge is { } bridge && await bridge.ShowConfirmAsync(title,
                summary + "\n" + string.Join("\n", updateItems ?? []) + "\n覆盖前会先备份原有 Mod。");

        var itemList = (updateItems ?? [])
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var dialog = new ModUpdateConfirmDialog
        {
            Title = title,
            Summary = summary,
            UpdateItems = itemList
        };

        var host = CreateHostedDialogWindow(title, dialog);
        dialog.ConfirmCommand = new DelegateCommand(_ => host.Close(true));
        dialog.CancelCommand = new DelegateCommand(_ => host.Close(false));

        return await host.ShowDialog<bool>(owner);
    }

    public async Task<ModpackDropDialogResult?> ShowModpackDropDialogAsync(
        string filePath,
        IReadOnlyList<(string DisplayName, string GamePath)>? pathEntries = null,
        string title = "导入 Modpack",
        string? preferredPath = null)
    {
        var owner = GetMainWindow();
        if (owner is null)
        {
            var bridge = PlatformDialogBridge;
            if (bridge is null) return null;
            var detection = await Task.Run(() => ModpackTypeDetector.Detect(filePath));
            var accepted = false;
            try
            {
                if (detection.Type == ModpackType.Unknown || !string.IsNullOrWhiteSpace(detection.ErrorMessage))
                {
                    await bridge.ShowMessageAsync(title, detection.ErrorMessage ?? "无法识别整合包类型。");
                    return null;
                }
                var options = (pathEntries ?? [])
                    .Where(x => !string.IsNullOrWhiteSpace(x.GamePath))
                    .Where(x => !OperatingSystem.IsAndroid() ||
                        PlatformInstalledGames.Current?.SupportsPcGame(x.GamePath) == true)
                    .Select(x => (x.DisplayName, TargetPath: x.GamePath)).ToArray();
                if (options.Length == 0)
                {
                    await bridge.ShowMessageAsync(title, OperatingSystem.IsAndroid()
                        ? "请先安装 Steam PC Base。原生 Android 游戏暂不支持整合包安装。"
                        : "请先导入并选择一个游戏版本。");
                    return null;
                }
                var target = await bridge.ShowModInstallTargetDialogAsync(options, "选择安装路径",
                    preferredPath, OperatingSystem.IsAndroid()
                        ? "为整合包新建 Steam PC SMAPI 4.5.2 实例。Mod 兼容性为实验性，不保证可运行。"
                        : "选择整合包的目标游戏路径。");
                if (target.Action != ModInstallTargetDialogAction.Confirm ||
                    string.IsNullOrWhiteSpace(target.SelectedPath)) return null;
                var name = await bridge.ShowInputAsync(title, "输入版本实例名称",
                    detection.ModpackName ?? Path.GetFileNameWithoutExtension(filePath));
                if (string.IsNullOrWhiteSpace(name)) return null;
                name = name.Trim();
                var (valid, error) = InstanceNameValidator.Validate(name);
                if (!valid)
                {
                    await bridge.ShowMessageAsync(title, error);
                    return null;
                }
                var destination = Path.Combine(target.SelectedPath, "versions", name);
                if (Directory.Exists(destination) || File.Exists(destination))
                {
                    await bridge.ShowMessageAsync(title, "实例名称已存在：" + name);
                    return null;
                }
                accepted = true;
                return new ModpackDropDialogResult
                {
                    Detection = detection, InstanceName = name,
                    TargetGamePath = target.SelectedPath, ModpackFilePath = filePath
                };
            }
            finally
            {
                if (!accepted && !string.IsNullOrWhiteSpace(detection.TempExtractPath))
                    ModpackTypeDetector.CleanupTempDirectory(detection.TempExtractPath);
            }
        }

        // 构造路径显示名列表与并行 gamePath 列表（按索引映射）
        var displayNames = new List<string>();
        var gamePaths = new List<string>();
        if (pathEntries != null)
        {
            foreach (var (name, gamePath) in pathEntries)
            {
                if (string.IsNullOrWhiteSpace(gamePath))
                {
                    continue;
                }

                var fullGamePath = Path.GetFullPath(gamePath);
                // 路径名只用于识别，安装目标必须同时显示完整地址，避免多个同名 Base 路径无法区分。
                displayNames.Add(string.IsNullOrWhiteSpace(name)
                    ? fullGamePath
                    : $"{name}\n{fullGamePath}");
                gamePaths.Add(fullGamePath);
            }
        }

        // 默认选中 preferredPath 对应的路径（当前版本所在的 Base 路径）
        var defaultIndex = -1;
        if (!string.IsNullOrWhiteSpace(preferredPath) && gamePaths.Count > 0)
        {
            for (var i = 0; i < gamePaths.Count; i++)
            {
                if (string.Equals(gamePaths[i], preferredPath, StringComparison.OrdinalIgnoreCase))
                {
                    defaultIndex = i;
                    break;
                }
            }
        }
        if (defaultIndex < 0 && displayNames.Count > 0)
        {
            // 回退：preferredPath 是某个 gamePath 的子目录（版本路径 → Base 路径）
            if (!string.IsNullOrWhiteSpace(preferredPath))
            {
                for (var i = 0; i < gamePaths.Count; i++)
                {
                    if (preferredPath.StartsWith(gamePaths[i], StringComparison.OrdinalIgnoreCase) &&
                        preferredPath.Length > gamePaths[i].Length)
                    {
                        defaultIndex = i;
                        break;
                    }
                }
            }
        }
        if (defaultIndex < 0 && displayNames.Count > 0)
        {
            defaultIndex = 0;
        }

        var dialog = new ModpackDropDialog
        {
            Title = title,
            IsLoading = true,
            HasError = false,
            ModpackName = Path.GetFileNameWithoutExtension(filePath),
            PathEntryDisplayNames = displayNames,
            HasPathEntries = displayNames.Count > 0,
            SelectedPathIndex = defaultIndex
        };

        // 检测结果在后台任务中产出；ImportCommand 闭包捕获此变量构造返回结果。
        ModpackDetectionResult? detectionResult = null;

        var host = CreateHostedDialogWindow(title, dialog);
        dialog.ImportCommand = new DelegateCommand(_ =>
        {
            if (detectionResult == null)
            {
                // 检测尚未完成时忽略导入（按钮理论上不可见，但防御性判断）
                return;
            }

            var instanceName = dialog.InstanceName?.Trim();
            if (string.IsNullOrWhiteSpace(instanceName))
            {
                instanceName = detectionResult.ModpackName ?? Path.GetFileNameWithoutExtension(filePath);
            }

            // 验证实例名称合法性（防止 Unicode 特殊字符、emoji、Windows 保留名等导致目录创建失败）
            var (isValid, error) = InstanceNameValidator.Validate(instanceName);
            if (!isValid)
            {
                dialog.HasError = true;
                dialog.ErrorMessage = error;
                return;
            }

            // 按选中索引解析目标游戏路径
            var targetGamePath = string.Empty;
            var idx = dialog.SelectedPathIndex;
            if (idx >= 0 && idx < gamePaths.Count)
            {
                targetGamePath = gamePaths[idx];
            }

            // 重名检测：扫描目标 Base 路径下 versions 子目录，防止创建同名实例
            if (!string.IsNullOrWhiteSpace(targetGamePath))
            {
                var versionsDir = System.IO.Path.Combine(targetGamePath, "versions");
                if (System.IO.Directory.Exists(versionsDir))
                {
                    try
                    {
                        foreach (var dir in System.IO.Directory.GetDirectories(versionsDir))
                        {
                            var existingName = System.IO.Path.GetFileName(dir);
                            if (string.Equals(existingName, instanceName, StringComparison.OrdinalIgnoreCase))
                            {
                                dialog.HasError = true;
                                dialog.ErrorMessage = $"实例名称已存在: {instanceName}";
                                return;
                            }
                        }
                    }
                    catch
                    {
                        // 忽略扫描异常
                    }
                }
            }

            host.Close(new ModpackDropDialogResult
            {
                Detection = detectionResult,
                InstanceName = instanceName,
                TargetGamePath = targetGamePath,
                ModpackFilePath = filePath
            });
        });
        dialog.CancelCommand = new DelegateCommand(_ =>
        {
            // 取消时清理临时解压目录，避免遗留
            if (!string.IsNullOrEmpty(detectionResult?.TempExtractPath))
            {
                ModpackTypeDetector.CleanupTempDirectory(detectionResult.TempExtractPath);
            }
            host.Close(null);
        });

        // 异步检测整合包类型并填充元数据：对话框显示后并行执行，避免阻塞 UI。
        _ = Task.Run(() =>
        {
            ModpackDetectionResult result;
            try
            {
                result = ModpackTypeDetector.Detect(filePath);
            }
            catch (Exception ex)
            {
                result = new ModpackDetectionResult
                {
                    Type = ModpackType.Unknown,
                    FilePath = filePath,
                    ErrorMessage = $"检测失败: {ex.Message}"
                };
            }

            detectionResult = result;

            // 在 UI 线程更新对话框属性（StyledProperty 跨线程写入会抛异常）
            _ = Dispatcher.UIThread.InvokeAsync(() =>
            {
                var hasError = result.Type == ModpackType.Unknown || !string.IsNullOrEmpty(result.ErrorMessage);
                if (hasError)
                {
                    dialog.HasError = true;
                    dialog.ErrorMessage = result.ErrorMessage ?? "无法识别整合包类型";
                    dialog.IsLoading = false;
                    return;
                }

                dialog.ModpackName = result.ModpackName ?? Path.GetFileNameWithoutExtension(filePath);
                dialog.ModpackVersion = string.IsNullOrWhiteSpace(result.ModpackVersion) ? "-" : result.ModpackVersion;
                dialog.ModpackAuthor = string.IsNullOrWhiteSpace(result.ModpackAuthor) ? "-" : result.ModpackAuthor;
                dialog.ModpackDescription = string.IsNullOrWhiteSpace(result.ModpackDescription) ? "-" : result.ModpackDescription;
                dialog.ModCountText = result.ModCount.ToString();
                dialog.ModpackTypeText = result.Type.ToString();
                dialog.ModpackIconPath = result.ModpackIconPath ?? string.Empty;
                // 版本实例名默认填整合包名，用户可编辑
                if (string.IsNullOrWhiteSpace(dialog.InstanceName))
                {
                    dialog.InstanceName = dialog.ModpackName;
                }
                dialog.IsLoading = false;
            });
        });

        return await host.ShowDialog<ModpackDropDialogResult?>(owner);
    }

    /// <summary>通过文件选择器选取一个 Modpack 整合包文件（.zip/.cfmodpack/.7z），返回本地路径。</summary>
    public async Task<string?> PickModpackFileAsync()
    {
        var types = new FilePickerFileType[]
        {
            new("整合包文件") { Patterns = ["*.zip", "*.cfmodpack", "*.7z"] },
            new("所有文件") { Patterns = ["*.*"] }
        };
        var owner = GetMainWindow();
        if (owner is null)
            return PlatformDialogBridge is { } bridge
                ? await bridge.PickFilePathAsync("选择 Modpack 整合包文件", types) : null;
        return await PickFilePathAsync(owner, "选择 Modpack 整合包文件", types);
    }

    public async Task<bool> ShowNestedFolderFixDialogAsync(
        string sourceFolder,
        string targetFolder,
        string title = "嵌套目录修复",
        string message = "检测到压缩包目录层级异常，可自动整理到正确目录结构。")
    {
        var owner = GetMainWindow();
        if (owner == null)
            return PlatformDialogBridge is { } bridge && await bridge.ShowConfirmAsync(title,
                $"{message}\n来源：{sourceFolder}\n目标：{targetFolder}");

        var dialog = new NestedFolderFixDialog
        {
            Title = title,
            Message = message,
            SourceFolder = sourceFolder,
            TargetFolder = targetFolder
        };

        var host = CreateHostedDialogWindow(title, dialog);
        dialog.FixCommand = new DelegateCommand(_ => host.Close(true));
        dialog.SkipCommand = new DelegateCommand(_ => host.Close(false));

        return await host.ShowDialog<bool>(owner);
    }

    public async Task<ModpackFailureDialogAction> ShowModpackFailureDialogAsync(
        string failureReason,
        string logPath,
        string title = "Modpack 安装失败")
    {
        var owner = GetMainWindow();
        if (owner == null)
        {
            if (PlatformDialogBridge is not { } bridge) return ModpackFailureDialogAction.Close;
            return await bridge.ShowConfirmAsync(title, $"{failureReason}\n日志：{logPath}\n是否重试？")
                ? ModpackFailureDialogAction.Retry : ModpackFailureDialogAction.Close;
        }

        var dialog = new ModpackFailureDialog
        {
            Title = title,
            FailureReason = failureReason,
            LogPath = logPath
        };

        var host = CreateHostedDialogWindow(title, dialog);
        dialog.OpenLogCommand = new DelegateCommand(_ => TryOpenExternal(logPath));
        dialog.RetryCommand = new DelegateCommand(_ => host.Close(ModpackFailureDialogAction.Retry));
        dialog.CloseCommand = new DelegateCommand(_ => host.Close(ModpackFailureDialogAction.Close));

        return await host.ShowDialog<ModpackFailureDialogAction>(owner);
    }

    public async Task ShowBrowserDownloadGuideDialogAsync(
        string downloadUrl,
        string title = "浏览器下载指引",
        string guideMessage = "该资源需要在浏览器完成授权或手动下载。请打开链接并完成下载后返回。")
    {
        var owner = GetMainWindow();
        if (owner == null)
        {
            if (PlatformDialogBridge is { } bridge &&
                await bridge.ShowConfirmAsync(title, guideMessage + "\n" + downloadUrl + "\n是否打开浏览器？"))
                bridge.OpenBrowser(downloadUrl);
            return;
        }

        var dialog = new BrowserDownloadGuideDialog
        {
            Title = title,
            GuideMessage = guideMessage,
            DownloadUrl = downloadUrl
        };

        var host = CreateHostedDialogWindow(title, dialog);
        dialog.OpenInBrowserCommand = new DelegateCommand(_ =>
        {
            TryOpenExternal(downloadUrl);
            host.Close();
        });
        dialog.CopyLinkCommand = new DelegateCommand(async _ =>
        {
            if (owner.Clipboard != null && !string.IsNullOrWhiteSpace(downloadUrl))
            {
                await owner.Clipboard.SetTextAsync(downloadUrl);
            }

            host.Close();
        });

        await host.ShowDialog(owner);
    }

    public async Task<string?> ShowIconPickerDialogAsync(
        string title = "选择图标")
    {
        var owner = GetMainWindow();
        if (owner == null)
        {
            if (PlatformDialogBridge is not { } bridge) return null;
            var choices = new (string DisplayName, string TargetPath)[]
            {
                ("经典", "avares://SVL.Avalonia/Assets/Icons/Vanilla.png"),
                ("模组", "avares://SVL.Avalonia/Assets/Icons/Modded.png"),
                ("祝尼魔", "avares://SVL.Avalonia/Assets/Icons/Junimo.png"),
                ("绿色祝尼魔", "avares://SVL.Avalonia/Assets/Icons/Junimo2.png"),
                ("上传 PNG", "__upload__")
            };
            var result = await bridge.ShowModInstallTargetDialogAsync(choices, title, null, null);
            if (result.Action != ModInstallTargetDialogAction.Confirm) return null;
            return result.SelectedPath == "__upload__"
                ? await bridge.PickFilePathAsync("选择 PNG 图标",
                    [new FilePickerFileType("PNG 图像") { Patterns = ["*.png"], MimeTypes = ["image/png"] }])
                : result.SelectedPath;
        }

        var options = new List<IconPickerOption>
        {
            new() { Name = "经典", IconPath = "avares://SVL.Avalonia/Assets/Icons/Vanilla.png" },
            new() { Name = "模组", IconPath = "avares://SVL.Avalonia/Assets/Icons/Modded.png" },
            new() { Name = "祝尼魔", IconPath = "avares://SVL.Avalonia/Assets/Icons/Junimo.png" },
            new() { Name = "绿色祝尼魔", IconPath = "avares://SVL.Avalonia/Assets/Icons/Junimo2.png" },
            new() { Name = "上传", IconPath = string.Empty, IsCustom = true }
        };

        var dialog = new IconPickerDialog
        {
            Title = title,
            Options = options
        };

        var host = CreateHostedDialogWindow(title, dialog);
        dialog.SelectOptionCommand = new DelegateCommand(async parameter =>
        {
            if (parameter is not IconPickerOption option)
            {
                return;
            }

            if (option.IsCustom)
            {
                var customPath = await PickFilePathAsync(
                    owner,
                    "选择 PNG 图标",
                    [new FilePickerFileType("PNG 图像") { Patterns = ["*.png"], MimeTypes = ["image/png"] }]);
                if (!string.IsNullOrWhiteSpace(customPath))
                {
                    host.Close(customPath);
                }

                return;
            }

            host.Close(option.IconPath);
        });
        dialog.CancelCommand = new DelegateCommand(_ => host.Close(null));

        return await host.ShowDialog<string?>(owner);
    }

    public async Task<SmapiVersionEntry?> ShowSmapiVersionPickerAsync(
        string targetPath,
        string gameBasePath,
        RemoteCatalogService catalogService,
        string title = "选择 SMAPI 版本",
        IReadOnlyList<string>? availablePaths = null)
    {
        var owner = GetMainWindow();
        if (owner == null)
        {
            if (PlatformDialogBridge is { } bridge)
                await bridge.ShowMessageAsync(title, "Android 的 SMAPI 运行宿主仍在开发，暂不能安装桌面版 SMAPI。");
            return null;
        }

        var viewModel = new SmapiVersionPickerViewModel(targetPath, gameBasePath, catalogService, availablePaths);
        var dialog = new SmapiVersionPickerDialog
        {
            DataContext = viewModel
        };

        var host = CreateHostedDialogWindow(title, dialog);
        host.Width = 550;
        host.Height = 550;
        host.MinWidth = 480;
        host.MinHeight = 420;
        host.SizeToContent = SizeToContent.Manual;
        host.CanResize = true;

        // 绑定取消按钮
        var cancelButton = dialog.FindControl<Button>("CancelButton");
        if (cancelButton != null)
        {
            cancelButton.Click += (_, _) => host.Close(null);
        }

        // 通过回调关闭窗口并返回结果
        viewModel.RequestClose = result => host.Close(result);

        // 初始化弹窗数据
        _ = viewModel.InitializeAsync();

        return await host.ShowDialog<SmapiVersionEntry?>(owner);
    }

    public async Task ShowWindowTitleHelpDialogAsync(
        string helpText,
        string title = "窗口标题帮助")
    {
        var owner = GetMainWindow();
        if (owner == null)
        {
            if (PlatformDialogBridge is { } bridge) await bridge.ShowMessageAsync(title, helpText);
            return;
        }

        var dialog = new WindowTitleHelpDialog
        {
            Title = title,
            HelpText = helpText
        };

        var host = CreateHostedDialogWindow(title, dialog);
        dialog.CloseCommand = new DelegateCommand(_ => host.Close());

        await host.ShowDialog(owner);
    }

    public async Task ShowLocalModDetailDialogAsync(
        string modName,
        string version,
        string author,
        string description,
        string? folderPath = null,
        string? sourceFileName = null,
        string? uniqueId = null,
        bool isEnabled = true,
        bool hasUpdate = false,
        IEnumerable<object>? dependencies = null,
        Action<object?>? onDependencyClick = null,
        string title = "本地 Mod 详情")
    {
        var owner = GetMainWindow();
        if (owner == null)
        {
            if (PlatformDialogBridge is { } bridge)
                await bridge.ShowMessageAsync(title, $"{modName}\n版本：{version}\n作者：{author}\n{description}\n{folderPath}");
            return;
        }

        var dialog = new LocalModDetailDialog
        {
            Title = title,
            ModName = modName,
            Version = version,
            Author = author,
            Description = description,
            UniqueId = string.IsNullOrWhiteSpace(uniqueId) ? "无" : uniqueId,
            ModPath = folderPath ?? string.Empty,
            SourceFileName = string.IsNullOrWhiteSpace(sourceFileName) ? "无" : sourceFileName,
            HasUpdate = hasUpdate,
            IsModEnabled = isEnabled,
            IsModDisabled = !isEnabled,
            IsEnabledText = isEnabled ? "已启用" : "已禁用",
            Dependencies = dependencies,
            HasDependencies = dependencies?.Any() == true,
            CanOpenFolder = !string.IsNullOrWhiteSpace(folderPath)
        };

        var host = CreateHostedDialogWindow(title, dialog);
        host.SizeToContent = SizeToContent.Width;
        host.Height = 680;
        host.MinHeight = 460;
        host.MaxHeight = 820;
        host.CanResize = true;
        dialog.OpenFolderCommand = new DelegateCommand(_ =>
        {
            if (!string.IsNullOrWhiteSpace(folderPath))
            {
                TryOpenExternal(folderPath);
            }
        });
        dialog.OpenDependencyCommand = new DelegateCommand(parameter =>
        {
            onDependencyClick?.Invoke(parameter);
            host.Close();
        });
        dialog.OpenLocalizationContributionCommand = new DelegateCommand(_ =>
        {
            if (!string.IsNullOrWhiteSpace(uniqueId))
            {
                var url = $"https://svl.qzz.io/contribute.html?uniqueid={Uri.EscapeDataString(uniqueId)}&rawtitle={Uri.EscapeDataString(modName)}&rawdescription={Uri.EscapeDataString(description ?? string.Empty)}&auto=1";
                TryOpenExternal(url);
                return;
            }

            TryOpenExternal("https://svl.qzz.io/contribute.html");
        });
        dialog.ShowLocalizationContributorInfoCommand = new DelegateCommand(_ =>
        {
            _ = ShowMessageAsync(
                "贡献本地化",
                "点击“贡献本地化”可打开社区贡献页面，为当前 Mod 提交中文名称与描述。\n\n若已在列表中看到依赖项，可先点击依赖进行快速筛选和核对。");
        });
        dialog.CloseCommand = new DelegateCommand(_ => host.Close());

        await host.ShowDialog(owner);
    }

    public async Task<string?> BrowseFolderPathAsync(string title)
    {
        var owner = GetMainWindow();
        if (owner == null)
        {
            if (PlatformDialogBridge is not { } bridge) return null;
            var path = (await bridge.ShowInputAsync(title,
                "请输入应用可直接访问的目录路径；系统授权的外部文件夹暂不能作为普通路径使用。", ""))?.Trim();
            if (string.IsNullOrEmpty(path)) return null;
            if (Path.IsPathFullyQualified(path) && Directory.Exists(path)) return path;
            await bridge.ShowMessageAsync(title, "目录不存在或不可直接访问。");
            return null;
        }

        return await PickFolderPathAsync(owner, title);
    }

    public async Task<string?> BrowseFilePathAsync(
        string title,
        IReadOnlyList<FilePickerFileType>? fileTypes = null)
    {
        var owner = GetMainWindow();
        if (owner is null)
            return PlatformDialogBridge is { } bridge
                ? await bridge.PickFilePathAsync(title, fileTypes) : null;
        return await PickFilePathAsync(owner, title, fileTypes);
    }

    public async Task<string?> SaveFilePathAsync(
        string title,
        string suggestedFileName,
        IReadOnlyList<FilePickerFileType>? fileTypes = null)
    {
        var owner = GetMainWindow();
        if (owner == null)
            return PlatformDialogBridge is { } bridge
                ? await bridge.PickSaveFilePathAsync(title, suggestedFileName, fileTypes) : null;

        return await PickSaveFilePathAsync(owner, title, suggestedFileName, fileTypes);
    }

    internal void ReleasePickedFile(string path) => PlatformDialogBridge?.ReleasePickedFile(path);

    /// <summary>Finalize an Android SAF destination after the caller has written its local staging file.</summary>
    public Task<string> CompleteSaveFilePathAsync(string localPath) =>
        PlatformDialogBridge is { } bridge
            ? bridge.CompleteSaveFilePathAsync(localPath)
            : Task.FromResult(localPath);

    private static Window CreateHostedDialogWindow(string title, Control content)
    {
        return new Window
        {
            Title = string.IsNullOrWhiteSpace(title) ? "对话框" : title,
            Content = content,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };
    }

    private static async Task<string?> PickFolderPathAsync(Window owner, string title)
    {
        var items = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });

        var folder = items.FirstOrDefault();
        if (folder?.Path == null)
        {
            return null;
        }

        var uri = folder.Path;
        return uri.IsAbsoluteUri ? Uri.UnescapeDataString(uri.LocalPath) : uri.ToString();
    }

    private static async Task<string?> PickFilePathAsync(
        Window owner,
        string title,
        IReadOnlyList<FilePickerFileType>? fileTypes = null)
    {
        var items = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = fileTypes
        });

        var file = items.FirstOrDefault();
        if (file?.Path == null)
        {
            return null;
        }

        var uri = file.Path;
        return uri.IsAbsoluteUri ? Uri.UnescapeDataString(uri.LocalPath) : uri.ToString();
    }

    private static async Task<string?> PickSaveFilePathAsync(
        Window owner,
        string title,
        string suggestedFileName,
        IReadOnlyList<FilePickerFileType>? fileTypes = null)
    {
        var normalizedName = string.IsNullOrWhiteSpace(suggestedFileName)
            ? "download.zip"
            : suggestedFileName.Trim();
        var defaultExtension = Path.GetExtension(normalizedName);
        if (defaultExtension.Length > 1 &&
            defaultExtension[1..].All(char.IsDigit))
        {
            // “SMAPI 4.5.2”这类版本号会被 Path.GetExtension 误判为“.2”，
            // 不能把它传给系统文件选择器，否则类型会显示为“.2 文件 (*.2)”。
            defaultExtension = string.Empty;
        }

        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = normalizedName,
            DefaultExtension = string.IsNullOrWhiteSpace(defaultExtension) ? null : defaultExtension,
            ShowOverwritePrompt = true,
            FileTypeChoices = fileTypes
        });

        if (file?.Path == null)
        {
            return null;
        }

        var uri = file.Path;
        return uri.IsAbsoluteUri ? Uri.UnescapeDataString(uri.LocalPath) : uri.ToString();
    }

    public static async Task<bool> OpenFolderAsync(string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return false;
        }

        if (OperatingSystem.IsAndroid())
        {
            return PlatformDialogBridge is not null && await PlatformDialogBridge.OpenFolderAsync(folderPath);
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = folderPath,
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryOpenExternal(string pathOrUrl)
    {
        if (string.IsNullOrWhiteSpace(pathOrUrl))
        {
            return;
        }

        if (OperatingSystem.IsAndroid())
        {
            if (Uri.TryCreate(pathOrUrl, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            {
                try { PlatformDialogBridge?.OpenBrowser(pathOrUrl); } catch { }
                return;
            }

            _ = OpenFolderAsync(pathOrUrl);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = pathOrUrl,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore failures for optional UX actions.
        }
    }

    private sealed class DelegateCommand : ICommand
    {
        private readonly Action<object?> _execute;
        private readonly Func<object?, bool>? _canExecute;

        public event EventHandler? CanExecuteChanged;

        public DelegateCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
        {
            _execute = execute;
            _canExecute = canExecute;
        }

        public bool CanExecute(object? parameter)
        {
            return _canExecute?.Invoke(parameter) ?? true;
        }

        public void Execute(object? parameter)
        {
            _execute(parameter);
        }

        public void RaiseCanExecuteChanged()
        {
            CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
