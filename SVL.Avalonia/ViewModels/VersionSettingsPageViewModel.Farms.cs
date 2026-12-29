using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SVL.Core.Platform.Services;
using SVL.Avalonia.Services;

namespace SVL.Avalonia.ViewModels;

public sealed record FarmBackupRow(string Label, string Detail, IAsyncRelayCommand Restore, IAsyncRelayCommand Export);
public sealed record FarmChoice(string Slot, string Description, bool Valid, bool HasYesterday, FarmBackupRow[] History)
{
    public bool HasHistory => History.Length != 0;
}

public sealed partial class VersionSettingsPageViewModel
{
    private static readonly FilePickerFileType[] FarmTypes =
        [new("农场存档 ZIP") { Patterns = ["*.zip"], MimeTypes = ["application/zip", "application/x-zip-compressed"] }];
    internal Func<bool> IsFarmInUse { get; init; } = DesktopFarmSession.IsGameRunning;
    public bool IsFarmSection => SelectedSection == "Farms";
    internal string FarmDataPath { get; init; } = PcSaveLibrary.GameDataPath;
    [ObservableProperty] private bool _farmBusy;
    [ObservableProperty] private string _farmNotice = "";
    [ObservableProperty] private string _farmAutoText = "";
    [ObservableProperty] private string _farmAutoAction = "设置";
    [ObservableProperty] private IReadOnlyList<FarmChoice> _farmChoices = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasFarm))] private FarmChoice? _currentFarm;
    public bool HasFarm => CurrentFarm != null;
    private PcSaveLibrary OpenFarmLibrary() => new(FarmDataPath, IsFarmInUse);

    [RelayCommand]
    private async Task OpenFarmsAsync()
    {
        if (FarmBusy) return;
        SelectedSection = "Farms";
        await FarmOperationAsync(_ => Task.FromResult(""));
    }

    // Keep a single exclusive lease through file selection, confirmation and replacement.
    private async Task FarmOperationAsync(Func<PcSaveLibrary, Task<string>> action)
    {
        if (!IsFarmSection || FarmBusy) return;
        FarmBusy = true;
        string? slot = CurrentFarm?.Slot;
        FarmNotice = "正在检查存档…";
        try
        {
            using var library = await Task.Run(OpenFarmLibrary);
            var message = await action(library);
            var snapshot = await Task.Run(() => (library.AutoEnabled, library.RemindAfterGame,
                Farms: library.Farms().Select(f => (Farm: f, History: library.Backups(f.Slot))).ToArray()));
            FarmAutoText = snapshot.AutoEnabled
                ? $"启动前自动备份已更改的农场，每个保留最近 {PcSaveLibrary.AutoLimit} 份。"
                : "启动前自动备份已关闭，覆盖前仍会保留原档。";
            FarmAutoAction = snapshot.AutoEnabled ? "关闭" : "开启";
            ReminderAction = snapshot.RemindAfterGame ? "关闭提醒" : "开启提醒";
            FarmChoices = snapshot.Farms.Select(row =>
                new FarmChoice(row.Farm.Slot, row.Farm.Description, row.Farm.Valid, row.Farm.HasYesterday,
                    row.History.Select(BackupRow).ToArray())).ToArray();
            // Only a completed replacement may change the upload target, never a canceled preview.
            slot = library.AppliedSlot ?? slot;
            CurrentFarm = FarmChoices.FirstOrDefault(f => f.Slot == slot) ?? FarmChoices.FirstOrDefault();
            FarmNotice = message.Length > 0 ? message : HasFarm
                ? $"共 {FarmChoices.Count} 个农场 · 手动和覆盖前备份单独保留。"
                : "暂无农场。可导入一个完整的 PC 农场 ZIP，或在游戏中过夜保存。";
            await RefreshFarmProfilesAsync();
            Status = FarmNotice;
        }
        catch (OperationCanceledException) when (_farmSession?.IsCancellationRequested == true)
        {
            // Let the sync owner finish cancellation without opening a second dialog on a detached view.
            throw;
        }
        catch (Exception e)
        {
            FarmNotice = e is XmlException ? "存档 XML 不完整，无法读取。" : e.Message;
            Status = FarmNotice;
            await _dialogService.ShowMessageAsync("存档管理", FarmNotice);
        }
        finally { FarmBusy = false; }
    }

    private FarmBackupRow BackupRow(PcSaveBackup item)
    {
        string label = item.Kind switch { "safety" => "覆盖前", "auto" => "启动前", _ => "手动" };
        return new(label, $"{item.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {item.Bytes / 1048576d:0.##} MB",
            new AsyncRelayCommand(() => FarmOperationAsync(lib => ConfirmFarmAsync(lib,
                () => lib.PreviewBackup(item), $"恢复 {item.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} 的备份"))),
            new AsyncRelayCommand(() => FarmOperationAsync(lib => ExportZipAsync(lib, item.Slot, item))));
    }

    [RelayCommand]
    private Task ToggleFarmAutoAsync() => FarmOperationAsync(async lib =>
    {
        bool enabled = lib.AutoEnabled;
        if (enabled && !await _dialogService.ShowConfirmAsync("关闭自动备份",
            "将对所有 PC 实例生效。现有备份不会删除，恢复或导入覆盖前仍会保留原档。确定关闭？")) return "";
        await Task.Run(() => lib.AutoEnabled = !enabled);
        return enabled ? "已关闭启动前备份。" : "下次启动游戏前将自动备份。";
    });

    [RelayCommand]
    private Task BackupFarmAsync() => CurrentFarm is { Valid: true } farm
        ? FarmOperationAsync(async lib =>
        {
            await Task.Run(() => lib.Backup(farm.Slot));
            return "已保存手动备份。";
        }) : Task.CompletedTask;

    [RelayCommand]
    private Task ExportFarmAsync() => CurrentFarm is { Valid: true } farm
        ? FarmOperationAsync(lib => ExportZipAsync(lib, farm.Slot, null)) : Task.CompletedTask;

    private async Task<string> ExportZipAsync(PcSaveLibrary lib, string slot, PcSaveBackup? item)
    {
        var path = await _dialogService.SaveFilePathAsync("导出农场存档", $"{slot}-{DateTime.Now:yyyyMMdd-HHmmss}.zip", FarmTypes);
        if (string.IsNullOrEmpty(path)) return "";
        // The native picker requests confirmation before replacing an existing ZIP.
        await Task.Run(() => lib.Export(item ?? lib.Backup(slot), path, replaceConfirmed: true));
        return item == null ? "已备份并导出 ZIP。" : "已导出所选备份。";
    }

    [RelayCommand]
    private Task ImportFarmAsync() => FarmOperationAsync(async lib =>
    {
        var file = await _dialogService.BrowseFilePathAsync("导入单个 PC 农场 ZIP", FarmTypes);
        if (string.IsNullOrEmpty(file)) return "";
        return await ConfirmFarmAsync(lib, () => lib.PreviewImport(file), "导入农场");
    });

    [RelayCommand]
    private Task PreviousDayAsync() => CurrentFarm is { HasYesterday: true } farm
        ? FarmOperationAsync(lib => ConfirmFarmAsync(lib, () => lib.PreviewYesterday(farm.Slot),
            "回到前一天", "只回退游戏保留的两份 _old 文件，Mod 附加文件仍为当前版本。\n"))
        : Task.CompletedTask;

    private async Task<string> ConfirmFarmAsync(PcSaveLibrary lib, Func<PcSavePreview> prepare, string title, string note = "")
    {
        var preview = await Task.Run(prepare);
        if (preview.Identical) return "内容相同，无需替换。";
        if (title == "导入农场" && preview.Overwrites)
        {
            note = $"本机  {preview.CurrentDescription}\n{preview.Comparison}\n";
            if (preview.Risk && !await ConfirmConflictAsync(preview)) return "已保留本机存档。";
        }
        string warning = preview.Overwrites
            ? "将替换所有 PC 实例共享的同名存档。替换前自动备份原目录，备份失败将停止。"
            : "将添加到所有 PC 实例共享的存档目录。";
        if (!await _dialogService.ShowConfirmAsync(title,
            $"{preview.Description}\n{preview.Slot}\n\n{note}{warning}\n请确认游戏与 Mod 版本匹配。继续吗？"))
            return "已取消，原存档未更改。";
        await Task.Run(() => lib.Apply(preview));
        return preview.Overwrites ? "已恢复，原档保留在「覆盖前」备份中。" : "已添加农场。";
    }
}
