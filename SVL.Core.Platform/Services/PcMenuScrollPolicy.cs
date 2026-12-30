namespace SVL.Core.Platform.Services;

/// <summary>
/// 当前可见可滚动菜单的屏幕（后备缓冲区）像素边界。
/// </summary>
public readonly record struct PcScrollableMenuBounds(
    bool Active,
    double TrackLeft,
    double TrackTop,
    double TrackWidth,
    double TrackHeight,
    double UpLeft,
    double UpTop,
    double UpWidth,
    double UpHeight,
    double DownLeft,
    double DownTop,
    double DownWidth,
    double DownHeight,
    double UiScale)
{
    public static PcScrollableMenuBounds Inactive => default;

    // Some validated menus receive wheel input without exposing a vanilla scrollbar.
    // Do not enable this globally: inventory drags and fishing need immediate presses.
    public static PcScrollableMenuBounds ForWheelPage(string? type, double uiScale) => type switch
    {
        "GenericModConfigMenu.Framework.ModConfigMenu" or
        "GenericModConfigMenu.Framework.SpecificModConfigMenu" or
        "StardewValley.Menus.CraftingPage" or
        "StardewValley.Menus.AboutMenu" => Inactive with { Active = true, UiScale = uiScale },
        _ => Inactive
    };

    public bool ContainsUpArrow(double x, double y) =>
        Active && UpWidth > 0 && UpHeight > 0 &&
        x >= UpLeft && x < UpLeft + UpWidth &&
        y >= UpTop && y < UpTop + UpHeight;

    public bool ContainsDownArrow(double x, double y) =>
        Active && DownWidth > 0 && DownHeight > 0 &&
        x >= DownLeft && x < DownLeft + DownWidth &&
        y >= DownTop && y < DownTop + DownHeight;

    public bool ContainsWidenedTrack(double x, double y)
    {
        if (!Active || TrackWidth <= 0 || TrackHeight <= 0) return false;
        var s = Math.Max(1d, UiScale);
        var padX = 36d * s;
        var padY = 16d * s;
        return x >= TrackLeft - padX && x <= TrackLeft + TrackWidth + padX &&
               y >= TrackTop - padY && y <= TrackTop + TrackHeight + padY;
    }
}

public enum PcTouchMouseActionKind
{
    None,
    Press,
    Move,
    Release,
    Tap,
    ScrollWheel,
    Cancel
}

public readonly record struct PcTouchMouseAction(
    PcTouchMouseActionKind Kind,
    double X = 0,
    double Y = 0,
    int WheelDelta = 0)
{
    public static PcTouchMouseAction None => default;
    public static PcTouchMouseAction Press(double x, double y) => new(PcTouchMouseActionKind.Press, x, y);
    public static PcTouchMouseAction Move(double x, double y) => new(PcTouchMouseActionKind.Move, x, y);
    public static PcTouchMouseAction Release(double x, double y) => new(PcTouchMouseActionKind.Release, x, y);
    public static PcTouchMouseAction Tap(double x, double y) => new(PcTouchMouseActionKind.Tap, x, y);
    public static PcTouchMouseAction ScrollWheel(int delta) => new(PcTouchMouseActionKind.ScrollWheel, WheelDelta: delta);
    public static PcTouchMouseAction Cancel => new(PcTouchMouseActionKind.Cancel);
}

/// <summary>
/// 将手机触摸手势转换为对 PC 星露谷友好的滚动/点击/拖拽动作：
/// - 无可滚动菜单或点击上下箭头：100% 直通 Press/Move/Release。
/// - 按住加宽后的滚动条轨道：相对拖动并按步长发送 ScrollWheel(±120)，杜绝绝对坐标跳底。
/// - 在菜单主体区域触摸：
///   - 垂直滑动超过阈值：自然方向滚动（上滑向下翻、下滑向上翻），不误触选项或购买。
///   - 水平滑动超过阈值：立刻补发 Press 并进入直通模式，保持滑块拖拽流畅。
///   - 长按超过 180ms 未滑动：补发 Press 并进入直通模式。
///   - 短按抬起：发射原子 Tap。
/// </summary>
public sealed class PcMenuScrollPolicy
{
    private const int WheelNotch = 120;
    private const double HoldDelayMs = 180d;
    private const double TrackStepPx = 28d;
    private const double BodySwipeStartPx = 24d;
    private const double BodySwipeStepPx = 64d;
    private const double HorizontalDragStartPx = 20d;
    private const double VerticalBiasRatio = 1.35d;

    private enum Mode
    {
        Idle,
        Passthrough,
        Pending,
        ScrollbarDrag,
        BodySwipeScroll
    }

    private Mode _mode = Mode.Idle;
    private double _downX;
    private double _downY;
    private long _downMs;
    private double _anchorY;
    private bool _moving;
    private double _scale = 1d;

