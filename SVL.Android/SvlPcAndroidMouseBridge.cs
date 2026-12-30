using Microsoft.Xna.Framework.Input;

namespace SVL.Android;

/// <summary>
/// 通过 Android Activity 的 DispatchTouchEvent 将触摸转化为 PC 星露谷使用的
/// XNA MouseState。仅在 SVL 自有 GameHost 的实验性 PC 入口启用。
/// Android 事件可能在一帧之间 DOWN/UP；保留一次 Pressed + 一次 Released 采样，
/// 让 PC 游戏原有按下/松开检测能够识别快速点击。
/// </summary>
public static class SvlPcAndroidMouseBridge
{
    private static readonly object Sync = new();
    private static int _x;
    private static int _y;
    private static int _scrollWheel;
    private static bool _touched;
    private static bool _down;
    private static bool _releasePending;
    private static bool _pressSampled;
    private static bool _frameEmittedPress;
    private static bool _frameSawRelease;
    private static bool _virtualLeft;
    private static bool _virtualRight;
    private static bool _virtualMiddle;
    [ThreadStatic]
    private static bool _inBridge;

    public static void OnTouch(float x, float y, bool down, bool canceled = false)
    {
        lock (Sync)
        {
            _x = Math.Max(0, (int)Math.Round(x));
            _y = Math.Max(0, (int)Math.Round(y));
            _touched = true;
            if (down)
            {
                if (!_down && !_releasePending) _pressSampled = false;
                _down = true;
            }
            else
            {
                _down = false;
                _releasePending = !canceled;
            }
        }
    }

    public static void OnMove(float x, float y)
    {
        lock (Sync)
        {
            if (!_touched) return;
            _x = Math.Max(0, (int)Math.Round(x));
            _y = Math.Max(0, (int)Math.Round(y));
        }
    }

    /// <summary>原子触发一次单帧点击（按下+抬起），供菜单手势区分轻点与滑动滚动。</summary>
    public static void OnTap(float x, float y)
    {
        lock (Sync)
        {
            _x = Math.Max(0, (int)Math.Round(x));
            _y = Math.Max(0, (int)Math.Round(y));
            _touched = true;
            _down = false;
            _pressSampled = false;
            _releasePending = true;
        }
    }

    /// <summary>累加虚拟滚轮增量（±120 为一格），不干扰游戏原有滚轮基线。</summary>
    public static void AddScrollWheel(int delta, float? touchX = null, float? touchY = null)
    {
        if (delta == 0) return;
        lock (Sync)
        {
            _touched = true;
            // A menu may route wheel input by cursor position. A scrolling gesture has no preceding click.
            if (touchX.HasValue && touchY.HasValue)
            {
                _x = Math.Max(0, (int)Math.Round(touchX.Value));
                _y = Math.Max(0, (int)Math.Round(touchY.Value));
            }
            _scrollWheel = unchecked(_scrollWheel + delta);
        }
    }

    /// <summary>更新来自虚拟按键的鼠标左/中/右键按住状态。</summary>
    public static void SetVirtualButtons(bool left, bool right, bool middle)
    {
        lock (Sync)
        {
            _virtualLeft = left;
            _virtualRight = right;
            _virtualMiddle = middle;
            if (left || right || middle) _touched = true;
        }
    }

    public static MouseState GetState()
    {
        // 安卓原始 MouseState 的其他按键、滚轮等信息尽量保留。
        MouseState raw;
        var prev = _inBridge;
        _inBridge = true;
        try { raw = Mouse.GetState(); }
        finally { _inBridge = prev; }

        lock (Sync)
        {
            if (!_touched) return raw;

            var pressed = _down;
            if (_down)
            {
                _frameEmittedPress = true;
            }
            else if (_releasePending && !_pressSampled)
            {
                // DOWN 和 UP 都发生在上一帧间隔内，本帧内所有调用都看到 Pressed。
                pressed = true;
                _frameEmittedPress = true;
            }
            else
            {
                _frameSawRelease = true;
            }

            return new MouseState(_x, _y, unchecked(raw.ScrollWheelValue + _scrollWheel),
                pressed || _virtualLeft ? ButtonState.Pressed : ButtonState.Released,
                _virtualMiddle ? ButtonState.Pressed : raw.MiddleButton,
                _virtualRight ? ButtonState.Pressed : raw.RightButton,
                raw.XButton1, raw.XButton2);
        }
    }

