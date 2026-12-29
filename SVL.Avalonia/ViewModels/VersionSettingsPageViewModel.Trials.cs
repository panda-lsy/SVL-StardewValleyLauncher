using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SVL.Avalonia.Services;

namespace SVL.Avalonia.ViewModels;

public sealed partial class VersionSettingsPageViewModel
{
    [ObservableProperty] private bool _trialsAvailable;
    [ObservableProperty] private bool _trialActive;
    [ObservableProperty] private bool _trialCanJudge;
    [ObservableProperty] private bool _trialCanRetry;
    [ObservableProperty] private string _trialStatus = "";
    private ModTrial? _trial;
    private TrialRound? _round;
    private CancellationTokenSource? _trialCopy;

    private void ResetTrialView()
    {
        _trialCopy?.Cancel();
        TrialsAvailable = TrialActive = TrialCanJudge = TrialCanRetry = false;
        _round = null;
        _trial = null;
        TrialStatus = "";
    }

    private void ShowTrial(ModTrial plan)
    {
        TrialsAvailable = true;
        _trial = plan;
        try
        {
            _round = plan.Read();
            TrialActive = _round != null;
            TrialCanRetry = _round is { Finished: false };
            TrialCanJudge = TrialCanRetry && !_round!.Safe;
            TrialStatus = _round == null
                ? $"安全模式不加载 Mod。二分排障按配套组件和必需前置分为 {plan.Size} 组，建议先确认空载正常。"
                : plan.Describe(_round);
        }
        catch (Exception)
        {
            TrialActive = true;
            TrialCanRetry = TrialCanJudge = false;
            TrialStatus = "Mod 或分组规则已变化，或进度已失效。请结束排障后重新开始。";
        }
    }

    [RelayCommand]
    private Task StartSafeAsync() => RunTrialAsync("safe");
    [RelayCommand]
    private Task BisectAsync() => RunTrialAsync("bisect");
    [RelayCommand]
    private Task TrialPassedAsync() => RunTrialAsync("pass");
    [RelayCommand]
    private Task TrialFailedAsync() => RunTrialAsync("fail");
    [RelayCommand]
    private Task RetryTrialAsync() => RunTrialAsync("retry");
    [RelayCommand]
    private Task EndTrialAsync() => RunTrialAsync("end");

    private async Task RunTrialAsync(string action)
    {
        var generation = _rescueGeneration;
        if (RescueBusy || !RescueCurrent(generation) || _trial is not { } plan) return;
        var root = _rescueRoot!;
        var current = _round;
        RescueBusy = true;
        using var copy = _trialCopy = new CancellationTokenSource();
        try
        {
            if (action != "end" && current == null &&
                !await _dialogService.ShowConfirmAsync(action == "safe" ? "安全模式启动" : "自动二分排障",
                    "将通过 SMAPI 加载临时 Mods 目录，不改变原 Mod 的启用状态。游戏和存档仍与原实例共用，请只测试到标题页，勿载入个人存档。" +
                    (action == "safe" ? "" : "\n请先确认完整组合可复现、空载正常。退出后标记本轮结果，下一组将自动启动。")))
                return;
            if (!RescueCurrent(generation)) return;
            TrialStatus = action == "end" ? "正在清理排障副本…" : "正在检查排障目录…关闭面板可取消。";
            int shown = -1;
            IProgress<(int Done, int Total)> progress = new Progress<(int Done, int Total)>(update =>
            {
                if (!ReferenceEquals(_trialCopy, copy) || !RescueCurrent(generation) || update.Done <= shown) return;
                shown = update.Done;
                TrialStatus = shown == update.Total ? "正在切换排障副本…" :
                    $"正在校验和准备文件 {shown:N0} / {update.Total:N0}，关闭面板可取消。";
            });
            var next = await Task.Run(() =>
            {
                using var lease = OpenFarmLibrary();
                copy.Token.ThrowIfCancellationRequested();
                if (action == "end") { plan.Clear(); return null; }
                if (plan.Read() != current) throw new IOException("排障进度已变化，请刷新。");
                var round = action switch
                {
                    "safe" or "bisect" when current == null => plan.Start(action == "safe"),
                    "retry" when current is { Finished: false } => current with { Run = Guid.NewGuid() },
                    "pass" or "fail" when current != null => plan.Advance(current, action == "fail"),
                    _ => throw new InvalidOperationException("请先结束当前排障。")
                };
                plan.Prepare(round, copy.Token, (done, total) => progress.Report((done, total)));
                if (plan.LastPreparation is { } stats)
                    DebugConsoleService.Instance.Append($"SVL.TrialPrep groups={round.Count} copied={stats.Copied} " +
                        $"reused={stats.Reused} parked={stats.Parked} scanMs={stats.ScanMs} verifyCopyMs={stats.VerifyCopyMs} " +
                        $"moveMs={stats.MoveMs} cleanupMs={stats.CleanupMs} totalMs={stats.TotalMs} " +
                        $"dirs={stats.Directories} scanWorkers={stats.ScanWorkers}");
                return round;
            });
            if (!RescueCurrent(generation)) return;
            shown = int.MaxValue;
            ShowTrial(plan);
            if (next is { Finished: false })
                await LaunchTrialAsync(root, next.Run, copy.Token);
        }
        catch (OperationCanceledException) when (copy.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!RescueCurrent(generation)) return;
            ShowTrial(plan);
            TrialStatus = $"未完成 · {ex.Message} " + TrialStatus;
        }
        finally
        {
            if (ReferenceEquals(_trialCopy, copy)) _trialCopy = null;
            if (generation == _rescueGeneration) RescueBusy = false;
        }
    }
}
