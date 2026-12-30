using SVL.Avalonia.Services;
using SVL.Core.Platform.Services;
using System.Diagnostics;

namespace SVL.Avalonia.ViewModels;

public sealed partial class VersionSettingsPageViewModel
{
    private bool SupportsTrial => IsSmapiInstance;

    private async Task LaunchTrialAsync(string root, Guid run, CancellationToken cancellation)
    {
        var folder = Path.GetDirectoryName(root)!;
        var exe = Path.Combine(folder, OperatingSystem.IsWindows() ? "StardewModdingAPI.exe" : "StardewModdingAPI");
        if (!File.Exists(exe)) throw new IOException("实例缺少 SMAPI 启动文件，请先修复安装。");
        var started = Stopwatch.StartNew();
        var farms = await Task.Run(() => DesktopFarmSession.Prepare(FarmDataPath, IsFarmInUse), cancellation);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            var mods = ModTrial.ResolveLaunch(root, run, out var isProfile);
            if (mods.Contains('"')) throw new IOException("排障目录包含无效字符。");
            var service = new ExternalProcessService(DebugConsoleService.Instance.AppendSmapi, SmapiTerminal.Instance.Attach);
            var trace = new DesktopStartupTrace(folder, true,
                isProfile ? StartupMode.Profile : StartupMode.Trial, started);
            var process = trace.Start(service, exe, $"--mods-path \"{mods}\"", folder, mods)
                ?? throw new IOException("无法启动 SMAPI，请检查安装和运行权限。");
            _ = WaitForTrialAsync(process, farms, trace);
        }
        catch { farms.Dispose(); throw; }
    }

    private static async Task WaitForTrialAsync(Process process, PcSaveLibrary lease, DesktopStartupTrace trace)
    {
        using (lease)
        using (process)
        {
            try { await process.WaitForExitAsync(); trace.Exited(process.ExitCode); }
            catch (Exception e) { DebugConsoleService.Instance.AppendSmapi(e.Message, true); }
        }
    }
}