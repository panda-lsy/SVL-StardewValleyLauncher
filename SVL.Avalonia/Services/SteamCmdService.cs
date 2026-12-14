using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using SVL.Core.Platform.IO;

namespace SVL.Avalonia.Services;

/// <summary>SteamCMD 登录结果。</summary>
public enum SteamCmdLoginStatus
{
    /// <summary>登录成功（凭据已缓存，后续下载可复用）。</summary>
    Success,
    /// <summary>需要 Steam Guard / 两步验证码。</summary>
    NeedsGuardCode,
    /// <summary>账号或密码错误。</summary>
    InvalidCredentials,
    /// <summary>其他错误。</summary>
    Error
}

/// <summary>SteamCMD 登录结果详情。</summary>
public sealed record SteamCmdLoginResult(SteamCmdLoginStatus Status, string Message)
{
    public static SteamCmdLoginResult Success() => new(SteamCmdLoginStatus.Success, "登录成功");
}

/// <summary>Depot 下载结果详情。</summary>
public sealed record SteamCmdDepotResult(bool Success, string Message, string? ContentPath);

/// <summary>游戏版本选项（内置 Manifest ID 或"最新版"）。</summary>
public sealed record SteamGameVersionOption(string DisplayName, string? ManifestId)
{
    /// <summary>版本描述（来自 SteamCMD app_info 的 branch description），选中后在下方展示。</summary>
    public string Description { get; init; } = string.Empty;

    public override string ToString() => DisplayName;
}

/// <summary>
/// SteamCMD 集成服务：下载/安装 SteamCMD，登录 Steam 账号，通过 download_depot 下载
/// Stardew Valley 游戏文件（AppID 413150），根据当前系统选择对应 Depot，支持按 Manifest ID
/// 选择特定历史版本。SteamCMD 管理游戏文件下载和工作目录，HttpDownloadService 用于下载 SteamCMD 本身。
/// 参考：https://developer.valvesoftware.com/wiki/SteamCMD
/// </summary>
public sealed partial class SteamCmdService
{
    public const int StardewAppId = 413150;
    public const int StardewWindowsDepotId = 413151;
    public const int StardewMacDepotId = 413152;
    public const int StardewLinuxDepotId = 413153;

    private const string SteamCmdInstallerRoot = "https://steamcdn-a.akamaihd.net/client/installer/";

    private readonly HttpDownloadService _httpDownloadService;
    private readonly string _traceLogPath;
    private bool _preparedForLogin;

    public SteamCmdService(HttpDownloadService httpDownloadService, string? steamCmdDirectory = null, string? traceLogPath = null)
    {
        _httpDownloadService = httpDownloadService;
        _traceLogPath = traceLogPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SVL", "Avalonia", "logs", "steam-trace.log");
        var root = steamCmdDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SVL", "Avalonia", "steamcmd");
        // Android 复用桌面下载页和完整 ViewModel，但 SteamCMD 本身没有 Android 构建。
        // 构造 UI 不应执行平台支持断言；实际安装/运行仍通过 GetCurrentPlatform 明确拒绝。
        SteamCmdDirectory = OperatingSystem.IsAndroid() ? root :
            steamCmdDirectory != null ? root : ResolveInstallDirectory(root, GetCurrentPlatform());
    }

    public string SteamCmdDirectory { get; }

