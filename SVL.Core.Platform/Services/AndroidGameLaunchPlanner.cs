namespace SVL.Core.Platform.Services;

/// <summary>
/// SVL 自己管理的 Android 启动模式。Cinderbox 和第三方 SMAPI Launcher 不是运行依赖。
/// PC 游戏目录与 Android 商店安装是两个独立的本体来源。
/// </summary>
public enum AndroidGameRuntimeMode
{
    PcVanilla,
    PcSmapi,
    OfficialVanilla,
    OfficialSmapi
}

public enum AndroidGameLaunchMechanism
{
    None,
    OfficialAndroidPackage,
    SvlPcMonoGameHost,
    SvlAndroidSmapiHost
}

public sealed record AndroidGameRuntimeOption(
    AndroidGameRuntimeMode Mode, string Name, string Description)
{
    public override string ToString() => Name;
}

public sealed record AndroidGameRuntimeEnvironment(
    IReadOnlyCollection<string> LaunchablePackages,
    string? SelectedPcGameDirectory,
    bool SvlPcHostReady,
    bool SvlPcSmapiReady,
    bool SvlAndroidSmapiHostReady,
    bool Is64BitProcess,
    int ApiLevel);

public sealed record AndroidGameLaunchDecision(
    AndroidGameRuntimeMode Mode, bool CanLaunch, AndroidGameLaunchMechanism Mechanism,
    string? PackageName, string? PcGamePath, string Message)
{
    public bool SmapiRequested => Mode is AndroidGameRuntimeMode.PcSmapi
        or AndroidGameRuntimeMode.OfficialSmapi;
}

/// <summary>
/// 纯净、可测试的 SVL 游戏版本/宿主决策。实际 PC MonoGame 宿主与 Android SMAPI
/// 尚未集成时必须明确拒绝启动，绝不可误启动第三方 Cinderbox 来冒充 SVL 的实现。
/// </summary>
public static class AndroidGameLaunchPlanner
{
    public static IReadOnlyList<AndroidGameRuntimeOption> Modes { get; } =
    [
        new(AndroidGameRuntimeMode.PcVanilla, "PC 版 · SVL 原版运行时",
            "使用当前选中的 PC 游戏版本。需 SVL 自己的 Android MonoGame 运行宿主。"),
        new(AndroidGameRuntimeMode.PcSmapi, "PC 版 · SVL SMAPI 运行时",
            "同一个 PC 游戏版本使用独立 Mod 配置；需 SVL Android 专用 SMAPI 适配层。"),
        new(AndroidGameRuntimeMode.OfficialVanilla, "Android 版 · 原生原版",
            "通过系统打开已安装的正版 Android 游戏，无第三方启动器依赖。"),
        new(AndroidGameRuntimeMode.OfficialSmapi, "Android 版 · SVL SMAPI 运行时",
            "基于官方 Android 本体的兼容适配。需要 SVL 自己实现 APK 资源解析及 SMAPI 入口。")
    ];

    public static IReadOnlyList<string> OfficialGamePackages { get; } =
    [
        "com.chucklefish.stardewvalley",
        "com.chucklefish.stardewvalleysamsung"
    ];

    // 为升级后的旧预览版兼容已有配置中的 Cinderbox* 文本值，不再启动 Cinderbox。
    public static AndroidGameRuntimeMode NormalizeMode(string? value) => value switch
    {
        "CinderboxVanilla" => AndroidGameRuntimeMode.PcVanilla,
        "CinderboxSmapi" => AndroidGameRuntimeMode.PcSmapi,
        _ when Enum.TryParse<AndroidGameRuntimeMode>(value, true, out var parsed)
             && Enum.IsDefined(parsed) => parsed,
        _ => AndroidGameRuntimeMode.OfficialVanilla
    };

    public static AndroidGameLaunchDecision Plan(
        AndroidGameRuntimeMode mode, AndroidGameRuntimeEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(environment.LaunchablePackages);
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));

        AndroidGameLaunchDecision Refuse(string reason) =>
            new(mode, false, AndroidGameLaunchMechanism.None, null, null, reason);

        if (environment.ApiLevel < 26)
            return Refuse("最低需要 Android 8.0（API 26）。");
        if (!environment.Is64BitProcess)
            return Refuse("此运行方式要求 64 位 Android 进程，无法使用 32 位运行环境。");

        var pc = mode is AndroidGameRuntimeMode.PcVanilla or AndroidGameRuntimeMode.PcSmapi;
        if (pc)
        {
            var gamePath = environment.SelectedPcGameDirectory;
            if (string.IsNullOrWhiteSpace(gamePath) ||
                !File.Exists(Path.Combine(gamePath, "Stardew Valley.dll")) ||
                !File.Exists(Path.Combine(gamePath, "StardewValley.GameData.dll")) ||
                !Directory.Exists(Path.Combine(gamePath, "Content")))
                return Refuse("请先在 SVL 版本列表中选择已验证的 PC 游戏版本。");

            if (!environment.SvlPcHostReady)
                return Refuse("SVL 自有 PC MonoGame Android GameHost 尚未接入，已保留当前版本，但不能直接执行 Windows/PC 游戏 DLL。");

            if (mode == AndroidGameRuntimeMode.PcSmapi && !environment.SvlPcSmapiReady)
                return Refuse("SVL PC 版 Android SMAPI 兼容层尚未安装或不匹配此游戏版本。");

            return new(mode, true, AndroidGameLaunchMechanism.SvlPcMonoGameHost,
                null, gamePath, "运行当前选中的 SVL PC 游戏版本。");
        }

        var packages = new HashSet<string>(environment.LaunchablePackages,
            StringComparer.OrdinalIgnoreCase);
        var installed = OfficialGamePackages.FirstOrDefault(packages.Contains);
        if (installed is null)
            return Refuse("未检测到 Play Store 或 Galaxy Store 正版 Android《星露谷物语》。");

        if (mode == AndroidGameRuntimeMode.OfficialVanilla)
            return new(mode, true, AndroidGameLaunchMechanism.OfficialAndroidPackage,
                installed, null, "通过系统启动原生正版游戏，不加载 SMAPI。");

        if (!environment.SvlAndroidSmapiHostReady)
            return Refuse("已检测到原生游戏，但 SVL 自有 Android SMAPI GameHost 尚未接入；不能把第三方 SMAPI Launcher 当作内部宿主。");

        return new(mode, true, AndroidGameLaunchMechanism.SvlAndroidSmapiHost,
            installed, null, "通过 SVL 自有兼容层加载此 Android 游戏及其 SMAPI。");
    }
}
