using global::Android.App;
using global::Android.Content;
using global::Android.Graphics;
using global::Android.Graphics.Drawables;
using global::Android.Text;
using global::Android.Text.Style;
using global::Android.Views;
using global::Android.Widget;

namespace SVL.Android;

/// <summary>
/// 最上层 SMAPI 实时日志浮窗：可拖动、可缩放、级别筛选、复制、清空、触摸穿透。
/// </summary>
internal sealed class PcSmapiLogOverlay : FrameLayout
{
    private readonly Activity _activity;
    private readonly LinearLayout _panel;
    private readonly TextView _statsText;
    private readonly TextView _filterBtn;
    private readonly TextView _passBtn;
    private readonly TextView _logText;
    private readonly ScrollView _scrollView;
    private readonly View _resizeHandle;
    private readonly TextView _passPill;

    private int _minLevel; // 0=全部, 2=Info+, 3=警错
    private long _lastVersion = -1;
    private bool _passThrough;
    private bool _isOpen;
    private bool _disposed;
    private float _dragStartRawX, _dragStartRawY, _panelStartX, _panelStartY;
    private float _resizeStartRawX, _resizeStartRawY;
    private int _resizeStartW, _resizeStartH;
    private int _panelWidth, _panelHeight;
    private string _renderedPlainText = string.Empty;

    private int Dp(int value) => (int)(value * Resources!.DisplayMetrics!.Density);

    public bool IsOpen => _isOpen;

    public PcSmapiLogOverlay(Activity activity) : base(activity)
    {
        _activity = activity;
        Visibility = ViewStates.Gone;
        Elevation = Dp(28);
        SetClipChildren(false);
        SetClipToPadding(false);

        var metrics = Resources!.DisplayMetrics!;
        _panelWidth = Math.Clamp((int)(metrics.WidthPixels * 0.56f), Dp(340), Dp(680));
        _panelHeight = Math.Clamp((int)(metrics.HeightPixels * 0.58f), Dp(200), Dp(460));

        _panel = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        var panelBg = new GradientDrawable();
        panelBg.SetColor(Color.Argb(212, 12, 20, 26));
        panelBg.SetCornerRadius(Dp(12));
        panelBg.SetStroke(Dp(1), Color.Argb(110, 255, 255, 255));
        _panel.Background = panelBg;
        _panel.Elevation = Dp(24);
        _panel.ClipToOutline = true;

        // 标题栏（支持拖动移动位置）
        var header = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetBackgroundColor(Color.Argb(230, 18, 30, 40));
        header.SetPadding(Dp(10), Dp(4), Dp(6), Dp(4));

        var title = new TextView(activity)
        {
            Text = "SMAPI 日志",
            TextSize = 12,
            Typeface = Typeface.DefaultBold
        };
        title.SetTextColor(Color.Rgb(86, 214, 196));
        header.AddView(title, new LinearLayout.LayoutParams(-2, -2));

        _statsText = new TextView(activity) { TextSize = 10 };
        _statsText.SetTextColor(Color.Argb(210, 220, 232, 240));
        _statsText.SetPadding(Dp(8), 0, Dp(6), 0);
        header.AddView(_statsText, new LinearLayout.LayoutParams(0, -2, 1f));

        _filterBtn = MakeChip(activity, "全部", Color.Argb(60, 255, 255, 255));
        _filterBtn.Click += (_, _) =>
        {
            _minLevel = _minLevel switch { 0 => 2, 2 => 3, _ => 0 };
            _filterBtn.Text = _minLevel switch { 0 => "全部", 2 => "Info+", _ => "警错" };
            _lastVersion = -1;
            RefreshLog();
        };
        header.AddView(_filterBtn, ChipLayout());

        _passBtn = MakeChip(activity, "穿透", Color.Argb(60, 255, 255, 255));
        _passBtn.Click += (_, _) => SetPassThrough(!_passThrough);
        header.AddView(_passBtn, ChipLayout());

        var copyBtn = MakeChip(activity, "复制", Color.Argb(60, 255, 255, 255));
        copyBtn.Click += (_, _) =>
        {
            try
            {
                var clipboard = activity.GetSystemService(Context.ClipboardService) as global::Android.Content.ClipboardManager;
                clipboard?.PrimaryClip = ClipData.NewPlainText("SMAPI 日志", _renderedPlainText);
                Toast.MakeText(activity, "已复制当前日志", ToastLength.Short)?.Show();
            }
            catch
            {
            }
        };
        header.AddView(copyBtn, ChipLayout());

        var clearBtn = MakeChip(activity, "清空", Color.Argb(60, 255, 255, 255));
        clearBtn.Click += (_, _) =>
        {
            PcSmapiLogBuffer.Clear();
            _lastVersion = -1;
            RefreshLog();
        };
        header.AddView(clearBtn, ChipLayout());

        var closeBtn = MakeChip(activity, "×", Color.Argb(110, 214, 72, 72));
        closeBtn.Click += (_, _) => Hide();
        header.AddView(closeBtn, ChipLayout());

        header.Touch += OnHeaderTouch;
        _panel.AddView(header, new LinearLayout.LayoutParams(-1, -2));

        // 正文区域
        var bodyFrame = new FrameLayout(activity);
        _scrollView = new ScrollView(activity) { FillViewport = true };
        _logText = new TextView(activity)
        {
            TextSize = 10.5f,
            Typeface = Typeface.Monospace
        };
        _logText.SetPadding(Dp(10), Dp(6), Dp(10), Dp(18));
        _logText.SetTextColor(Color.Rgb(230, 236, 240));
        _logText.SetLineSpacing(Dp(1), 1.05f);
        _scrollView.AddView(_logText, new ViewGroup.LayoutParams(-1, -2));
        bodyFrame.AddView(_scrollView, new LayoutParams(-1, -1));

        // 右下角缩放手柄
        _resizeHandle = new View(activity);
        var gripBg = new GradientDrawable();
        gripBg.SetColor(Color.Argb(130, 86, 214, 196));
        gripBg.SetCornerRadius(Dp(4));
        _resizeHandle.Background = gripBg;
        var gripLp = new LayoutParams(Dp(18), Dp(18), GravityFlags.Bottom | GravityFlags.End)
        {
            RightMargin = Dp(4),
            BottomMargin = Dp(4)
        };
        _resizeHandle.Touch += OnResizeTouch;
        bodyFrame.AddView(_resizeHandle, gripLp);

        _panel.AddView(bodyFrame, new LinearLayout.LayoutParams(-1, 0, 1f));

        var panelLp = new LayoutParams(_panelWidth, _panelHeight, GravityFlags.Top | GravityFlags.Start)
        {
            LeftMargin = Math.Max(Dp(12), (metrics.WidthPixels - _panelWidth) / 2),
            TopMargin = Dp(56)
        };
        AddView(_panel, panelLp);

        // 穿透模式下用于恢复交互的顶部小胶囊
        _passPill = MakeChip(activity, "日志穿透中 · 点此恢复操作", Color.Argb(215, 27, 157, 139));
        _passPill.TextSize = 11;
        _passPill.SetPadding(Dp(12), Dp(6), Dp(12), Dp(6));
        _passPill.Visibility = ViewStates.Gone;
        _passPill.Elevation = Dp(30);
        _passPill.Click += (_, _) => SetPassThrough(false);
        var pillLp = new LayoutParams(-2, -2, GravityFlags.Top | GravityFlags.CenterHorizontal)
        {
            TopMargin = Dp(10)
        };
        AddView(_passPill, pillLp);
    }

