using System;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using SVL.Avalonia.Services;

namespace SVL.Avalonia.ViewModels;

public sealed partial class VersionSettingsPageViewModel
{
    [RelayCommand]
    private async Task RollbackLastInstallAsync()
    {
        int generation = _rescuePageGeneration;
        if (!TryGetCurrentModsPath(out var root) || !IsCurrent()) return;

        bool IsCurrent() => generation == _rescuePageGeneration && IsModsTab && IsModManageSection && !IsScanningMods &&
            TryGetCurrentModsPath(out var current) && root == current && root == _scannedModsRoot;

        try
        {
            var last = await Task.Run(() => ModInstallTransaction.Peek(root));
            if (!IsCurrent()) return;
            if (last == null)
            {
                await _dialogService.ShowMessageAsync("回滚上次安装", "当前实例没有可回滚的安装记录。支持此版本起的普通 Mod 下载、拖入和本地导入。");
                return;
            }

            var changes = last.Changes;
            int originalCount = changes.Count(c => c.Before != null);
            string details = string.Join("\n", changes.Take(8).Select(c =>
                $"{(c.Before == null ? "移除新增" : "恢复原版")}　{c.Name}"));
            if (changes.Length > 8) details += $"\n……另有 {changes.Length - 8} 个目录";
            string prompt = $"{last.Time:yyyy-MM-dd HH:mm:ss} · 恢复 {originalCount} 个旧目录，移除 {changes.Length - originalCount} 个新增目录。\n\n" +
                details + "\n\n请先退出游戏。若检测到配置或其他文件变化，将停止回滚以保护你的修改。";
            if (!await _dialogService.ShowConfirmAsync(last.Pending ? "恢复中断的安装" : "回滚上次安装", prompt) || !IsCurrent()) return;

            var staging = IsAndroidModStaging;
            Status = "正在核对文件和安装记录…";
            await Task.Run(() =>
            {
                using var lease = staging ? null : global::SVL.Core.Platform.Services.PcSaveLibrary.AcquireGameLock(FarmDataPath);
                ModInstallTransaction.Rollback(root, last);
            });
            if (!IsCurrent()) return;
            await ReloadModsAsync();
            Status = $"已回滚安装，恢复至安装前状态（{changes.Length} 个目录）。";
        }
        catch (Exception ex)
        {
            Status = $"无法回滚：{ex.Message}";
            await _dialogService.ShowMessageAsync("回滚上次安装", Status);
        }
    }
}
