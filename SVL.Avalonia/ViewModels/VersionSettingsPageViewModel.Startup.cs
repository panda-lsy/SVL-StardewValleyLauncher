using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SVL.Avalonia.Services;

namespace SVL.Avalonia.ViewModels;

public sealed record StartupInterval(string Phase, string Duration, double Share);

public sealed record StartupBreakdown(string Summary, string Details, string Comparison,
    StartupInterval[] Intervals, string History, string Ranking, string Advice)
{
    private static string Title(StartupPoint point) => point switch
    {
        StartupPoint.Prepared => "启动前检查与准备",
        StartupPoint.Process => "进程创建",
        StartupPoint.Window => "游戏窗口出现",
        StartupPoint.GameCache => "游戏缓存",
        StartupPoint.EntryAdapted => "入口适配",
        StartupPoint.HarmonyStart => "开始安装补丁",
        StartupPoint.HarmonyEnd => "补丁安装完成",
        StartupPoint.CoreReady => "核心就绪",
        StartupPoint.Runner => "运行器初始化",
        StartupPoint.ComponentInit => "组件初始化",
        StartupPoint.ComponentContent => "组件内容加载",
        StartupPoint.Scan => "开始扫描",
        StartupPoint.Metadata => "开始读取清单",
        StartupPoint.LoadMods => "开始加载 Mod",
        StartupPoint.ModsListed => "Mod 清单就绪",
        StartupPoint.PacksListed => "内容包清单就绪",
        StartupPoint.LaunchMods => "开始初始化 Mod",
        StartupPoint.ModsReady => "SMAPI 就绪",
        StartupPoint.FirstUpdate => "首次更新",
        StartupPoint.FirstDraw => "游戏首帧",
        _ => "其他"
    };

    private static string Time(long ms) => ms < 1000 ? $"{ms} ms" : $"{ms / 1000d:0.00} 秒";
    private static string Label(StartupSample s) =>
        (s.Smapi ? "SMAPI" : "原版") + (s.Mode switch
        {
            StartupMode.Profile => " · 配置方案",
            StartupMode.Trial => " · 排障",
            StartupMode.Safe => " · 安全启动",
            StartupMode.SafeProfile => " · 配置方案（安全启动）",
            _ => ""
        });

    public bool ShowRanking => Ranking.Length > 0;

    private static string ModTime(long us) => us < 1000 ? "<1 ms" : Time(us / 1000);
    private static string Rank(StartupSample s)
    {
        if (!s.Smapi) return "";
        if (s.ModCosts is not { Length: > 0 } rows) return "本次没有可区分的单 Mod 计时数据。";
        var lines = new List<string> { s.Android
            ? "首帧前回调累计 · 包含嵌套调用，不能相加为启动总时长"
            : "加载阶段估算 · 按相邻 SMAPI 日志到达间隔计算，受缓冲影响，不含 Entry" };
        foreach (var row in rows)
        {
            var parts = new List<string>();
            if (row.EntryUs > 0) parts.Add($"入口 {ModTime(row.EntryUs)}");
            if (row.LaunchUs > 0) parts.Add($"启动事件 {ModTime(row.LaunchUs)}");
            if (row.TickUs > 0) parts.Add($"更新 {ModTime(row.TickUs)}");
            string detail = parts.Count > 0 ? "  ·  " + string.Join(" / ", parts) : "";
            lines.Add($"{lines.Count}.  {row.Id}    {ModTime(row.TotalUs)}{detail}");
        }
        return string.Join("\n", lines);
    }

    private static string Suggest(StartupSample run, StartupPoint? peak)
    {
        if (run.Abnormal)
            return $"游戏进程异常退出（0x{run.ExitCode:X8}），本次不参与对比。先查看 SMAPI 日志和系统错误，再用安全模式复测。";
        if (run.Endpoint == StartupPoint.Process)
            return "仅观测到进程创建。稍后刷新，若没有出现窗口，请检查启动日志。";
        if (run.Total >= 1000 && run.GcPauseMs > run.Total / 10)
            return "GC 停顿超过总耗时的 10%。建议关闭其他占用内存的应用，再用相同方案复测。";
        if (run.ModCosts is { Length: > 0 } rows && rows[0].TotalUs >= Math.Max(100000, run.Total * 20))
        {
            var m = rows[0];
            string step = m.LoadUs > 0 ? "加载间隔较长，先检查磁盘读取和重复版本" :
                m.JsonUs > m.TotalUs / 2 ? "读取数据占比较高，先检查关联内容包数量" :
                m.EntryUs >= Math.Max(m.LaunchUs, m.TickUs) ? "入口初始化较慢，先核对该 Mod 与前置的版本" :
                m.LaunchUs >= m.TickUs ? "启动事件耗时较高，建议分批排查关联内容包" :
                "首次更新耗时较高，建议检查依赖和地图扩展";
            return $"{m.Id} 的{step}。在独立配置方案中保留必要前置，重复启动对照，勿直接删除原文件。";
        }
        return peak switch
        {
            StartupPoint.Prepared => "准备阶段较长。检查备份磁盘空间及方案副本是否能复用。",
            StartupPoint.Metadata or StartupPoint.LoadMods => "建议先在 Mod 管理中排查重复清单和失效的前置。",
            StartupPoint.FirstDraw or StartupPoint.FirstUpdate => "首次更新或绘制前的等待较长。可用独立方案减少高清贴图或特效，再复测。",
            _ => "请使用相同方案再启动一次，对照最长区间。首次生成缓存可能增加等待时间。"
        };
    }

    internal static StartupBreakdown? Describe(StartupSample[] samples)
    {
        if (samples.Length == 0) return null;
        var run = samples[0];
        var prior = samples.Skip(1).FirstOrDefault(run.Comparable);
        var comparison = "暂无启动方式、Mod 数量和计时终点一致的记录";
        if (prior != null)
        {
            var difference = run.Total - prior.Total;
            comparison = difference == 0 ? "与上次同类启动持平" :
                $"比上次同类启动{(difference > 0 ? "慢" : "快")} {Time(Math.Abs(difference))}";
        }
        if (run.Abnormal) comparison = "进程异常退出";
        StartupPoint? peak = null;
        long last = 0, longest = 0;
        string from = "开始", gap = "";
        var bars = new List<StartupInterval>();
        foreach (var point in run.Offsets.Where(p => p.Value <= run.Total).OrderBy(p => p.Value).ThenBy(p => p.Key))
        {
            string to = Title(point.Key);
            var delta = point.Value - last;
            if (delta > longest)
            {
                longest = delta;
                peak = point.Key;
                gap = $"最长区间为{from} → {to}，用时 {Time(delta)}";
            }
            if (delta > 0) bars.Add(new(to, Time(delta), 100d * delta / run.Total));
            (last, from) = (point.Value, to);
        }
        var info = new List<string> { run.Started.ToLocalTime().ToString("MM-dd HH:mm"), Label(run) };
        if (run.Mods >= 0) info.Add($"{run.Mods} 个 Mod");
        if (run.Packs >= 0) info.Add($"{run.Packs} 个内容包");
        if (run.GcPauseMs >= 0) info.Add("GC 停顿 " + Time(run.GcPauseMs));
        if (run.ManagedBytes >= 0) info.Add($"首帧托管内存 {run.ManagedBytes / 1048576d:F0} MiB");
        var origin = run.Android ? "从游戏加载器创建起算，不含启动前备份和资源索引。" :
            "从启动前准备起算。桌面端记录可观测的启动节点，未测量游戏首帧。";
        var details = string.Join("  ·  ", info) + "\n" + origin;
        if (bars.Count > 1) details += "\n" + gap + "。";
        var history = string.Join("\n", samples.Select(s =>
            $"{s.Started.ToLocalTime():MM-dd HH:mm}    {Label(s)}    {Title(s.Endpoint)}    {Time(s.Total)}{(s.Abnormal ? " · 异常退出" : "")}"));
        return new($"{Title(run.Endpoint)} · {Time(run.Total)}", details, comparison, bars.ToArray(), history, Rank(run), Suggest(run, peak));
    }
}

