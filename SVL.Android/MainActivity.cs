using global::Android.App;
using global::Android.Content.PM;
using Avalonia.Android;
using global::Android.OS;
using global::Android.Views;

namespace SVL.Android;

[Activity(
    Theme = "@style/Theme.AppCompat.Light.NoActionBar",
    Icon = "@drawable/icon",
    MainLauncher = true,
    Exported = true,
    // 硬性锁定横屏，正反横屏可随设备转向切换；不允许竖屏导致桌面布局挤压。
    ScreenOrientation = ScreenOrientation.SensorLandscape,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public sealed class MainActivity : AvaloniaMainActivity<MobileApp>
{
    internal static MainActivity? Current { get; private set; }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Current = this;
        EnableImmersiveLandscape(Window);
    }

    protected override void OnDestroy()
    {
        if (ReferenceEquals(Current, this)) Current = null;
        base.OnDestroy();
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (hasFocus) EnableImmersiveLandscape(Window);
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
