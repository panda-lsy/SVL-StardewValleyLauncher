using global::Android.App;
using global::Android.Content.PM;
using global::Android.Content;
using Avalonia.Android;
using global::Android.OS;
using global::Android.Views;

namespace SVL.Android;

// Keep the original launcher component for pinned shortcuts. An icon tap while
// the game is on top must not attach the singleton Avalonia view a second time.
[Activity(Theme = "@android:style/Theme.NoDisplay", Icon = "@drawable/icon",
    MainLauncher = true, Exported = true, NoHistory = true, AlwaysRetainTaskState = true)]
[IntentFilter([Intent.ActionView], Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataScheme = "nxm", DataHost = "stardewvalley")]
public sealed class MainActivity : Activity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        try
        {
            var link = Intent?.Action == Intent.ActionView &&
                (Intent.Flags & ActivityFlags.LaunchedFromHistory) == 0 &&
                Intent.Data is { Scheme: "nxm", Host: "stardewvalley" } ? Intent.Data : null;
            if (LauncherActivity.Current is { IsFinishing: false, IsDestroyed: false } existing)
            {
                if (link?.ToString() is { } address) MobileApp.ReceiveNxm(address);
                // A launch from another task can otherwise leave the launcher behind it.
                if (existing.TaskId != TaskId && OperatingSystem.IsAndroidVersionAtLeast(29))
                    (GetSystemService(ActivityService) as ActivityManager)?.AppTasks?
                        .FirstOrDefault(t => t.TaskInfo?.TaskId == existing.TaskId)?.MoveToFront();
                return;
            }
            // Android can retain the game task after reclaiming the launcher process.
            if (!IsTaskRoot && link == null && Intent?.Action is null or Intent.ActionMain) return;
            using var next = new Intent(this, typeof(LauncherActivity));
            if (link != null) next.SetAction(Intent.ActionView).SetData(link);
            StartActivity(next);
        }
        finally { Finish(); }
    }
}

