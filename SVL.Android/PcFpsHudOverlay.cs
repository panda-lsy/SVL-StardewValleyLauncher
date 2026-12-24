using global::Android.App;
using global::Android.Graphics;
using global::Android.Graphics.Drawables;
using global::Android.Views;
using global::Android.Widget;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>
/// Minecraft Sodium Extra 风格的游戏内帧率浮窗：完全触摸穿透，仅在开启时以 2 Hz 刷新。
/// </summary>
internal sealed class PcFpsHudOverlay : FrameLayout
{
    private readonly Microsoft.Xna.Framework.Game _game;
    private readonly PcFpsTracker _tracker;
    private readonly PcTouchOverlay _controls;
    private readonly LinearLayout _pill;
    private readonly TextView _fpsLine;
    private readonly TextView _detailLine;
    private readonly PcUiTick _tick;

    private PcDisplayOptions _options;
    private bool _disposed;
    private bool _tickScheduled;

    private int Dp(int value) => (int)(value * Resources!.DisplayMetrics!.Density);

    public PcFpsHudOverlay(
        Activity activity,
        Microsoft.Xna.Framework.Game game,
        PcFpsTracker tracker,
        PcDisplayOptions options,
        PcTouchOverlay controls)
        : base(activity)
    {
        _game = game;
        _tracker = tracker;
        _options = options;
        _controls = controls;
        _tick = new PcUiTick(RefreshAndReschedule);

        Elevation = Dp(14);
        Clickable = false;
        Focusable = false;
        SetClipChildren(false);
        SetClipToPadding(false);

        _pill = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        var bg = new GradientDrawable();
        bg.SetColor(Color.Argb(172, 12, 18, 24));
        bg.SetCornerRadius(Dp(8));
        bg.SetStroke(Dp(1), Color.Argb(75, 255, 255, 255));
        _pill.Background = bg;
        _pill.SetPadding(Dp(9), Dp(4), Dp(9), Dp(4));
        _pill.Clickable = false;
        _pill.Focusable = false;

        _fpsLine = new TextView(activity)
        {
            Text = "-- FPS",
            TextSize = 11f,
            Typeface = Typeface.Create(Typeface.Monospace, TypefaceStyle.Bold),
            Clickable = false,
            Focusable = false
        };
        _fpsLine.SetTextColor(Color.Rgb(74, 222, 128));
        _pill.AddView(_fpsLine, new LinearLayout.LayoutParams(-2, -2));

        _detailLine = new TextView(activity)
        {
            TextSize = 9.5f,
            Typeface = Typeface.Monospace,
            Clickable = false,
            Focusable = false
        };
        _detailLine.SetTextColor(Color.Argb(205, 200, 214, 224));
        _pill.AddView(_detailLine, new LinearLayout.LayoutParams(-2, -2));

        AddView(_pill, new LayoutParams(-2, -2, GravityFlags.Top | GravityFlags.Start));
        ApplyOptions(options);
    }

    public override bool OnInterceptTouchEvent(MotionEvent? ev) => false;
    public override bool OnTouchEvent(MotionEvent? e) => false;

    public void ApplyOptions(PcDisplayOptions options)
    {
        _options = options;
        _detailLine.Visibility = options.DetailedFpsHud ? ViewStates.Visible : ViewStates.Gone;
        ApplyPosition();

        if (options.ShowFpsHud && !_disposed)
        {
            Visibility = ViewStates.Visible;
            RenderSnapshot();
            StartTick();
        }
        else
        {
            StopTick();
            Visibility = ViewStates.Gone;
        }
    }

    public void RefreshLayoutForKeyVisibility()
    {
        if (_disposed) return;
        ApplyPosition();
    }

    private void ApplyPosition()
    {
        var lp = _options.FpsHudPosition switch
        {
            PcFpsHudPosition.BottomCenter => new LayoutParams(-2, -2, GravityFlags.Bottom | GravityFlags.CenterHorizontal)
            {
                BottomMargin = Dp(10)
            },
            PcFpsHudPosition.TopRight => new LayoutParams(-2, -2, GravityFlags.Top | GravityFlags.End)
            {
                RightMargin = Dp(10),
                TopMargin = Dp(116)
            },
            PcFpsHudPosition.BottomRight => new LayoutParams(-2, -2, GravityFlags.Bottom | GravityFlags.End)
            {
                RightMargin = Dp(10),
                BottomMargin = Dp(10)
            },
            _ => new LayoutParams(-2, -2, GravityFlags.Top | GravityFlags.Start)
            {
                LeftMargin = Dp(10),
                TopMargin = _controls.IsKeysHiddenByUser ? Dp(10) : Dp(108)
            }
        };
        _pill.LayoutParameters = lp;
    }

    private void StartTick()
    {
        if (_tickScheduled || _disposed) return;
        _tickScheduled = true;
        PostDelayed(_tick, 500);
    }

    private void StopTick()
    {
        if (!_tickScheduled) return;
        _tickScheduled = false;
        RemoveCallbacks(_tick);
    }

    private void RefreshAndReschedule()
    {
        _tickScheduled = false;
        if (_disposed || !_options.ShowFpsHud || Visibility != ViewStates.Visible) return;
        RenderSnapshot();
        StartTick();
    }

    private void RenderSnapshot()
    {
        var snap = _tracker.GetSnapshot(System.Diagnostics.Stopwatch.GetTimestamp(), System.Diagnostics.Stopwatch.Frequency);
        _fpsLine.Text = PcFpsTracker.FormatSodiumCompact(snap);
        var color = snap.IsStale || snap.SampleCount == 0
            ? Color.Argb(210, 200, 214, 224)
            : PcFpsTracker.ClassifyTier(snap.CurrentFps, _options.MaxFps) switch
            {
                PcFpsTier.Good => Color.Rgb(74, 222, 128),
                PcFpsTier.Fair => Color.Rgb(251, 191, 36),
                _ => Color.Rgb(248, 113, 113)
            };
        _fpsLine.SetTextColor(color);

        if (_options.DetailedFpsHud)
        {
            var pp = _game.GraphicsDevice?.PresentationParameters;
            var w = pp is { BackBufferWidth: > 0 } ? pp.BackBufferWidth : SvlPcGraphicsApiCompat.PhysicalSize.Width;
            var h = pp is { BackBufferHeight: > 0 } ? pp.BackBufferHeight : SvlPcGraphicsApiCompat.PhysicalSize.Height;
            _detailLine.Text = PcFpsTracker.FormatDetailLine(
                w, h, SvlPcGraphicsApiCompat.EffectiveScalePercent, GC.GetTotalMemory(false));
        }
    }

    public void DisposeOverlay()
    {
        if (_disposed) return;
        _disposed = true;
        StopTick();
        _tick.Dispose();
    }
}
