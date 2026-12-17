namespace SVL.Avalonia.Services;

public interface IAndroidSmapiPreparation
{
    Task<string> InspectAsync(CancellationToken token);
    Task<string?> PrepareAsync(CancellationToken token);
    Task<string> ProbeNativeHostAsync(CancellationToken token) =>
        throw new NotSupportedException("当前平台没有原生宿主诊断。");
    Task<AndroidSmapiTarget> GetDownloadTargetAsync(CancellationToken token) =>
        throw new NotSupportedException("当前平台未提供 Android SMAPI 在线安装。");
    Task<string> PrepareDownloadedAsync(string zipPath, AndroidSmapiTarget target, CancellationToken token) =>
        throw new NotSupportedException("当前平台未提供 Android SMAPI 在线安装。");
}

public sealed record AndroidSmapiTarget(string PackageName, long BuildCode, string DisplayName, string Version, string ApkFingerprint);

public static class PlatformAndroidSmapi
{
    public const string ReleaseUrl = "https://github.com/NRTnarathip/SMAPI-Android-1.6/releases";
    public const long NexusModId = 44436;
    public const string NexusUrl = "https://www.nexusmods.com/stardewvalley/mods/44436?tab=files";
    public static IAndroidSmapiPreparation? Current { get; set; }
}
