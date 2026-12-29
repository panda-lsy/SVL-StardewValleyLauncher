using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SVL.Avalonia.Models;
using SVL.Avalonia.Services;
using SVL.Core.Platform.Abstractions;
using SVL.Core.Platform.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace SVL.Avalonia.ViewModels;

public partial class LaunchPageViewModel : ObservableObject
{
    internal string FarmDataPath { get; init; } = PcSaveLibrary.GameDataPath;
    private bool SupportsHomeProfiles => PlatformInstalledGames.Current != null
        ? _pcSupported && _pcSmapi && !_isAndroidSelected
        : ShowModManageButton && _preferredLaunchModeToken != "vanilla";
    private bool ProfileChoiceReady => !HomeProfilesBusy && !_catalogUnavailable && (!ShowHomeProfiles || HomeProfileIndex == 0 || SelectedProfile != null);
    private readonly IGameInstallPathLocator _gameInstallPathLocator;
    private readonly IExternalProcessService _externalProcessService;
    private readonly AppUserSettingsStore _settingsStore;
    private readonly InstanceLaunchSettingsStore _instanceLaunchSettingsStore;
    private readonly LocalizationService _localizationService;
    private readonly ImageResourceService _imageResourceService;
    private string _currentGamePath = string.Empty;
    private string _preferredLaunchModeToken = "auto";
    private bool _isAndroidSelected;

    public event Action? NavigateToInstancesRequested;
    public event Action? NavigateToVersionSettingsRequested;
    public event Action? NavigateToModManageRequested;

    /// <summary>游戏进程已启动并完成窗口标题处理，主窗口据此执行可见性策略。</summary>
    public event Action<LauncherVisibilityBehavior>? GameStartedRequested;

    /// <summary>游戏进程退出，主窗口据此恢复或关闭自身。</summary>
    public event Action<LauncherVisibilityBehavior>? GameExitedRequested;

    [ObservableProperty]
    private string _instanceName = string.Empty;

    [ObservableProperty]
    private string _gameVersion = string.Empty;

    [ObservableProperty]
    private string _versionStatus = string.Empty;

    [ObservableProperty]
    private bool _isLaunching;

    [ObservableProperty]
    private string _launchButtonText = string.Empty;

    [ObservableProperty]
    private bool _showModManageButton;

    [ObservableProperty]
    private bool _hasInstances;

    [ObservableProperty]
    private string _actionStatus = string.Empty;

    [ObservableProperty]
    private string _preferredLaunchMode = string.Empty;

    [ObservableProperty]
    private bool _enableSafeLaunch;

    [ObservableProperty]
    private string _safeLaunchState = string.Empty;

    [ObservableProperty]
    private string _instanceInfoLabel = string.Empty;

    [ObservableProperty]
    private string _launchModeLabel = string.Empty;

    [ObservableProperty]
    private string _safeLaunchLabel = string.Empty;

    [ObservableProperty]
    private string _statusLabel = string.Empty;

    [ObservableProperty]
    private string _refreshButtonText = string.Empty;

    [ObservableProperty]
    private string _versionSelectButtonText = string.Empty;

    [ObservableProperty]
    private string _modManageButtonText = string.Empty;

    [ObservableProperty]
    private string _versionSettingsButtonText = string.Empty;

    [ObservableProperty]
    private string _welcomeTitle = string.Empty;

    [ObservableProperty]
    private string _getStartedTitle = string.Empty;

    [ObservableProperty]
    private string _statusHeadline = string.Empty;

    [ObservableProperty]
    private string _statusSubline = string.Empty;

    [ObservableProperty]
    private string _brandText = string.Empty;

    [ObservableProperty]
    private string _guideNoInstanceLead = string.Empty;

    [ObservableProperty]
    private string _guideStep1 = string.Empty;

    [ObservableProperty]
    private string _guideStep2 = string.Empty;

    [ObservableProperty]
    private string _guideStep3 = string.Empty;

    [ObservableProperty]
    private string _guideStep4 = string.Empty;

    [ObservableProperty]
    private string _guideUsageTitle = string.Empty;

    [ObservableProperty]
    private string _guideUsageLine1 = string.Empty;

    [ObservableProperty]
    private string _guideUsageLine2 = string.Empty;

    [ObservableProperty]
    private string _guideUsageModManageLine = string.Empty;

    [ObservableProperty]
    private string _instanceIconSource = "avares://SVL.Avalonia/Assets/Icons/Junimo.png";

    public bool ShowOnboardingCard => !HasInstances;

    public bool ShowDesktopDetails => PlatformInstalledGames.Current is null;

    public bool ShowMobileDetails => PlatformInstalledGames.Current is not null;

    public bool ShowDesktopOnboarding => !HasInstances && ShowDesktopDetails;