    /// <summary>在每帧游戏更新结束时推进按压状态，保证同一帧内游戏和 Mod 读到一致的 MouseState。</summary>
    public static void EndGameFrame()
    {
        lock (Sync)
        {
            if (_frameEmittedPress)
            {
                _pressSampled = true;
                if (!_down) _releasePending = false;
                _frameEmittedPress = false;
            }
            else if (_frameSawRelease && !_down)
            {
                _releasePending = false;
            }
            _frameSawRelease = false;
        }
    }

#if SVL_A7_PCSMAPI_HARMONY || SVL_PCSMAPI_HARMONY
    private static bool _mousePatched;

    /// <summary>
    /// 通过 Harmony 拦截 Microsoft.Xna.Framework.Input.Mouse.GetState()/SetPosition()，
    /// 让未经 IL 改写的外部 Mod（如 GMCM）与手柄指针更新都共享同一套虚拟鼠标状态。
    /// </summary>
    public static bool TryPatchMonoGameMouse(Action<string> log)
    {
        if (_mousePatched) return true;
        try
        {
            var harmony = new HarmonyLib.Harmony("io.qzz.svl.mouse-bridge");
            var target = typeof(Mouse).GetMethod(nameof(Mouse.GetState), Type.EmptyTypes);
            var prefix = typeof(SvlPcAndroidMouseBridge).GetMethod(nameof(PrefixGetState),
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            if (target is null || prefix is null)
            {
                log("Mouse.GetState patch skipped: method missing.");
                return false;
            }

            harmony.Patch(target, prefix: new HarmonyLib.HarmonyMethod(prefix));

            var windowGetter = typeof(Mouse).GetMethod(nameof(Mouse.GetState), [typeof(Microsoft.Xna.Framework.GameWindow)]);
            if (windowGetter is not null)
                harmony.Patch(windowGetter, prefix: new HarmonyLib.HarmonyMethod(prefix));

            var setPosTarget = typeof(Mouse).GetMethod(nameof(Mouse.SetPosition), [typeof(int), typeof(int)]);
            var setPosPrefix = typeof(SvlPcAndroidMouseBridge).GetMethod(nameof(PrefixSetPosition),
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            if (setPosTarget is not null && setPosPrefix is not null)
                harmony.Patch(setPosTarget, prefix: new HarmonyLib.HarmonyMethod(setPosPrefix));

            _mousePatched = true;
            log("Patched Microsoft.Xna.Framework.Input.Mouse.GetState()/SetPosition() via Harmony.");
            return true;
        }
        catch (Exception ex)
        {
            log($"Mouse.GetState patch failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool PrefixGetState(ref MouseState __result)
    {
        if (_inBridge) return true;
        _inBridge = true;
        try
        {
            __result = GetState();
            return false;
        }
        finally
        {
            _inBridge = false;
        }
    }

    private static bool PrefixSetPosition(int x, int y)
    {
        SetPosition(x, y);
        return false;
    }
#endif

    public static void SetPosition(int x, int y)
    {
        lock (Sync)
        {
            _x = Math.Max(0, x);
            _y = Math.Max(0, y);
            _touched = true;
        }
    }

    /// <summary>仅释放触摸与虚拟鼠标按键状态，保留光标坐标（避免焦点切换清空手柄吸附指针）。</summary>
    internal static void ReleaseButtons()
    {
        lock (Sync)
        {
            _down = _releasePending = _pressSampled = _frameEmittedPress = _frameSawRelease = false;
            _virtualLeft = _virtualRight = _virtualMiddle = false;
        }
    }

    internal static void Reset(bool resetScrollWheel = false)
    {
        lock (Sync)
        {
            _x = _y = 0;
            if (resetScrollWheel) _scrollWheel = 0;
            _touched = _down = _releasePending = _pressSampled = _frameEmittedPress = _frameSawRelease = false;
            _virtualLeft = _virtualRight = _virtualMiddle = false;
        }
    }
}
