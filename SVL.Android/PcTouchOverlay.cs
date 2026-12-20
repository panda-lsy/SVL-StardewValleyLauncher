using global::Android.Content;
using global::Android.Graphics;
using global::Android.Views;
using Microsoft.Xna.Framework.Input;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>虚拟键和鼠标分开跟踪；摇杆与方向键按每根手指的位置独立更新，并支持 SVL 悬浮菜单与游戏内实时编辑。</summary>
internal sealed class PcTouchOverlay : View
{
    private readonly Microsoft.Xna.Framework.Game _game;
    private readonly string _profilePath;
    private PcTouchProfiles _profiles;
    private PcTouchLayout _layout;
    private Keys[] _keys = [];
    private PcTouchInput _input;
    private readonly Paint _paint = new(PaintFlags.AntiAlias) { TextAlign = Paint.Align.Center };
    private readonly Paint _bitmapPaint = new(PaintFlags.AntiAlias | PaintFlags.FilterBitmap);
    private readonly PcMenuScrollPolicy _menuScroll = new();
    private readonly Bitmap? _svlIcon;
    private readonly RectF _iconDest = new();
    private readonly global::Android.Graphics.Path _iconClipPath = new();
    private readonly Action _flushHold;
    private readonly Action _flushTap;
    private bool _pairIntact;
    internal PcPinchZoom Zoom { get; } = new();
    private readonly HashSet<Keys> _pressed = [];
    private readonly HashSet<Keys> _buttons = [];

    private bool _hiddenByIme;
    private bool _hiddenByUser;
    private int _svlPointerId = -1;

    // 游戏内实时编辑状态
    private bool _editing;
    private PcTouchLayout? _editBackup;
    private int _selectedIndex;
    private int _dragPointerId = -1;
    private float _dragOffsetX, _dragOffsetY;

    public event Action? SvlMenuRequested;
    public event Action? EditStateChanged;

    public bool IsEditing => _editing;
    public bool IsKeysHiddenByUser => _hiddenByUser;
    public PcTouchProfiles Profiles => _profiles;
    public PcTouchLayout CurrentLayout => _layout;
    public PcTouchKey SelectedKey => _layout.Keys[Math.Clamp(_selectedIndex, 0, _layout.Keys.Length - 1)];

    public void HideKeys(bool hidden)
    {
        if (hidden == _hiddenByIme) return;
        _hiddenByIme = hidden;
        ResetInput();
    }

    public void SetUserHidden(bool hidden)
    {
        if (hidden == _hiddenByUser) return;
        _hiddenByUser = hidden;
        ResetInput();
        PostInvalidateOnAnimation();
    }

    public PcTouchOverlay(Context context, Microsoft.Xna.Framework.Game game, PcTouchProfiles profiles, string profilePath)
        : base(context)
    {
        _game = game;
        _profilePath = profilePath;
        _profiles = profiles;
        _layout = profiles.Current;
        _input = new PcTouchInput(_layout);
        _flushHold = FlushPendingHold;
        _flushTap = FlushTap;
        try
        {
            _svlIcon = BitmapFactory.DecodeResource(context.Resources, Resource.Drawable.icon);
        }
        catch
        {
            _svlIcon = null;
        }
        ApplyLayoutState(_layout);
        SetWillNotDraw(false);
    }

    private void ApplyLayoutState(PcTouchLayout layout)
    {
        _layout = layout;
        _input = new PcTouchInput(layout);
        _keys = layout.Keys.Select(k => k.IsStick || k.IsSvlMenu ? Keys.None : Enum.Parse<Keys>(k.Key)).ToArray();
        _selectedIndex = Math.Clamp(_selectedIndex, 0, Math.Max(0, layout.Keys.Length - 1));
        Alpha = _editing ? 1f : (float)layout.Opacity;
        PostInvalidateOnAnimation();
    }

    public void SwitchProfile(int index)
    {
        if (index < 0 || index >= _profiles.Profiles.Length) return;
        _profiles = _profiles with { Active = index };
        try { _profiles.Save(_profilePath); } catch { }
        ResetInput();
        ApplyLayoutState(_profiles.Current);
        EditStateChanged?.Invoke();
    }

    public void BeginEditMode()
    {
        if (_editing) return;
        ResetInput();
        _editBackup = _layout;
        _editing = true;
        _selectedIndex = 0;
        Alpha = 1f;
        PostInvalidateOnAnimation();
        EditStateChanged?.Invoke();
    }

