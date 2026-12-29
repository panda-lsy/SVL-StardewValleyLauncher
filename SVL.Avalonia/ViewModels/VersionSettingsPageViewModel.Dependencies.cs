using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SVL.Avalonia.Services;

namespace SVL.Avalonia.ViewModels;

public sealed partial class VersionSettingsPageViewModel
{
    private ModDependencyGraph? _dependencyGraph;
    private int[] _dependencyKeys = [];
    [ObservableProperty] private string _dependencyFilter = "";
    [ObservableProperty] private string[] _dependencyChoices = [];
    [ObservableProperty] private int _dependencyIndex = -1;
    [ObservableProperty] private string _dependencyDescription = "";
    [ObservableProperty] private string _dependencySummary = "";
    [ObservableProperty] private bool _showDependencyMap;

    [RelayCommand]
    private async Task AnalyzeDependenciesAsync()
    {
        if (RescueBusy || IsScanningMods) return;
        await InspectModsAsync();
        if (RescueOpen && _dependencyGraph != null) ShowDependencyMap = true;
    }

    private void SetGraph(ModDependencyGraph? graph)
    {
        _dependencyGraph = graph;
        DependencySummary = graph == null ? "" :
            $"本地依赖 · {graph.Count} 个启用项 · {graph.Blocked} 个受影响 · {graph.CycleCount} 组循环";
        DependencyFilter = "";
        FilterDependencies();
        ShowDependencyMap = false;
    }

    partial void OnDependencyFilterChanged(string value) => FilterDependencies();
    partial void OnDependencyIndexChanged(int value) => UpdateDependencyText();

    private void FilterDependencies()
    {
        var labels = _dependencyGraph?.Labels ?? [];
        var query = DependencyFilter.Trim();
        _dependencyKeys = Enumerable.Range(0, labels.Length)
            .Where(i => labels[i].Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        DependencyChoices = _dependencyKeys.Select(i => labels[i]).ToArray();
        DependencyIndex = _dependencyKeys.Length == 0 ? -1 : 0;
        UpdateDependencyText();
    }

    private void UpdateDependencyText()
    {
        int i = DependencyIndex;
        DependencyDescription = i < 0 || i >= _dependencyKeys.Length
            ? "没有匹配的启用项" : _dependencyGraph?.Describe(_dependencyKeys[i]) ?? "";
    }

    // Include dependants of nested manifests when the user removes a whole folder.
    private async Task<bool> ConfirmModImpactAsync(IReadOnlyList<ModManageItem> targets, string title, string prompt)
    {
        if (IsScanningMods || !TryGetCurrentModsPath(out var root) || root != _scannedModsRoot)
        {
            Status = "实例或列表已变化，请刷新后重试。";
            return false;
        }
        var paths = targets.Select(t => t.FullPath).ToArray();
        var mods = Mods.Where(m => m.RescueHasManifest).Select(DescribeRescueMod).ToArray();
        var warning = new ModDependencyGraph(root, mods).RemovalWarning(paths);
        if (warning.Length == 0 && prompt.Length == 0) return true;
        if (prompt.Length == 0) prompt = $"{title}：确定处理所选的 {targets.Count} 个 Mod 吗？";
        if (!await _dialogService.ShowConfirmAsync(title, prompt + warning)) return false;
        if (!IsScanningMods && TryGetCurrentModsPath(out var now) && now == root && root == _scannedModsRoot &&
            targets.Select((item, i) => Mods.Contains(item) && item.FullPath == paths[i]).All(valid => valid))
            return true;
        Status = "实例或列表已变化，操作已取消。";
        return false;
    }
}
