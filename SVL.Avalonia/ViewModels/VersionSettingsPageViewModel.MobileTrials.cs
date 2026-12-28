using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SVL.Avalonia.Services;

namespace SVL.Avalonia.ViewModels;

public sealed partial class VersionSettingsPageViewModel
{
    private bool SupportsTrial => IsSmapiInstance && IsMobilePc && !IsAndroidModStaging;

    private static Task LaunchTrialAsync(string root, Guid run, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var host = PlatformInstalledGames.Current ?? throw new IOException("无法连接移动端运行宿主。");
        host.LaunchPcTrial(Path.GetDirectoryName(root)!, run);
        return Task.CompletedTask;
    }
}
