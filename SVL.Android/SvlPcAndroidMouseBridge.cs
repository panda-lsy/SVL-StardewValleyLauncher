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
        var raw = Mouse.GetState();
        lock (Sync)
        {
            if (!_touched) return raw;

            var pressed = _down;
            if (_down)
                _pressSampled = true;
            else if (_releasePending && !_pressSampled)
            {
                // DOWN 和 UP 都发生在上一帧间隔内，补发一次真实的按下状态。
                pressed = true;
                _pressSampled = true;
            }
            else
                _releasePending = false;

            return new MouseState(_x, _y, raw.ScrollWheelValue,
                pressed ? ButtonState.Pressed : ButtonState.Released,
                raw.MiddleButton, raw.RightButton, raw.XButton1, raw.XButton2);
        }
    }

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
            _touched = _down = _releasePending = _pressSampled = false;
        }
    }
}
