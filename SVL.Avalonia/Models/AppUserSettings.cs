namespace SVL.Avalonia.Models;

public sealed class AppUserSettings
{
    public string GameWindowTitle { get; set; } = "<default>";

    public string InstanceCustomLaunchArguments { get; set; } = string.Empty;

    public bool InstanceAutoConnectServer { get; set; }

    public string InstanceServerAddress { get; set; } = string.Empty;

    public string InstanceSteamInviteCode { get; set; } = string.Empty;

    public string LauncherTitle { get; set; } = "Stardew Valley Launcher";

    public string LauncherAppName { get; set; } = "SVL";

    /// <summary>
    /// 游戏启动后启动器的可见性行为：0=立即关闭，1=隐藏并在游戏退出后关闭，
    /// 2=隐藏并在游戏退出后恢复，3=最小化，4=保持不变。
    /// 使用整数保存以兼容旧 WPF 的 LauncherVisibility 枚举序列化格式。
    /// </summary>
    public int LauncherVisibility { get; set; } = 3;

    public bool EnableDownloadCache { get; set; } = true;

    public bool EnableDownloadProxy { get; set; }

    public string DownloadProxyUrl { get; set; } = string.Empty;

    public string DownloadProxyUserName { get; set; } = string.Empty;

    public string DownloadProxyPassword { get; set; } = string.Empty;

    public bool EnableDownloadFloatingTaskButton { get; set; } = true;

    public bool EnableAutoUpdateCheck { get; set; } = true;

    /// <summary>发现启动器新版本后自动下载，但不会自动安装或重启。</summary>
    public bool AutoDownloadUpdate { get; set; }

    /// <summary>启动时发现新版本后是否显示更新通知；不影响设置页中的手动检查。</summary>
    public bool ShowUpdateNotification { get; set; } = true;

    public string UpdateChannel { get; set; } = "稳定版";

    public string PreferredUpdateSource { get; set; } = "GitHub (推荐)";

    public string SkippedLauncherVersion { get; set; } = string.Empty;

    public bool RegisterNxmProtocolOnStartup { get; set; } = true;

    public string CollectionInstallConflictStrategy { get; set; } = "覆盖";

    /// <summary>整合包安装时的最大并发下载数（1-10），兼容旧 WPF 的 MaxConcurrentModDownloads。</summary>
    public int CollectionDownloadParallelism { get; set; } = 3;

    public string ThemeMode { get; set; } = "跟随系统";

    public string ThemeStyleName { get; set; } = "Stardew";

    public string ThemeColorScheme { get; set; } = "Blue";

    /// <summary>
    /// 可选的自定义强调色（#RRGGBB）。为空时跟随当前配色方案。
    /// 旧 WPF 的默认值 #7C4DFF 未实际应用，迁移时会按“未设置”处理。
    /// </summary>
    public string PrimaryColor { get; set; } = string.Empty;

    public string UiLanguage { get; set; } = "zh-CN";

    public bool ShowNotifications { get; set; } = true;

    /// <summary>来源为“全部”时是否提示类型筛选不可用。</summary>
    public bool ShowModTypeFilterDisabledNotice { get; set; } = true;

    public bool DebugMode { get; set; }

    public string LogLevel { get; set; } = "Info";

    public bool MinimizeToTrayOnStartup { get; set; }

    public bool MinimizeToTrayOnClose { get; set; }

    public int SettingsTabIndex { get; set; } = 0;

    public string InstanceName { get; set; } = "Default Instance";

    public string InstanceDescription { get; set; } = string.Empty;

    public bool IsFavoriteInstance { get; set; }

    public string PreferredInstancePath { get; set; } = string.Empty;

    public List<string> FavoriteInstanceKeys { get; set; } = [];

    public bool OverrideSteamLaunchOptions { get; set; }

    public string SteamLaunchOptions { get; set; } = string.Empty;

    public string PreferredLaunchMode { get; set; } = "自动";

    /// <summary>仅 Android 使用：SVL 自有 PC/Android 游戏宿主模式。旧 Cinderbox* 配置读取时迁移，不依赖 Cinderbox。</summary>
    public string AndroidRuntimeMode { get; set; } = "OfficialVanilla";

    /// <summary>Android 系统安装的游戏包名；为空时使用所选 PC 版本。</summary>
    public string AndroidSelectedPackageName { get; set; } = string.Empty;