    public bool ShowMobileOnboarding => !HasInstances && ShowMobileDetails && !IsRefreshingMobileInstance;

    public bool ShowNoInstanceIcon => !HasInstances;

    public bool ShowModdedInstanceIcon => HasInstances && ShowModManageButton;

    public bool ShowVanillaInstanceIcon => HasInstances && !ShowModManageButton;

    public bool CanOpenVersionSettings => HasInstances && !IsRefreshingMobileInstance;

    private bool _pcSupported;
    private bool _pcSmapi;
    private string? _pcLaunchError;
    private string? _pendingLaunchNotice;
    public bool CanLaunchGame => HasInstances && !IsLaunching && ProfileChoiceReady && !IsRefreshingMobileInstance &&
        (PlatformInstalledGames.Current is null || _isAndroidSelected || _pcSupported);

    partial void OnActionStatusChanged(string value)
    {
        RefreshStatusBanner();
    }

    partial void OnIsLaunchingChanged(bool value)
    {
        NotifyProfileControls();
        RefreshStatusBanner();
    }

    partial void OnEnableSafeLaunchChanged(bool value)
    {
        SafeLaunchState = GetSafeLaunchStateText(value);
    }

    partial void OnShowModManageButtonChanged(bool value)
    {
        NotifyInstanceFlavorIconVisibilityChanged();
        RefreshStatusBanner();
    }