[Activity(
    Theme = "@style/Theme.AppCompat.Light.NoActionBar",
    Icon = "@drawable/icon",
    Exported = false,
    LaunchMode = LaunchMode.SingleTop,
    // 硬性锁定横屏，正反横屏可随设备转向切换；不允许竖屏导致桌面布局挤压。
    ScreenOrientation = ScreenOrientation.SensorLandscape,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public sealed class LauncherActivity : AvaloniaMainActivity<MobileApp>
{
    internal static LauncherActivity? Current { get; private set; }
    private MobileFrameProbe? _frameProbe;
    private int _surfaceHintGeneration;
    private SVL.Core.Platform.Diagnostics.SessionLog? _session;

    private void BeginLog()
    {
        if (_session != null || !AndroidSvlStorage.HasAllFilesAccess()) return;
        _session = new(AndroidSvlStorage.LogsPath, false);
        _session.Write("SVL", "Android 启动器已启动");
        global::SVL.Avalonia.Services.DebugConsoleService.Instance.LineAdded += LogConsole;
    }

    private void LogConsole(global::SVL.Avalonia.Services.DebugLogEntry entry) =>
        _session?.Write("SVL", entry.Text);

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        // Avalonia 11.3 attaches Lifetime.MainView before detaching the previous
        // activity. During a configuration change both hosts can briefly exist.
        if (Current is { IsDestroyed: false } previous) previous.Content = null;
        base.OnCreate(savedInstanceState);
        Current = this;
        global::SVL.Avalonia.Services.ModpackInstallService.MobilePackFreeSpace = path =>
        {
            using var volume = new global::Android.OS.StatFs(path);
            return volume.AvailableBytes;
        };
        if (NoBackupFilesDir?.AbsolutePath is { } privateDir)
            global::SVL.Core.Platform.Services.FarmPairing.PrivateDirectory = Path.Combine(privateDir, "FarmLink");
        global::SVL.Avalonia.ViewModels.VersionSettingsPageViewModel.ScanFarmQr = AndroidFarmScanner.ScanAsync;
        global::SVL.Avalonia.Services.ModRescueLog.MobileDirectory = AndroidSvlStorage.LogsPath;
        BeginLog();
        SVL.Avalonia.Services.MobileNavigationTrace.Sink =
            message =>
            {
                _session?.Write("导航", message);
                global::Android.Util.Log.Info("SVL.Navigation", message);
            };
        if (CacheDir?.AbsolutePath is { } cache) _frameProbe = new MobileFrameProbe(cache);
        EnableImmersiveLandscape(Window);
        ReceiveNxm(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        ReceiveNxm(intent);
    }

    private const string NxmConsumedExtra = "svl.nxm.consumed";

    private static void ReceiveNxm(Intent? intent)
    {
        if (intent is null ||
            (intent.Flags & ActivityFlags.LaunchedFromHistory) != 0 ||
            intent.GetBooleanExtra(NxmConsumedExtra, false))
        {
            return;
        }

        if (intent.Action == Intent.ActionView && intent.DataString is { } link)
        {
            // 立即标记并清空 Intent，防止进程 ANR 重启或从最近任务返回时重复回放陈旧 NXM 回调。
            intent.PutExtra(NxmConsumedExtra, true);
            intent.SetData(null);
            intent.SetAction(null);
            MobileApp.ReceiveNxm(link);
        }
    }

    public override bool DispatchTouchEvent(MotionEvent? ev)
    {
        if (ev?.ActionMasked == MotionEventActions.Down)
            _frameProbe?.Start(Window?.DecorView?.Display?.RefreshRate ?? 60);
        return base.DispatchTouchEvent(ev);
    }

    protected override void OnResume()
    {
        base.OnResume();
        BeginLog();
        _session?.Write("SVL", "返回前台");
        MobileApp.OnHostResumed();
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        AndroidFarmScanner.OnPermission(requestCode, grantResults);
    }

    protected override void OnPause()
    {
        AndroidFarmScanner.Pause(this);
        _session?.Write("SVL", "进入后台");
        _frameProbe?.Stop();
        ++_surfaceHintGeneration;
        ApplySurfaceRefreshHint(0);
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        AndroidFarmScanner.Pause(this, destroyed: true);
        if (_session != null)
            global::SVL.Avalonia.Services.DebugConsoleService.Instance.LineAdded -= LogConsole;
        _session?.Write("SVL", "启动器会话结束");
        _session?.Dispose();
        _session = null;
        ++_surfaceHintGeneration;
        _frameProbe?.Stop();
        _frameProbe?.Dispose();
        _frameProbe = null;
        if (ReferenceEquals(Current, this))
        {
            Content = null;
            Current = null;
            SVL.Avalonia.Services.MobileNavigationTrace.Sink = null;
        }
        base.OnDestroy();
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (hasFocus)
        {
            EnableImmersiveLandscape(Window);
            ApplyLauncherRefreshRate();
        }
        else
        {
            ++_surfaceHintGeneration;
            ApplySurfaceRefreshHint(0);
        }
    }

    private void ApplyLauncherRefreshRate()
    {
        if (Window is not { } window || window.DecorView?.Display is not { } display ||
            display.GetMode() is not { } mode || window.Attributes is not { } attributes) return;
        try
        {
            var peak = global::Android.Provider.Settings.System.GetFloat(ContentResolver, "peak_refresh_rate", 0f);
            var power = GetSystemService(PowerService) as PowerManager;
            var rate = SVL.Core.Platform.Services.LauncherRefreshRatePolicy.Select(peak,
                power?.IsPowerSaveMode != false, display.GetSupportedModes()!
                    .Where(m => m.PhysicalWidth == mode.PhysicalWidth && m.PhysicalHeight == mode.PhysicalHeight)
                    .Select(m => m.RefreshRate));
            if (Math.Abs(attributes.PreferredRefreshRate - rate) > 0.1f)
            {
                attributes.PreferredRefreshRate = rate;
                window.Attributes = attributes;
            }
            global::Android.Util.Log.Info("SVL.FramePacing", $"launcher window refresh hint={rate:F1}Hz, current={display.RefreshRate:F1}Hz");
            // A SurfaceView can be recreated after a focus/resume transition.
            // Apply an independent vote to the actual launcher buffer surface.
            // No frame-production loop or global display setting is changed.
            var generation = ++_surfaceHintGeneration;
            ApplySurfaceRefreshHint(rate);
            foreach (var delay in new[] { 200, 1000 })
                window.DecorView.PostDelayed(() =>
                {
                    if (generation == _surfaceHintGeneration && HasWindowFocus && !IsFinishing && !IsDestroyed)
                        ApplySurfaceRefreshHint(rate);
                }, delay);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("SVL.FramePacing", $"refresh hint unavailable: {ex.GetType().Name}");
        }
    }

    private void ApplySurfaceRefreshHint(float rate)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(30) || Window?.PeekDecorView() is not { } root) return;
        try
        {
            var surfaces = EnumerateSurfaceViews(root)
                .Where(view => view.IsShown && view.Holder?.Surface?.IsValid == true).ToArray();
            // Never change an unrelated overlay or guess which of multiple
            // surfaces belongs to Avalonia. The launcher normally owns one.
            if (surfaces.Length != 1) return;
            var surface = surfaces[0].Holder!.Surface!;
            const int compatibilityDefault = 0; // Surface.FRAME_RATE_COMPATIBILITY_DEFAULT
            const int onlyIfSeamless = 0;       // Surface.CHANGE_FRAME_RATE_ONLY_IF_SEAMLESS
            if (OperatingSystem.IsAndroidVersionAtLeast(31))
                surface.SetFrameRate(rate, compatibilityDefault, onlyIfSeamless);
            else surface.SetFrameRate(rate, compatibilityDefault);
            global::Android.Util.Log.Info("SVL.FramePacing", $"launcher surface refresh hint={rate:F1}Hz");
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("SVL.FramePacing", $"surface hint unavailable: {ex.GetType().Name}");
        }
    }

    private static IEnumerable<SurfaceView> EnumerateSurfaceViews(View view)
    {
        if (view is SurfaceView surface) yield return surface;
        if (view is ViewGroup group)
            for (var index = 0; index < group.ChildCount; index++)
                if (group.GetChildAt(index) is { } child)
                    foreach (var descendant in EnumerateSurfaceViews(child))
                        yield return descendant;
    }

    internal static void EnableImmersiveLandscape(Window? window)
    {
        if (window?.PeekDecorView() is null) return;
        // 横屏允许内容延伸到刘海和摄像头区域；系统栏仍可从屏幕边缘暂时唤出。
        if (OperatingSystem.IsAndroidVersionAtLeast(28) && window?.Attributes is { } attributes)
        {
            attributes.LayoutInDisplayCutoutMode = OperatingSystem.IsAndroidVersionAtLeast(30)
                ? LayoutInDisplayCutoutMode.Always
                : LayoutInDisplayCutoutMode.ShortEdges;
            window.Attributes = attributes;
        }
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(35)) window?.SetDecorFitsSystemWindows(false);
            if (window?.InsetsController is { } controller)
            {
                controller.SystemBarsBehavior = (int)WindowInsetsControllerBehavior.ShowTransientBarsBySwipe;
                controller.Hide(WindowInsets.Type.SystemBars());
            }
        }
        else if (window?.DecorView is { } decor)
        {
            decor.SystemUiFlags =
                SystemUiFlags.Fullscreen | SystemUiFlags.HideNavigation |
                SystemUiFlags.ImmersiveSticky | SystemUiFlags.LayoutStable |
                SystemUiFlags.LayoutFullscreen | SystemUiFlags.LayoutHideNavigation;
        }
    }
}
