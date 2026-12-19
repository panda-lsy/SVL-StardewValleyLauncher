using global::Android.Content;
using global::Android.Graphics;
using global::Android.Views;
using Microsoft.Xna.Framework.Input;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>虚拟键和鼠标分开跟踪；摇杆与方向键按每根手指的位置独立更新。</summary>
internal sealed class PcTouchOverlay : View
{
    private readonly Microsoft.Xna.Framework.Game _game;
    private readonly PcTouchLayout _layout;
    private readonly Keys[] _keys;
    private readonly Paint _paint = new(PaintFlags.AntiAlias) { TextAlign = Paint.Align.Center };
    private readonly PcTouchInput _input;
    private readonly PcMenuScrollPolicy _menuScroll = new();
    private readonly Action _flushHold;
    private readonly Action _flushTap;
    private bool _pairIntact;
    internal PcPinchZoom Zoom { get; } = new();
    private readonly HashSet<Keys> _pressed = [];
    private readonly HashSet<Keys> _buttons = [];
    private bool _hidden;

    public void HideKeys(bool hidden)
    {
        if (hidden == _hidden) return;
        _hidden = hidden;
        ResetInput();
    }

    public PcTouchOverlay(Context context, Microsoft.Xna.Framework.Game game, PcTouchLayout layout)
        : base(context)
    {
        _game = game;
        _layout = layout;
        _input = new PcTouchInput(layout);
        _flushHold = FlushPendingHold;
        _flushTap = FlushTap;
        _keys = layout.Keys.Select(k => k.IsStick ? Keys.None : Enum.Parse<Keys>(k.Key)).ToArray();
        Alpha = (float)layout.Opacity;
        SetWillNotDraw(false);
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (_hidden) return;
        for (int i = 0; i < _keys.Length; i++)
        {
            var key = _layout.Keys[i];
            var box = key.Resolve(Width, Height);
            var x = (float)box.Left;
            var y = (float)box.Top;
            var side = (float)box.Size;
            var radius = side * .25f;
            _paint.Color = _input.Held(i) ? Color.Rgb(27, 157, 139) : Color.Rgb(30, 47, 65);
            _paint.SetStyle(Paint.Style.Fill);
            if (key.IsStick)
            {
                var cx = x + side / 2;
                var cy = y + side / 2;
                canvas.DrawCircle(cx, cy, side / 2, _paint);
                _paint.Color = Color.White;
                _paint.StrokeWidth = Math.Max(2f, side / 92);
                _paint.SetStyle(Paint.Style.Stroke);
                canvas.DrawCircle(cx, cy, side / 2, _paint);
                _paint.SetStyle(Paint.Style.Fill);
                canvas.DrawCircle(cx + (float)_input.Stick.X * side * .31f,
                    cy + (float)_input.Stick.Y * side * .31f, side * .17f, _paint);
                continue;
            }
            canvas.DrawRoundRect(x, y, x + side, y + side, radius, radius, _paint);
            _paint.Color = Color.White;
            _paint.StrokeWidth = Math.Max(2f, side / 44f);
            _paint.SetStyle(Paint.Style.Stroke);
            canvas.DrawRoundRect(x, y, x + side, y + side, radius, radius, _paint);
            _paint.SetStyle(Paint.Style.Fill);
            _paint.TextSize = side * .43f;
            var label = key.Label;
            _paint.TextSize *= Math.Min(1, side * .8f / Math.Max(1, _paint.MeasureText(label)));
            canvas.DrawText(label, x + side / 2, y + (side - _paint.Ascent() - _paint.Descent()) / 2, _paint);
        }
    }

