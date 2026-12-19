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
    private static bool _touched;
    private static bool _down;
    private static bool _releasePending;
    private static bool _pressSampled;
    private static bool _frameEmittedPress;
    private static bool _frameSawRelease;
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

            return new MouseState(_x, _y, raw.ScrollWheelValue,
                pressed ? ButtonState.Pressed : ButtonState.Released,
                raw.MiddleButton, raw.RightButton, raw.XButton1, raw.XButton2);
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
    /// 通过 Harmony 拦截 Microsoft.Xna.Framework.Input.Mouse.GetState()，
    /// 让未经 IL 改写的外部 Mod（如 GMCM）也能读取虚拟触控鼠标状态。
    /// </summary>
    public static bool TryPatchMonoGameMouse(Action<string> log)
    {
        if (_mousePatched) return true;
        try
        {
            var target = typeof(Mouse).GetMethod(nameof(Mouse.GetState), Type.EmptyTypes);
            var prefix = typeof(SvlPcAndroidMouseBridge).GetMethod(nameof(PrefixGetState),
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            if (target is null || prefix is null)
            {
                log("Mouse.GetState patch skipped: method missing.");
                return false;
            }

            var harmony = new HarmonyLib.Harmony("io.qzz.svl.mouse-bridge");
            harmony.Patch(target, prefix: new HarmonyLib.HarmonyMethod(prefix));
            _mousePatched = true;
            log("Patched Microsoft.Xna.Framework.Input.Mouse.GetState() via Harmony.");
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
#endif

    public static void SetPosition(int x, int y)
    {
        lock (Sync)
        {
            _x = Math.Max(0, x);
            _y = Math.Max(0, y);
        }
    }

    internal static void Reset()
    {
        lock (Sync)
        {
            _x = _y = 0;
            _touched = _down = _releasePending = _pressSampled = _frameEmittedPress = _frameSawRelease = false;
        }
    }
}