    /// <summary>Android 打开文件夹时默认使用的文件管理器包名；为空表示每次询问。</summary>
    public string AndroidDefaultFileManagerPackage { get; set; } = string.Empty;

    /// <summary>Android 默认文件管理器的显示名称。</summary>
    public string AndroidDefaultFileManagerLabel { get; set; } = string.Empty;

    /// <summary>系统安装的 Android 游戏按包名单独保存个性化信息。</summary>
    public Dictionary<string, AndroidInstancePreferences> AndroidInstancePreferences { get; set; } = new(StringComparer.Ordinal);

    public bool EnableSafeLaunch { get; set; }

    public string NexusApiKey { get; set; } = string.Empty;

    public string NexusOAuthAccessToken { get; set; } = string.Empty;

    public string NexusOAuthRefreshToken { get; set; } = string.Empty;

    public string NexusOAuthIdToken { get; set; } = string.Empty;

    public string NexusUserName { get; set; } = string.Empty;

    public string NexusMembershipType { get; set; } = string.Empty;

    public int NexusUserId { get; set; }

    /// <summary>旧 WPF Nexus OAuth 头像地址。</summary>
    public string NexusOAuthAvatarUrl { get; set; } = string.Empty;

    /// <summary>旧 WPF Nexus OAuth 头像本地缓存路径。</summary>
    public string NexusOAuthAvatarLocalPath { get; set; } = string.Empty;

    /// <summary>是否永久屏蔽 NexusMods 登录失效提醒（可在设置页重新开启）。</summary>
    public bool SuppressNexusAuthNotification { get; set; }

    /// <summary>窗口尺寸模式：默认/最大化/自定义。</summary>
    public string WindowSizeMode { get; set; } = "默认";

    /// <summary>自定义窗口宽度（仅 WindowSizeMode=自定义 时生效）。</summary>
    public int CustomWindowWidth { get; set; } = 1050;

    /// <summary>自定义窗口高度（仅 WindowSizeMode=自定义 时生效）。</summary>
    public int CustomWindowHeight { get; set; } = 680;

    /// <summary>是否启用动画效果。</summary>
    public bool EnableAnimations { get; set; } = true;

    /// <summary>主窗口背景透明度（0-100）；0 表示完全不透明。</summary>
    public int BackgroundTransparencyPercent { get; set; } = 25;

    /// <summary>旧版二值透明设置，仅用于兼容读取历史配置。</summary>
    public bool EnableTransparency { get; set; } = true;

    /// <summary>界面字体大小（pt）。</summary>
    public int FontSize { get; set; } = 14;

    /// <summary>下载分段线程数（1-16）。</summary>
    public int DownloadSegmentThreads { get; set; } = 4;

    /// <summary>Mod 更新检测并发数。</summary>
    public int MaxConcurrentModUpdateChecks { get; set; } = 4;

    /// <summary>Mod 汉化检测并发数。</summary>
    public int MaxConcurrentModLocalizationChecks { get; set; } = 4;

    /// <summary>SMAPI 默认下载源（GitHub/NexusMods）。</summary>
    public string DefaultSmapiSource { get; set; } = "GitHub";

    /// <summary>Mod 默认下载源（NexusMods/CurseForge）。</summary>
    public string DefaultModSource { get; set; } = "NexusMods";

    /// <summary>是否启用 NexusMods 搜索缓存。</summary>
    public bool EnableNexusModsSearchCache { get; set; } = true;

    /// <summary>NexusMods 搜索缓存保留时长（分钟）。</summary>
    public int CacheRetentionMinutes { get; set; } = 5;

    /// <summary>已完成下载归档缓存保留时长（分钟）。默认 7 天，避免清理搜索缓存时误删可复用的 Mod 归档。</summary>
    public int DownloadCacheRetentionMinutes { get; set; } = 10080;

    /// <summary>社区汉化首选源（GitHub / Gitee），默认 Gitee（国内访问更稳定）。</summary>
    public string LocalizationPreferredSource { get; set; } = "Gitee";
}

/// <summary>游戏启动后启动器的可见性行为。数值顺序兼容旧 WPF 配置。</summary>
public enum LauncherVisibilityBehavior
{
    CloseImmediately = 0,
    HideAndCloseOnExit = 1,
    HideAndRestoreOnExit = 2,
    Minimize = 3,
    KeepUnchanged = 4
}