public sealed partial class VersionSettingsPageViewModel
{
    [ObservableProperty] private bool _startupReportOpen;
    [ObservableProperty] private StartupBreakdown? _startupReport;
    [ObservableProperty] private string _startupReportHint = "";
    private int _startupRequest;

    private void ResetStartupReport()
    {
        ++_startupRequest;
        StartupReportOpen = false;
        StartupReport = null;
    }

    [RelayCommand]
    private async Task ToggleStartupReportAsync()
    {
        if (StartupReportOpen) { ResetStartupReport(); return; }
        StartupReportOpen = true;
        await RefreshStartupReportAsync();
    }

    [RelayCommand]
    private async Task RefreshStartupReportAsync()
    {
        int request = ++_startupRequest;
        StartupReportHint = "正在读取本机启动记录…";
        try
        {
            var instance = CurrentInstanceFolderPath;
            var report = await Task.Run(() => StartupBreakdown.Describe(StartupHistory.Read(instance)));
            if (request != _startupRequest || !StartupReportOpen) return;
            StartupReport = report;
            StartupReportHint = report == null ? "暂无记录。通过 SVL 启动此实例后可在这里查看。" :
                "下方显示到达各节点前的区间耗时。仅保留本机最近 10 次记录。";
        }
        catch (Exception)
        {
            if (request != _startupRequest) return;
            StartupReport = null;
            StartupReportHint = "读取启动记录失败，请检查实例和本机数据目录。";
        }
    }
}
