namespace SVL.Core.Platform.Services;

public readonly record struct PcFramePacingDecision(
    bool ShouldWait,
    int SleepMs,
    int UpdateSteps,
    bool ShouldDraw,
    long DrawElapsedTicks);

/// <summary>
/// 独立于 MonoGame 的帧率上限调度状态机：
/// 始终保持游戏逻辑更新（DoUpdate）以固定 60 Hz（TargetElapsedTime）推进，
/// 同时按目标帧率（30/45/60/90/120/无上限）独立控制渲染（DoDraw）节拍，
/// 避免高刷下游戏加速或低帧上限下游戏变慢。
/// </summary>
public sealed class PcFramePacingController
{
    public const long DefaultFixedStepTicks = 166_667L; // 1/60s in 100ns ticks
    public const long SleepThresholdTicks = 20_000L;    // 2ms
    // Even after a 300ms hitch, return control to the renderer and poll
    // fresh input between batches instead of replaying 18 updates at once.
    public const int MaxUpdatesPerDraw = 4;
    private int _updatesSinceDraw;

    private long _nextDrawTicks;
    private long _lastDrawClockTicks;
    private bool _hasDrawnOnce;
    private int _lastConfiguredMaxFps = 60;

    public void Reset(long currentClockTicks = 0)
    {
        _updatesSinceDraw = 0;
        _nextDrawTicks = currentClockTicks;
        _lastDrawClockTicks = currentClockTicks;
        _hasDrawnOnce = false;
    }

    /// <summary>
    /// 给定当前帧时钟与更新累加器，决定本次 Tick 是等待、推进几次 60Hz Update，以及是否执行 Draw。
    /// </summary>
    public PcFramePacingDecision Step(
        long currentClockTicks,
        ref long accumulatedUpdateTicks,
        long fixedStepTicks,
        long maxElapsedTicks,
        int maxFps)
    {
        var normalizedCap = PcDisplayOptions.NormalizeMaxFps(maxFps);
        if (fixedStepTicks <= 0) fixedStepTicks = DefaultFixedStepTicks;
        if (maxElapsedTicks < fixedStepTicks) maxElapsedTicks = fixedStepTicks * 4;

        if (normalizedCap != _lastConfiguredMaxFps)
        {
            _lastConfiguredMaxFps = normalizedCap;
            _nextDrawTicks = currentClockTicks;
        }

        if (accumulatedUpdateTicks < 0)
            accumulatedUpdateTicks = 0;

        // Keep a rendering deadline, independent of the 60 Hz update step.
        // 45 FPS must not alternate between waiting 16.7 and 33.3 ms. Conversely
        // a late GPU frame must not cause a burst of catch-up draws.
        var interval = normalizedCap == 60 ? fixedStepTicks :
            normalizedCap > 0 ? TimeSpan.TicksPerSecond / normalizedCap : 0L;
        var untilDraw = _hasDrawnOnce && interval > 0 ? _nextDrawTicks - currentClockTicks : 0L;
        var budget = MaxUpdatesPerDraw - _updatesSinceDraw;
        var untilUpdate = budget == 0 ? long.MaxValue : fixedStepTicks - accumulatedUpdateTicks;
        if (!_hasDrawnOnce && normalizedCap is > 0 and <= 60)
            untilDraw = untilUpdate;

        var wait = Math.Min(untilDraw, untilUpdate);
        if (wait > 0)
            return new PcFramePacingDecision(true, wait >= SleepThresholdTicks ? 1 : 0, 0, false, 0);

        accumulatedUpdateTicks = Math.Min(accumulatedUpdateTicks, maxElapsedTicks);
        var steps = (int)Math.Min(budget, accumulatedUpdateTicks / fixedStepTicks);
        accumulatedUpdateTicks -= steps * fixedStepTicks;
        if (untilDraw > 0)
        {
            _updatesSinceDraw += steps;
            return new PcFramePacingDecision(false, 0, steps, false, 0);
        }
        _updatesSinceDraw = 0;

        var elapsed = _hasDrawnOnce
            ? Math.Clamp(currentClockTicks - _lastDrawClockTicks, 1L, maxElapsedTicks)
            : steps > 0 ? steps * fixedStepTicks : interval > 0 ? interval : fixedStepTicks;
        // Absorb minor scheduler jitter, but rebase after a real stall or a cap change.
        var late = _hasDrawnOnce && interval > 0 ? -untilDraw : 0;
        // At low caps a 60 Hz display may only wake us on the next vsync.
        // Keep that fractional phase (e.g. 45 FPS on 60 Hz) until a whole frame was missed.
        var tolerance = normalizedCap < 60 ? interval : interval / 4;
        _nextDrawTicks = currentClockTicks + interval - (late < tolerance ? late : 0);
        _lastDrawClockTicks = currentClockTicks;
        _hasDrawnOnce = true;
        return new PcFramePacingDecision(false, 0, steps, true, elapsed);
    }
}