    /// <summary>用户可启动的游戏目录独立于 SteamCMD 下载工作区与可清理缓存。</summary>
    public string GetDefaultGameTargetPath(string? manifestId) => GetDefaultGameTargetPath(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), manifestId, GetCurrentPlatform());

    internal static string GetDefaultGameTargetPath(string localAppData, string? manifestId, OSPlatform platform)
    {
        var version = string.IsNullOrWhiteSpace(manifestId) ? "latest" :
            IsValidManifestId(manifestId) ? manifestId : string.Empty;
        if (version.Length == 0) return string.Empty;
        var depot = GetDepotId(platform).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Path.GetFullPath(Path.Combine(localAppData, "SVL", "Avalonia", "games", "Stardew Valley", depot, version));
    }

    internal static bool IsValidManifestId(string? manifestId) => string.IsNullOrWhiteSpace(manifestId) ||
        (manifestId.Length <= 20 && manifestId.All(char.IsAsciiDigit) && ulong.TryParse(manifestId, out var id) && id != 0);

    public string SteamCmdExecutablePath => RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
        ? Path.Combine(SteamCmdDirectory, "steamcmd.exe")
        : Path.Combine(SteamCmdDirectory, "steamcmd.sh");

    public bool IsSteamCmdInstalled => !OperatingSystem.IsAndroid() &&
        IsCompleteInstallation(SteamCmdDirectory, GetCurrentPlatform());

    internal static string ResolveInstallDirectory(string legacyRoot, OSPlatform platform)
    {
        if (platform == OSPlatform.Windows || IsCompleteInstallation(legacyRoot, platform)) return legacyRoot;
        if (platform == OSPlatform.OSX) return Path.Combine(legacyRoot, "macos");
        if (platform == OSPlatform.Linux) return Path.Combine(legacyRoot, "linux");
        throw new PlatformNotSupportedException("当前系统不支持安装 SteamCMD");
    }

    private static bool IsCompleteInstallation(string directory, OSPlatform platform)
    {
        if (platform == OSPlatform.Windows) return File.Exists(Path.Combine(directory, "steamcmd.exe"));
        if (!File.Exists(Path.Combine(directory, "steamcmd.sh"))) return false;
        if (platform == OSPlatform.OSX)
            return File.Exists(Path.Combine(directory, "steamcmd")) ||
                   File.Exists(Path.Combine(directory, "Steam.AppBundle", "Steam", "Contents", "MacOS", "steamcmd"));
        return platform == OSPlatform.Linux &&
               (File.Exists(Path.Combine(directory, "linux32", "steamcmd")) ||
                File.Exists(Path.Combine(directory, "linuxarm64", "steamcmd")));
    }

    internal static string GetInstallerFileName(OSPlatform platform)
    {
        if (platform == OSPlatform.Windows) return "steamcmd.zip";
        if (platform == OSPlatform.OSX) return "steamcmd_osx.tar.gz";
        if (platform == OSPlatform.Linux) return "steamcmd_linux.tar.gz";
        throw new PlatformNotSupportedException("当前系统不支持安装 SteamCMD");
    }

    private static OSPlatform GetCurrentPlatform() => OperatingSystem.IsWindows() ? OSPlatform.Windows :
        OperatingSystem.IsMacOS() ? OSPlatform.OSX : OperatingSystem.IsLinux() ? OSPlatform.Linux :
        throw new PlatformNotSupportedException("当前系统不支持安装 SteamCMD");

    /// <summary>查找当前平台已存在的 download_depot 内容目录。</summary>
    public string GetDepotContentPath() => GetDepotContentPath(GetDepotId(GetCurrentPlatform()));

    public string GetDepotContentPath(int depotId)
    {
        var candidates = GetDepotContentCandidates(SteamCmdDirectory, depotId, GetCurrentPlatform());
        return candidates.FirstOrDefault(HasDepotContents) ?? candidates[0];
    }

    internal static IReadOnlyList<string> GetDepotContentCandidates(string steamCmdDirectory, int depotId, OSPlatform platform)
    {
        string Under(string root) => Path.Combine(root, "steamapps", "content", $"app_{StardewAppId}", $"depot_{depotId}");
        var candidates = new List<string> { Under(steamCmdDirectory) };
        if (platform == OSPlatform.Linux)
        {
            // SteamCMD 的 Linux 启动脚本可能从架构目录运行真正的客户端，
            // 此时 depot 位于 linux32/steamapps 而不是安装目录的 steamapps。
            candidates.Add(Under(Path.Combine(steamCmdDirectory, "linux32")));
            candidates.Add(Under(Path.Combine(steamCmdDirectory, "linux64")));
            candidates.Add(Under(Path.Combine(steamCmdDirectory, "linuxarm64")));
        }
        return candidates;
    }

    private static bool HasDepotContents(string path)
    {
        try { return Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any(); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static string? ResolveCompletedDepotPath(
        string output, IReadOnlyList<string> candidates, string? expectedManifest, out string error)
    {
        var matches = DepotCompletionRegex().Matches(output ?? string.Empty);
        if (matches.Count == 0)
        {
            error = "SteamCMD 未报告游戏文件下载完成，已有下载文件已保留，请查看 SteamCMD 日志";
            return null;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (Match match in matches.Cast<Match>().Reverse())
        {
            var manifest = match.Groups["manifest"].Value;
            if (!string.IsNullOrWhiteSpace(expectedManifest) &&
                !string.Equals(expectedManifest.Trim(), manifest, StringComparison.Ordinal))
            {
                continue;
            }

            var reported = match.Groups["path"].Value;
            if (!OperatingSystem.IsWindows()) reported = reported.Replace('\\', '/');
            string fullReported;
            try { fullReported = Path.GetFullPath(reported); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }

            foreach (var candidate in candidates)
            {
                if (string.Equals(Path.GetFullPath(candidate), fullReported, comparison) && HasDepotContents(candidate))
                {
                    error = string.Empty;
                    return candidate;
                }
            }
        }

        error = "SteamCMD 报告的下载目录或 Manifest 与当前请求不匹配，已有下载文件已保留";
        return null;
    }

    [GeneratedRegex("Depot download complete\\s*:\\s*\"(?<path>[^\"\\r\\n]+)\"(?:\\s*\\(manifest\\s+(?<manifest>[0-9]+)\\))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DepotCompletionRegex();

    /// <summary>内置已知版本（Windows Depot 413151 的 Manifest ID，来源 SteamDB，作为兜底）。</summary>
    public static IReadOnlyList<SteamGameVersionOption> GetKnownVersions()
    {
        // 历史 Manifest 属于 Windows Depot，不能用于其他系统。
        if (!OperatingSystem.IsWindows()) return [new SteamGameVersionOption("最新版（当前分支）", null)];
        return
        [
            new SteamGameVersionOption("最新版（当前分支）", null),
            new SteamGameVersionOption("1.5.6 (64-bit)", "5609262347030774375"),
            new SteamGameVersionOption("1.5.6 (32-bit XNA)", "618057478175226131"),
            new SteamGameVersionOption("1.5.4", "7802000804251603756"),
            new SteamGameVersionOption("1.4.5", "6307986820908740561"),
            new SteamGameVersionOption("1.4.0", "2373680906867811602"),
            new SteamGameVersionOption("1.3.36", "3080804457574934302"),
            new SteamGameVersionOption("1.2.33", "5793210319202900873"),
            new SteamGameVersionOption("1.1", "7487215307508292747"),
            new SteamGameVersionOption("1.0", "3352391531516945586")
        ];
    }

    /// <summary>
    /// 通过 SteamCMD 自动获取当前系统 Depot 的可用版本分支（运行 app_info_print 并解析）。
    /// 不用硬编码：分支与 Manifest 都取自 SteamCMD 实际输出。
    /// </summary>
    public async Task<IReadOnlyList<SteamGameVersionOption>> FetchAvailableVersionsAsync(
        string? username,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsSteamCmdInstalled)
        {
            return [];
        }

        log?.Invoke("正在通过 SteamCMD 自动获取可用版本...");
        // 复用已缓存的登录凭证（+login 用户名）而非匿名，与游戏下载一致。
        var loginArg = string.IsNullOrWhiteSpace(username)
            ? "+login anonymous"
            : $"+login {EscapeArgument(username.Trim())}";
        var args = $"{loginArg} +app_info_update 1 +app_info_print {StardewAppId} +quit";
        // app_info_print 会输出数百行数据；完整内容仍用于解析，界面只显示状态和错误。
        Action<string>? statusLog = log == null ? null : line =>
        {
            if (IsSteamMetadataStatusLine(line)) log(line);
        };
        var commandResult = await RunSteamCmdAsync(args, statusLog, null, cancellationToken);
        var output = commandResult.Output;
        if (commandResult.ExitCode != 0 || output.Contains("FAILED login", StringComparison.OrdinalIgnoreCase) ||
            IsSteamPasswordPrompt(output) || IsSteamGuardPrompt(output))
            return [];
        var versions = ParseDepotVersions(output, GetDepotId(GetCurrentPlatform()));
        if (versions.Count > 0)
        {
            log?.Invoke($"已自动获取 {versions.Count} 个可用版本");
        }
        else
        {
            log?.Invoke("未能从 SteamCMD 解析可用版本（可能需登录或网络波动）");
        }

        return versions;
    }

    /// <summary>从 SteamCMD app_info_print 输出中解析指定 Depot 各分支（public/legacy_* 等）的 Manifest ID。</summary>
    internal static List<SteamGameVersionOption> ParseDepotVersions(string output, int depotId)
    {
        var result = new List<SteamGameVersionOption>();
        if (string.IsNullOrWhiteSpace(output))
        {
            return result;
        }

        // 按括号边界截取当前 Depot 和 manifests；不能依赖下一个 Depot ID 连续。
        var depotBlock = FindVdfBlock(output, depotId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var block = depotBlock == null ? null : FindVdfBlock(depotBlock, "manifests");
        if (block == null) return result;
        var matches = System.Text.RegularExpressions.Regex.Matches(
            block,
            @"""([\w.-]+)""\s*\{[^{}]*?""gid""\s*""(\d+)""");

        // 从 "branches" 段解析各分支的官方描述（如 "The legacy 1.5.6 version of Stardew Valley."）
        var descriptions = ParseBranchDescriptions(output);

        foreach (System.Text.RegularExpressions.Match match in matches)
        {
            var branch = match.Groups[1].Value;
            var gid = match.Groups[2].Value;
            if (string.IsNullOrWhiteSpace(gid))
            {
                continue;
            }

            var friendly = FriendlyBranchName(branch);
            descriptions.TryGetValue(branch, out var desc);
            // DisplayName 只放简短名称，描述放到 Description，选中后在下方展示。
            result.Add(new SteamGameVersionOption(friendly, gid)
            {
                Description = string.IsNullOrWhiteSpace(desc) ? string.Empty : Truncate(desc, 80)
            });
        }

        return result;
    }

    private static string? FindVdfBlock(string text, string key)
    {
        var match = Regex.Match(text, "\\\"" + Regex.Escape(key) + "\\\"\\s*\\{");
        if (!match.Success) return null;
        var start = match.Index + match.Length - 1;
        var depth = 0;
        var quoted = false;
        var escaped = false;
        for (var i = start; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted)
            {
                if (escaped) escaped = false;
                else if (ch == '\\') escaped = true;
                else if (ch == '"') quoted = false;
            }
            else if (ch == '"') quoted = true;
            else if (ch == '{') depth++;
            else if (ch == '}' && --depth == 0) return text.Substring(start, i - start + 1);
        }
        return null;
    }

    internal static int GetDepotId(OSPlatform platform)
    {
        if (platform == OSPlatform.Windows) return StardewWindowsDepotId;
        if (platform == OSPlatform.OSX) return StardewMacDepotId;
        if (platform == OSPlatform.Linux) return StardewLinuxDepotId;
        throw new PlatformNotSupportedException("当前系统没有对应的星露谷物语 Steam Depot");
    }

    /// <summary>解析 app_info_print 输出中 "branches" 段的 branch -> description 映射。</summary>
    private static Dictionary<string, string> ParseBranchDescriptions(string output)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(output))
        {
            return result;
        }

        var branchIdx = output.IndexOf("\"branches\"", StringComparison.OrdinalIgnoreCase);
        if (branchIdx < 0)
        {
            return result;
        }

        var branchesBlock = output.Substring(branchIdx);
        var matches = System.Text.RegularExpressions.Regex.Matches(
            branchesBlock,
            @"""([\w.-]+)""\s*\{[^}]*?""description""\s*""([^""]*)""");

        foreach (System.Text.RegularExpressions.Match match in matches)
        {
            result[match.Groups[1].Value] = match.Groups[2].Value;
        }

        return result;
    }

    private static string FriendlyBranchName(string branch)
    {
        return branch.ToLowerInvariant() switch
        {
            "public" => "最新版（当前分支）",
            "compatibility" => "兼容版（32 位 XNA）",
            "legacy_1.5.6" => "旧版 1.5.6",
            "legacy_1.6.8" => "旧版 1.6.8",
            "previous_version" => "上一版本",
            _ => branch
        };
    }

    private static string Truncate(string text, int max)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length <= max)
        {
            return text;
        }

        return text[..max] + "…";
    }

    /// <summary>下载当前系统的官方 SteamCMD 安装包，保留已有安装和账户数据。</summary>
    public async Task EnsureSteamCmdAsync(Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        if (IsSteamCmdInstalled)
        {
            log?.Invoke($"SteamCMD 已就绪: {SteamCmdExecutablePath}");
            return;
        }

        var platform = GetCurrentPlatform();
        var archiveName = GetInstallerFileName(platform);
        var archiveUrl = SteamCmdInstallerRoot + archiveName;
        if (platform != OSPlatform.Windows && (Directory.Exists(SteamCmdDirectory) || File.Exists(SteamCmdDirectory)))
            throw new IOException($"SteamCMD 安装目录已存在，已保留原有文件：{SteamCmdDirectory}");
        log?.Invoke("正在下载 SteamCMD 安装包...");
        if (platform == OSPlatform.Windows)
        {
            // 兼容旧 Windows 安装目录和已缓存的 Steam 登录状态。
            Directory.CreateDirectory(SteamCmdDirectory);
            var archivePath = Path.Combine(SteamCmdDirectory, archiveName);
            await _httpDownloadService.DownloadAsync(archiveUrl, archivePath, null, cancellationToken);
            log?.Invoke("正在解压 SteamCMD...");
            ZipFile.ExtractToDirectory(archivePath, SteamCmdDirectory, overwriteFiles: true);
            TryDeleteFile(archivePath);
        }
        else
        {
            // Unix 归档包含可执行权限及框架符号链接，先解压到全新目录，
            // 验证完整后再整体移动，避免覆盖旧版或残留安装中的用户文件。
            var parent = Path.GetDirectoryName(SteamCmdDirectory)
                         ?? throw new InvalidOperationException("无法确定 SteamCMD 安装目录");
            Directory.CreateDirectory(parent);
            var staging = Path.Combine(parent, ".svl-steamcmd-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                var archivePath = Path.Combine(staging, archiveName);
                var payload = Path.Combine(staging, "payload");
                await _httpDownloadService.DownloadAsync(archiveUrl, archivePath, null, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                log?.Invoke("正在解压 SteamCMD...");
                ExtractUnixBootstrap(archivePath, payload);
                if (!IsCompleteInstallation(payload, platform))
                    throw new InvalidDataException("SteamCMD 安装包缺少当前平台的启动脚本或程序");

                EnsureExecutable(Path.Combine(payload, "steamcmd.sh"));
                var nativeExecutable = platform == OSPlatform.OSX
                    ? Path.Combine(payload, "steamcmd")
                    : Path.Combine(payload, "linux32", "steamcmd");
                EnsureExecutable(nativeExecutable);
                cancellationToken.ThrowIfCancellationRequested();
                if (Directory.Exists(SteamCmdDirectory) || File.Exists(SteamCmdDirectory))
                    throw new IOException($"SteamCMD 安装目录已存在，已保留原有文件：{SteamCmdDirectory}");
                Directory.Move(payload, SteamCmdDirectory);
            }
            finally
            {
                // 仅清理本次创建的临时安装目录，不修改既有 SteamCMD 文件。
                TryDeleteDirectory(staging);
            }
        }

        if (!IsSteamCmdInstalled)
        {
            throw new InvalidOperationException("SteamCMD 安装失败：未找到可执行文件");
        }

        log?.Invoke("SteamCMD 安装完成");
        if (platform == OSPlatform.OSX && RuntimeInformation.OSArchitecture == Architecture.Arm64)
            log?.Invoke("SteamCMD 官方启动程序为 Intel 架构；Apple 芯片需要安装 Rosetta 2 才能启动。");
    }

    internal static void ExtractUnixBootstrap(string archivePath, string destination)
    {
        Directory.CreateDirectory(destination);
        using var file = File.OpenRead(archivePath);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        TarFile.ExtractToDirectory(gzip, destination, overwriteFiles: false);
    }

    private static void EnsureExecutable(string path)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var mode = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute);
    }

    /// <summary>先完成 SteamCMD 自更新，避免首次更新占用账号验证的等待时间。</summary>
    public async Task PrepareForLoginAsync(Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        if (_preparedForLogin) return;
        if (!IsSteamCmdInstalled) throw new InvalidOperationException("请先安装 SteamCMD");

        log?.Invoke("[SteamCMD] 正在检查客户端更新，首次运行可能需要几分钟，请稍候...");
        var result = await RunSteamCmdAsync("+quit", log, null, cancellationToken);
        if (result.ExitCode != 0)
            throw new IOException($"SteamCMD 更新或启动失败（退出码 {result.ExitCode}），请检查网络和上方日志后重试");

        _preparedForLogin = true;
        log?.Invoke("[SteamCMD] 客户端准备完成，开始账号验证。");
    }

    /// <summary>登录 Steam 账号（验证凭据并缓存 sentry，供后续 depot 下载复用）。</summary>
    public Task<SteamCmdLoginResult> LoginAsync(
        string username,
        string password,
        string? guardCode,
        Action<string>? log = null,
        CancellationToken cancellationToken = default,
        Func<CancellationToken, Task<string?>>? requestGuardCode = null,
        Action? onAppApproval = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        if (username.Any(char.IsControl) || password.Any(x => x is (char)13 or (char)10 or (char)0))
            throw new ArgumentException("Steam 账号和密码不能包含换行或控制字符。");
        if (!string.IsNullOrEmpty(guardCode) && !IsValidSteamGuardCode(guardCode))
            throw new ArgumentException("Steam Guard 验证码格式不合法。", nameof(guardCode));
        // 密码和验证码只写入子进程 stdin，不放入命令行或日志。
        var args = BuildLoginArgs(username);
        var secrets = new SteamCmdLoginSecrets(password, guardCode, requestGuardCode, onAppApproval);
        return RunLoginAsync(args, secrets, log, cancellationToken);
    }

    internal static bool IsValidSteamGuardCode(string? code) =>
        code is { Length: > 0 and <= 16 } && code.All(char.IsAsciiLetterOrDigit);

    /// <summary>下载游戏 Depot 到目标目录（targetPath 须不存在或为空目录）。</summary>
    public async Task<SteamCmdDepotResult> DownloadGameDepotAsync(
        string username,
        string? manifestId,
        string targetPath,
        Action<string>? log = null,
        Action<double>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsSteamCmdInstalled)
        {
            return new SteamCmdDepotResult(false, "SteamCMD 尚未准备，请返回登录页重新登录。", null);
        }

        if (string.IsNullOrWhiteSpace(username))
        {
            return new SteamCmdDepotResult(false, "请先登录 Steam 账号（会话未缓存）", null);
        }

        cancellationToken.ThrowIfCancellationRequested();
        manifestId = string.IsNullOrWhiteSpace(manifestId) ? null : manifestId.Trim();
        if (!IsValidManifestId(manifestId))
            return new SteamCmdDepotResult(false, "Manifest ID 必须是有效的 Steam 数字 ID。", null);

        var depotId = GetDepotId(GetCurrentPlatform());
        var depotContentCandidates = GetDepotContentCandidates(SteamCmdDirectory, depotId, GetCurrentPlatform());
        var cacheDir = GetGameCacheDir(manifestId);
        try
        {
            targetPath = string.IsNullOrWhiteSpace(targetPath) ? GetDefaultGameTargetPath(manifestId) :
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetPath));
            if (PathsOverlap(targetPath, SteamCmdDirectory) || PathsOverlap(targetPath, GameCacheRoot))
                return new SteamCmdDepotResult(false, "请选择 SteamCMD 工作目录和缓存目录之外的安装位置。", null);

            if (File.Exists(targetPath))
            {
                return new SteamCmdDepotResult(false, $"目标路径不是目录: {targetPath}", null);
            }

            if (Directory.Exists(targetPath) && Directory.EnumerateFileSystemEntries(targetPath).Any())
            {
                return new SteamCmdDepotResult(false, $"目标目录不为空: {targetPath}", null);
            }
        }
        catch (Exception ex)
        {
            return new SteamCmdDepotResult(false, $"无法检查目标目录: {ex.Message}", null);
        }

        string? depotContentPath = null;

        // 每次都由 SteamCMD 检查当前账号权限，并验证和复用工作目录的 Depot 文件。
        // 只有本次命令明确报告下载完成且 Manifest 匹配时才使用该目录。
        var depotCommand = string.IsNullOrWhiteSpace(manifestId)
            ? $"download_depot {StardewAppId} {depotId}"
            : $"download_depot {StardewAppId} {depotId} {manifestId.Trim()}";

        var versionLabel = string.IsNullOrWhiteSpace(manifestId) ? "最新版" : $"Manifest {manifestId.Trim()}";
        log?.Invoke($"开始下载 Stardew Valley 游戏文件（{versionLabel}）...");

        // 复用已缓存的会话：登录成功后 SteamCMD 会把登录态写到 config，这里只 +login 用户名
        // 即可免密复用，避免每次下载都重新认证/触发 Steam Guard。
        var loginArg = $"+login {EscapeArgument(username.Trim())}";

        // SteamCMD 的 depot 下载 stdout 会被块缓冲，无法实时拿进度。作为兜底：
        // 从日志里 "Downloading depot ... (N files, X MB)" 解析总大小，再监测 depot 目录
        // 增量来计算进度。
        long? totalBytes = null;
        var logWrapper = new Action<string>(msg =>
        {
            log?.Invoke(msg);
            if (totalBytes == null)
            {
                var totalMatch = System.Text.RegularExpressions.Regex.Match(
                    msg, @"Downloading depot \d+ \(\d+ files, ([\d.]+) MB\)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (totalMatch.Success && double.TryParse(totalMatch.Groups[1].Value, out var mb))
                {
                    totalBytes = (long)(mb * 1024 * 1024);
                }
            }
        });

        using var progressCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var monitor = StartDepotProgressMonitor(depotContentCandidates, () => totalBytes, onProgress, progressCts.Token);

        try
        {
            var commandResult = await RunSteamCmdAsync(
                loginArg + $" +{depotCommand} +quit",
                logWrapper,
                onProgress,
                cancellationToken);

            progressCts.Cancel();

            cancellationToken.ThrowIfCancellationRequested();

            if (commandResult.Output.Contains("FAILED login", StringComparison.OrdinalIgnoreCase) ||
                IsSteamPasswordPrompt(commandResult.Output) || IsSteamGuardPrompt(commandResult.Output) ||
                IsSteamAppApprovalPrompt(commandResult.Output))
            {
                return new SteamCmdDepotResult(false, "SteamCMD 缓存的登录已失效，请返回登录页重新登录。", null);
            }
            if (commandResult.ExitCode != 0)
            {
                return new SteamCmdDepotResult(false, $"SteamCMD 退出码异常: {commandResult.ExitCode}", null);
            }

            depotContentPath = ResolveCompletedDepotPath(commandResult.Output, depotContentCandidates, manifestId, out var depotError);
            if (depotContentPath == null)
            {
                return new SteamCmdDepotResult(false, depotError, null);
            }
            if (OperatingSystem.IsWindows() && !HasWindowsDepotLayout(depotContentPath))
                return new SteamCmdDepotResult(false,
                    "SteamCMD 报告完成，但目录缺少游戏主程序或 Content XNB。", null);
            log?.Invoke($"已确认 SteamCMD 游戏文件目录: {depotContentPath}");
        }
        finally
        {
            progressCts.Cancel();
            try { await monitor; } catch { }
        }

        // 在目标所在磁盘完成暂存后再发布。暂停时只清除本次复制的暂存，保留 SteamCMD 工作文件。
        try
        {
            await Task.Run(() => InstallGameDirectory(depotContentPath, targetPath, cancellationToken), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new SteamCmdDepotResult(false, $"复制游戏文件失败: {ex.Message}", depotContentPath);
        }

        // 保留已有的本机缓存管理入口。权限、校验和续传仍统一由 SteamCMD 处理。
        try
        {
            if (!Directory.Exists(cacheDir))
            {
                await Task.Run(() => InstallGameDirectory(targetPath, cacheDir, cancellationToken), cancellationToken);
                log?.Invoke($"游戏文件已写入缓存: {cacheDir}");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception cacheEx)
        {
            log?.Invoke($"写入游戏缓存失败（忽略）: {cacheEx.Message}");
        }

        log?.Invoke($"游戏文件已保存到: {targetPath}");
        return new SteamCmdDepotResult(true, "下载完成", targetPath);
    }

    internal static bool HasWindowsDepotLayout(string directory)
    {
        var content = Path.Combine(directory, "Content");
        return (File.Exists(Path.Combine(directory, "Stardew Valley.dll")) ||
                File.Exists(Path.Combine(directory, "Stardew Valley.exe")) ||
                File.Exists(Path.Combine(directory, "StardewValley.exe"))) &&
            Directory.Exists(content) && Directory.EnumerateFiles(content, "*.xnb", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false
            }).Any();
    }

    /// <summary>游戏下载缓存根目录（可在设置中清理）。</summary>
    public static string GameCacheRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SVL", "Avalonia", "cache", "game");

    private static string GetGameCacheDir(string? manifestId) => GetGameCacheDir(manifestId, GetCurrentPlatform());

    internal static string GetGameCacheDir(string? manifestId, OSPlatform platform)
    {
        var key = string.IsNullOrWhiteSpace(manifestId) ? "latest" : manifestId;
        var safe = new string(key.Where(char.IsLetterOrDigit).ToArray());
        if (string.IsNullOrWhiteSpace(safe))
        {
            safe = "latest";
        }
        // 保留 Windows 的旧缓存结构，其余平台必须隔离，避免命中 Windows 游戏文件。
        if (platform == OSPlatform.Windows) return Path.Combine(GameCacheRoot, safe);
        if (platform == OSPlatform.OSX) return Path.Combine(GameCacheRoot, "macos", safe);
        if (platform == OSPlatform.Linux) return Path.Combine(GameCacheRoot, "linux", safe);
        throw new PlatformNotSupportedException("当前系统没有对应的游戏缓存");
    }

    /// <summary>清理游戏下载缓存（供设置页调用）。</summary>
    public static void ClearGameCache()
    {
        try
        {
            if (Directory.Exists(GameCacheRoot))
            {
                Directory.Delete(GameCacheRoot, recursive: true);
            }
        }
        catch
        {
            // best-effort
        }
    }

    private static bool PathsOverlap(string left, string right)
    {
        static bool Contains(string root, string path)
        {
            var relative = Path.GetRelativePath(root, path);
            return relative != ".." && !Path.IsPathRooted(relative) &&
                !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
        return Contains(left, right) || Contains(right, left);
    }

    internal static void InstallGameDirectory(string sourceDir, string targetDir, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var parent = Path.GetDirectoryName(targetDir) ?? throw new IOException("请选择非根目录的安装位置。");
        Directory.CreateDirectory(parent);
        var staging = Path.Combine(parent, ".svl-game-install-" + Guid.NewGuid().ToString("N"));
        try
        {
            CopyDirectoryContents(sourceDir, staging, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var existed = Directory.Exists(targetDir);
            if (existed) Directory.Delete(targetDir, recursive: false);
            try { Directory.Move(staging, targetDir); }
            catch
            {
                if (existed && !File.Exists(targetDir)) Directory.CreateDirectory(targetDir);
                throw;
            }
        }
        finally
        {
            TryDeleteDirectory(staging);
        }
    }

    /// <summary>把 sourceDir 的内容复制到 destDir（保留目录结构）。</summary>
    internal static void CopyDirectoryContents(string sourceDir, string destDir, CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(sourceDir);
        var buffer = new byte[128 * 1024];
        CopyDirectoryContentsCore(root, destDir, root, buffer, cancellationToken);
    }

    private static void CopyDirectoryContentsCore(
        string sourceDir, string destDir, string sourceRoot, byte[] buffer, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(destDir);
        foreach (var item in new DirectoryInfo(sourceDir).EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = Path.Combine(destDir, item.Name);
            if (!OperatingSystem.IsWindows() && item.LinkTarget is { } link)
            {
                // macOS app 中的 Frameworks 依赖相对符号链接；不要跟随或复制链接外的文件。
                if (Path.IsPathRooted(link)) throw new InvalidDataException($"游戏文件包含绝对符号链接: {item.FullName}");
                var resolved = Path.GetFullPath(link, sourceDir);
                var relative = Path.GetRelativePath(sourceRoot, resolved);
                if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    throw new InvalidDataException($"游戏文件包含指向目录外的符号链接: {item.FullName}");
                if (item is DirectoryInfo) Directory.CreateSymbolicLink(target, link);
                else File.CreateSymbolicLink(target, link);
            }
            else if (item is DirectoryInfo directory)
            {
                CopyDirectoryContentsCore(directory.FullName, target, sourceRoot, buffer, cancellationToken);
            }
            else
            {
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"游戏文件包含不支持的重解析点: {item.FullName}");
                using (var source = File.OpenRead(item.FullName))
                using (var destination = File.Create(target))
                {
                    while (source.Read(buffer) is var read && read > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        destination.Write(buffer, 0, read);
                    }
                }
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(target, File.GetUnixFileMode(item.FullName));
            }
        }
    }

    /// <summary>监测 depot 下载目录的字节增量来估算下载进度（SteamCMD stdout 缓冲，实时进度不可靠）。</summary>
    private static Task StartDepotProgressMonitor(
        IReadOnlyList<string> depotContentPaths,
        Func<long?> getTotalBytes,
        Action<double>? onProgress,
        CancellationToken cancellationToken)
    {
        return Task.Run(async () =>
        {
            try
            {
                static long GetSize(string path)
                {
                    if (!Directory.Exists(path)) return 0;
                    return Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                        .Sum(file =>
                        {
                            try { return new FileInfo(file).Length; }
                            catch { return 0L; }
                        });
                }

                // 已存在的 depot 不代表本次下载进度，避免复用旧文件时立即显示 99%。
                var initialSizes = depotContentPaths.Select(path =>
                {
                    try { return GetSize(path); }
                    catch { return 0L; }
                }).ToArray();
                // 等待拿到总大小（从日志 "Downloading depot ... (N files, X MB)" 解析）
                long? total = null;
                while (!cancellationToken.IsCancellationRequested)
                {
                    total = getTotalBytes();
                    if (total is long t && t > 0)
                    {
                        break;
                    }
                    await Task.Delay(200, cancellationToken);
                }

                if (total is not long totalSize || totalSize <= 0)
                {
                    return;
                }

                while (!cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        long size = 0;
                        for (var i = 0; i < depotContentPaths.Count; i++)
                        {
                            size = Math.Max(size, Math.Max(0, GetSize(depotContentPaths[i]) - initialSizes[i]));
                        }
                        if (size > 0 || initialSizes.All(initial => initial == 0))
                            onProgress?.Invoke(Math.Clamp(size * 100.0 / totalSize, 0, 99));
                    }
                    catch { }

                    await Task.Delay(500, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                // 正常取消
            }
            catch
            {
                // 监测失败不影响下载
            }
        }, cancellationToken);
    }

    /// <summary>把 sourceDir 的内容合并移动到 destDir（不删除 destDir 本身，保留用户目录）。</summary>
    private static void MoveDirectoryContents(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);

        foreach (var subDir in Directory.GetDirectories(sourceDir))
        {
            var target = Path.Combine(destDir, Path.GetFileName(subDir));
            if (Directory.Exists(target))
            {
                MoveDirectoryContents(subDir, target);
                TryDeleteDirectory(subDir);
            }
            else
            {
                Directory.Move(subDir, target);
            }
        }

        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var target = Path.Combine(destDir, Path.GetFileName(file));
            if (File.Exists(target))
            {
                File.Delete(target);
            }
            File.Move(file, target);
        }
    }

    /// <summary>
    /// 运行用户输入的自定义 SteamCMD 指令（如 app_update、download_depot、quit 等）。
    /// 把输入包装为 "+&lt;command&gt; +quit" 运行并实时转发日志。
    /// </summary>
    public async Task RunCustomCommandAsync(
        string commandLine,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsSteamCmdInstalled)
        {
            log?.Invoke("SteamCMD 未安装，请先点击\"下载 SteamCMD\"");
            return;
        }

        var trimmed = commandLine?.Trim() ?? string.Empty;
        trimmed = trimmed.TrimStart('+');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return;
        }

        if (IsCredentialBearingCustomCommand(trimmed))
            throw new InvalidOperationException(
                "账号、密码和 Steam Guard 只能通过登录页输入，禁止将登录指令放入会记录日志的自定义命令栏。");

        log?.Invoke($"[SteamCMD] 执行自定义指令: +{trimmed}");

        var arguments = $"+{trimmed} +quit";
        await RunSteamCmdAsync(arguments, log, null, cancellationToken);
    }

    internal static string BuildLoginArgs(string username) =>
        "+login " + EscapeArgument(username);

    internal static bool IsSteamPasswordPrompt(string prompt) =>
        Regex.IsMatch(prompt, @"(?i)(?:^|\s)(?:enter\s+)?password\s*[:>]") ||
        prompt.Contains("enter your password", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSteamGuardPrompt(string prompt) =>
        Regex.IsMatch(prompt, @"(?i)(?:enter|input|type)[^\r\n]{0,80}(?:steam\s*guard|two.factor|authenticator|e-?mail)[^\r\n]{0,40}code") ||
        Regex.IsMatch(prompt, @"(?i)(?:enter|input|type)[^\r\n]{0,40}code[^\r\n]{0,80}(?:steam\s*guard|two.factor|authenticator|e-?mail)") ||
        Regex.IsMatch(prompt, @"(?i)(?:steam\s*guard|two.factor|authenticator|e-?mail|steam\s*guard\s*app)\s*code\s*[:>]");

    internal static bool IsSteamAppApprovalPrompt(string prompt) =>
        Regex.IsMatch(prompt, @"(?i)waiting\s+for\s+(?:the\s+)?(?:login\s+)?(?:confirmation|approval)(?:[\s.:!]|$)") ||
        Regex.IsMatch(prompt, @"(?i)\b(?:confirm|approve|accept)\b[^\r\n]{0,120}\b(?:steam\s+(?:mobile\s+)?(?:app|authenticator)|mobile\s+(?:app|device|authenticator)|(?:your|the)\s+phone)\b") ||
        Regex.IsMatch(prompt, @"(?i)\bsteam\s+(?:mobile\s+)?(?:app|authenticator)\b[^\r\n]{0,120}\b(?:confirm|approve|accept)\b");

    internal static bool IsCredentialBearingCustomCommand(string command) =>
        Regex.IsMatch(command,
            @"(?i)(?:^|\s|\+)login\s|set_steam_guard_code|\bpassword\s",
            RegexOptions.CultureInvariant);

    private sealed record SteamCmdLoginSecrets(
        string Password, string? GuardCode, Func<CancellationToken, Task<string?>>? RequestGuardCode,
        Action? OnAppApproval);

    private async Task<SteamCmdLoginResult> RunLoginAsync(
        string args, SteamCmdLoginSecrets secrets, Action<string>? log, CancellationToken cancellationToken)
    {
        var result = await RunSteamCmdAsync(args + " +quit", log, null, cancellationToken, secrets);
        return ClassifyLoginResult(result.ExitCode, result.Output);
    }

    internal static SteamCmdLoginResult ClassifyLoginResult(int exitCode, string output)
    {
        if (output.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
            return new SteamCmdLoginResult(SteamCmdLoginStatus.Error, "登录尝试过于频繁，请稍后再试");

        if (output.Contains("Invalid Password", StringComparison.OrdinalIgnoreCase))
            return new SteamCmdLoginResult(SteamCmdLoginStatus.InvalidCredentials, "账号或密码错误");

        // 登录成功判定：新版本 SteamCMD 不再打印 "Logged in OK"，
        // 而是到达 "Waiting for client config" / "Waiting for user info" 即表示已通过认证。
        // 必须放在 "Steam Guard" 判定之前，否则成功登录时出现的 "Steam Guard code provided"
        // 会被误判为"需要验证码"。
        if (exitCode == 0 && !output.Contains("FAILED login", StringComparison.OrdinalIgnoreCase) &&
            (output.Contains("Logged in OK", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("Waiting for user info", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("Waiting for client config", StringComparison.OrdinalIgnoreCase)))
        {
            return SteamCmdLoginResult.Success();
        }

        if (output.Contains("Two-factor code", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("Two-factor", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("Steam Guard", StringComparison.OrdinalIgnoreCase))
        {
            return new SteamCmdLoginResult(
                SteamCmdLoginStatus.NeedsGuardCode,
                "需要 Steam Guard 验证码（邮箱验证码或手机令牌），请填写后重试");
        }

        return new SteamCmdLoginResult(
            SteamCmdLoginStatus.Error,
            $"登录失败（退出码 {exitCode}），请查看日志");
    }

    private readonly StringBuilder _lastOutput = new();

    /// <summary>
    /// 串行化所有 SteamCMD 进程执行。并发运行两个 steamcmd（如登录等待 Guard 时又触发
    /// app_info 自动查询）会互相干扰日志/锁文件，导致异常。用信号量保证同一时刻只有一个。
    /// </summary>
    private static readonly SemaphoreSlim SteamCmdLock = new(1, 1);

    /// <summary>写入独立步骤追踪日志，用于定位登录闪退的崩溃点（即使进程被原生终止也会保留）。</summary>
    private void Trace(string msg)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_traceLogPath)!);
            File.AppendAllText(_traceLogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {msg}{Environment.NewLine}");
        }
        catch
        {
            // best-effort
        }
    }

    /// <summary>掩盖命令参数中的 +login 密码/验证码，避免明文写进追踪日志。</summary>
    private static string RedactArgs(string args)
    {
        if (string.IsNullOrWhiteSpace(args))
        {
            return args;
        }

        // 登录参数允许空格、引号和加号，整条命令隐藏才能保证不会泄漏。
        return args.Contains("+login", StringComparison.OrdinalIgnoreCase)
            ? "[含登录参数，已隐藏]"
            : args;
    }

    internal static bool IsOsTypeEnumerationAssertion(string line) => Regex.IsMatch(
        line, @"Assertion Failed:\s*Missing String for EOSType\s*\(-?\d+\)", RegexOptions.IgnoreCase);

    internal static bool IsSteamMetadataStatusLine(string line) => Regex.IsMatch(line,
        @"\[SteamCMD\]|error|fail|invalid|timeout|timed out|rate limit|steam guard|two.factor|connecting|checking for|downloading update|update complete|assertion",
        RegexOptions.IgnoreCase);

    /// <summary>运行 SteamCMD 命令，实时转发输出到 log，解析进度百分比。</summary>
    /// <remarks>
    /// SteamCMD 首次运行时会自更新：它会打印 "[ NN%] Downloading update" 后 relaunch 自身，
    /// 此时父进程提前退出，实际命令（登录/下载）由子进程执行而未被本方法捕获。
    /// 因此在检测到自更新标记后会自动重跑一次，确保真实命令被执行并被捕获。
    /// </remarks>
    private sealed record SteamCmdCommandResult(int ExitCode, string Output);

    private async Task<SteamCmdCommandResult> RunSteamCmdAsync(
        string arguments,
        Action<string>? log,
        Action<double>? onProgress,
        CancellationToken cancellationToken,
        SteamCmdLoginSecrets? loginSecrets = null)
    {
        await SteamCmdLock.WaitAsync(cancellationToken);
        try
        {
            Trace($"RunSteamCmd 开始: {RedactArgs(arguments)}");
            for (var attempt = 0; attempt < 2; attempt++)
            {
                // 先清理残留的 steamcmd 进程：若上次自更新 relaunch 的子进程仍在运行，
                // 新实例会只打印 banner 就退出（"Already running" 类问题）。
                // 放到后台线程执行，避免占用 UI 线程导致卡顿。
                await Task.Run(KillLeftoverSteamCmdProcesses);
                Trace($"RunSteamCmd 清理完成，第 {attempt} 次执行: {RedactArgs(arguments)}");

                var (exitCode, selfUpdated) = await RunSteamCmdOnceAsync(arguments, log, onProgress,
                    cancellationToken, loginSecrets);
                Trace($"RunSteamCmd 完成 attempt={attempt} exitCode={exitCode} selfUpdated={selfUpdated}");

                if (!selfUpdated)
                {
                    return new SteamCmdCommandResult(exitCode, _lastOutput.ToString());
                }

                if (attempt == 0)
                {
                    log?.Invoke("[SteamCMD] 检测到自更新，重新执行命令以完成实际操作...");
                }
                else
                {
                    log?.Invoke("[SteamCMD] 自更新后仍检测到更新标记，停止重试");
                    return new SteamCmdCommandResult(exitCode, _lastOutput.ToString());
                }
            }

            return new SteamCmdCommandResult(1, _lastOutput.ToString());
        }
        catch (OperationCanceledException)
        {
            Trace("RunSteamCmd 已取消/超时");
            throw; // 取消/超时向上传播，由调用方给出明确提示
        }
        catch (Exception ex)
        {
            // 任何其它异常都不再向上冒泡，避免导致整个应用闪退
            Trace($"RunSteamCmd 异常: {ex.GetType().Name}: {ex.Message}");
            log?.Invoke($"[SteamCMD] 命令执行异常: {ex.Message}");
            return new SteamCmdCommandResult(1, _lastOutput.ToString());
        }
        finally
        {
            SteamCmdLock.Release();
        }
    }

    private void KillLeftoverSteamCmdProcesses()
    {
        try
        {
            var executablePath = Path.GetFullPath(SteamCmdExecutablePath);
            foreach (var process in Process.GetProcessesByName("steamcmd"))
            {
                try
                {
                    var processPath = process.MainModule?.FileName;
                    if (string.IsNullOrWhiteSpace(processPath) ||
                        !string.Equals(Path.GetFullPath(processPath), executablePath, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                    // ignore
                }
            }
        }
        catch
        {
            // ignore
        }
    }

    private async Task<(int ExitCode, bool SelfUpdated)> RunSteamCmdOnceAsync(
        string arguments,
        Action<string>? log,
        Action<double>? onProgress,
        CancellationToken cancellationToken,
        SteamCmdLoginSecrets? loginSecrets)
    {
        _lastOutput.Clear();

        var startInfo = new ProcessStartInfo
        {
            FileName = SteamCmdExecutablePath,
            Arguments = arguments,
            WorkingDirectory = SteamCmdDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var consoleLogs = new[] { "console.log", "console_log.txt" }
            .Select(name => Path.Combine(SteamCmdDirectory, "logs", name))
            .Select(path => (Path: path, Offset: File.Exists(path) ? new FileInfo(path).Length : 0L))
            .ToArray();
        using var process = new Process { StartInfo = startInfo };
        cancellationToken.ThrowIfCancellationRequested();
        process.Start();
        Trace("  进程已启动");

        // stdin 在登录挑战期间保持打开；只在 SteamCMD 明确提示 Password /
        // Steam Guard 时写入对应信息，避免已有缓存会话把密码当作普通命令读取。
        // 不在 ProcessStartInfo.Arguments、Windows 进程列表或应用日志存储密码。

        if (loginSecrets is null) process.StandardInput.Close();
        using var inputLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var syncLock = new object();
        var displayLock = new object();
        var lastDisplayed = new Dictionary<string, long>(StringComparer.Ordinal);
        var selfUpdated = false;
        var osAssertionReported = 0;
        var loginInputSync = new object();
        var passwordSent = false;
        var guardRequested = false;
        var appApprovalReported = false;
        Task? guardTask = null;
        string? submittedGuardCode = loginSecrets?.GuardCode;

        void FeedLoginPrompt(string prompt)
        {
            if (loginSecrets is not { } credentials || inputLifetime.IsCancellationRequested || process.HasExited) return;
            lock (loginInputSync)
            {
                if (!passwordSent && IsSteamPasswordPrompt(prompt))
                {
                    passwordSent = true;
                    process.StandardInput.WriteLine(credentials.Password);
                    process.StandardInput.Flush();
                    return;
                }

                if (!guardRequested && IsSteamGuardPrompt(prompt))
                {
                    // 同一个提示会同时出现在 stdout/stderr 和控制台日志，最多提交一次。
                    guardRequested = true;
                    guardTask = Task.Run(async () =>
                    {
                        try
                        {
                            var code = credentials.GuardCode;
                            if (string.IsNullOrEmpty(code) && credentials.RequestGuardCode is { } request)
                                code = await request(inputLifetime.Token).WaitAsync(inputLifetime.Token);
                            lock (loginInputSync)
                            {
                                if (inputLifetime.IsCancellationRequested || process.HasExited) return;
                                if (!IsValidSteamGuardCode(code))
                                {
                                    TryKillProcess(process);
                                    return;
                                }
                                submittedGuardCode = code;
                                process.StandardInput.WriteLine(code);
                                process.StandardInput.Flush();
                            }
                        }
                        catch (OperationCanceledException) when (inputLifetime.IsCancellationRequested) { }
                        catch { TryKillProcess(process); }
                    });
                }
                else if (!guardRequested && !appApprovalReported && IsSteamAppApprovalPrompt(prompt))
                {
                    appApprovalReported = true;
                    credentials.OnAppApproval?.Invoke();
                }
            }
        }

        void ProcessLine(string raw)
        {
            // 先识别原始提示，再过滤所有由本应用接收的输出（包括用于分类的缓冲区）。
            FeedLoginPrompt(raw);
            if (loginSecrets is { } credentials)
            {
                lock (loginInputSync)
                {
                    raw = raw.Replace(credentials.Password, "[Steam 密码已隐藏]", StringComparison.Ordinal);
                    if (!string.IsNullOrEmpty(submittedGuardCode))
                        raw = raw.Replace(submittedGuardCode, "[Steam Guard 已隐藏]", StringComparison.Ordinal);
                }
            }
            var trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                return;
            }

            lock (syncLock) _lastOutput.AppendLine(raw);
            if (IsOsTypeEnumerationAssertion(trimmed))
            {
                if (Interlocked.Exchange(ref osAssertionReported, 1) == 0)
                    log?.Invoke("[SteamCMD] 已折叠重复的系统类型检查提示，正在等待客户端更新或登录结果。");
                return;
            }

            lock (displayLock)
            {
                var now = Environment.TickCount64;
                if (!lastDisplayed.TryGetValue(trimmed, out var last) || now - last >= 2000)
                {
                    if (lastDisplayed.Count >= 256) lastDisplayed.Clear();
                    lastDisplayed[trimmed] = now;
                    log?.Invoke(trimmed);
                }
            }

            var progressMatch = ProgressRegex().Match(trimmed);
            if (progressMatch.Success && onProgress != null &&
                double.TryParse(progressMatch.Groups[1].Value, out var percent))
            {
                onProgress(Math.Clamp(percent, 0, 100));
            }

            var updateProgressMatch = UpdateProgressRegex().Match(trimmed);
            if (updateProgressMatch.Success && onProgress != null &&
                double.TryParse(updateProgressMatch.Groups[1].Value, out var updatePercent))
            {
                onProgress(Math.Clamp(updatePercent, 0, 100));
            }

            if (trimmed.Contains("Downloading update", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("Update complete", StringComparison.OrdinalIgnoreCase))
            {
                selfUpdated = true;
            }
        }

        async Task ReadOutputAsync(StreamReader reader)
        {
            try
            {
                // 两条管道均可出现没有换行的登录提示和用 \r 刷新的进度。
                var buffer = new char[4096];
                var pending = string.Empty;
                while (await reader.ReadAsync(buffer.AsMemory(), cancellationToken) is var read && read > 0)
                {
                    var lines = (pending + new string(buffer, 0, read)).Split(['\r', '\n']);
                    foreach (var line in lines.AsSpan(0, lines.Length - 1)) ProcessLine(line);
                    pending = lines[^1];
                    FeedLoginPrompt(pending);
                    ParseProgress(pending, onProgress);
                }
                ProcessLine(pending);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (IOException) { }
        }

        var outputTasks = new List<Task>
        {
            Task.Run(() => ReadOutputAsync(process.StandardOutput)),
            Task.Run(() => ReadOutputAsync(process.StandardError))
        };
        outputTasks.AddRange(consoleLogs.Select(logFile => Task.Run(() =>
            TailSteamLogFile(logFile.Path, logFile.Offset, process, ProcessLine, cancellationToken))));

        try
        {
            await process.WaitForExitAsync(cancellationToken);
            Trace($"  进程退出 exit={process.ExitCode}");
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { }
        }
        finally
        {
            inputLifetime.Cancel();
            await Task.WhenAll(outputTasks);
            if (guardTask is not null) await guardTask;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return (process.ExitCode, selfUpdated);
    }

    /// <summary>只读取本次 SteamCMD 进程启动后写入的控制台日志。</summary>
    private static async Task TailSteamLogFile(
        string filePath, long offset, Process process, Action<string> processLine, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var exited = process.HasExited;
                try
                {
                    if (File.Exists(filePath))
                    {
                        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        if (offset > stream.Length) offset = 0;
                        if (offset < stream.Length)
                        {
                            stream.Seek(offset, SeekOrigin.Begin);
                            using var reader = new StreamReader(stream, Encoding.UTF8);
                            var content = await reader.ReadToEndAsync(cancellationToken);
                            offset = stream.Position;
                            foreach (var line in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                                processLine(line);
                        }
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                if (exited) return;
                await Task.Delay(150, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    // SteamCMD 下载进度有两种：进度条式 "progress: 25.63"（depot 下载，无 %）
    // 与自更新 "[ 32%]"。这里不要求末尾 %，兼容 depot 下载进度。
    [GeneratedRegex(@"progress:\s*([\d.]+)")]
    private static partial Regex ProgressRegex();

    [GeneratedRegex(@"\[\s*(\d+)%\s*\]")]
    private static partial Regex UpdateProgressRegex();

    /// <summary>从原始输出文本扫描所有进度值（兼容 SteamCMD 用 \r 原地刷新、无换行的进度行）。</summary>
    private static void ParseProgress(string text, Action<double>? onProgress)
    {
        if (onProgress == null || string.IsNullOrEmpty(text))
        {
            return;
        }

        foreach (System.Text.RegularExpressions.Match match in ProgressRegex().Matches(text))
        {
            if (double.TryParse(match.Groups[1].Value, out var percent))
            {
                onProgress(Math.Clamp(percent, 0, 100));
            }
        }

        foreach (System.Text.RegularExpressions.Match match in UpdateProgressRegex().Matches(text))
        {
            if (double.TryParse(match.Groups[1].Value, out var percent))
            {
                onProgress(Math.Clamp(percent, 0, 100));
            }
        }
    }

    private static string EscapeArgument(string value)
    {
        if (value == null)
        {
            return "\"\"";
        }

        var builder = new StringBuilder(value.Length + 2);
        builder.Append('\"');
        var backslashes = 0;
        foreach (var character in value)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            if (character == '\"')
            {
                builder.Append('\\', backslashes * 2 + 1);
                builder.Append('\"');
                backslashes = 0;
                continue;
            }

            if (backslashes > 0)
            {
                builder.Append('\\', backslashes);
                backslashes = 0;
            }

            builder.Append(character);
        }

        builder.Append('\\', backslashes * 2);
        builder.Append('\"');
        return builder.ToString();
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // ignore
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // ignore
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // ignore
        }
    }
}
