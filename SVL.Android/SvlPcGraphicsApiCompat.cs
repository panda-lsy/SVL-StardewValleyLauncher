using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>
/// PC MonoGame 的多显示器与纹理“原图尺寸”扩展，在 Android 单显示器上提供
/// 与当前 GameWindow/Texture2D 对应的兼容接口。
/// 不尝试移动 Android 全屏 Activity 到不存在的桌面显示器。
/// </summary>
public static class SvlPcGraphicsApiCompat
{
    private sealed class TextureImageSize
    {
        public int Width;
        public int Height;
    }

    private static readonly ConditionalWeakTable<Texture2D, TextureImageSize> ImageSizes = new();
    private static int _physicalWidth;
    private static int _physicalHeight;
    private static int _scaledWidth;
    private static int _scaledHeight;
    private static int _effectiveScalePercent = 100;
    private static float _minZoomLevel = PcDisplayOptions.DefaultMinZoomLevel;
    private static DisplayMode? _cachedScaledDisplayMode;

    public static int EffectiveScalePercent => Volatile.Read(ref _effectiveScalePercent);
    public static float MinZoomLevel => Volatile.Read(ref _minZoomLevel);
    public static (int Width, int Height) PhysicalSize => (Volatile.Read(ref _physicalWidth), Volatile.Read(ref _physicalHeight));

    public static (int Width, int Height) ConfigureRenderScale(int physicalWidth, int physicalHeight, int scalePercent)
    {
        var longSide = Math.Max(1, Math.Max(physicalWidth, physicalHeight));
        var shortSide = Math.Max(1, Math.Min(physicalWidth, physicalHeight));
        Volatile.Write(ref _physicalWidth, longSide);
        Volatile.Write(ref _physicalHeight, shortSide);

        var (w, h) = PcDisplayOptions.ComputeScaledSize(longSide, shortSide, scalePercent);
        if (scalePercent >= 100 || (w == longSide && h == shortSide))
        {
            Volatile.Write(ref _effectiveScalePercent, 100);
            Volatile.Write(ref _scaledWidth, 0);
            Volatile.Write(ref _scaledHeight, 0);
            Volatile.Write(ref _minZoomLevel, PcDisplayOptions.DefaultMinZoomLevel);
            Volatile.Write(ref _cachedScaledDisplayMode, null);
            return (longSide, shortSide);
        }

        Volatile.Write(ref _effectiveScalePercent, scalePercent);
        Volatile.Write(ref _scaledWidth, w);
        Volatile.Write(ref _scaledHeight, h);
        Volatile.Write(ref _minZoomLevel, PcDisplayOptions.ComputeMinZoomLevel(scalePercent, w, h));
        Volatile.Write(ref _cachedScaledDisplayMode, null);
        return (w, h);
    }