    partial void OnHasInstancesChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowOnboardingCard));
        OnPropertyChanged(nameof(ShowDesktopOnboarding));
        OnPropertyChanged(nameof(ShowMobileOnboarding));
        OnPropertyChanged(nameof(CanOpenVersionSettings));
        OnPropertyChanged(nameof(CanLaunchGame));
        NotifyInstanceFlavorIconVisibilityChanged();
        RefreshStatusBanner();
    }

    public LaunchPageViewModel(
        IGameInstallPathLocator gameInstallPathLocator,
        IExternalProcessService externalProcessService,
        AppUserSettingsStore settingsStore,
        LocalizationService localizationService,
        ImageResourceService imageResourceService)
    {
        _gameInstallPathLocator = gameInstallPathLocator;
        _externalProcessService = externalProcessService;
        _settingsStore = settingsStore;
        _instanceLaunchSettingsStore = new InstanceLaunchSettingsStore(settingsStore);
        _localizationService = localizationService;
        _imageResourceService = imageResourceService;
        _localizationService.LanguageChanged += ApplyLocalizedTexts;
        _imageResourceService.ResourcesChanged += RefreshInstanceFromLocalEnvironment;
        ApplyLocalizedTexts();
        RefreshFromSettingsAndEnvironment();
        NotifyInstanceFlavorIconVisibilityChanged();
        RefreshStatusBanner();
    }

    private void NotifyInstanceFlavorIconVisibilityChanged()
    {
        OnPropertyChanged(nameof(ShowNoInstanceIcon));
        OnPropertyChanged(nameof(ShowModdedInstanceIcon));
        OnPropertyChanged(nameof(ShowVanillaInstanceIcon));
    }

    private void RefreshStatusBanner()
    {
        if (IsLaunching)
        {
            StatusHeadline = _localizationService.Get("Launch.Status.StartingTitle");
            StatusSubline = _localizationService.Get("Launch.Status.StartingSubtitle");
            return;
        }

        if (IsRefreshingMobileInstance)
        {
            StatusHeadline = "正在检查当前游戏实例";
            StatusSubline = "版本确认完成后即可启动游戏。";
            return;
        }

        if (!HasInstances)
        {
            StatusHeadline = _localizationService.Get("Launch.Status.NoInstanceTitle");
            StatusSubline = _pcLaunchError ?? _localizationService.Get("Launch.Status.NoInstanceSubtitle");
            return;
        }

        if (PlatformInstalledGames.Current is not null && !_isAndroidSelected)
        {
            StatusHeadline = _pcSupported ? "Steam 电脑版 · 单机" : "电脑版 · 当前版本无法启动";
            StatusSubline = _pcLaunchError ?? (!_pcSupported
                ? "请在「版本选择」中选择由 SVL 在手机上安装的 Steam 电脑版。"
                : _pcSmapi ? "仅加载本实例的 Mods。暂不支持 Steam 联机和成就。"
                : "可在顶部「键位」调整触控布局。暂不支持 Steam 联机和成就。");
            return;
        }

        StatusHeadline = ShowModManageButton
            ? _localizationService.Get("Launch.Status.ReadySmapiTitle")
            : _localizationService.Get("Launch.Status.ReadyVanillaTitle");
        StatusSubline = string.IsNullOrWhiteSpace(ActionStatus)
            ? _localizationService.Get("Launch.Status.ReadySubtitle")
            : ActionStatus;
    }

    private void ApplyLocalizedTexts()
    {
        InstanceInfoLabel = Text("Launch.InstanceInfo");
        LaunchModeLabel = Text("Launch.Mode");
        SafeLaunchLabel = Text("Launch.SafeLaunch");
        StatusLabel = Text("Launch.Status");
        RefreshButtonText = Text("Launch.Refresh");
        VersionSelectButtonText = Text("Launch.VersionSelect");
        ModManageButtonText = Text("Launch.ModManage");
        VersionSettingsButtonText = Text("Launch.VersionSettings");
        WelcomeTitle = Text("Launch.Welcome");
        GetStartedTitle = Text("Launch.GetStarted");
        BrandText = Text("Launch.Brand");
        GuideNoInstanceLead = Text("Launch.Guide.NoInstanceLead");
        GuideStep1 = Text("Launch.Guide.Step1");
        GuideStep2 = Text("Launch.Guide.Step2");
        GuideStep3 = Text("Launch.Guide.Step3");
        GuideStep4 = Text("Launch.Guide.Step4");
        GuideUsageTitle = Text("Launch.Guide.UsageTitle");
        GuideUsageLine1 = Text("Launch.Guide.UsageLine1");
        GuideUsageLine2 = Text(PlatformInstalledGames.Current is null ? "Launch.Guide.UsageLine2" : "Launch.Guide.MobileUsageLine2");
        GuideUsageModManageLine = Text(PlatformInstalledGames.Current is null ? "Launch.Guide.UsageModManage" : "Launch.Guide.MobileUsageModManage");
        LaunchButtonText = IsLaunching ? Text("Launch.Button.Launching") : Text("Launch.Button.Launch");
        PreferredLaunchMode = GetLaunchModeDisplayText(_preferredLaunchModeToken);
        SafeLaunchState = GetSafeLaunchStateText(EnableSafeLaunch);
        RefreshStatusBanner();
    }

    [RelayCommand]
    private void RefreshLocalGamePath()
    {
        RefreshFromSettingsAndEnvironment(true);
    }

    public void RefreshFromSettingsAndEnvironment(bool updateStatus = false)
    {
        if (OperatingSystem.IsAndroid() && PlatformInstalledGames.Current is not null)
        {
            if (global::Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
                _ = RefreshMobileInstanceAsync(updateStatus);
            else
                global::Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = RefreshMobileInstanceAsync(updateStatus));
            return;
        }
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var settings = _settingsStore.Load();
        RefreshLaunchPreferencesFromSettings(settings);
        if (OperatingSystem.IsAndroid()) MobileNavigationTrace.Stage("launch-preferences", watch.Elapsed.TotalMilliseconds);
        watch.Restart();
        RefreshInstanceFromLocalEnvironment(settings);
        if (OperatingSystem.IsAndroid()) MobileNavigationTrace.Stage("launch-instance-probe", watch.Elapsed.TotalMilliseconds);
        if (updateStatus)
        {
            ActionStatus = Format("Launch.Action.Refreshed", DateTime.Now.ToString("HH:mm:ss"));
        }
    }

    public void RefreshLaunchPreferencesFromSettings() => RefreshLaunchPreferencesFromSettings(_settingsStore.Load());

    private void RefreshLaunchPreferencesFromSettings(AppUserSettings settings)
    {
        _preferredLaunchModeToken = NormalizeLaunchModeToken(settings.PreferredLaunchMode);
        PreferredLaunchMode = GetLaunchModeDisplayText(_preferredLaunchModeToken);
        EnableSafeLaunch = settings.EnableSafeLaunch;
        SafeLaunchState = GetSafeLaunchStateText(EnableSafeLaunch);
    }

    private void RefreshInstanceFromLocalEnvironment() => RefreshFromSettingsAndEnvironment();

    private void RefreshInstanceFromLocalEnvironment(AppUserSettings settings)
    {
        _isAndroidSelected = false;
        _pcSupported = _pcSmapi = false;
        _pcLaunchError = null;
        if (PlatformInstalledGames.Current is { } platform)
        {
            ApplyMobileInstance(ProbeMobileInstance(settings, platform));
            return;
        }

        OnPropertyChanged(nameof(CanOpenVersionSettings));
        OnPropertyChanged(nameof(CanLaunchGame));
        var preferredPath = settings.PreferredInstancePath;
        if (!string.IsNullOrWhiteSpace(preferredPath) && Directory.Exists(preferredPath))
        {
            HasInstances = true;
            _currentGamePath = preferredPath;
            InstanceName = string.IsNullOrWhiteSpace(settings.InstanceName)
                ? Path.GetFileName(preferredPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                : settings.InstanceName;
            GameVersion = Text("Launch.Instance.SelectedLoaded");

            var preferredHasSmapi = InstanceIconResolver.IsSmapiRuntime(preferredPath);
            var selectedModeToken = NormalizeLaunchModeToken(settings.PreferredLaunchMode);
            // Auto 模式与 ResolveLaunchTarget 保持同一优先级：存在 SMAPI 运行时就启动 SMAPI。
            // 隔离实例没有 Base 的双变体语义，必须按实际运行时判定；实例名不能决定图标。
            var isIsolatedInstance = InstanceIconResolver.IsVersionIsolatedInstance(preferredPath);
            var selectedIsSmapi = preferredHasSmapi &&
                                  (isIsolatedInstance ||
                                   string.Equals(selectedModeToken, "smapi", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(selectedModeToken, "auto", StringComparison.OrdinalIgnoreCase));
            var gameVersion = DetectGameVersion(preferredPath);
            ShowModManageButton = preferredHasSmapi;
            var smapiVersion = preferredHasSmapi ? DetectSmapiVersion(preferredPath) : "未安装";
            VersionStatus = BuildVersionStatusText(selectedIsSmapi, gameVersion, smapiVersion);
            SetInstanceIconSource(ResolveInstanceIconSource(preferredPath, selectedIsSmapi));
            RefreshHomeProfiles();
            ActionStatus = Format("Launch.Action.LoadedInstance", InstanceName);
            return;
        }

        var steamPath = _gameInstallPathLocator.TryLocateSteamStardewPath();
        var gogPath = _gameInstallPathLocator.TryLocateGogStardewPath();
        var xboxPath = _gameInstallPathLocator.TryLocateXboxStardewPath();
        var gamePath = steamPath ?? gogPath ?? xboxPath;

        if (string.IsNullOrWhiteSpace(gamePath) || !Directory.Exists(gamePath))
        {
            HasInstances = false;
            _currentGamePath = string.Empty;
            InstanceName = Text("Launch.Instance.NoneName");
            GameVersion = Text("Launch.Instance.NoneVersion");
            VersionStatus = Text("Launch.Instance.NoneStatus");
            ShowModManageButton = false;
            SetInstanceIconSource(ResolveNoneInstanceIcon());
            RefreshHomeProfiles();
            ActionStatus = Text("Launch.Action.NoPathDetected");
            return;
        }

        HasInstances = true;
        _currentGamePath = gamePath;
        InstanceName = Path.GetFileName(gamePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        GameVersion = Text("Launch.Instance.DetectedLocal");

        var hasSmapi = InstanceIconResolver.IsSmapiRuntime(gamePath);
        var detectedGameVersion = DetectGameVersion(gamePath);
        var detectedSmapiVersion = hasSmapi ? DetectSmapiVersion(gamePath) : "未安装";

        ShowModManageButton = hasSmapi;
        VersionStatus = BuildVersionStatusText(hasSmapi, detectedGameVersion, detectedSmapiVersion);
        SetInstanceIconSource(ResolveInstanceIconSource(gamePath, hasSmapi));
        RefreshHomeProfiles();
        ActionStatus = Format("Launch.Action.DetectedPath", gamePath);
    }

    private void SetInstanceIconSource(string source)
    {
        var normalized = NormalizeImageSource(source);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return;
        }

        if (File.Exists(normalized))
        {
            if (OperatingSystem.IsAndroid())
            {
                // A stable file stamp preserves the decoded icon across navigation.
                // Metadata changes still invalidate the source.
                var info = new FileInfo(normalized);
                InstanceIconSource = $"{normalized}?v={info.LastWriteTimeUtc.Ticks}-{info.Length}";
            }
            else InstanceIconSource = $"{normalized}?v={DateTime.UtcNow.Ticks}";
            return;
        }

        if (string.Equals(InstanceIconSource, normalized, StringComparison.OrdinalIgnoreCase))
        {
            if (OperatingSystem.IsAndroid()) return;
            InstanceIconSource = string.Empty;
        }

        InstanceIconSource = normalized;
    }

    private static string NormalizeImageSource(string source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return string.Empty;
        }

        var index = source.IndexOfAny(['?', '#']);
        return index < 0 ? source : source[..index];
    }

    private static string BuildVersionStatusText(bool isSmapiMode, string gameVersion, string smapiVersion)
    {
        if (isSmapiMode)
        {
            return string.IsNullOrWhiteSpace(smapiVersion)
                ? "SMAPI 未安装"
                : $"SMAPI {smapiVersion}";
        }

        var resolvedGameVersion = string.IsNullOrWhiteSpace(gameVersion) ? "未知版本" : gameVersion;
        return $"原版 {resolvedGameVersion}";
    }

    private static string DetectGameVersion(string? gamePath)
    {
        if (PlatformInstalledGames.Current != null && gamePath != null)
            gamePath = SVL.Core.Platform.Services.PcSmapiInstance.BaseOf(gamePath);
        if (string.IsNullOrWhiteSpace(gamePath) || !Directory.Exists(gamePath))
        {
            return "未知版本";
        }

        var depsPath = Path.Combine(gamePath, "Stardew Valley.deps.json");
        if (File.Exists(depsPath))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(depsPath));
                if (doc.RootElement.TryGetProperty("targets", out var targetsElement))
                {
                    foreach (var target in targetsElement.EnumerateObject())
                    {
                        foreach (var package in target.Value.EnumerateObject())
                        {
                            if (!package.Name.StartsWith("Stardew Valley/", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            var parts = package.Name.Split('/');
                            if (parts.Length == 2)
                            {
                                return parts[1];
                            }
                        }
                    }
                }
            }
            catch
            {
                // Fallback to file metadata below.
            }
        }

        var dllPath = Path.Combine(gamePath, "Stardew Valley.dll");
        if (!File.Exists(dllPath))
        {
            return "未知版本";
        }

        try
        {
            var fileVersion = System.Diagnostics.FileVersionInfo.GetVersionInfo(dllPath).FileVersion;
            return string.IsNullOrWhiteSpace(fileVersion) ? "未知版本" : fileVersion;
        }
        catch
        {
            return "未知版本";
        }
    }

    private static string DetectSmapiVersion(string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath) || !Directory.Exists(gamePath))
        {
            return "未安装";
        }

        var markers = new[]
        {
            Path.Combine(gamePath, "StardewModdingAPI.exe"),
            Path.Combine(gamePath, "StardewModdingAPI"),
            Path.Combine(gamePath, "StardewModdingAPI.dll")
        };

        var markerPath = markers.FirstOrDefault(File.Exists);
        if (string.IsNullOrWhiteSpace(markerPath))
        {
            return "未安装";
        }

        try
        {
            var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(markerPath).FileVersion;
            return string.IsNullOrWhiteSpace(version) ? "Unknown" : version;
        }
        catch
        {
            return "Unknown";
        }
    }

    private string ResolveInstanceIconSource(string instancePath, bool isSmapiInstance)
    {
        // 自定义图标优先级高于系统预设图标
        var customIcon = InstanceIconResolver.ResolveDisplayIconPath(instancePath, isSmapiInstance);
        if (!string.IsNullOrWhiteSpace(customIcon))
        {
            return customIcon;
        }

        // 异常检测：路径无效或游戏文件缺失时使用异常图标
        var isAnomaly = IsInstanceAnomaly(instancePath);
        return ResolveDefaultInstanceIcon(isSmapiInstance, isAnomaly);
    }

    /// <summary>检测实例是否处于异常状态（路径无效或关键游戏文件缺失）。</summary>
    private static bool IsInstanceAnomaly(string? instancePath)
    {
        if (string.IsNullOrWhiteSpace(instancePath) || !Directory.Exists(instancePath))
        {
            return true;
        }

        // 关键游戏文件均不存在则视为异常
        return !File.Exists(Path.Combine(instancePath, "Stardew Valley.dll")) &&
               !File.Exists(Path.Combine(instancePath, "Stardew Valley.exe")) &&
               !File.Exists(Path.Combine(instancePath, "Stardew Valley.deps.json"));
    }

    private string ResolveNoneInstanceIcon()
    {
        var resolved = _imageResourceService.Get("launch.instance.none");
        return string.IsNullOrWhiteSpace(resolved)
            ? "avares://SVL.Avalonia/Assets/Icons/Junimo.png"
            : resolved;
    }

    /// <summary>
    /// 解析默认预设图标。【临时占位】后续有新的预设条件可随时更换。
    /// 优先级：自定义图标 > 系统预设图标（SMAPI=Modded.png / 原版=Vanilla.png / 异常=Junimo2.png）
    /// </summary>
    private string ResolveDefaultInstanceIcon(bool isSmapiInstance, bool isAnomaly)
    {
        // 异常状态直接使用异常图标（不经过 imageResourceService 覆盖，确保异常可见性）
        if (isAnomaly)
        {
            var anomalyResolved = _imageResourceService.Get("launch.instance.anomaly");
            return string.IsNullOrWhiteSpace(anomalyResolved)
                ? InstanceIconResolver.ResolveDefaultPresetIcon(isSmapiInstance, isAnomaly)
                : anomalyResolved;
        }

        var key = isSmapiInstance ? "launch.instance.modded" : "launch.instance.vanilla";
        var fallback = InstanceIconResolver.ResolveDefaultPresetIcon(isSmapiInstance, isAnomaly);
        var resolved = _imageResourceService.Get(key);
        return string.IsNullOrWhiteSpace(resolved) ? fallback : resolved;
    }

    [RelayCommand]
    private async Task LaunchGame()
    {
        if (IsLaunching || !ProfileChoiceReady) return;
        var profile = SelectedProfile;
        if (PlatformInstalledGames.Current is { } platform)
        {
            if (!CanLaunchGame) return;
            var mobile = _settingsStore.Load();
            var selectedPackage = mobile.AndroidSelectedPackageName;
            if (string.IsNullOrWhiteSpace(selectedPackage))
            {
                if (_isAndroidSelected || !_pcSupported || mobile.PreferredInstancePath != _currentGamePath ||
                    (!_pcSmapi && NormalizeLaunchModeToken(mobile.PreferredLaunchMode) == "smapi"))
                {
                    HandleStaleMobileLaunch();
                    return;
                }
                IsLaunching = true;
                LaunchButtonText = Text("Launch.Button.Launching");
                try
                {
                    _pcLaunchError = null;
                    if (profile == null)
                        platform.LaunchPcGame(_currentGamePath, _pcSmapi, mobile.DebugMode);
                    else
                    {
                        if (!_pcSmapi) throw new IOException("请切换至 SMAPI 实例。");
                        var instance = _currentGamePath;
                        var run = await PrepareHomeProfileAsync(profile, instance);
                        var latest = _settingsStore.Load();
                        if (latest.PreferredInstancePath != instance || !string.IsNullOrEmpty(latest.AndroidSelectedPackageName)
                            || !ReferenceEquals(platform, PlatformInstalledGames.Current))
                            throw new IOException("所选实例已变更，请刷新后启动。");
                        platform.LaunchPcTrial(instance, run);
                    }
                }
                catch (OperationCanceledException) { HomeProfileMessage = "已取消准备方案。"; }
                catch (Exception ex)
                {
                    if (profile != null) HomeProfileMessage = ex.Message;
                    _pcLaunchError = "启动失败：" + ex.Message;
                    ActionStatus = _pcLaunchError;
                    NotificationService.Show("启动失败", ex.Message, notificationType: NotificationType.Error);
                }
                finally
                {
                    IsLaunching = false;
                    LaunchButtonText = Text("Launch.Button.Launch");
                }
            }
            else
            {
                if (!_isAndroidSelected || selectedPackage != _selectedAndroidPackage)
                {
                    HandleStaleMobileLaunch();
                    return;
                }
                platform.TryLaunch(selectedPackage, out var message);
                ActionStatus = message;
            }
            return;
        }

        RefreshLaunchPreferencesFromSettings();
        var settings = _settingsStore.Load();

        if (!HasInstances)
        {
            ActionStatus = Text("Launch.Action.RequireInstance");
            return;
        }

        if (string.IsNullOrWhiteSpace(_currentGamePath) || !Directory.Exists(_currentGamePath))
        {
            ActionStatus = Text("Launch.Action.InvalidInstancePath");
            return;
        }

        try
        {
            var instanceSettings = _instanceLaunchSettingsStore.GetEffective(_currentGamePath, settings);
            settings.GameWindowTitle = instanceSettings.WindowTitle;
            settings.InstanceCustomLaunchArguments = instanceSettings.CustomArguments;
            settings.InstanceAutoConnectServer = instanceSettings.AutoConnectServer;
            settings.InstanceServerAddress = instanceSettings.ServerAddress;
            settings.InstanceSteamInviteCode = instanceSettings.SteamInviteCode;
            settings.OverrideSteamLaunchOptions = instanceSettings.OverrideSteamLaunchOptions;
            settings.SteamLaunchOptions = instanceSettings.SteamLaunchOptions;
        }
        catch (Exception ex)
        {
            ActionStatus = $"无法读取当前版本的启动设置：{ex.Message}";
            return;
        }

        var selectedPath = _currentGamePath;
        var launchTarget = ResolveLaunchTarget(selectedPath, _preferredLaunchModeToken);
        if (profile != null && (!SupportsHomeProfiles ||
            !string.Equals(Path.GetFileNameWithoutExtension(launchTarget), "StardewModdingAPI", StringComparison.OrdinalIgnoreCase)))
        {
            HomeProfileMessage = ActionStatus = "所选方案需要 SMAPI，请检查启动模式并刷新。";
            return;
        }
        if (string.IsNullOrWhiteSpace(launchTarget) || (!File.Exists(launchTarget) && !Directory.Exists(launchTarget)))
        {
            ActionStatus = Format("Launch.Action.TargetNotFound", PreferredLaunchMode);
            return;
        }

        IsLaunching = true;
        LaunchButtonText = Text("Launch.Button.Launching");

        var launchArguments = BuildLaunchArguments(settings, out var connectionNotice);
        var hasArguments = !string.IsNullOrWhiteSpace(launchArguments);

        Process? gameProcess = null;
        var processLifecycleTransferred = false;
        try
        {
            if (profile != null)
            {
                if (launchArguments.Contains("--mods-path", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("启动参数中已指定 --mods-path，请移除后再使用配置方案。");
                if (_externalProcessService is not IProcessStartService)
                    throw new IOException("当前启动服务不支持独立 Mod 目录。");
                var run = await PrepareHomeProfileAsync(profile, selectedPath);
                var mods = new ModProfiles(_profileRoot!, HomeProfileStorage).TryResolve(run)
                    ?? throw new IOException("启动记录已失效，请重试。");
                if (mods.Contains('"')) throw new IOException("方案路径包含无效字符。");
                launchArguments = $"--mods-path \"{mods}\" {launchArguments}".TrimEnd();
                hasArguments = true;
            }
            var launched = false;
            if (File.Exists(launchTarget) && _externalProcessService is IProcessStartService processStarter)
            {
                gameProcess = processStarter.TryStartProcess(
                    launchTarget,
                    launchArguments,
                    Path.GetDirectoryName(launchTarget));
                launched = gameProcess != null;
            }
            else
            {
                launched = hasArguments && !Directory.Exists(launchTarget)
                    ? _externalProcessService.TryLaunchProcess(
                        launchTarget,
                        launchArguments,
                        Path.GetDirectoryName(launchTarget))
                    : _externalProcessService.TryOpenPath(launchTarget);
            }

            if (!launched)
            {
                ActionStatus = Text("Launch.Action.LaunchFailed");
                return;
            }

            var safeText = EnableSafeLaunch ? Text("Launch.Action.SafeTag") : string.Empty;
            var argsText = hasArguments ? Format("Launch.Action.ArgsTag", launchArguments) : string.Empty;
            ActionStatus = Format(
                "Launch.Action.Started",
                DateTime.Now.ToString("HH:mm:ss"),
                Path.GetFileName(launchTarget),
                PreferredLaunchMode,
                safeText,
                argsText);
            if (!string.IsNullOrWhiteSpace(connectionNotice)) ActionStatus += "；" + connectionNotice;

            // 只有拿到真实进程句柄且配置了自定义标题时才等待窗口并设置标题；
            // 启动器不应等待游戏退出，否则“启动中”会持续整个游戏生命周期。
            if (gameProcess != null && OperatingSystem.IsWindows())
            {
                var titleTemplate = ResolveGameWindowTitle(settings.GameWindowTitle);
                if (!string.IsNullOrWhiteSpace(titleTemplate))
                {
                    await WindowTitleService.SetWindowTitleAsync(
                        gameProcess,
                        titleTemplate,
                        InstanceName,
                        _currentGamePath);
                }
                else
                {
                    // 与旧 WPF 启动流程一致：隐藏/最小化前先等待游戏窗口出现，
                    // 避免游戏尚在启动时把启动器提前藏起来。
                    await WindowTitleService.WaitForGameWindowAsync(gameProcess);
                }
            }

            if (gameProcess != null)
            {
                var visibility = (LauncherVisibilityBehavior)Math.Clamp(settings.LauncherVisibility, 0, 4);
                GameStartedRequested?.Invoke(visibility);

                // 只有隐藏并等待游戏退出的两种策略需要把进程句柄交给生命周期监视器；
                // 其余策略在启动动作完成后即可释放句柄，避免启动器长期持有游戏进程资源。
                if (visibility is LauncherVisibilityBehavior.HideAndCloseOnExit or
                    LauncherVisibilityBehavior.HideAndRestoreOnExit)
                {
                    BeginProcessLifecycleMonitor(gameProcess, visibility);
                    processLifecycleTransferred = true;
                }
            }
        }
        catch (OperationCanceledException) when (profile != null)
        {
            HomeProfileMessage = ActionStatus = "已取消准备方案。";
        }
        catch (Exception ex)
        {
            if (profile != null) HomeProfileMessage = ex.Message;
            ActionStatus = Format("Launch.Action.LaunchFailed") + $"：{ex.Message}";
        }
        finally
        {
            if (!processLifecycleTransferred)
            {
                gameProcess?.Dispose();
            }
            IsLaunching = false;
            LaunchButtonText = Text("Launch.Button.Launch");
        }
    }

    private void BeginProcessLifecycleMonitor(Process process, LauncherVisibilityBehavior visibility)
    {
        try
        {
            process.Exited += (_, _) =>
            {
                try
                {
                    GameExitedRequested?.Invoke(visibility);
                }
                catch (Exception ex)
                {
                    global::SVL.Core.Platform.Diagnostics.RuntimeDebugLog.WriteLine($"[Launch] 处理游戏退出后的窗口行为失败: {ex.Message}");
                }
                finally
                {
                    process.Dispose();
                }
            };
            process.EnableRaisingEvents = true;
        }
        catch
        {
            // 若当前平台/进程不支持 Exited 事件，不能留下未释放的句柄。
            process.Dispose();
            throw;
        }
    }

    private static string ResolveGameWindowTitle(string? configuredTitle)
    {
        var normalized = configuredTitle?.Trim() ?? string.Empty;
        return string.IsNullOrWhiteSpace(normalized) ||
               string.Equals(normalized, "<default>", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : normalized;
    }

    [RelayCommand]
    private void NavigateToVersionSelect()
    {
        ActionStatus = Text("Launch.Action.NavigateVersionSelect");
        NavigateToInstancesRequested?.Invoke();
    }

    [RelayCommand]
    private void OpenModManage()
    {
        if (IsRefreshingMobileInstance || !HasInstances || string.IsNullOrWhiteSpace(_currentGamePath))
        {
            ActionStatus = Text("Launch.Action.RequireValidInstance");
            return;
        }

        ActionStatus = Text("Launch.Action.OpenModManage");
        NavigateToModManageRequested?.Invoke();
    }

    [RelayCommand]
    private void OpenVersionSettings()
    {
        if (!CanOpenVersionSettings)
        {
            ActionStatus = Text("Launch.Action.RequireInstance");
            return;
        }

        ActionStatus = Text("Launch.Action.OpenVersionSettings");
        NavigateToVersionSettingsRequested?.Invoke();
    }

    private static string ResolveLaunchTarget(string gamePath, string launchModeToken)
    {
        var smapiCandidates = new[]
        {
            Path.Combine(gamePath, "StardewModdingAPI.exe"),
            Path.Combine(gamePath, "StardewModdingAPI")
        };

        var gameCandidates = new[]
        {
            Path.Combine(gamePath, "Stardew Valley.exe"),
            Path.Combine(gamePath, "StardewValley.exe"),
            Path.Combine(gamePath, "StardewValley"),
            Path.Combine(gamePath, "Stardew Valley.app")
        };

        if (string.Equals(launchModeToken, "smapi", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var candidate in smapiCandidates)
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            return string.Empty;
        }

        if (string.Equals(launchModeToken, "vanilla", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var candidate in gameCandidates)
            {
                if (File.Exists(candidate) || Directory.Exists(candidate))
                {
                    return candidate;
                }
            }

            return string.Empty;
        }

        foreach (var candidate in smapiCandidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        foreach (var candidate in gameCandidates)
        {
            if (File.Exists(candidate) || Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return string.Empty;
    }

    private string Text(string key) => _localizationService.Get(key);

    private string Format(string key, params object[] args) => string.Format(Text(key), args);

    private string GetSafeLaunchStateText(bool enabled) => enabled
        ? Text("Launch.SafeLaunch.Enabled")
        : Text("Launch.SafeLaunch.Disabled");

    private string GetLaunchModeDisplayText(string modeToken)
    {
        return modeToken switch
        {
            "smapi" => Text("Launch.ModeValue.Smapi"),
            "vanilla" => Text("Launch.ModeValue.Vanilla"),
            _ => Text("Launch.ModeValue.Auto")
        };
    }

    private static string NormalizeLaunchModeToken(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
        {
            return "auto";
        }

        var normalized = mode.Trim();

        if (string.Equals(normalized, "SMAPI", StringComparison.OrdinalIgnoreCase))
        {
            return "smapi";
        }

        if (string.Equals(normalized, "原版", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "vanilla", StringComparison.OrdinalIgnoreCase))
        {
            return "vanilla";
        }

        if (string.Equals(normalized, "自动", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return "auto";
        }

        return "auto";
    }

    private string BuildLaunchArguments(Models.AppUserSettings settings, out string connectionNotice)
    {
        var args = new List<string>();
        connectionNotice = string.Empty;

        if (EnableSafeLaunch)
        {
            args.Add("--safe");
        }

        if (!string.IsNullOrWhiteSpace(settings.InstanceCustomLaunchArguments))
        {
            args.Add(settings.InstanceCustomLaunchArguments.Trim());
        }

        if (settings.InstanceAutoConnectServer)
        {
            if (ulong.TryParse(settings.InstanceSteamInviteCode?.Trim(), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var lobbyId) && lobbyId > 0)
                args.Add($"+connect_lobby {lobbyId.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
            else
                connectionNotice = "未提供有效的 Steam 大厅数字 ID，请在游戏联机菜单手动加入";
        }

        return string.Join(" ", args);
    }
}
