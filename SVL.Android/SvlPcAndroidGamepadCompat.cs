using System.Linq.Expressions;
using System.Reflection;
using global::Android.OS;
using global::Android.Views;
using Microsoft.Xna.Framework.Input;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>
/// 修复 Android MonoGame 上游手柄兼容性问题：
/// 1) 上游 GamePad.PlatformSetVibration 忽略所有马达强度参数，即使游戏传入 (0, 0) 也会无条件触发 500ms 震动导致一直震；
/// 2) 当 SurfaceView 短暂失焦（如关闭悬浮菜单）时，将来自手柄/摇杆的按键与摇杆轴作为兜底转发给 MonoGame GamePad。
/// </summary>
internal static class SvlPcAndroidGamepadCompat
{
    private const BindingFlags Members = BindingFlags.Static | BindingFlags.Instance |
                                         BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly object Sync = new();
    private static readonly PcGamepadVibrationPolicy[] Policies =
    [
        new(), new(), new(), new()
    ];

    private static bool _initialized;
    private static bool _vibrationPatched;
    private static bool _cursorWatcherInstalled;
    private static int _cursorPatched;
    private static int _hardwareCursorInterceptLogged;
    private static int _inGameGamepadCursorLogged;
    private static Action<string>? _log;
    private static Func<object, bool>? _getRawHardwareCursorField;
    private static Func<object?>? _getGame1Options;
    private static Func<object, bool>? _getGamepadControls;
    private static Func<object, bool>? _getSnappyMenus;
    private static Func<object?>? _getActiveMenu;
    private static Func<int>? _getMouseX;
    private static Func<int>? _getMouseY;
    private static FieldInfo? _gamePadsField;
    private static FieldInfo? _deviceField;
    private static MethodInfo? _onKeyDownMethod;
    private static MethodInfo? _onKeyUpMethod;
    private static MethodInfo? _onGenericMotionMethod;

    public static void EnsureInstalled(Action<string> log)
    {
        lock (Sync)
        {
            _log = log;
            if (!_initialized)
            {
                _initialized = true;
                var gpType = typeof(GamePad);
                _gamePadsField = gpType.GetField("GamePads", Members);
                var androidGpType = gpType.Assembly.GetType("Microsoft.Xna.Framework.Input.AndroidGamePad");
                _deviceField = androidGpType?.GetField("_device", Members);
                _onKeyDownMethod = gpType.GetMethod("OnKeyDown", Members, [typeof(Keycode), typeof(KeyEvent)]);
                _onKeyUpMethod = gpType.GetMethod("OnKeyUp", Members, [typeof(Keycode), typeof(KeyEvent)]);
                _onGenericMotionMethod = gpType.GetMethod("OnGenericMotionEvent", Members, [typeof(MotionEvent)]);
            }
        }

#if SVL_A7_PCSMAPI_HARMONY || SVL_PCSMAPI_HARMONY
        bool installCursorWatcher;
        lock (Sync)
        {
            installCursorWatcher = !_cursorWatcherInstalled;
            if (installCursorWatcher) _cursorWatcherInstalled = true;
        }
        if (installCursorWatcher)
        {
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoadForCursor;
            foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies())
                TryPatchStardewCursor(loaded);
        }

        if (_vibrationPatched) return;
        try
        {
            var target = typeof(GamePad).GetMethod(
                nameof(GamePad.SetVibration),
                BindingFlags.Public | BindingFlags.Static,
                binder: null,
                [typeof(int), typeof(float), typeof(float), typeof(float), typeof(float)],
                modifiers: null);
            var prefix = typeof(SvlPcAndroidGamepadCompat).GetMethod(nameof(PrefixSetVibration), Members);
            if (target is null || prefix is null)
            {
                log("GamePad.SetVibration patch skipped: method missing.");
                return;
            }

            var harmony = new HarmonyLib.Harmony("io.qzz.svl.gamepad-compat");
            harmony.Patch(target, prefix: new HarmonyLib.HarmonyMethod(prefix));
            _vibrationPatched = true;
            log("Patched Microsoft.Xna.Framework.Input.GamePad.SetVibration to respect motor intensity and zero-stop.");
        }
        catch (Exception ex)
        {
            log($"GamePad.SetVibration patch failed: {ex.GetType().Name}: {ex.Message}");
        }
#endif
    }