    private void PushKeys()
    {
        _buttons.Clear();
        _pressed.Clear();
        for (var i = 0; i < _keys.Length; i++)
        {
            if (_keys[i] == Keys.None || !_input.Held(i)) continue;
            _pressed.Add(_keys[i]);
            if (!_layout.Keys[i].IsDirection) _buttons.Add(_keys[i]);
        }
        var movement = _input.Stick.Movement;
        if ((movement & PcMovement.Up) != 0) _pressed.Add(Keys.W);
        if ((movement & PcMovement.Left) != 0) _pressed.Add(Keys.A);
        if ((movement & PcMovement.Down) != 0) _pressed.Add(Keys.S);
        if ((movement & PcMovement.Right) != 0) _pressed.Add(Keys.D);
        SvlPcAndroidKeyboardBridge.SetKeys(_pressed, _buttons);
        // Coalesce high-frequency touch move events into the next display frame.
        PostInvalidateOnAnimation();
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null || Width <= 0 || Height <= 0) return false;
        var action = e.ActionMasked;
        if (action == MotionEventActions.Cancel) { ResetInput(); return true; }
        if (Zoom.Captured)
        {
            // The pair owns the gesture until the last finger lifts. Do not let
            // either pointer turn into a click or a virtual button after a lift.
            if (action is MotionEventActions.PointerUp or MotionEventActions.PointerDown) _pairIntact = false;
            if (_pairIntact && action == MotionEventActions.Move && e.PointerCount == 2) Zoom.Move(Span(e));
            if (action == MotionEventActions.Up) Zoom.End();
            return true;
        }
        if (Zoom.Pending)
        {
            if (action == MotionEventActions.PointerDown && e.PointerCount == 2 &&
                _layout.HitTest(e.GetX(e.ActionIndex), e.GetY(e.ActionIndex), Width, Height) < 0 &&
                Zoom.Capture(Span(e), Height * .05))
            {
                RemoveCallbacks(_flushTap);
                _pairIntact = true;
                _input.End(_input.MouseId);
                return true;
            }
            if (action == MotionEventActions.Move &&
                Math.Abs(e.GetX() - Zoom.X) + Math.Abs(e.GetY() - Zoom.Y) < Height * .02f) return true;
            RemoveCallbacks(_flushTap);
            FlushTap();
        }
        if (action == MotionEventActions.Move)
        {
            bool changed = false;
            for (var i = 0; i < e.PointerCount; i++)
            {
                var pointer = e.GetPointerId(i);
                if (pointer == _input.MouseId) SendMouse(e.GetX(i), e.GetY(i), action);
                else changed |= _input.Move(pointer, e.GetX(i), e.GetY(i), Width, Height);
            }
            if (changed) PushKeys();
            return true;
        }
        var index = e.ActionIndex;
        var id = e.GetPointerId(index);
        var x = e.GetX(index);
        var y = e.GetY(index);
        if (action is MotionEventActions.Down or MotionEventActions.PointerDown)
        {
            _input.Begin(id, x, y, Width, Height, !_hidden);
            if (_input.MouseId == id && action == MotionEventActions.Down && !_hidden && Zoom.Defer(x, y, Height))
                PostDelayed(_flushTap, 100);
            else if (_input.MouseId == id) SendMouse(x, y, action);
            else if (_input.OwnsKey(id)) PushKeys();
        }
        else if (action is MotionEventActions.Up or MotionEventActions.PointerUp)
        {
            var wasKey = _input.OwnsKey(id);
            if (_input.MouseId == id) SendMouse(x, y, action);
            _input.End(id);
            if (wasKey) PushKeys();
        }
        return true;
    }

    private static double Span(MotionEvent e)
    {
        var dx = e.GetX(0) - e.GetX(1);
        var dy = e.GetY(0) - e.GetY(1);
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private void FlushTap()
    {
        if (!Zoom.Pending) return;
        if (Zoom.Flush()) SendMouse(Zoom.X, Zoom.Y, MotionEventActions.Down);
        else _input.End(_input.MouseId);
    }

    private void SendMouse(float x, float y, MotionEventActions action)
    {
        var buffer = _game.GraphicsDevice?.PresentationParameters;
        if (buffer is { BackBufferWidth: > 0, BackBufferHeight: > 0 })
        {
            x = Math.Clamp(x * buffer.BackBufferWidth / Width, 0, buffer.BackBufferWidth - 1);
            y = Math.Clamp(y * buffer.BackBufferHeight / Height, 0, buffer.BackBufferHeight - 1);
        }

        var nowMs = global::Android.OS.SystemClock.UptimeMillis();
        PcTouchMouseAction[] actions;
        if (action == MotionEventActions.Move)
        {
            actions = _menuScroll.Move(x, y, nowMs);
            if (!_menuScroll.HasPendingHold) RemoveCallbacks(_flushHold);
        }
        else if (action is MotionEventActions.Down or MotionEventActions.PointerDown)
        {
            RemoveCallbacks(_flushHold);
            actions = _menuScroll.Begin(x, y, nowMs, PcMenuScrollState.Current);
            if (_menuScroll.HasPendingHold) PostDelayed(_flushHold, 190);
        }
        else
        {
            RemoveCallbacks(_flushHold);
            actions = _menuScroll.End(x, y, nowMs, canceled: action == MotionEventActions.Cancel);
        }

        DispatchMouseActions(actions);
    }

    private void FlushPendingHold()
    {
        if (!_menuScroll.HasPendingHold) return;
        DispatchMouseActions(_menuScroll.Tick(global::Android.OS.SystemClock.UptimeMillis()));
    }

    private static void DispatchMouseActions(PcTouchMouseAction[] actions)
    {
        foreach (var act in actions)
        {
            switch (act.Kind)
            {
                case PcTouchMouseActionKind.Press:
                    SvlPcAndroidMouseBridge.OnTouch((float)act.X, (float)act.Y, down: true);
                    break;
                case PcTouchMouseActionKind.Move:
                    SvlPcAndroidMouseBridge.OnMove((float)act.X, (float)act.Y);
                    break;
                case PcTouchMouseActionKind.Release:
                    SvlPcAndroidMouseBridge.OnTouch((float)act.X, (float)act.Y, down: false);
                    break;
                case PcTouchMouseActionKind.Tap:
                    SvlPcAndroidMouseBridge.OnTap((float)act.X, (float)act.Y);
                    break;
                case PcTouchMouseActionKind.ScrollWheel:
                    SvlPcAndroidMouseBridge.AddScrollWheel(act.WheelDelta);
                    break;
                case PcTouchMouseActionKind.Cancel:
                    SvlPcAndroidMouseBridge.OnTouch(0, 0, down: false, canceled: true);
                    break;
            }
        }
    }

    public void ResetInput()
    {
        RemoveCallbacks(_flushTap);
        Zoom.End(cancel: true);
        RemoveCallbacks(_flushHold);
        _menuScroll.Reset();
        _input.Reset();
        SvlPcAndroidKeyboardBridge.Reset();
        SvlPcAndroidMouseBridge.Reset();
        Invalidate();
    }
}
