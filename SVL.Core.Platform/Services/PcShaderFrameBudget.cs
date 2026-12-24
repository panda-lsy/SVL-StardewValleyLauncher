namespace SVL.Core.Platform.Services;

/// <summary>Use completed world frames, not loading screens or a single slow warp.
/// Latch reductions until the next session or an explicit reset to avoid repeatedly
/// rebuilding targets and visibly oscillating between effects.</summary>
public sealed class PcShaderFrameBudget
{
    private int _frames, _slow, _hitches, _badWindows;
    private long _ticks;
    public int Level { get; private set; }

    public void Reset()
    {
        Level = 0;
        ClearWindow();
    }

    private void ClearWindow()
    {
        _frames = _slow = _hitches = _badWindows = 0;
        _ticks = 0;
    }

    public bool Record(long intervalTicks, bool collected = false)
    {
        if (Level >= 3) return false;
        if (intervalTicks <= 0 || intervalTicks >= TimeSpan.TicksPerSecond / 2)
        {
            ClearWindow();
            return false;
        }

        // GC can stall a frame in a completely unshaded world. Do not charge
        // that outlier to shader quality; keep evaluating the surrounding frames.
        if (collected && intervalTicks >= 50 * TimeSpan.TicksPerMillisecond) return false;
        _ticks += intervalTicks;
        _frames++;
        if (intervalTicks >= 42 * TimeSpan.TicksPerMillisecond) _slow++;
        if (intervalTicks >= 100 * TimeSpan.TicksPerMillisecond) _hitches++;
        if (_ticks < 2 * TimeSpan.TicksPerSecond) return false;

        // Respect 30 FPS caps; require sustained overload or recurring long frames.
        var overloaded = _slow * 3 >= _frames || _hitches >= 2 ||
            (_hitches != 0 && _frames * TimeSpan.TicksPerSecond < 28 * _ticks);
        _badWindows = overloaded ? _badWindows + 1 : 0;
        _ticks = _frames = _slow = _hitches = 0;
        if (_badWindows < 2) return false;
        _badWindows = 0;
        Level++;
        return true;
    }
}
