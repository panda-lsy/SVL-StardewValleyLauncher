using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SVL.Avalonia.Services;

namespace SVL.Avalonia.ViewModels;

public sealed record RescueRow(string Title, string Detail, string ActionLabel, IAsyncRelayCommand Action)
{
    public bool HasAction => ActionLabel.Length != 0;
}

public partial class ModManageItem
{
    internal bool RescueHasManifest { get; init; }
    internal string RescueEntryDll { get; init; } = "";
    internal string RescueMinimumApi { get; init; } = "";
    internal string RescueVersion { get; init; } = "";
}

public sealed partial class VersionSettingsPageViewModel
{
    public event Action<string>? RescueSearchRequested;
    [ObservableProperty] private bool _rescueOpen;
    [ObservableProperty] private bool _rescueBusy;
    [ObservableProperty] private string _rescueSummary = "";
    [ObservableProperty] private string _rescueLogStatus = "";
    [ObservableProperty] private IReadOnlyList<RescueRow> _rescueRows = [];
    [ObservableProperty] private bool _hasMoreRescueRows;
    [ObservableProperty] private int _rescueFilter;
    [ObservableProperty] private bool _hasRescueIssues;
    [ObservableProperty] private bool _emptyRescueFilter;
    private RescueIssue[] _rescueIssues = [];
    private RescueIssue[] _rescueFiltered = [];

    partial void OnRescueFilterChanged(int value)
    {
        if (RescueOpen && HasRescueIssues) FilterRescue();
    }

    private void FilterRescue()
    {
        _rescueFiltered = RescueFilter is >= 1 and <= 3
            ? _rescueIssues.Where(i => (int)i.Kind == RescueFilter - 1).ToArray() : _rescueIssues;
        EmptyRescueFilter = _rescueFiltered.Length == 0 && HasRescueIssues;
        RescueRows = [];
        MoreRescueRows();
    }
    private int _rescueGeneration;
    private int _rescuePageGeneration;

    internal void LeaveRescue()
    {
        _rescuePageGeneration++;
        CloseRescue();
    }

    // The group switch summarizes its children. Only the folder name tells us
    // whether SMAPI loads a real parent manifest independently of those children.
    internal static RescueMod DescribeRescueMod(ModManageItem mod) => new(
        mod.FullPath, mod.DisplayName, mod.SourceDisplayName, mod.UniqueId.Trim(), mod.RescueVersion,
        !IsDisabledFolderName(mod.FullPath), mod.RescueEntryDll, mod.RescueMinimumApi,
        mod.DisplayDependencies.Where(d => d.IsRequired).Select(d =>
            new RescueDependency(d.UniqueId.Trim(), d.MinimumVersion)).ToArray())
    {
        PackageParentPath = mod.IsChildMod ? mod.ParentModId ?? "" : ""
    };
    private string? _rescueRoot;
    private string? _scannedModsRoot;
    private string[] _unreadableMods = [];

