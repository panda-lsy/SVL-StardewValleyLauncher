namespace SVL.Core.Platform.Services;

/// <summary>UI-thread recognizer. Only the game thread may change Options.</summary>
public sealed class PcPinchZoom
{
    // A short tap is delivered on Up. Only a deliberate hold should start a tool
    // while we're still waiting for a possible second finger.
    public const int HoldDelayMs = 260;
    private volatile bool _enabled;
    private volatile float _currentZoom = 1;
    private int _generation;
    private int _gestureGeneration;
    private int _steps;
    private int _previewSteps;
    private double _span;
    private double _minimumSpan;
    public bool Pending { get; private set; }
    public bool Captured { get; private set; }
    public float X { get; private set; }
    public float Y { get; private set; }
    public float PreviewZoom => Apply(_currentZoom, _previewSteps);
    private bool Active => _enabled && _gestureGeneration == Volatile.Read(ref _generation);

    public int Poll(bool allowed, float currentZoom = 1)
    {
        if (_enabled && !allowed) Interlocked.Increment(ref _generation);
        if (allowed && float.IsFinite(currentZoom)) _currentZoom = currentZoom;
        _enabled = allowed;
        var steps = Interlocked.Exchange(ref _steps, 0);
        return allowed ? steps : 0;
    }

    public static float Apply(float zoom, int steps) =>
        Math.Clamp(MathF.Round(zoom * 20 + steps) / 20, .75f, 2f);

    // Reserve only the central play area. Toolbar/HUD presses must be immediate.
    public bool Defer(float x, float y, float height)
    {
        if (!_enabled || Captured || Pending || height <= 0 || y < height * .18f || y > height * .82f) return false;
        _gestureGeneration = Volatile.Read(ref _generation);
        (X, Y, Pending) = (x, y, true);
        return true;
    }

    public bool Capture(double span, double minimum)
    {
        if (!Active || !Pending || !double.IsFinite(span) || span < 0 || !double.IsFinite(minimum)) return false;
        Pending = false;
        Captured = true;
        _previewSteps = 0;
        // Even two fingers initially too close to measure must not fall through as a click.
        _minimumSpan = Math.Max(1, minimum);
        _span = span >= _minimumSpan ? span : 0;
        return true;
    }

    public bool Flush()
    {
        if (!Pending) return false;
        Pending = false;
        return Active;
    }

    public void Move(double span)
    {
        if (!Active || !Captured || !double.IsFinite(span) || span <= 0) return;
        span = Math.Max(span, _minimumSpan);
        if (_span == 0)
        {
            if (span > _minimumSpan) _span = span;
            return;
        }
        // Consume only whole 5% increments; jitter cannot reverse the last step.
        var ticks = (int)Math.Clamp(Math.Log(span / _span) / Math.Log(1.05), -25, 25);
        if (ticks == 0) return;
        _span *= Math.Pow(1.05, ticks);
        var start = (int)MathF.Round(_currentZoom * 20);
        _previewSteps = Math.Clamp(start + _previewSteps + ticks, 15, 40) - start;
    }

    public void End(bool cancel = false)
    {
        // One viewport rebuild per pinch. Intermediate sizes invalidate all of
        // DynamicShader's depth, shadow and downsampled world targets.
        if (!cancel && Captured && Active && _previewSteps != 0)
            Interlocked.Add(ref _steps, _previewSteps);
        _previewSteps = 0;
        Captured = Pending = false;
        if (cancel) Interlocked.Exchange(ref _steps, 0);
    }
}