    public bool EndEditMode(bool save, out string? error)
    {
        error = null;
        if (!_editing) return true;
        _dragPointerId = -1;
        if (save)
        {
            try
            {
                _layout.Validate();
                var nextProfiles = _profiles.Profiles.ToArray();
                nextProfiles[_profiles.Active] = _layout;
                var updated = _profiles with { Profiles = nextProfiles };
                updated.Save(_profilePath);
                _profiles = updated;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
        else if (_editBackup is not null)
        {
            _layout = _editBackup;
        }
        _editBackup = null;
        _editing = false;
        ApplyLayoutState(_layout);
        EditStateChanged?.Invoke();
        return true;
    }

    public void ResizeSelected(double delta)
    {
        if (!_editing) return;
        var keys = _layout.Keys.ToArray();
        keys[_selectedIndex] = keys[_selectedIndex].WithSize(keys[_selectedIndex].Size + delta);
        ApplyLayoutState(_layout with { Keys = keys });
        EditStateChanged?.Invoke();
    }

    public void AdjustOpacity(double delta)
    {
        if (!_editing) return;
        var next = Math.Clamp(_layout.Opacity + delta, .2, 1);
        ApplyLayoutState(_layout with { Opacity = next });
        EditStateChanged?.Invoke();
    }

    public bool AddNextKey(out string? status)
    {
        status = null;
        if (!_editing) return false;
        if (_layout.Keys.Length >= PcTouchLayout.MaxKeys)
        {
            status = "每个方案最多 24 个按键";
            return false;
        }
        var next = PcTouchLayout.Choices.FirstOrDefault(k => k != PcTouchKey.Stick && _layout.Keys.All(x => x.Key != k));
        if (string.IsNullOrEmpty(next))
        {
            status = "没有可继续添加的按键";
            return false;
        }
        var point = (from y in new[] { .5, .68, .32, .86, .14 }
                     from x in new[] { .5, .4, .6, .3, .7, .2, .8, .1, .9 }
                     where _layout.HitTest(x * 2, y, 2, 1) < 0
                     select new PcTouchKey(next, x, y, next == PcTouchKey.SvlMenu ? .10 : .14)).FirstOrDefault()
            ?? new PcTouchKey(next, .5, .5, next == PcTouchKey.SvlMenu ? .10 : .14);
        _selectedIndex = _layout.Keys.Length;
        ApplyLayoutState(_layout with { Keys = [.. _layout.Keys, point] });
        EditStateChanged?.Invoke();
        return true;
    }

    public bool RemoveSelectedKey(out string? status)
    {
        status = null;
        if (!_editing) return false;
        if (_layout.Keys.Length <= 1)
        {
            status = "至少保留一个按键";
            return false;
        }
        if (SelectedKey.IsSvlMenu)
        {
            status = "建议保留 SVL 键以便随时打开菜单";
            return false;
        }
        var remaining = _layout.Keys.Where((_, i) => i != _selectedIndex).ToArray();
        _selectedIndex = Math.Clamp(_selectedIndex, 0, remaining.Length - 1);
        ApplyLayoutState(_layout with { Keys = remaining });
        EditStateChanged?.Invoke();
        return true;
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (_hiddenByIme) return;
        if (_editing)
        {
            canvas.DrawColor(Color.Argb(64, 0, 0, 0));
        }

        for (int i = 0; i < _keys.Length; i++)
        {
            var key = _layout.Keys[i];
            if (_hiddenByUser && !_editing && !key.IsSvlMenu) continue;

            var box = key.Resolve(Width, Height);
            var x = (float)box.Left;
            var y = (float)box.Top;
            var side = (float)box.Size;
            var radius = side * .25f;
            var isSelected = _editing && i == _selectedIndex;
            var isHeld = !_editing && (_input.Held(i) || (key.IsSvlMenu && _svlPointerId >= 0));

            _paint.Alpha = _editing ? (int)(Math.Clamp(_layout.Opacity, .45, 1) * 255) : 255;
            if (isSelected) _paint.Alpha = 255;

            if (key.IsSvlMenu)
            {
                var cx = x + side / 2;
                var cy = y + side / 2;
                _paint.Color = isSelected ? Color.Rgb(27, 157, 139) : isHeld ? Color.Rgb(27, 157, 139) : Color.Argb(220, 20, 34, 46);
                _paint.SetStyle(Paint.Style.Fill);
                canvas.DrawCircle(cx, cy, side / 2, _paint);
                if (_svlIcon is not null && !_svlIcon.IsRecycled)
                {
                    var clipInset = Math.Max(1.5f, side / 32f);
                    var clipRadius = Math.Max(1f, side / 2 - clipInset);
                    _iconClipPath.Reset();
                    _iconClipPath.AddCircle(cx, cy, clipRadius, global::Android.Graphics.Path.Direction.Cw!);
                    var save = canvas.Save();
                    canvas.ClipPath(_iconClipPath);
                    _iconDest.Set(cx - clipRadius, cy - clipRadius, cx + clipRadius, cy + clipRadius);
                    _bitmapPaint.Alpha = _editing && !isSelected ? (int)(Math.Clamp(_layout.Opacity, .55, 1) * 255) : 255;
                    canvas.DrawBitmap(_svlIcon, null, _iconDest, _bitmapPaint);
                    canvas.RestoreToCount(save);
                }
                else
                {
                    _paint.Color = Color.White;
                    _paint.TextSize = side * 0.30f;
                    canvas.DrawText("SVL", cx, y + (side - _paint.Ascent() - _paint.Descent()) / 2, _paint);
                }
                _paint.Color = isSelected ? Color.Gold : Color.Rgb(27, 157, 139);
                _paint.StrokeWidth = Math.Max(2.5f, side / 32f);
                _paint.SetStyle(Paint.Style.Stroke);
                canvas.DrawCircle(cx, cy, side / 2 - _paint.StrokeWidth / 2, _paint);
                continue;
            }

            _paint.Color = isSelected || isHeld ? Color.Rgb(27, 157, 139) : Color.Rgb(30, 47, 65);
            _paint.SetStyle(Paint.Style.Fill);
            if (key.IsStick)
            {
                var cx = x + side / 2;
                var cy = y + side / 2;
                canvas.DrawCircle(cx, cy, side / 2, _paint);
                _paint.Color = isSelected ? Color.Gold : Color.White;
                _paint.StrokeWidth = Math.Max(2f, side / (isSelected ? 48f : 92f));
                _paint.SetStyle(Paint.Style.Stroke);
                canvas.DrawCircle(cx, cy, side / 2, _paint);
                _paint.SetStyle(Paint.Style.Fill);
                _paint.Color = Color.White;
                canvas.DrawCircle(cx + (float)_input.Stick.X * side * .31f,
                    cy + (float)_input.Stick.Y * side * .31f, side * .17f, _paint);
                continue;
            }

            canvas.DrawRoundRect(x, y, x + side, y + side, radius, radius, _paint);
            _paint.Color = isSelected ? Color.Gold : Color.White;
            _paint.StrokeWidth = Math.Max(2f, side / (isSelected ? 28f : 44f));
            _paint.SetStyle(Paint.Style.Stroke);
            canvas.DrawRoundRect(x, y, x + side, y + side, radius, radius, _paint);
            _paint.SetStyle(Paint.Style.Fill);
            _paint.Color = Color.White;
            _paint.TextSize = side * .43f;
            var label = key.Label;
            _paint.TextSize *= Math.Min(1, side * .8f / Math.Max(1, _paint.MeasureText(label)));
            canvas.DrawText(label, x + side / 2, y + (side - _paint.Ascent() - _paint.Descent()) / 2, _paint);
        }

        if (Zoom.Captured)
        {
            var cx = Width * .5f;
            var cy = Height * .12f;
            var size = Height * .046f;
            _paint.SetStyle(Paint.Style.Fill);
            _paint.Color = Color.Argb(235, 16, 26, 34);
            canvas.DrawRoundRect(cx - 3 * size, cy - size, cx + 3 * size, cy + size, size, size, _paint);
            _paint.Color = Color.White;
            _paint.TextSize = size;
            canvas.DrawText($"缩放 {MathF.Round(Zoom.PreviewZoom * 100)}%", cx,
                cy - (_paint.Ascent() + _paint.Descent()) / 2, _paint);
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
        if (_editing) return HandleEditTouch(e);

        var action = e.ActionMasked;
        if (action == MotionEventActions.Cancel) { ResetInput(); return true; }

        // A captured pair owns the stream through the last Up, including a third
        // finger on the floating menu. Never reinterpret the remaining finger.
        if (Zoom.Captured)
        {
            if (_pairIntact && e.PointerCount == 2 && action is MotionEventActions.Move or MotionEventActions.PointerUp)
                Zoom.Move(Span(e));
            if (action is MotionEventActions.PointerUp or MotionEventActions.PointerDown) _pairIntact = false;
            if (action == MotionEventActions.Up) Zoom.End();
            PostInvalidateOnAnimation();
            return true;
        }

        // 先检测 SVL 悬浮键，确保在任何模式下（包括隐藏普通按键）都能唤出菜单
        var activeIndex = e.ActionIndex;
        var activeId = e.GetPointerId(activeIndex);
        if (!_hiddenByIme && action is MotionEventActions.Down or MotionEventActions.PointerDown)
        {
            var hit = _layout.HitTest(e.GetX(activeIndex), e.GetY(activeIndex), Width, Height);
            if (hit >= 0 && _layout.Keys[hit].IsSvlMenu)
            {
                _svlPointerId = activeId;
                PostInvalidateOnAnimation();
                return true;
            }
        }
        if (activeId == _svlPointerId)
        {
            if (action is MotionEventActions.Up or MotionEventActions.PointerUp)
            {
                var hit = _layout.HitTest(e.GetX(activeIndex), e.GetY(activeIndex), Width, Height);
                _svlPointerId = -1;
                PostInvalidateOnAnimation();
                if (hit >= 0 && _layout.Keys[hit].IsSvlMenu)
                    SvlMenuRequested?.Invoke();
            }
            return true;
        }

        if (Zoom.Pending)
        {
            if (action == MotionEventActions.PointerDown && e.PointerCount == 2 &&
                (!ShowGameKeys() || _layout.HitTest(e.GetX(e.ActionIndex), e.GetY(e.ActionIndex), Width, Height) < 0) &&
                Zoom.Capture(Span(e), Height * .05))
            {
                RemoveCallbacks(_flushTap);
                _pairIntact = true;
                _input.End(_input.MouseId);
                PostInvalidateOnAnimation();
                return true;
            }
            // Drifting before the second finger lands must not trigger a tool.
            if (action == MotionEventActions.Move) return true;
            RemoveCallbacks(_flushTap);
            FlushTap();
        }
        if (action == MotionEventActions.Move)
        {
            bool changed = false;
            for (var i = 0; i < e.PointerCount; i++)
            {
                var pointer = e.GetPointerId(i);
                if (pointer == _svlPointerId) continue;
                if (pointer == _input.MouseId) SendMouse(e.GetX(i), e.GetY(i), action);
                else changed |= _input.Move(pointer, e.GetX(i), e.GetY(i), Width, Height);
            }
            if (changed) PushKeys();
            return true;
        }
        var x = e.GetX(activeIndex);
        var y = e.GetY(activeIndex);
        if (action is MotionEventActions.Down or MotionEventActions.PointerDown)
        {
            _input.Begin(activeId, x, y, Width, Height, ShowGameKeys());
            if (_input.MouseId == activeId && action == MotionEventActions.Down && !_hiddenByIme && Zoom.Defer(x, y, Height))
                PostDelayed(_flushTap, PcPinchZoom.HoldDelayMs);
            else if (_input.MouseId == activeId) SendMouse(x, y, action);
            else if (_input.OwnsKey(activeId)) PushKeys();
        }
        else if (action is MotionEventActions.Up or MotionEventActions.PointerUp)
        {
            var wasKey = _input.OwnsKey(activeId);
            if (_input.MouseId == activeId) SendMouse(x, y, action);
            _input.End(activeId);
            if (wasKey) PushKeys();
        }
        return true;
    }

    private bool HandleEditTouch(MotionEvent e)
    {
        var action = e.ActionMasked;
        var index = e.ActionIndex;
        var pointerId = e.GetPointerId(index);
        switch (action)
        {
            case MotionEventActions.Down:
            case MotionEventActions.PointerDown:
                if (_dragPointerId >= 0) return true;
                var hit = _layout.HitTest(e.GetX(index), e.GetY(index), Width, Height);
                if (hit < 0) return true;
                _selectedIndex = hit;
                var box = _layout.Keys[hit].Resolve(Width, Height);
                _dragOffsetX = e.GetX(index) - (float)(box.Left + box.Size / 2);
                _dragOffsetY = e.GetY(index) - (float)(box.Top + box.Size / 2);
                _dragPointerId = pointerId;
                PostInvalidateOnAnimation();
                EditStateChanged?.Invoke();
                return true;
            case MotionEventActions.Move:
                if (_dragPointerId < 0) return true;
                var pIndex = e.FindPointerIndex(_dragPointerId);
                if (pIndex < 0) return true;
                var cx = e.GetX(pIndex) - _dragOffsetX;
                var cy = e.GetY(pIndex) - _dragOffsetY;
                var keys = _layout.Keys.ToArray();
                keys[_selectedIndex] = keys[_selectedIndex] with
                {
                    X = Math.Clamp(cx / Width, 0, 1),
                    Y = Math.Clamp(cy / Height, 0, 1)
                };
                ApplyLayoutState(_layout with { Keys = keys });
                return true;
            case MotionEventActions.Up:
            case MotionEventActions.PointerUp:
            case MotionEventActions.Cancel:
                if (pointerId == _dragPointerId || action == MotionEventActions.Cancel)
                {
                    _dragPointerId = -1;
                    EditStateChanged?.Invoke();
                }
                return true;
            default:
                return true;
        }
    }

    private bool ShowGameKeys() => !_hiddenByIme && !_hiddenByUser;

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
        _svlPointerId = -1;
        _menuScroll.Reset();
        _input.Reset();
        SvlPcAndroidKeyboardBridge.Reset();
        SvlPcAndroidMouseBridge.Reset();
        Invalidate();
    }
}
