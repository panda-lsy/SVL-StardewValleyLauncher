namespace SVL.Avalonia.Services;

/// <summary>
/// SteamKit2 Android 平台注入点；桌面 SteamCMD 路径完全独立。
/// QR 挑战 URL 为一次性会话数据。刷新令牌由平台宿主保管，不向界面传递。
/// </summary>
public interface ISteamMobileDepotBridge : IAsyncDisposable
{
    bool IsLoggedIn { get; }
    /// <summary>
    /// 尝试恢复本机已批准的会话。无有效的本机会话时返回 false，临时错误或取消由异常报告。
    /// </summary>
    Task<bool> RestoreSessionAsync(CancellationToken token) => Task.FromResult(false);
    Task<string> LoginWithQrAsync(
        Action<string> challengeUrlChanged,
        Action<string> statusChanged,
        CancellationToken cancellationToken);
    Task<string> LoginWithCredentialsAsync(
        string username,
        string password,
        bool preferGuardCode,
        Func<SteamMobileGuardPrompt, CancellationToken, Task<string>> requestGuardCode,
        Action<string> statusChanged,
        CancellationToken cancellationToken);
    // 默认实现允许只负责认证的桥接测试替身继续运行。
    Task<IReadOnlyList<SteamMobileGameVersion>> GetWindowsGameVersionsAsync(CancellationToken token) =>
        Task.FromResult<IReadOnlyList<SteamMobileGameVersion>>([]);
    string GetWindowsGameInstallPath(SteamMobileGameVersion version) => throw new NotSupportedException();
    Task<SteamMobileDepotDownloadResult> DownloadWindowsGameAsync(
        SteamMobileGameVersion version,
        Action<SteamMobileDownloadProgress> progressChanged,
        CancellationToken token) => throw new NotSupportedException();
    bool TryOpenSteamApp();
    void SignOut();

    /// <summary>
    /// 检查当前 Android 应用实际看到的网络、VPN 和 Steam HTTPS 连通性。
    /// 只做不携带账号凭据的诊断；不意味着 Steam CM WebSocket 或 Depot 授权已成功。
    /// </summary>
    Task<SteamMobileNetworkCheckResult> CheckNetworkAsync(CancellationToken cancellationToken);
}

public sealed record SteamMobileGuardPrompt(bool IsEmail, bool PreviousCodeWasIncorrect);

public sealed record SteamMobileNetworkCheckResult(
    bool NetworkAvailable,
    bool VpnTransportDetected,
    bool SteamHttpsReachable,
    string Description);

public sealed record SteamMobileGameVersion(ulong ManifestId, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed record SteamMobileDownloadProgress(long DownloadedBytes, long TotalBytes, string CurrentFile)
{
    public long? SessionDownloadedBytes { get; init; }
    public int? ActiveTransfers { get; init; }
    public double? NetworkBytesPerSecond { get; init; }
    public string? RecoveryStatus { get; init; }
}

public sealed record SteamMobileDepotDownloadResult(
    string GameDirectory, ulong ManifestId, int DownloadedFiles)
{
    public IReadOnlyList<string> VerifiedRelativePaths { get; init; } = [];
}

/// <summary>由 Android 应用启动时设置；不在桌面 VM 中硬编码 Android SDK 依赖。</summary>
public static class SteamMobileDepotBridge
{
    public static ISteamMobileDepotBridge? Current { get; set; }
}
