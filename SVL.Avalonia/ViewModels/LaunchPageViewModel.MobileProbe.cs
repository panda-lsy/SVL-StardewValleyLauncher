using System.Diagnostics;
using Avalonia.Threading;
using SVL.Avalonia.Models;
using SVL.Avalonia.Services;
using SVL.Core.Platform.Services;

namespace SVL.Avalonia.ViewModels;

public partial class LaunchPageViewModel
{
    private long _mobileProbeGeneration;
    private readonly SemaphoreSlim _mobileProbeGate = new(1, 1);
    private bool _isRefreshingMobileInstance;
    private string? _selectedAndroidPackage;

    public bool IsRefreshingMobileInstance => _isRefreshingMobileInstance;

    private sealed record MobileInstanceProbe(
        AppUserSettings Settings, PlatformInstalledGame? AndroidGame, string? Path,
        bool Supported, bool Smapi, string Version, string? Icon, bool Anomaly, string? Error);

    // Only file/package metadata is read on the worker; all localization,
    // observable property updates and theme resource lookups stay on the UI thread.
    internal async Task RefreshMobileInstanceAsync(bool updateStatus = false)
    {
        if (PlatformInstalledGames.Current is not { } platform) return;
        var generation = ++_mobileProbeGeneration;
        SetMobileProbeBusy(true);
        MobileInstanceProbe? result = null;
        var watch = Stopwatch.StartNew();
        await _mobileProbeGate.WaitAsync();
        try
        {
            if (generation != _mobileProbeGeneration) return;
            result = await Task.Run(() => ProbeMobileInstance(_settingsStore.Load(), platform));
        }
        catch (Exception)
        {
            // Fail closed. A failed lookup must not leave an earlier launch target enabled.
            result = new(new AppUserSettings(), null, null, false, false, "", null, false,
                "无法检查本地游戏，请重新选择或刷新版本。");
        }
        finally
        {
            _mobileProbeGate.Release();
        }
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (generation != _mobileProbeGeneration) return;
            try
            {
                if (!ReferenceEquals(platform, PlatformInstalledGames.Current)) return;
                ApplyMobileInstance(result!);
                if (updateStatus && HasInstances && result!.Error is null)
                    ActionStatus = Format("Launch.Action.Refreshed", DateTime.Now.ToString("HH:mm:ss"));
            }
            finally
            {
                SetMobileProbeBusy(false);
                MobileNavigationTrace.Stage("launch-mobile-probe-total", watch.Elapsed.TotalMilliseconds);
            }
        });
    }

    private void SetMobileProbeBusy(bool value)
    {
        if (_isRefreshingMobileInstance == value) return;
        _isRefreshingMobileInstance = value;
        OnPropertyChanged(nameof(IsRefreshingMobileInstance));
        OnPropertyChanged(nameof(CanLaunchGame));
        OnPropertyChanged(nameof(CanOpenVersionSettings));
        OnPropertyChanged(nameof(ShowMobileOnboarding));
        RefreshStatusBanner();
    }

    private static MobileInstanceProbe ProbeMobileInstance(AppUserSettings settings, IPlatformInstalledGames platform)
    {
        if (!string.IsNullOrWhiteSpace(settings.AndroidSelectedPackageName))
        {
            var game = platform.GetInstalledGames().FirstOrDefault(item =>
                string.Equals(item.PackageName, settings.AndroidSelectedPackageName, StringComparison.Ordinal));
            if (game is null)
                return new(settings, null, null, false, false, "", null, false,
                    "所选 Android 游戏已卸载或无法访问，请刷新版本列表。");
            AndroidInstancePreferences? preferences = null;
            settings.AndroidInstancePreferences?.TryGetValue(game.PackageName, out preferences);
            return new(settings, game, null, true, false, game.Version,
                ProbeIcon(preferences?.IconSource), false, null);
        }

        var path = settings.PreferredInstancePath;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return new(settings, null, null, false, false, "", null, false,
                string.IsNullOrWhiteSpace(path) ? null : "所选游戏目录不存在，请重新选择版本。");

        var smapi = PcSmapiInstance.IsInstance(path);
        var selectedMode = NormalizeLaunchModeToken(settings.PreferredLaunchMode);
        var supported = platform.SupportsPcGame(path) && (smapi || selectedMode != "smapi");
        // An incomplete isolated instance must never be treated as a runnable vanilla Base.
        if (!smapi && InstanceIconResolver.IsVersionIsolatedInstance(path)) supported = false;
        var icon = ProbeIcon(InstanceIconResolver.ResolveDisplayIconPath(path, smapi));
        return new(settings, null, path, supported, smapi, DetectGameVersion(path),
            icon, IsInstanceAnomaly(PcSmapiInstance.BaseOf(path)), supported ? null : "所选电脑版或 SMAPI 实例不完整，无法启动。");
    }

    private static string? ProbeIcon(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        if (source.StartsWith("avares://", StringComparison.OrdinalIgnoreCase)) return source;
        var path = NormalizeImageSource(source);
        var info = new FileInfo(path);
        return info.Exists ? $"{path}?v={info.LastWriteTimeUtc.Ticks}-{info.Length}" : null;
    }

    private void ApplyMobileInstance(MobileInstanceProbe result)
    {
        RefreshLaunchPreferencesFromSettings(result.Settings);
        _selectedAndroidPackage = result.AndroidGame?.PackageName;
        _isAndroidSelected = result.AndroidGame is not null;
        _pcSupported = result.Path is not null && result.Supported;
        _pcSmapi = result.Smapi;
        _pcLaunchError = result.Error;
        _currentGamePath = result.Path ?? string.Empty;
        HasInstances = _isAndroidSelected || result.Path is not null;
        ShowModManageButton = _pcSupported && _pcSmapi;
        RefreshHomeProfiles();
        if (result.AndroidGame is { } game)
        {
            AndroidInstancePreferences? preferences = null;
            result.Settings.AndroidInstancePreferences?.TryGetValue(game.PackageName, out preferences);
            InstanceName = string.IsNullOrWhiteSpace(preferences?.Name) ? game.DisplayName : preferences.Name;
            GameVersion = "游戏版本：" + game.Version;
            VersionStatus = "安卓版 · 原版";
            PreferredLaunchMode = "Android 原版";
            ActionStatus = "已选择系统安装的 Android 游戏。";
        }
        else if (result.Path is { } path)
        {
            InstanceName = string.IsNullOrWhiteSpace(result.Settings.InstanceName)
                ? Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                : result.Settings.InstanceName;
            GameVersion = Text("Launch.Instance.SelectedLoaded");
            VersionStatus = result.Smapi ? $"SMAPI · {result.Version}" : $"原版 {result.Version}";
            PreferredLaunchMode = result.Smapi ? "SMAPI · 实验性" : "原版";
            ActionStatus = result.Error ?? Format("Launch.Action.LoadedInstance", InstanceName);
        }
        else
        {
            InstanceName = result.Error is null ? Text("Launch.Instance.NoneName") : "所选游戏不可用";
            GameVersion = Text("Launch.Instance.NoneVersion");
            VersionStatus = Text("Launch.Instance.NoneStatus");
            ActionStatus = result.Error ?? Text("Launch.Action.NoPathDetected");
        }
        InstanceIconSource = result.Icon ?? (HasInstances
            ? ResolveDefaultInstanceIcon(result.Smapi, result.Anomaly) : ResolveNoneInstanceIcon());
        OnPropertyChanged(nameof(CanLaunchGame));
        OnPropertyChanged(nameof(CanOpenVersionSettings));
        RefreshStatusBanner();
        ApplyPendingLaunchNotice();
    }

    private void HandleStaleMobileLaunch()
    {
        const string notice = "所选版本或启动模式已更新，已自动刷新，请确认后再次点击启动。";
        _pendingLaunchNotice = notice;
        RefreshFromSettingsAndEnvironment();
        if (!IsRefreshingMobileInstance) ApplyPendingLaunchNotice();
        NotificationService.Show("版本已更新", notice, notificationType: NotificationType.Info);
    }

    private void ApplyPendingLaunchNotice()
    {
        var notice = _pendingLaunchNotice;
        _pendingLaunchNotice = null;
        if (string.IsNullOrWhiteSpace(notice) || _pcLaunchError is not null) return;
        ActionStatus = notice;
        StatusSubline = notice;
    }
}