    private LinearLayout.LayoutParams ChipLayout() => new(-2, -2) { LeftMargin = Dp(4) };

    private TextView MakeChip(Context context, string text, Color bgColor)
    {
        var view = new TextView(context)
        {
            Text = text,
            TextSize = 10.5f,
            Gravity = GravityFlags.Center
        };
        view.SetTextColor(Color.White);
        view.SetPadding(Dp(8), Dp(4), Dp(8), Dp(4));
        var bg = new GradientDrawable();
        bg.SetColor(bgColor);
        bg.SetCornerRadius(Dp(6));
        view.Background = bg;
        return view;
    }

    private void OnHeaderTouch(object? sender, TouchEventArgs e)
    {
        var ev = e.Event;
        if (ev is null || _passThrough) { e.Handled = false; return; }
        switch (ev.ActionMasked)
        {
            case MotionEventActions.Down:
                _dragStartRawX = ev.RawX;
                _dragStartRawY = ev.RawY;
                _panelStartX = _panel.GetX();
                _panelStartY = _panel.GetY();
                e.Handled = true;
                break;
            case MotionEventActions.Move:
                var nextX = Math.Clamp(_panelStartX + (ev.RawX - _dragStartRawX), 0, Math.Max(0, Width - _panel.Width));
                var nextY = Math.Clamp(_panelStartY + (ev.RawY - _dragStartRawY), 0, Math.Max(0, Height - _panel.Height));
                _panel.SetX(nextX);
                _panel.SetY(nextY);
                e.Handled = true;
                break;
            default:
                e.Handled = false;
                break;
        }
    }

    private void OnResizeTouch(object? sender, TouchEventArgs e)
    {
        var ev = e.Event;
        if (ev is null || _passThrough) { e.Handled = false; return; }
        switch (ev.ActionMasked)
        {
            case MotionEventActions.Down:
                _resizeStartRawX = ev.RawX;
                _resizeStartRawY = ev.RawY;
                _resizeStartW = _panel.Width;
                _resizeStartH = _panel.Height;
                e.Handled = true;
                break;
            case MotionEventActions.Move:
                var maxW = Math.Max(Dp(280), Width - (int)_panel.GetX());
                var maxH = Math.Max(Dp(150), Height - (int)_panel.GetY());
                var lp = (LayoutParams)_panel.LayoutParameters!;
                lp.Width = Math.Clamp(_resizeStartW + (int)(ev.RawX - _resizeStartRawX), Dp(280), maxW);
                lp.Height = Math.Clamp(_resizeStartH + (int)(ev.RawY - _resizeStartRawY), Dp(150), maxH);
                _panel.LayoutParameters = lp;
                e.Handled = true;
                break;
            default:
                e.Handled = false;
                break;
        }
    }

