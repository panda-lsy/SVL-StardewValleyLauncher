namespace SVL.Avalonia.Services;

/// <summary>平台已安装的游戏；应用包名不是文件系统目录。</summary>
public sealed record PlatformInstalledGame(string PackageName, string DisplayName, string Version);

public interface IPlatformInstalledGames
{
    IReadOnlyList<PlatformInstalledGame> GetInstalledGames();
    bool TryLaunch(string packageName, out string message);
    bool SupportsPcGame(string path) => false;
    Task<string> InstallPcSmapiAsync(string path, string zipPath) =>
        throw new NotSupportedException("当前平台不支持 Steam 轻量实例。");
    Task<string> InstallNamedPcSmapiAsync(string path, string zipPath, string instanceName, CancellationToken cancellationToken) =>
        throw new NotSupportedException("当前平台不支持整合包轻量实例。");
    void LaunchPcTrial(string path, Guid run) =>
        throw new NotSupportedException("当前平台不支持独立排障。");
    void LaunchPcGame(string path, bool smapi, bool debug) =>
        throw new NotSupportedException("当前平台没有电脑版运行宿主。");
    /// <summary>已安装游戏对应的启动器私有暂存目录；不可用时不得回退到其他实例。</summary>
    string? GetModStagingRoot(string packageName) => null;
    /// <summary>Android PC 宿主的全局默认显示预设路径（版本未单独覆盖时回退）。</summary>
    string? GetPcDisplayOptionsFallbackPath() => null;
    /// <summary>Android PC 宿主的触控键位方案文件路径。</summary>
    string? GetPcTouchProfilePath() => null;
}

/// <summary>Android 宿主在创建视图模型前注入；桌面不使用此入口。</summary>
public static class PlatformInstalledGames
{
    public static IPlatformInstalledGames? Current { get; set; }
}
