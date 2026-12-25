namespace SVL.Core.Platform.Services;

/// <summary>
/// 在高刷解耦模式（DoUpdate 60 Hz、DoDraw >60 Hz）下，确保 SMAPI 的 Display.Rendering
/// 在每一次真实渲染帧（DrawFrameId）内至少触发一次，避免依赖 Display.Rendering 重置计数的
/// Mod（如 UI Info Suite 2 的 IconHandler.Reset）在同 tick 多次绘制时漏重置造成 HUD 频闪。
/// </summary>
public sealed class PcSmapiRenderFrameGate
{
    private long _lastDrawFrameId = -1;

    public bool ShouldResetLastRenderTick(
        long currentDrawFrameId,
        uint lastRenderEventTick,
        uint ticksElapsed,
        out uint resetValue)
    {
        if (currentDrawFrameId <= 0 || currentDrawFrameId == _lastDrawFrameId)
        {
            resetValue = lastRenderEventTick;
            return false;
        }

        _lastDrawFrameId = currentDrawFrameId;
        if (lastRenderEventTick != ticksElapsed)
        {
            resetValue = lastRenderEventTick;
            return false;
        }

        resetValue = unchecked(ticksElapsed - 1u);
        return true;
    }

    public void Reset() => _lastDrawFrameId = -1;
}