    public void SetPassThrough(bool enabled)
    {
        _passThrough = enabled;
        _panel.Alpha = enabled ? 0.62f : 1f;
        _resizeHandle.Visibility = enabled ? ViewStates.Gone : ViewStates.Visible;
        _passPill.Visibility = enabled && _isOpen ? ViewStates.Visible : ViewStates.Gone;
        var bg = (GradientDrawable)_passBtn.Background!;
        bg.SetColor(enabled ? Color.Rgb(27, 157, 139) : Color.Argb(60, 255, 255, 255));
        _passBtn.Text = enabled ? "穿透中" : "穿透";
    }

    public void Show()
    {
        if (_disposed) return;
        _isOpen = true;
        Visibility = ViewStates.Visible;
        _passPill.Visibility = _passThrough ? ViewStates.Visible : ViewStates.Gone;
        BringToFront();
        _lastVersion = -1;
        RefreshLog();
        RemoveCallbacks(TickRefresh);
        PostDelayed(TickRefresh, 200);
    }

    public void Hide()
    {
        _isOpen = false;
        RemoveCallbacks(TickRefresh);
        Visibility = ViewStates.Gone;
    }

    public void Toggle()
    {
        if (_isOpen) Hide();
        else Show();
    }

    public override bool OnInterceptTouchEvent(MotionEvent? ev)
    {
        if (!_passThrough) return base.OnInterceptTouchEvent(ev);
        return false;
    }

    public override bool DispatchTouchEvent(MotionEvent? e)
    {
        if (!_passThrough || e is null) return base.DispatchTouchEvent(e);
        // 穿透模式下仅允许顶部恢复胶囊接收点击，其余触摸穿透给下方游戏画面
        var loc = new int[2];
        _passPill.GetLocationInWindow(loc);
        var x = e.RawX;
        var y = e.RawY;
        if (_passPill.Visibility == ViewStates.Visible &&
            x >= loc[0] && x <= loc[0] + _passPill.Width &&
            y >= loc[1] && y <= loc[1] + _passPill.Height)
        {
            return base.DispatchTouchEvent(e);
        }
        return false;
    }

    private void TickRefresh()
    {
        if (_disposed || !_isOpen || _activity.IsDestroyed || _activity.IsFinishing) return;
        RefreshLog();
        PostDelayed(TickRefresh, 250);
    }

    private void RefreshLog()
    {
        var (items, version, errors, warnings) = PcSmapiLogBuffer.Snapshot(_lastVersion);
        if (version == _lastVersion) return;
        _lastVersion = version;

        var filtered = _minLevel == 0
            ? items
            : items.Where(e => e.Level >= _minLevel).ToArray();
        _statsText.Text = $"{filtered.Length} 条 · 错 {errors} · 警 {warnings}";

        var wasAtBottom = _scrollView.ChildCount == 0 ||
            _scrollView.ScrollY + _scrollView.Height >= _logText.Height - Dp(28);

        var ssb = new SpannableStringBuilder();
        var plain = new System.Text.StringBuilder();
        foreach (var entry in filtered)
        {
            var levelTag = entry.Level switch
            {
                0 => "TRC",
                1 => "DBG",
                2 => "INF",
                3 => "WRN",
                4 => "ERR",
                5 => "ALR",
                _ => "LOG"
            };
            var color = entry.Level switch
            {
                0 => Color.Rgb(145, 160, 174),
                1 => Color.Rgb(178, 190, 200),
                2 => Color.Rgb(234, 240, 244),
                3 => Color.Rgb(255, 210, 96),
                >= 4 => Color.Rgb(255, 118, 118),
                _ => Color.Rgb(234, 240, 244)
            };
            var line = $"[{entry.Time:HH:mm:ss} {levelTag} {entry.Source}] {entry.Message}\n";
            var start = ssb.Length();
            ssb.Append(line);
            ssb.SetSpan(new ForegroundColorSpan(color), start, ssb.Length(), SpanTypes.ExclusiveExclusive);
            plain.Append(line);
        }

        if (filtered.Length == 0)
        {
            ssb.Append("暂无匹配的日志记录。\n");
        }

        _renderedPlainText = plain.ToString();
        _logText.SetText(ssb, TextView.BufferType.Spannable);
        if (wasAtBottom)
        {
            _scrollView.Post(() => _scrollView.FullScroll(FocusSearchDirection.Down));
        }
    }

    public void DisposeOverlay()
    {
        _disposed = true;
        RemoveCallbacks(TickRefresh);
    }
}
