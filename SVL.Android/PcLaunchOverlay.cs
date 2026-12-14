using Stopwatch = System.Diagnostics.Stopwatch;
using global::Android.App;
using global::Android.Graphics;
using global::Android.Views;
using global::Android.Widget;

namespace SVL.Android;

/// <summary>仅在准备游戏时遮住底下的 Surface 和虚拟按键；不估算虚假的进度。</summary>
internal sealed class PcLaunchOverlay : LinearLayout
{
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private readonly Queue<string> _lines = new();
    private readonly TextView _stage;
    private readonly TextView? _log;
    private readonly ProgressBar _progress;
    private readonly Activity _activity;
    private bool _closed;

    public PcLaunchOverlay(Activity activity, bool smapi, bool debug) : base(activity)
    {
        _activity = activity;
        Orientation = Orientation.Vertical;
        SetGravity(GravityFlags.Center);
        Clickable = true;
        SetBackgroundColor(Color.Rgb(18, 29, 48));
        int Dp(int value) => (int)(value * Resources!.DisplayMetrics!.Density);
        SetPadding(Dp(24), Dp(8), Dp(24), Dp(8));
        TextView Label(int size, Color color)
        {
            var view = new TextView(activity) { TextSize = size, Gravity = GravityFlags.Center };
            view.SetTextColor(color);
            AddView(view);
            return view;
        }
        Label(19, Color.White).Text = smapi ? "Stardew Valley  ·  SMAPI" : "Stardew Valley  ·  原版";
        _progress = new ProgressBar(activity) { Indeterminate = true };
        AddView(_progress, Dp(46), Dp(46));
        _stage = Label(15, Color.Rgb(255, 207, 125));
        if (debug)
        {
            _log = Label(12, Color.Rgb(176, 201, 232));
            _log.Gravity = GravityFlags.Start;
            _log.SetLines(5);
            _log.SetPadding(0, Dp(8), 0, 0);
            _log.SetWidth(Dp(420));
        }
    }

    public void Report(string message)
    {
        global::Android.Util.Log.Info("SVL.PcHost", message);
        _activity.RunOnUiThread(() =>
        {
            if (_closed || _activity.IsDestroyed || _activity.IsFinishing) return;
            _stage.Text = message;
            if (_log is null) return;
            _lines.Enqueue($"[{_elapsed.Elapsed.TotalSeconds,5:0.0}s]  {message}");
            if (_lines.Count > 5) _lines.Dequeue();
            _log.Text = string.Join("\n", _lines);
        });
    }

    public void Fail(Exception exception)
    {
        _closed = true;
        _progress.Visibility = ViewStates.Gone;
        _stage.SetMaxLines(4);
        _stage.Text = "启动失败：" + exception.GetBaseException().Message;
        var back = new Button(_activity) { Text = "返回启动器" };
        back.Click += (_, _) => _activity.Finish();
        AddView(back);
    }

    public void Complete() => PostDelayed(() =>
    {
        if (_closed || _activity.IsDestroyed || _activity.IsFinishing) return;
        _closed = true;
        (Parent as ViewGroup)?.RemoveView(this);
    }, 160);
}