    public static bool TryGetScaledBackBuffer(out int width, out int height)
    {
        width = Volatile.Read(ref _scaledWidth);
        height = Volatile.Read(ref _scaledHeight);
        return width > 0 && height > 0;
    }

#if SVL_A7_PCSMAPI_HARMONY || SVL_PCSMAPI_HARMONY
    private static bool _displayModePatched;
    private static bool _uiScaleWatcherInstalled;
    private static int _uiScalePatched;
    private static Action<string>? _uiScaleLog;
    private static readonly System.Reflection.ConstructorInfo? DisplayModeCtor =
        typeof(DisplayMode).GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public,
            binder: null,
            [typeof(int), typeof(int), typeof(SurfaceFormat)],
            modifiers: null);

    /// <summary>
    /// 在启用渲染分辨率缩放时，让 MonoGame 的 GraphicsAdapter.CurrentDisplayMode 返回缩放后的逻辑尺寸，
    /// 配合 SurfaceHolder.SetFixedSize 让 Adreno 硬件缩放器低开销拉伸至全屏。
    /// </summary>
    public static void EnsureDisplayModePatchInstalled(Action<string> log)
    {
        if (_displayModePatched) return;
        try
        {
            var getter = typeof(GraphicsAdapter).GetProperty(nameof(GraphicsAdapter.CurrentDisplayMode))?.GetMethod;
            var postfix = typeof(SvlPcGraphicsApiCompat).GetMethod(nameof(PostfixCurrentDisplayMode),
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            if (getter is null || postfix is null || DisplayModeCtor is null)
            {
                log("DisplayMode patch skipped: CurrentDisplayMode getter or ctor missing.");
                return;
            }

            var harmony = new HarmonyLib.Harmony("io.qzz.svl.display-mode-scale");
            harmony.Patch(getter, postfix: new HarmonyLib.HarmonyMethod(postfix));
            var forceFullScreen = typeof(GraphicsDeviceManager).GetMethod(
                "ForceSetFullScreen",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            var fullScreenPrefix = typeof(SvlPcGraphicsApiCompat).GetMethod(
                nameof(PrefixForceSetFullScreen),
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            if (forceFullScreen is not null && fullScreenPrefix is not null)
            {
                harmony.Patch(forceFullScreen, prefix: new HarmonyLib.HarmonyMethod(fullScreenPrefix));
                log("Patched GraphicsDeviceManager.ForceSetFullScreen for background game thread safety.");
            }
            _displayModePatched = true;
            log("Patched GraphicsAdapter.CurrentDisplayMode for hardware render scaling.");
        }
        catch (Exception ex)
        {
            log($"DisplayMode patch failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 当渲染分辨率低于 100% 时，按缩放比例补偿 StardewValley.Options.uiScale，
    /// 防止游戏内 HUD/菜单随 BackBuffer 缩小而等比放大，同时保留世界渲染降分辨率的 GPU 帧率收益。
    /// </summary>
    public static void EnsureUiScalePatchInstalled(Action<string> log)
    {
        _uiScaleLog = log;
        if (_uiScaleWatcherInstalled || EffectiveScalePercent >= 100) return;
        _uiScaleWatcherInstalled = true;
        // GMCM is loaded by SMAPI after the game assembly.
        AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoadForUiScale;
        foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies())
            PatchScaledMenus(loaded);
    }

    private static void OnAssemblyLoadForUiScale(object? sender, AssemblyLoadEventArgs args)
    {
        PatchScaledMenus(args.LoadedAssembly);
    }

    private static void PatchScaledMenus(System.Reflection.Assembly assembly)
    {
        var name = assembly.GetName().Name;
        if (name == "Stardew Valley" && TryPatchUiScaleAssembly(assembly))
            SvlPcScaledMenuCompat.Install(assembly, false, _uiScaleLog!);
        else if (name == "GenericModConfigMenu" && Volatile.Read(ref _uiScalePatched) != 0)
            SvlPcScaledMenuCompat.Install(assembly, true, _uiScaleLog!);
    }

    private static bool TryPatchUiScaleAssembly(System.Reflection.Assembly assembly)
    {
        if (Volatile.Read(ref _uiScalePatched) != 0) return true;
        var asmName = assembly.GetName().Name;
        if (!string.Equals(asmName, "Stardew Valley", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var optionsType = assembly.GetType("StardewValley.Options", throwOnError: false);
            var getter = optionsType?.GetProperty("uiScale",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)?.GetMethod;
            var postfix = typeof(SvlPcGraphicsApiCompat).GetMethod(nameof(PostfixGetUiScale),
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            if (getter is null || postfix is null)
            {
                _uiScaleLog?.Invoke("UI scale patch skipped: StardewValley.Options.get_uiScale not found.");
                return false;
            }

            if (Interlocked.Exchange(ref _uiScalePatched, 1) != 0) return true;
            var harmony = new HarmonyLib.Harmony("io.qzz.svl.ui-scale-compensate");
            harmony.Patch(getter, postfix: new HarmonyLib.HarmonyMethod(postfix));
            _uiScaleLog?.Invoke(
                $"Patched StardewValley.Options.get_uiScale for render-scale UI compensation (effectiveScale={EffectiveScalePercent}%).");
            return true;
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _uiScalePatched, 0);
            _uiScaleLog?.Invoke($"UI scale patch failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static void PostfixGetUiScale(ref float __result)
    {
        var scalePercent = Volatile.Read(ref _effectiveScalePercent);
        if (scalePercent >= 100) return;
        var w = Volatile.Read(ref _scaledWidth);
        var h = Volatile.Read(ref _scaledHeight);
        __result = PcDisplayOptions.ComputeCompensatedUiScale(__result, scalePercent, w, h);
    }

    private static bool PrefixForceSetFullScreen()
    {
        if (global::Android.OS.Looper.MainLooper is { IsCurrentThread: true })
            return true;
        var activity = Game.Activity;
        if (activity is not null && !activity.IsFinishing && !activity.IsDestroyed)
        {
            activity.RunOnUiThread(() =>
            {
                if (!activity.IsFinishing && !activity.IsDestroyed)
                    LauncherActivity.EnableImmersiveLandscape(activity.Window);
            });
        }
        return false;
    }

    private static void PostfixCurrentDisplayMode(ref DisplayMode __result)
    {
        var w = Volatile.Read(ref _scaledWidth);
        var h = Volatile.Read(ref _scaledHeight);
        if (w <= 0 || h <= 0 || DisplayModeCtor is null) return;
        var cached = Volatile.Read(ref _cachedScaledDisplayMode);
        if (cached is null || cached.Width != w || cached.Height != h || cached.Format != __result.Format)
        {
            cached = (DisplayMode)DisplayModeCtor.Invoke([w, h, __result.Format]);
            Volatile.Write(ref _cachedScaledDisplayMode, cached);
        }
        __result = cached;
    }
#endif

    // GameRunner requests 1280×720 both during construction and LoadContent. Android's
    // ResetClientBounds uses that ratio, leaving a 16:9 viewport inside wider surfaces.
    // Keep the Android display's aspect ratio even when the PC options change resolution.
    public static void SetSurfaceWidth(GraphicsDeviceManager manager, int requested)
    {
        if (TryGetScaledBackBuffer(out var sw, out _))
        {
            manager.PreferredBackBufferWidth = sw;
            return;
        }
        var display = manager.GraphicsDevice?.DisplayMode;
        manager.PreferredBackBufferWidth = display is { Width: > 0, Height: > 0 }
            ? Math.Max(display.Width, display.Height) : requested;
    }

    public static void SetSurfaceHeight(GraphicsDeviceManager manager, int requested)
    {
        if (TryGetScaledBackBuffer(out _, out var sh))
        {
            manager.PreferredBackBufferHeight = sh;
            global::Android.Util.Log.Info("SVL.PcHost",
                $"横屏缩放目标尺寸：{manager.PreferredBackBufferWidth}×{manager.PreferredBackBufferHeight} ({EffectiveScalePercent}%)");
            return;
        }
        var display = manager.GraphicsDevice?.DisplayMode;
        manager.PreferredBackBufferHeight = display is { Width: > 0, Height: > 0 }
            ? Math.Min(display.Width, display.Height) : requested;
        global::Android.Util.Log.Info("SVL.PcHost",
            $"横屏目标尺寸：{manager.PreferredBackBufferWidth}×{manager.PreferredBackBufferHeight}");
    }

    public static int GetDisplayIndex(GameWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        return 0; // 当前 Android GameHost 绑定的单个 Activity 显示器。
    }

    public static Rectangle GetDisplayBounds(GameWindow window, int displayIndex)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (displayIndex != 0)
            throw new ArgumentOutOfRangeException(nameof(displayIndex),
                "当前 SVL Android GameHost 只有一个有效的屏幕。");
        var bounds = window.ClientBounds;
        return new Rectangle(0, 0, Math.Max(1, bounds.Width), Math.Max(1, bounds.Height));
    }

    public static bool CenterOnDisplay(GameWindow window, int displayIndex)
    {
        ArgumentNullException.ThrowIfNull(window);
        // Android 使用横屏全屏窗口，没有 PC 桌面窗口居中的几何意义。
        return displayIndex == 0;
    }

    public static void SetImageSize(Texture2D texture, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(texture);
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "原图尺寸必须为正数。");
        var size = ImageSizes.GetOrCreateValue(texture);
        size.Width = width;
        size.Height = height;
    }

    public static int GetActualWidth(Texture2D texture)
    {
        ArgumentNullException.ThrowIfNull(texture);
        return ImageSizes.TryGetValue(texture, out var size) && size.Width > 0
            ? size.Width : texture.Width;
    }

    public static int GetActualHeight(Texture2D texture)
    {
        ArgumentNullException.ThrowIfNull(texture);
        return ImageSizes.TryGetValue(texture, out var size) && size.Height > 0
            ? size.Height : texture.Height;
    }
}
