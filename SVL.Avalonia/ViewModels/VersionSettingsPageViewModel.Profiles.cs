using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SVL.Avalonia.Services;

namespace SVL.Avalonia.ViewModels;

public sealed partial class VersionSettingsPageViewModel
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowSelectionActionsBar))]
    private bool _profilesOpen;
    [ObservableProperty] private bool _profileBusy;
    [ObservableProperty] private bool _includeProfileConfigs;
    public static readonly FilePickerFileType ProfileJsonType = new("SVL 配置方案 JSON")
        { Patterns = ["*.json"], MimeTypes = ["application/json", "text/json"] };
    partial void OnProfileIndexChanged(int value)
    {
        IncludeProfileConfigs = false;
        ProfileDiffText = "";
        if (CompareProfileIndex == value && value >= 0)
            CompareProfileIndex = Array.FindIndex(_profiles, p => p != _profiles.ElementAtOrDefault(value));
    }
    [ObservableProperty] private string _profileName = "";
    [ObservableProperty] private string _profileStatus = "";
    [ObservableProperty] private string[] _profileChoices = [];
    [ObservableProperty] private int _profileIndex = -1;
    private ModProfile[] _profiles = [];
    private CancellationTokenSource? _profileOperation;

    [RelayCommand]
    private void CloseProfiles()
    {
        _profileOperation?.Cancel();
        _profileOperation = null;
        ProfileBusy = ProfilesOpen = false;
        ProfileSyncOpen = ProfileSharing = false;
        ClearProfileInvitation();
        ProfileAddress = null;
        ProfileChoices = [];
        ProfileDiffText = "";
        CompareProfileIndex = -1;
        _profiles = [];
        ProfileIndex = -1;
        IncludeProfileConfigs = false;
        ProfileName = "";
        ProfileStatus = "";
    }

    [RelayCommand]
    private async Task OpenProfilesAsync()
    {
        if (RescueBusy || ProfileBusy || IsScanningMods) return;
        CloseRescue();
        ProfilesOpen = true;
        await OperateProfileAsync("list");
    }

    private bool ProfileReady(out string root)
    {
        root = "";
        return ProfilesOpen && IsModManageSection && IsModsTab && !IsScanningMods &&
            TryGetCurrentModsPath(out root) && root == _scannedModsRoot;
    }

    [RelayCommand]
    private async Task OperateProfileAsync(string action)
    {
        if (ProfileBusy || !ProfilesOpen) return;
        if (!SupportsTrial || !ProfileReady(out var root))
        {
            ProfileStatus = "请在已完成扫描的电脑 SMAPI 实例中使用配置方案。";
            return;
        }
        using var operation = _profileOperation = new CancellationTokenSource();
        bool Current() => ReferenceEquals(operation, _profileOperation) && !operation.IsCancellationRequested &&
            ProfileReady(out var now) && now == root;
        bool exchangeStarted = action is "hostSend" or "hostReceive" or "scanProfile" or "pairProfile";
        ProfileBusy = true;
        try
        {
            var store = new ModProfiles(root);
            var current = _profiles.ElementAtOrDefault(ProfileIndex);
            if (!exchangeStarted && action is not ("list" or "capture" or "checked" or "import") && current == null)
                throw new IOException("请先选择一个方案。");
            var name = ProfileName;
            var mods = Mods.Where(m => m.RescueHasManifest).Select(DescribeRescueMod).ToArray();
            ProfileDiffText = "";
            if (action == "compare")
            {
                await CompareProfilesAsync(store, current!, mods, operation.Token, Current);
                return;
            }
            if (action is "repair" or "zip")
            {
                await RepairProfileAsync(store, current!, mods, action == "zip", operation.Token, Current);
                return;
            }
            if (action == "export")
            {
                bool include = IncludeProfileConfigs;
                IncludeProfileConfigs = false;
                if (include && (!await _dialogService.ShowConfirmAsync("包含独立配置",
                    "config.json 可能含账号、密钥或本机路径。方案文件未经加密，请只传给可信设备。确定包含配置吗？") || !Current())) return;
                var path = await _dialogService.SaveFilePathAsync("导出配置方案",
                    $"SVL-{DateTime.Now:yyyyMMdd-HHmmss}.svlprofile.json", [ProfileJsonType]);
                if (string.IsNullOrWhiteSpace(path) || !Current()) return;
                ProfileStatus = "正在导出方案…";
                await Task.Run(() =>
                {
                    using var lease = OpenFarmLibrary();
                    store.Export(current!.Key, path, mods, include, operation.Token);
                }, operation.Token);
                await _dialogService.CompleteSaveFilePathAsync(path);
                if (Current()) ProfileStatus = $"已导出「{current!.Name}」 · {(include ? "清单与可用配置" : "仅 Mod 清单")}。";
                return;
            }
            if (action == "clean")
            {
                ProfileStatus = "正在统计副本占用…";
                var key = current!.Key;
                var space = await Task.Run(() => store.Measure(key, operation.Token), operation.Token);
                if (!Current()) return;
                if (space.Files == 0)
                {
                    ProfileStatus = "此方案尚无可清理的副本。";
                    return;
                }
                ProfileStatus = $"「{current.Name}」副本占用 {space.Bytes / 1048576d:N2} MiB · {space.Files:N0} 个文件。";
                if (!await _dialogService.ShowConfirmAsync("清理方案副本",
                    $"{ProfileStatus}\n保留方案和 {space.Configs} 份 config.json。副本中的其他文件和自定义修改将被删除，下次启动从原 Mod 和保留的补齐文件重建。原 Mod 和存档不变。") || !Current()) return;
                ProfileStatus = "正在保留配置并清理副本…";
                await Task.Run(() =>
                {
                    using var lease = OpenFarmLibrary();
                    store.Clean(key, mods, space, operation.Token);
                }, operation.Token);
                if (Current()) ProfileStatus = $"已清理「{current.Name}」的副本，保留方案和独立配置。";
                return;
            }
            ModProfileFile? import = null;
            if (exchangeStarted)
            {
                ProfileSharing = true;
                import = await TransferProfileAsync(action, store, current, mods, Current, operation.Token);
                if (!Current() || import == null) return;
                ProfileSharing = false;
                action = "import";
            }
            else if (action == "import")
            {
                var path = await _dialogService.BrowseFilePathAsync("导入配置方案", [ProfileJsonType]);
                if (string.IsNullOrWhiteSpace(path)) return;
                try
                {
                    if (!Current()) return;
                    import = await Task.Run(() => ModProfiles.ReadExchange(path), operation.Token);
                }
                finally { _dialogService.ReleasePickedFile(path); }
            }
            if (import != null)
            {
                if (!Current()) return;
                int originalCount = import.Mods.Length;
                if (OperatingSystem.IsAndroid()) import = ModProfiles.ForMobileHost(import, mods);
                var installedIds = mods.Where(m => m.Enabled && !ModRescue.HasDisabledParent(root, m.Path))
                    .Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var unavailable = import.Mods.Where(id => !installedIds.Contains(id)).ToArray();
                var summary = unavailable.Length == 0 ? "本机已启用清单中的全部 Mod。"
                    : $"缺失或停用 {unavailable.Length} 项（前 5 项）{string.Join("、", unavailable.Take(5))}。导入后可自动补齐。";
                if (originalCount != import.Mods.Length)
                    summary += $"\n跳过 {originalCount - import.Mods.Length} 个本机未提供的 SMAPI 内置组件，不另行下载。";
                if (!await _dialogService.ShowConfirmAsync("导入配置方案",
                    $"「{import.Name}」包含 {import.Mods.Length} 个 Mod 和 {import.Configs?.Count ?? 0} 份独立配置。\n{summary}\n同名方案会另存，原 Mod、默认方案及存档不变。仅导入可信方案。", operation.Token) || !Current())
                {
                    if (Current()) ProfileStatus = "已取消导入。";
                    return;
                }
            }
            var checkedPaths = Mods.Where(m => m.IsSelected).Select(m => m.FullPath).ToHashSet(StringComparer.Ordinal);
            var selected = Mods.Where(m => m.RescueHasManifest && (m.IsSelected ||
                m.IsChildMod && checkedPaths.Contains(m.ParentModId ?? "")))
                .Select(m => m.UniqueId.Trim()).ToArray();
            if (action == "select")
            {
                var installed = mods.Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (current!.Ids.Any(id => !installed.Contains(id)))
                    throw new IOException("清单含实例中没有的 Mod。已在方案内补齐的项目只能随方案启动，无法在原列表勾选。");
                var chosen = store.Select(mods, current.Ids).Select(m => m.Path).ToHashSet(StringComparer.Ordinal);
                foreach (var mod in Mods) mod.IsSelected = chosen.Contains(mod.FullPath);
                ProfileStatus = $"已勾选 {chosen.Count} 个目录，可调整后另存为新方案。";
                return;
            }
            if (action == "launch")
            {
                if (current!.Archived) throw new IOException("请先恢复已归档的方案。");
                if (!await _dialogService.ShowConfirmAsync("用配置方案启动",
                    $"将用「{current.Name}」启动 {current.Ids.Length} 个 Mod。首次启动会复制所选 Mod，以后复用独立配置。存档仍与本实例共用，请先备份并核对存档需要的 Mod。") || !Current()) return;
                ProfileStatus = "正在检查方案及前置…收起可取消。";
                IProgress<(int Done,int Total)> progress = new Progress<(int Done,int Total)>(p =>
                {
                    if (Current()) ProfileStatus = $"正在准备独立副本 {p.Done:N0} / {p.Total:N0}，收起可取消。";
                });
                var run = await Task.Run(() =>
                {
                    using var lease = OpenFarmLibrary();
                    return store.Prepare(current.Key, mods, operation.Token, (done,total) => progress.Report((done,total)));
                }, operation.Token);
                if (!Current()) return;
                await LaunchTrialAsync(root, run, operation.Token);
                if (Current()) ProfileStatus = $"已启动「{current.Name}」，原 Mod 启用状态未改变。";
                return;
            }
            var result = await Task.Run(() =>
            {
                operation.Token.ThrowIfCancellationRequested();
                ModProfile? saved = action switch
                {
                    "capture" => store.Create(name, mods, mods.Where(m => m.Enabled &&
                        !ModRescue.HasDisabledParent(root, m.Path)).Select(m => m.Id), operation.Token),
                    "checked" => store.Create(name, mods, selected, operation.Token),
                    "rename" => store.Edit(current!.Key, name, token: operation.Token),
                    "archive" => store.Edit(current!.Key, archive: !current.Archived, token: operation.Token),
                    "import" => store.Import(import!, mods, operation.Token, allowPending: true),
                    "list" => null,
                    _ => throw new InvalidOperationException()
                };
                return (Rows: store.Read().OrderBy(p => p.Archived).ToArray(), Saved: saved);
            }, operation.Token);
            if (!Current()) return;
            ShowProfiles(result.Rows, result.Saved?.Key);
            ProfileName = "";
            ProfileStatus = result.Saved == null
                ? "新方案从已启用的 Mod 创建。自动补齐优先用缓存，缺少时按已记录的来源下载，也可手选 ZIP。"
                : $"已{(result.Saved.Archived ? "归档" : "保存")}「{result.Saved.Name}」 · {result.Saved.Ids.Length} 个 Mod";
            if (import != null && result.Saved != null)
            {
                var active = mods.Where(m => m.Enabled && !ModRescue.HasDisabledParent(root, m.Path))
                    .Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var missing = result.Saved.Ids.Where(id => !active.Contains(id)).ToArray();
                if (missing.Length > 0)
                    ProfileStatus += $" · 缺失或停用 {missing.Length} 项，请先自动补齐：{string.Join("、", missing.Take(5))}";
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (Current()) ProfileStatus = "未完成 · " + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(operation, _profileOperation))
            {
                _profileOperation = null;
                ProfileSharing = ProfileBusy = false;
                if (exchangeStarted) ClearProfileInvitation();
            }
        }
    }
}