    public bool HasPendingHold => _mode == Mode.Pending;
    public bool IsScrolling => _mode is Mode.ScrollbarDrag or Mode.BodySwipeScroll;

    public PcTouchMouseAction[] Begin(double x, double y, long nowMs, PcScrollableMenuBounds menu)
    {
        if (!menu.Active || menu.ContainsUpArrow(x, y) || menu.ContainsDownArrow(x, y))
        {
            _mode = Mode.Passthrough;
            return [PcTouchMouseAction.Press(x, y)];
        }

        _scale = Math.Max(1d, menu.UiScale);
        _downX = x;
        _downY = y;
        _downMs = nowMs;
        _anchorY = y;
        _moving = false;

        if (menu.ContainsWidenedTrack(x, y))
        {
            _mode = Mode.ScrollbarDrag;
            return [];
        }

        _mode = Mode.Pending;
        return [];
    }

    public PcTouchMouseAction[] Move(double x, double y, long nowMs)
    {
        switch (_mode)
        {
            case Mode.Passthrough:
                return [PcTouchMouseAction.Move(x, y)];

            case Mode.ScrollbarDrag:
                return EmitScrollSteps(y, TrackStepPx * _scale, invert: false);

            case Mode.BodySwipeScroll:
                return EmitScrollSteps(y, BodySwipeStepPx * _scale, invert: true);

            case Mode.Pending:
            {
                var dx = x - _downX;
                var dy = y - _downY;
                var absDx = Math.Abs(dx);
                var absDy = Math.Abs(dy);

                if (absDy >= BodySwipeStartPx * _scale && absDy > absDx * VerticalBiasRatio)
                {
                    _mode = Mode.BodySwipeScroll;
                    // The first notch belongs to the threshold crossing, even on a short flick.
                    _anchorY = y;
                    return [PcTouchMouseAction.ScrollWheel(Math.Sign(dy) * WheelNotch *
                        Math.Max(1, (int)(absDy / (BodySwipeStepPx * _scale))))];
                }

                if (absDx >= HorizontalDragStartPx * _scale && absDx >= absDy)
                {
                    _mode = Mode.Passthrough;
                    return [PcTouchMouseAction.Press(_downX, _downY), PcTouchMouseAction.Move(x, y)];
                }

                if (absDy >= 8 * _scale && absDy > absDx) _moving = true;
                if (!_moving && nowMs - _downMs >= HoldDelayMs)
                {
                    _mode = Mode.Passthrough;
                    return [PcTouchMouseAction.Press(_downX, _downY), PcTouchMouseAction.Move(x, y)];
                }

                return [];
            }

            default:
                return [];
        }
    }

    public PcTouchMouseAction[] Tick(long nowMs)
    {
        if (_mode != Mode.Pending || _moving || nowMs - _downMs < HoldDelayMs)
            return [];
        _mode = Mode.Passthrough;
        return [PcTouchMouseAction.Press(_downX, _downY)];
    }

    public PcTouchMouseAction[] End(double x, double y, long nowMs, bool canceled = false)
    {
        // Android can coalesce all MOVE events of a fast swipe into UP.
        if (!canceled && _mode is Mode.Pending or Mode.BodySwipeScroll or Mode.ScrollbarDrag)
        {
            var dy = Math.Abs(y - _downY);
            if (_mode != Mode.Pending ||
                (dy >= BodySwipeStartPx * _scale && dy > Math.Abs(x - _downX) * VerticalBiasRatio))
            {
                var final = Move(x, y, nowMs);
                _mode = Mode.Idle;
                return final;
            }
        }
        var previous = _mode;
        _mode = Mode.Idle;

        if (canceled)
            return previous == Mode.Passthrough ? [PcTouchMouseAction.Cancel] : [];

        return previous switch
        {
            Mode.Passthrough => [PcTouchMouseAction.Release(x, y)],
            Mode.Pending => [PcTouchMouseAction.Tap(_downX, _downY)],
            _ => []
        };
    }

    public void Reset() => _mode = Mode.Idle;

    private PcTouchMouseAction[] EmitScrollSteps(double y, double stepPx, bool invert)
    {
        var dy = y - _anchorY;
        var steps = (int)(dy / stepPx);
        if (steps == 0) return [];

        _anchorY += steps * stepPx;
        // 滚动条拖动（invert=false）：手指向下（dy>0）→ 向下滚动（负 WheelDelta）
        // 菜单主体滑动（invert=true）：手指向上（dy<0）→ 向下滚动（负 WheelDelta）
        var delta = invert ? steps * WheelNotch : -steps * WheelNotch;
        return [PcTouchMouseAction.ScrollWheel(delta)];
    }
}
