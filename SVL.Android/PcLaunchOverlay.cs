using Stopwatch = System.Diagnostics.Stopwatch;
using global::Android.App;
using global::Android.Content.Res;
using global::Android.Graphics;
using global::Android.Graphics.Drawables;
using global::Android.Views;
using global::Android.Widget;

namespace SVL.Android;

/// <summary>主题化启动遮罩。只显示真实阶段，不用时间推算百分比。</summary>
internal sealed class PcLaunchOverlay : LinearLayout
{
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private readonly Queue<string> _lines = new();
    private readonly TextView _stage, _timer, _steps, _hint;
    private readonly TextView? _log;
    private readonly ProgressBar _progress;
    private readonly ProgressBar? _spinner;
    private readonly Activity _activity;
    private readonly MobileLaunchTheme _theme;
    private readonly PcLaunchDiagnostics _diagnostics;
    private global::Android.Animation.ObjectAnimator? _progressAnimator;
    private bool _closed;
    private string _lastStage = "正在准备游戏";
    private int _phase;
    private long _phaseStarted;

    private int Dp(int value) => (int)(value * Resources!.DisplayMetrics!.Density);

    public PcLaunchOverlay(Activity activity, bool smapi, bool debug) : base(activity)
    {
        _activity = activity;
        _diagnostics = new PcLaunchDiagnostics(activity.CacheDir!.AbsolutePath);
        _theme = MobileLaunchTheme.Read(activity, activity.Intent);
        Orientation = global::Android.Widget.Orientation.Vertical;
        SetGravity(GravityFlags.Center);
        Clickable = true;
        Background = new GradientDrawable(GradientDrawable.Orientation.TlBr,
            [_theme.Background, _theme.Surface]);
        SetPadding(Dp(24), Dp(8), Dp(24), Dp(8));

        var card = new LinearLayout(activity) { Orientation = global::Android.Widget.Orientation.Vertical };
        card.SetGravity(GravityFlags.Center);
        card.SetPadding(Dp(24), Dp(14), Dp(24), Dp(12));
        card.Elevation = Dp(8);
        var shape = new GradientDrawable();
        shape.SetColor(_theme.Surface);
        shape.SetCornerRadius(Dp(20));
        shape.SetStroke(Dp(1), new Color(_theme.Border));
        card.Background = shape;
        var available = Resources!.DisplayMetrics!.WidthPixels - Dp(48);
        AddView(card, Math.Min(Dp(540), Math.Max(Dp(240), available)), -2);

        TextView Label(string value, int size, int color)
        {
            var view = new TextView(activity) { Text = value, TextSize = size, Gravity = GravityFlags.Center };
            view.SetTextColor(new Color(color));
            card.AddView(view, -1, -2);
            return view;
        }
        Label("S V L  /  GAME HOST", 12, _theme.Accent);
        Label(smapi ? "Stardew Valley · SMAPI" : "Stardew Valley · 原版", 22, _theme.Text);
        _steps = Label("", 12, _theme.Muted);
        _steps.SetPadding(0, Dp(8), 0, Dp(4));
        _progress = new ProgressBar(activity, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal)
        {
            Indeterminate = false,
            Max = 400,
            Progress = 0,
            IndeterminateTintList = ColorStateList.ValueOf(new Color(_theme.Accent)),
            ProgressTintList = ColorStateList.ValueOf(new Color(_theme.Accent))
        };
        _progress.ProgressBackgroundTintList = ColorStateList.ValueOf(new Color(_theme.Border));
        card.AddView(_progress, -1, Dp(8));
        if (_theme.Animations)
        {
            _spinner = new ProgressBar(activity, null, global::Android.Resource.Attribute.ProgressBarStyleSmall)
            {
                Indeterminate = true,
                IndeterminateTintList = ColorStateList.ValueOf(new Color(_theme.Accent))
            };
            var spinnerLayout = new LinearLayout.LayoutParams(Dp(24), Dp(24)) { TopMargin = Dp(6) };
            card.AddView(_spinner, spinnerLayout);
        }
        _stage = Label("正在准备游戏", 16, _theme.Text);
        _stage.SetPadding(0, Dp(8), 0, 0);
        _stage.SetMaxLines(3);
        _timer = Label("", 12, _theme.Muted);
        _hint = Label("正在读取游戏资源，请稍候", 12, _theme.Muted);
        var back = new Button(activity) { Text = "取消启动 / 返回启动器" };
        back.SetAllCaps(false);
        back.SetTextColor(new Color(_theme.Text));
        back.SetMinHeight(Dp(48));
        var buttonShape = new GradientDrawable();
        buttonShape.SetColor(_theme.Surface);
        buttonShape.SetStroke(Dp(1), new Color(_theme.Border));
        buttonShape.SetCornerRadius(Dp(12));
        back.Background = buttonShape;
        if (_theme.Animations)
        {
            back.Touch += (_, e) =>
            {
                var action = e.Event?.ActionMasked;
                if (action == MotionEventActions.Down)
                    back.Animate()?.ScaleX(0.97f)?.ScaleY(0.97f)?.SetDuration(90)?.Start();
                else if (action is MotionEventActions.Up or MotionEventActions.Cancel)
                    back.Animate()?.ScaleX(1f)?.ScaleY(1f)?.SetDuration(120)?.Start();
                e.Handled = false;
            };
        }
        back.Click += (_, _) => _activity.Finish();
        var backLayout = new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(12) };
        card.AddView(back, backLayout);
        if (debug)
        {
            _log = Label("", 11, _theme.Muted);
            _log.Gravity = GravityFlags.Start;
            _log.SetLines(3);
        }
        UpdatePhase();
        if (_theme.Animations)
        {
            card.Alpha = 0f;
            card.ScaleX = 0.94f;
            card.ScaleY = 0.94f;
            card.TranslationY = Dp(14);
            card.Animate()?.Alpha(1f)?.ScaleX(1f)?.ScaleY(1f)?.TranslationY(0f)
                ?.SetDuration(280)
                ?.SetInterpolator(new global::Android.Views.Animations.DecelerateInterpolator())
                ?.Start();
        }
        Tick();
    }

    private void UpdatePhase()
    {
        string[] labels = ["资源检查", "运行环境", "游戏初始化", "首帧"];
        _steps.Text = string.Join("   ·   ", labels.Select((label, i) =>
            (i < _phase ? "✓ " : i == _phase ? "● " : "○ ") + label));
        var targetProgress = _phase * 100;
        if (_theme.Animations && _progress.Progress != targetProgress)
        {
            _progressAnimator?.Cancel();
            _progressAnimator?.Dispose();
            _progressAnimator = global::Android.Animation.ObjectAnimator.OfInt(
                _progress, "progress", _progress.Progress, targetProgress);
            if (_progressAnimator is not null)
            {
                _progressAnimator.SetDuration(380);
                _progressAnimator.SetInterpolator(new global::Android.Views.Animations.DecelerateInterpolator());
                _progressAnimator.Start();
            }
            else
            {
                _progress.Progress = targetProgress;
            }
        }
        else
        {
            _progress.Progress = targetProgress;
        }
    }

    private void Tick()
    {
        if (_closed || _activity.IsDestroyed || _activity.IsFinishing) return;
        _diagnostics.Pulse();
        var seconds = _elapsed.ElapsedMilliseconds;
        _timer.Text = $"总耗时 {seconds / 1000d:0} 秒 · 当前阶段 {(seconds - _phaseStarted) / 1000d:0} 秒";
        if (seconds - _phaseStarted >= 15000)
            _hint.Text = "当前阶段耗时较长。可返回启动器，避免重复启动。";
        PostDelayed(Tick, 500);
    }

    public void SetForeground(bool foreground) => _diagnostics.SetForeground(foreground);
    public void StopMonitoring() => _diagnostics.Dispose();

    public void Report(string message)
    {
        _diagnostics.Record(message);
        global::Android.Util.Log.Info("SVL.PcHost", message);
        _activity.RunOnUiThread(() =>
        {
            if (_closed || _activity.IsDestroyed || _activity.IsFinishing) return;
            var next = message.Contains("首帧") ? 3 :
                message.Contains("初始化游戏") || message.Contains("虚拟按键") ? 2 :
                message.Contains("兼容") || message.Contains("SMAPI") || message.Contains("程序集") ? 1 : _phase;
            if (next > _phase)
            {
                _phase = next;
                _phaseStarted = _elapsed.ElapsedMilliseconds;
                _hint.Text = "正在执行当前阶段";
                UpdatePhase();
            }
            var changed = !string.Equals(_lastStage, message, StringComparison.Ordinal);
            _lastStage = message;
            _stage.Text = message;
            if (changed && _theme.Animations)
            {
                _stage.Animate()?.Cancel();
                _stage.Alpha = 0.35f;
                _stage.TranslationY = Dp(4);
                _stage.Animate()?.Alpha(1f)?.TranslationY(0f)?.SetDuration(180)?.Start();
            }
            if (_log is null) return;
            _lines.Enqueue($"[{_elapsed.Elapsed.TotalSeconds,5:0.0}s]  {message}");
            if (_lines.Count > 3) _lines.Dequeue();
            _log.Text = string.Join("\n", _lines);
        });
    }

    public void Fail(Exception exception)
    {
        if (_closed || _activity.IsFinishing || _activity.IsDestroyed) return;
        _closed = true;
        _progressAnimator?.Cancel();
        _progressAnimator?.Dispose();
        _progressAnimator = null;
        _diagnostics.Record("启动失败");
        StopMonitoring();
        _progress.Visibility = ViewStates.Gone;
        if (_spinner is not null) _spinner.Visibility = ViewStates.Gone;
        _timer.Text = $"失败阶段：{_lastStage} · {_elapsed.Elapsed.TotalSeconds:0.0} 秒";
        _hint.Text = "返回启动器后可重新尝试";
        _stage.SetMaxLines(4);
        _stage.Text = "启动失败：" + SVL.Core.Platform.Services.PcLaunchFailure.Describe(exception);
    }

    public void Complete() => _activity.RunOnUiThread(() =>
    {
        if (_closed || _activity.IsDestroyed || _activity.IsFinishing) return;
        _closed = true;
        _progressAnimator?.Cancel();
        _progressAnimator?.Dispose();
        _progressAnimator = null;
        _diagnostics.Record("首帧就绪");
        StopMonitoring();
        _progress.Indeterminate = false;
        _progress.Progress = 400;
        if (_spinner is not null) _spinner.Visibility = ViewStates.Gone;
        _hint.Text = "游戏已就绪";
        if (_theme.Animations)
        {
            Animate()?.Alpha(0f)?.ScaleX(1.03f)?.ScaleY(1.03f)
                ?.SetDuration(260)
                ?.SetInterpolator(new global::Android.Views.Animations.DecelerateInterpolator())
                ?.Start();
            PostDelayed(() => (Parent as ViewGroup)?.RemoveView(this), 280);
        }
        else (Parent as ViewGroup)?.RemoveView(this);
    });

    protected override void OnDetachedFromWindow()
    {
        _progressAnimator?.Cancel();
        _progressAnimator?.Dispose();
        _progressAnimator = null;
        base.OnDetachedFromWindow();
    }
}
