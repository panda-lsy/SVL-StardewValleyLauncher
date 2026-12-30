using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SVL.Avalonia.Services;

namespace SVL.Avalonia.ViewModels;

public sealed partial class VersionSettingsPageViewModel
{
    [ObservableProperty] private int _compareProfileIndex = -1;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasProfileDiff))] private string _profileDiffText = "";
    public bool HasProfileDiff => ProfileDiffText.Length != 0;
    partial void OnCompareProfileIndexChanged(int value) => ProfileDiffText = "";

    private void ShowProfiles(ModProfile[] rows, Guid? selected)
    {
        _profiles = rows;
        ProfileChoices = rows.Select(p => $"{(p.Archived ? "[已归档] " : "")}{p.Name} · {p.Ids.Length} 个 Mod").ToArray();
        ProfileIndex = selected == null ? (rows.Length == 0 ? -1 : 0) : Array.FindIndex(rows, p => p.Key == selected);
        CompareProfileIndex = Array.FindIndex(rows, p => p.Key != rows.ElementAtOrDefault(ProfileIndex)?.Key);
        ProfileDiffText = "";
    }

    private async Task CompareProfilesAsync(ModProfiles store, ModProfile row, RescueMod[] mods,
        System.Threading.CancellationToken token, Func<bool> current)
    {
        if (_profiles.ElementAtOrDefault(CompareProfileIndex) is not { } other)
            throw new IOException("请先选择另一个方案。");
        ProfileStatus = "正在比对 Mod 清单和配置…";
        var diff = await Task.Run(() =>
        {
            using var lease = OpenFarmLibrary();
            return store.Compare(row.Key, other.Key, mods, token);
        }, token);
        if (!current()) return;
        static string List(string label, string[] ids) =>
            $"{label}（{ids.Length}）" + (ids.Length == 0 ? "" : "  " + string.Join("、", ids));
        ProfileStatus = $"「{row.Name}」与「{other.Name}」共有 {diff.Shared} 个 Mod。配置按文件内容对比，仅显示 ID。";
        ProfileDiffText = string.Join("\n",
            List($"仅「{row.Name}」", diff.LeftOnly), List($"仅「{other.Name}」", diff.RightOnly),
            diff.ConfigsComplete ? List("配置不同", diff.ChangedConfigs) : "无法完整核对配置，已跳过配置对比。",
            List($"「{row.Name}」缺失或停用", diff.MissingLeft), List($"「{other.Name}」缺失或停用", diff.MissingRight));
        foreach (var issue in diff.Issues) ProfileDiffText += "\n" + issue;
    }

    private async Task RepairProfileAsync(ModProfiles store, ModProfile row, RescueMod[] mods, bool manual,
        System.Threading.CancellationToken token, Func<bool> current)
    {
        if (row.Archived) throw new IOException("请先恢复已归档的方案。");
        if (!await _dialogService.ShowConfirmAsync("补齐方案 Mod",
            $"仅为「{row.Name}」补齐缺失 Mod 和必需前置。{(manual ? "优先使用选择的 ZIP，其他项查找本机缓存。" : "先查本机缓存。缺失时，按方案记录的项目和文件编号从 CurseForge 或 Nexus Mods 下载。")}无法确定版本时停止，不覆盖原 Mod 或启用已停用的目录。文件可能含可执行代码，请仅确认可信方案。", token) || !current()) return;
        string? picked = null;
        try
        {
            if (manual)
            {
                picked = await _dialogService.BrowseFilePathAsync("选择可信 Mod ZIP",
                    [new FilePickerFileType("Mod ZIP") { Patterns = ["*.zip"], MimeTypes = ["application/zip", "application/x-zip-compressed"] }]);
                if (string.IsNullOrWhiteSpace(picked) || !current()) return;
            }
            ProfileStatus = "正在核对缓存和必需前置，收起可取消…";
            var downloaded = 0;
            if (manual)
            {
                await Task.Run(() =>
                {
                    using var lease = OpenFarmLibrary();
                    store.Repair(row.Key, mods, token, picked);
                }, token);
            }
            else
            {
                var http = _packDownloads ??= new HttpDownloadService(_settingsStore) { ProtectPackSpace = true };
                var progress = new Progress<string>(message =>
                {
                    if (current() && ProfileBusy) ProfileStatus = message;
                });
                await store.RepairOnlineAsync(row.Key, mods, async (target, path, budget, ct) =>
                {
                    string label = $"{target.Id} · {target.Platform} #{target.Project}/{target.File}";
                    ((IProgress<string>)progress).Report($"正在获取 {label}，收起可取消…");
                    try
                    {
                        var result = await FetchPackFileAsync(http, target, path, ct, budget).ConfigureAwait(false);
                        if (result == path) downloaded++;
                        return result;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        var reason = ex is IOException or InvalidDataException && (ex.Message.StartsWith("空间不足") || ex.Message.StartsWith("补齐下载总量") ||
                            ex.Message.StartsWith("无法获取 Nexus Mods 文件")) ? ex.Message : "请检查网络、文件可用性和平台下载权限，或从 ZIP 补齐。";
                        throw new IOException($"无法获取 {label}。{reason}", ex);
                    }
                }, token, () => OpenFarmLibrary());
            }
            if (!current()) return;
            var rows = await Task.Run(() => store.Read().OrderBy(p => p.Archived).ToArray(), token);
            if (!current()) return;
            ShowProfiles(rows, row.Key);
            ProfileStatus = $"「{row.Name}」已齐备，共 {rows.Single(p => p.Key == row.Key).Ids.Length} 个 Mod。" +
                (downloaded > 0 ? $"已在线下载 {downloaded} 个文件。" : "");
        }
        finally { if (!string.IsNullOrWhiteSpace(picked)) _dialogService.ReleasePickedFile(picked); }
    }

    private ModProfile[] _farmProfiles = [];
    private string? _farmProfileRoot;
    [ObservableProperty] private string[] _farmProfileLabels = [];
    [ObservableProperty] private int _farmProfileIndex = -1;
    [ObservableProperty] private string _farmBindingText = "";
    [ObservableProperty] private bool _showFarmProfiles;
    [ObservableProperty] private bool _hasFarmBinding;
    internal event Action<string, Guid, string>? RequestBoundProfile;

    private async Task RefreshFarmProfilesAsync()
    {
        _farmProfileRoot = null;
        _farmProfiles = [];
        ShowFarmProfiles = HasFarmBinding = false;
        if (!IsFarmSection || !SupportsTrial || !TryGetCurrentModsPath(out var root)) return;
        var store = new ModProfiles(root);
        if (!store.HasCatalog) return;
        try
        {
            var profiles = await Task.Run(() => store.Read().Where(p => !p.Archived).ToArray());
            if (!IsFarmSection || !TryGetCurrentModsPath(out var now) || now != root || profiles.Length == 0) return;
            _farmProfiles = profiles;
            _farmProfileRoot = root;
            FarmProfileLabels = profiles.Select(p => p.Name).ToArray();
            UpdateFarmBinding();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        {
            FarmNotice += " 无法读取配置方案，请检查方案索引。";
        }
    }

    partial void OnCurrentFarmChanged(FarmChoice? value) => UpdateFarmBinding();

    private void UpdateFarmBinding()
    {
        ShowFarmProfiles = CurrentFarm is { Valid: true } && _farmProfiles.Length > 0;
        var index = Array.FindIndex(_farmProfiles, p => p.BoundSlots.Contains(CurrentFarm?.Slot));
        HasFarmBinding = index >= 0;
        FarmProfileIndex = HasFarmBinding ? index : _farmProfiles.Length > 0 ? 0 : -1;
        FarmBindingText = HasFarmBinding ? $"已绑定「{_farmProfiles[index].Name}」" : "此存档尚未绑定 Mod 方案";
    }

    [RelayCommand]
    private async Task FarmProfileAsync(string action)
    {
        if (!ShowFarmProfiles || FarmBusy || !IsFarmSection || !SupportsTrial ||
            CurrentFarm is not { Valid: true } farm || !TryGetCurrentModsPath(out var root) || root != _farmProfileRoot) return;
        if (action == "use")
        {
            var linked = _farmProfiles.FirstOrDefault(p => p.BoundSlots.Contains(farm.Slot));
            if (linked != null) RequestBoundProfile?.Invoke(root, linked.Key, farm.Slot);
            return;
        }
        var selected = _farmProfiles.ElementAtOrDefault(FarmProfileIndex);
        if (action != "unbind" && (action != "bind" || selected == null)) return;
        await FarmOperationAsync(library => Task.Run(() =>
        {
            if (!library.Farms().Any(f => f.Valid && f.Slot == farm.Slot))
                throw new IOException("存档已变化，请刷新后选择。");
            new ModProfiles(root).BindFarm(farm.Slot, action == "bind" ? selected!.Key : null);
            return action == "bind" ? $"已绑定「{selected!.Name}」，存档文件未更改。" : "已解除绑定。";
        }));
    }
}