    // The normal list deliberately ignores broken JSON and Modpack manifests.
    // Keep only unreadable files and incomplete Mod-shaped objects for diagnostics.
    private static void RecordUnrecognizedManifest(string path, HashSet<string> unreadable)
    {
        if (!File.Exists(path)) return;
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return;
            using var doc = TryReadManifestDocument(path);
            RecordIndexedManifest(Path.GetDirectoryName(path)!, doc?.RootElement, unreadable);
            return;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or IOException or UnauthorizedAccessException) { }
        unreadable.Add(Path.GetDirectoryName(path)!);
    }

    private static void RecordIndexedManifest(string directory, System.Text.Json.JsonElement? manifest,
        HashSet<string> unreadable)
    {
        if (manifest is { ValueKind: System.Text.Json.JsonValueKind.Object } obj &&
            (TryGetJsonPropertyIgnoreCase(obj, "files", out _) ||
             TryGetJsonPropertyIgnoreCase(obj, "manifestType", out _) ||
             !(TryGetJsonPropertyIgnoreCase(obj, "UniqueID", out _) ||
               TryGetJsonPropertyIgnoreCase(obj, "ContentPackFor", out _) ||
               TryGetJsonPropertyIgnoreCase(obj, "EntryDll", out _)))) return;
        unreadable.Add(directory);
    }

    [RelayCommand]
    private void CloseRescue()
    {
        EndConfigEditor();
        _packPreview?.Cancel();
        CloseProfiles();
        ResetTrialView();
        _rescueGeneration++;
        RescueOpen = RescueBusy = HasMoreRescueRows = false;
        HasRescueIssues = EmptyRescueFilter = false;
        RescueFilter = 0;
        SetGraph(null);
        _rescueIssues = _rescueFiltered = [];
        RescueRows = [];
        _rescueRoot = null;
    }

    private bool RescueCurrent(int generation) => generation == _rescueGeneration && RescueOpen &&
        IsModsTab && IsModManageSection && !IsScanningMods && TryGetCurrentModsPath(out var root) &&
        root == _rescueRoot && root == _scannedModsRoot;

    [RelayCommand]
    private async Task InspectModsAsync()
    {
        if (IsScanningMods || RescueBusy || !IsModsTab || !IsModManageSection) return;
        CloseRescue();
        var generation = _rescueGeneration;
        RescueOpen = RescueBusy = true;
        RescueSummary = "正在检查安装与前置…";
        RescueLogStatus = "";
        try
        {
            if (!TryGetCurrentModsPath(out var root) || root != _scannedModsRoot)
            {
                RescueSummary = "当前实例尚未完成扫描，请先刷新 Mod 列表。";
                return;
            }
            _rescueRoot = root;
            var mods = Mods.Where(m => m.RescueHasManifest).Select(DescribeRescueMod).ToArray();
            var mobile = OperatingSystem.IsAndroid();
            var logDirectory = mobile ? ModRescueLog.MobileDirectory : Path.Combine(FarmDataPath, "ErrorLogs");
            var smapi = SmapiVersionText;
            var unreadable = _unreadableMods;
            var report = await Task.Run(() => ModRescue.Inspect(root, smapi, mods, logDirectory, mobile, unreadable));
            if (!RescueCurrent(generation)) return;
            if (SupportsTrial)
            {
                var plan = await Task.Run(() => new ModTrial(root, mods));
                if (!RescueCurrent(generation)) return;
                ShowTrial(plan);
            }
            SetGraph(report.Graph);
            _rescueIssues = report.Issues;
            RescueLogStatus = report.LogStatus;
            RescueSummary = $"已检查 {report.Enabled} 个启用目录 · " + (report.Issues.Length == 0
                ? "未发现已知问题" : $"前置 {Count(RescueKind.Dependency)} · 安装 {Count(RescueKind.Installation)} · 日志 {Count(RescueKind.Log)}");
            HasRescueIssues = report.Issues.Length > 0;
            FilterRescue();
            int Count(RescueKind kind) => report.Issues.Count(i => i.Kind == kind);
        }
        catch (Exception ex)
        {
            if (generation == _rescueGeneration) RescueSummary = "检查失败，请刷新 Mod 列表后重试。" + ex.Message;
        }
        finally { if (generation == _rescueGeneration) RescueBusy = false; }
    }

    [RelayCommand]
    private async Task RefreshRescueAsync()
    {
        if (!RescueOpen || RescueBusy || IsScanningMods) return;
        var page = _rescuePageGeneration;
        await ReloadModsAsync();
        if (page == _rescuePageGeneration && IsModManageSection && IsModsTab && !RescueOpen)
            await InspectModsAsync();
    }

    [RelayCommand]
    private void MoreRescueRows()
    {
        var generation = _rescueGeneration;
        var rows = RescueRows.ToList();
        foreach (var issue in _rescueFiltered.Skip(rows.Count).Take(5))
        {
            var label = issue.Action switch
            {
                RescueAction.Search => "搜索前置",
                RescueAction.Enable => "启用前置",
                RescueAction.Details => "查看详情",
                _ => ""
            };
            rows.Add(new RescueRow(issue.Title, issue.Detail, label,
                new AsyncRelayCommand(() => HandleRescueAsync(issue, generation))));
        }
        RescueRows = rows;
        HasMoreRescueRows = rows.Count < _rescueFiltered.Length;
    }

    private async Task HandleRescueAsync(RescueIssue issue, int generation)
    {
        if (RescueBusy) return;
        try
        {
            if (!RescueCurrent(generation)) return;
            if (issue.Action == RescueAction.Search)
            {
                RescueSearchRequested?.Invoke(SimplifyUniqueIdForDisplay(issue.Target));
                return;
            }
            var mod = Mods.FirstOrDefault(m => m.FullPath == issue.Target);
            if (mod == null) return;
            if (issue.Action == RescueAction.Details)
            {
                await ShowLocalItemDetail(mod);
                return;
            }
            if (issue.Action != RescueAction.Enable || !IsDisabledFolderName(mod.FullPath)) return;
            RescueBusy = true;
            if (!await _dialogService.ShowConfirmAsync("启用前置 Mod",
                $"将启用 {mod.DisplayName}（{mod.UniqueId}）。请先退出游戏，确认信任此 Mod。可在 Mod 管理中再次禁用。") ||
                !RescueCurrent(generation) || !IsDisabledFolderName(mod.FullPath) || !Mods.Contains(mod)) return;
            using (var lease = OpenFarmLibrary())
            {
                ValidateRescueTarget(_rescueRoot!, mod);
                if (!TryEnableModDirectory(mod)) { RescueSummary = Status; return; }
            }
            var page = _rescuePageGeneration;
            await ReloadModsAsync();
            if (page == _rescuePageGeneration) await InspectModsAsync();
        }
        catch (Exception e)
        {
            if (generation == _rescueGeneration) RescueSummary = "操作未完成。" + e.Message;
        }
        finally { if (generation == _rescueGeneration) RescueBusy = false; }
    }

    internal static void ValidateRescueTarget(string root, ModManageItem mod)
    {
        const string changed = "目录或清单已变化，请刷新后重新检查。";
        if (!IsDisabledFolderName(mod.FullPath) || ModRescue.HasDisabledParent(root, mod.FullPath))
            throw new IOException(changed);
        for (var dir = new DirectoryInfo(mod.FullPath); ; dir = dir.Parent ?? throw new IOException(changed))
        {
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException(changed);
            if (dir.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))) break;
        }
        var manifest = FindManifestPath(mod.FullPath) ?? throw new IOException(changed);
        if (File.GetAttributes(manifest).HasFlag(FileAttributes.ReparsePoint)) throw new IOException(changed);
        using var doc = TryReadManifestDocument(manifest);
        if (doc == null || string.IsNullOrWhiteSpace(mod.UniqueId) ||
            !string.Equals(mod.UniqueId, GetJsonStringFlexibleByCandidates(doc.RootElement, "UniqueID", "UniqueId"),
                StringComparison.OrdinalIgnoreCase)) throw new IOException(changed);
    }
}
