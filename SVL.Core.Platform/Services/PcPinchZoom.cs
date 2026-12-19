namespace SVL.Core.Platform.Services;

/// <summary>UI-thread recognizer. Only the game thread may change Options.</summary>
public sealed class PcPinchZoom
{
    private volatile bool _enabled;
    private int _steps;
    private double _span;
    public bool Pending { get; private set; }
    public bool Captured { get; private set; }
    public float X { get; private set; }
    public float Y { get; private set; }

    public int Poll(bool allowed)
    {
        _enabled = allowed;
        var steps = Interlocked.Exchange(ref _steps, 0);
        return allowed ? steps : 0;
    }

    public static float Apply(float zoom, int steps) =>
        Math.Clamp(MathF.Round(zoom * 20 + steps) / 20, .75f, 2f);

    // Reserve only the central play area. Toolbar/HUD presses must be immediate.
    public bool Defer(float x, float y, float height)
    {
        if (!_enabled || Captured || y < height * .18f || y > height * .82f) return false;
        (X, Y, Pending) = (x, y, true);
        return true;
    }

    public bool Capture(double span, double minimum)
    {
        if (!_enabled || !Pending || !double.IsFinite(span) || span < minimum || span <= 0) return false;
        Pending = false;
        Captured = true;
        _span = span;
        return true;
    }

    public bool Flush()
    {
        if (!Pending) return false;
        Pending = false;
        return _enabled;
    }

    public void Move(double span)
    {
        if (!_enabled || !Captured || !double.IsFinite(span) || span <= 0) return;
        // Consume only whole 5% increments; jitter cannot reverse the last step.
        var ticks = (int)Math.Clamp(Math.Log(span / _span) / Math.Log(1.05), -25, 25);
        if (ticks == 0) return;
        _span *= Math.Pow(1.05, ticks);
        Interlocked.Add(ref _steps, ticks);
    }

    public void End(bool cancel = false)
    {
        Captured = Pending = false;
        if (cancel) Interlocked.Exchange(ref _steps, 0);
    }
}