#if SVL_A7_PCSMAPI_HARMONY || SVL_PCSMAPI_HARMONY
    private static void OnAssemblyLoadForCursor(object? sender, AssemblyLoadEventArgs args) =>
        TryPatchStardewCursor(args.LoadedAssembly);

    private static void TryPatchStardewCursor(Assembly assembly)
    {
        if (!string.Equals(assembly.GetName().Name, "Stardew Valley", StringComparison.Ordinal))
            return;
        if (Interlocked.Exchange(ref _cursorPatched, 1) != 0)
            return;

        try
        {
            var optionsType = assembly.GetType("StardewValley.Options", throwOnError: false);
            var game1Type = assembly.GetType("StardewValley.Game1", throwOnError: false);
            var menuType = assembly.GetType("StardewValley.Menus.IClickableMenu", throwOnError: false);
            var hwGetter = optionsType?.GetProperty("hardwareCursor", Members)?.GetMethod;
            var drawMouse = menuType?.GetMethods(Members).FirstOrDefault(m =>
                m.Name == "drawMouse" &&
                m.GetParameters() is { Length: 3 } ps &&
                ps[1].ParameterType == typeof(bool) &&
                ps[2].ParameterType == typeof(int));
            var hwPrefix = typeof(SvlPcAndroidGamepadCompat).GetMethod(nameof(PrefixGetHardwareCursor), Members);
            var drawMousePrefix = typeof(SvlPcAndroidGamepadCompat).GetMethod(nameof(PrefixDrawMouse), Members);
            if (optionsType is null || game1Type is null || hwGetter is null || drawMouse is null ||
                hwPrefix is null || drawMousePrefix is null)
            {
                Interlocked.Exchange(ref _cursorPatched, 0);
                _log?.Invoke("Stardew cursor compat patch skipped: target methods missing.");
                return;
            }

            if (optionsType.GetField("_hardwareCursor", Members) is { } hwField)
            {
                var optParam = Expression.Parameter(typeof(object), "opt");
                _getRawHardwareCursorField = Expression.Lambda<Func<object, bool>>(
                    Expression.Field(Expression.Convert(optParam, optionsType), hwField),
                    optParam).Compile();
            }

            if (game1Type.GetProperty("options", Members)?.GetMethod is { IsStatic: true } getOptionsMethod)
            {
                _getGame1Options = Expression.Lambda<Func<object?>>(
                    Expression.Convert(Expression.Call(getOptionsMethod), typeof(object))).Compile();
            }
            if (optionsType.GetField("gamepadControls", Members) is { } gpField)
            {
                var optParam = Expression.Parameter(typeof(object), "opt");
                _getGamepadControls = Expression.Lambda<Func<object, bool>>(
                    Expression.Field(Expression.Convert(optParam, optionsType), gpField),
                    optParam).Compile();
            }
            if (optionsType.GetField("snappyMenus", Members) is { } snField)
            {
                var optParam = Expression.Parameter(typeof(object), "opt");
                _getSnappyMenus = Expression.Lambda<Func<object, bool>>(
                    Expression.Field(Expression.Convert(optParam, optionsType), snField),
                    optParam).Compile();
            }
            if (game1Type.GetProperty("activeClickableMenu", Members)?.GetMethod is { IsStatic: true } getActiveMenu)
            {
                _getActiveMenu = Expression.Lambda<Func<object?>>(
                    Expression.Convert(Expression.Call(getActiveMenu), typeof(object))).Compile();
            }
            if (game1Type.GetMethod("getMouseX", Members, Type.EmptyTypes) is { IsStatic: true } getMouseX)
                _getMouseX = Expression.Lambda<Func<int>>(Expression.Call(getMouseX)).Compile();
            if (game1Type.GetMethod("getMouseY", Members, Type.EmptyTypes) is { IsStatic: true } getMouseY)
                _getMouseY = Expression.Lambda<Func<int>>(Expression.Call(getMouseY)).Compile();

            var harmony = new HarmonyLib.Harmony("io.qzz.svl.gamepad-cursor-compat");
            harmony.Patch(hwGetter, prefix: new HarmonyLib.HarmonyMethod(hwPrefix));
            harmony.Patch(drawMouse, prefix: new HarmonyLib.HarmonyMethod(drawMousePrefix));
            _log?.Invoke("Patched StardewValley.Options.get_hardwareCursor() & IClickableMenu.drawMouse() for Android gamepad cursor visibility.");
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _cursorPatched, 0);
            _log?.Invoke($"Stardew cursor compat patch failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool PrefixGetHardwareCursor(object __instance, ref bool __result)
    {
        if (Volatile.Read(ref _hardwareCursorInterceptLogged) == 0 &&
            _getRawHardwareCursorField?.Invoke(__instance) == true &&
            Interlocked.Exchange(ref _hardwareCursorInterceptLogged, 1) == 0)
        {
            _log?.Invoke("Android 宿主已拦截 Options.hardwareCursor=true -> false，保持手柄/软件指针可见");
        }
        __result = false;
        return false;
    }

    private static void PrefixDrawMouse(ref bool __1, ref int __2)
    {
        var options = _getGame1Options?.Invoke();
        if (options is null || _getGamepadControls?.Invoke(options) != true)
            return;

        __1 = true;

        if (Volatile.Read(ref _inGameGamepadCursorLogged) == 0)
        {
            var activeMenu = _getActiveMenu?.Invoke();
            if (activeMenu is not null &&
                !string.Equals(activeMenu.GetType().Name, "TitleMenu", StringComparison.Ordinal) &&
                Interlocked.Exchange(ref _inGameGamepadCursorLogged, 1) == 0)
            {
                _log?.Invoke(
                    $"Gamepad menu drawMouse active: menu={activeMenu.GetType().Name}, " +
                    $"snappy={_getSnappyMenus?.Invoke(options)}, cursor={__2}, " +
                    $"pos=({_getMouseX?.Invoke()},{_getMouseY?.Invoke()})");
            }
        }
    }

    private static bool PrefixSetVibration(
        int index,
        float leftMotor,
        float rightMotor,
        float leftTrigger,
        float rightTrigger,
        ref bool __result)
    {
        __result = ApplyVibration(index, leftMotor, rightMotor, leftTrigger, rightTrigger);
        return false;
    }
#endif

    private static bool ApplyVibration(
        int index,
        float leftMotor,
        float rightMotor,
        float leftTrigger,
        float rightTrigger)
    {
        if (index < 0 || index >= Policies.Length) return false;

        PcGamepadVibrationDecision decision;
        lock (Sync)
        {
            decision = Policies[index].Update(
                leftMotor, rightMotor, leftTrigger, rightTrigger, SystemClock.UptimeMillis());
        }

        if (decision.Action == PcGamepadVibrationAction.None) return true;

        var vibrator = GetVibrator(index);
        if (vibrator is null || !vibrator.HasVibrator) return false;

        try
        {
            if (decision.Action == PcGamepadVibrationAction.Cancel)
            {
                vibrator.Cancel();
                return true;
            }

            if (OperatingSystem.IsAndroidVersionAtLeast(26))
            {
                var amp = vibrator.HasAmplitudeControl
                    ? decision.Amplitude
                    : VibrationEffect.DefaultAmplitude;
                using var effect = VibrationEffect.CreateOneShot(decision.DurationMs, amp);
                vibrator.Vibrate(effect);
            }
            else
            {
#pragma warning disable CA1422
                vibrator.Vibrate(decision.DurationMs);
#pragma warning restore CA1422
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void CancelAllVibration()
    {
        lock (Sync)
        {
            for (var i = 0; i < Policies.Length; i++)
                Policies[i].Reset();
        }

        for (var i = 0; i < Policies.Length; i++)
        {
            try
            {
                var vibrator = GetVibrator(i);
                if (vibrator is { HasVibrator: true })
                    vibrator.Cancel();
            }
            catch { }
        }
    }

    public static bool TryForwardKeyDown(Keycode keyCode, KeyEvent? e)
    {
        if (!IsGamepadSource(e?.Source) || _onKeyDownMethod is null) return false;
        try { return _onKeyDownMethod.Invoke(null, [keyCode, e]) is true; }
        catch { return false; }
    }

    public static bool TryForwardKeyUp(Keycode keyCode, KeyEvent? e)
    {
        if (!IsGamepadSource(e?.Source) || _onKeyUpMethod is null) return false;
        try { return _onKeyUpMethod.Invoke(null, [keyCode, e]) is true; }
        catch { return false; }
    }

    public static bool TryForwardGenericMotion(MotionEvent? e)
    {
        if (e is null || !IsGamepadSource(e.Source) || _onGenericMotionMethod is null) return false;
        try { return _onGenericMotionMethod.Invoke(null, [e]) is true; }
        catch { return false; }
    }

    private static bool IsGamepadSource(InputSourceType? source)
    {
        if (source is not { } s) return false;
        const InputSourceType mask = InputSourceType.Gamepad | InputSourceType.Joystick | InputSourceType.Dpad;
        return (s & mask) != 0;
    }

    private static Vibrator? GetVibrator(int index)
    {
        try
        {
            if (_gamePadsField?.GetValue(null) is not Array pads || index < 0 || index >= pads.Length)
                return null;
            var pad = pads.GetValue(index);
            if (pad is null || _deviceField?.GetValue(pad) is not InputDevice device)
                return null;
            if (OperatingSystem.IsAndroidVersionAtLeast(31))
                return device.VibratorManager?.DefaultVibrator;
#pragma warning disable CA1422
            return device.Vibrator;
#pragma warning restore CA1422
        }
        catch
        {
            return null;
        }
    }
}
