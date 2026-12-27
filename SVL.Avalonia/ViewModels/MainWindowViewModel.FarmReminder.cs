using System;
using System.Linq;
using System.Threading.Tasks;
using SVL.Core.Platform.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace SVL.Avalonia.ViewModels;

public partial class MainWindowViewModel
{
    private bool _checkingFarmChange;
    private string? _changedSlot;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasFarmReminder))]
    private string _farmReminder = "";
    public bool HasFarmReminder => FarmReminder.Length > 0;

    [RelayCommand]
    private void DismissFarmReminder()
    {
        _changedSlot = null;
        FarmReminder = "";
    }

    [RelayCommand]
    private async Task ReviewFarmChangeAsync()
    {
        var settings = VersionSettingsPage;
        if (settings.FarmBusy || _changedSlot == null) return;
        settings.ReloadFromSettings();
        if (!ReferenceEquals(CurrentPageViewModel, settings))
            NavigateToPage("版本设置", settings, pushCurrentToBackStack: true);
        await settings.OpenFarmsCommand.ExecuteAsync(null);
        if (!settings.IsFarmSection)
        {
            FarmReminder = "请先选择 Steam PC 实例再同步";
            return;
        }
        settings.CurrentFarm = settings.FarmChoices.FirstOrDefault(f => f.Slot == _changedSlot);
        if (!settings.SyncOpen) settings.ToggleFarmSyncCommand.Execute(null);
        DismissFarmReminder();
    }

    // Called on the UI dispatcher after a game exits or SVL is recreated.
    public async Task CheckFarmChangesAsync()
    {
        var settings = VersionSettingsPage;
        if (_checkingFarmChange || settings.FarmBusy || !PcSaveLibrary.HasSession(settings.FarmDataPath)) return;
        _checkingFarmChange = true;
        var started = System.Diagnostics.Stopwatch.StartNew();
        void Trace(string step) => global::SVL.Core.Platform.Diagnostics.RuntimeDebugLog.WriteLine($"[Farms] {step} {started.ElapsedMilliseconds} ms");
        try
        {
            Trace("pending");
            // MainActivity may resume just before :pcgame releases its exclusive lease.
            for (int attempt = 0; attempt < 8; ++attempt)
            {
                if (attempt > 0) await Task.Delay(450);
                if (settings.FarmBusy) return;
                string[]? changed = await Task.Run(settings.TryTakeChangedFarms);
                if (changed == null) continue;
                Trace(changed.Length == 0 ? "unchanged" : "changed");
                if (changed.Length == 0) return;
                _changedSlot = changed[0];
                var name = _changedSlot[.._changedSlot.LastIndexOf('_')];
                FarmReminder = changed.Length == 1 ? $"「{name}」的存档有更新" : $"{changed.Length} 个农场有更新";
                return;
            }
            Trace("busy");
        }
        catch (Exception ex)
        {
            Trace(ex.GetType().Name);
            global::SVL.Core.Platform.Diagnostics.RuntimeDebugLog.WriteLine($"[Farms] 存档同步提醒未完成 {ex.GetType().Name}");
        }
        finally { _checkingFarmChange = false; }
    }
}
