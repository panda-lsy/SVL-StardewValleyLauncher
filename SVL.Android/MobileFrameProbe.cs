using global::Android.Views;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>Short, touch-triggered UI vsync callback sample, not actual GPU-presented FPS.</summary>
internal sealed class MobileFrameProbe : Java.Lang.Object, Choreographer.IFrameCallback
{
    private readonly string _path;
    private readonly List<double> _intervals = new(300);
    private long _first, _last, _startedAt;
    private double _firstCallbackMs;
    private double _budget = 1000d / 60;
    private bool _active;

    public MobileFrameProbe(string cache) => _path = Path.Combine(cache, "launcher-frame-pacing.txt");

    public void Start(double refreshRate)
    {
        if (_active) return;
        _budget = 1000d / (refreshRate > 0 ? refreshRate : 60);
        _first = _last = 0;
        _firstCallbackMs = 0;
        _startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        _intervals.Clear();
        _active = true;
        Choreographer.Instance?.PostFrameCallback(this);
    }

    public void DoFrame(long frameTimeNanos)
    {
        if (!_active) return;
        if (_first == 0)
        {
            _first = frameTimeNanos;
            _firstCallbackMs = System.Diagnostics.Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds;
        }
        if (_last != 0) _intervals.Add((frameTimeNanos - _last) / 1_000_000d);
        _last = frameTimeNanos;
        if (frameTimeNanos - _first < 2_000_000_000L && _intervals.Count < 300)
        {
            Choreographer.Instance?.PostFrameCallback(this);
            return;
        }
        _active = false;
        var result = "launcher UI callback pacing (not presented FPS) " + FrameIntervalSummary.FromMilliseconds(_intervals, _budget).Format() +
            FormattableString.Invariant($" firstCallback={_firstCallbackMs:F2}ms sampledAt={DateTimeOffset.UtcNow:O}");
        global::Android.Util.Log.Info("SVL.FramePacing", result);
        _ = Task.Run(() =>
        {
            try { File.WriteAllText(_path, result); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        });
    }

    public void Stop()
    {
        _active = false;
        Choreographer.Instance?.RemoveFrameCallback(this);
    }
}
