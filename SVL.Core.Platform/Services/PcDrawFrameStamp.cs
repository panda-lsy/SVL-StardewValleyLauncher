namespace SVL.Core.Platform.Services;

/// <summary>
/// 将基于 Game1.ticks 的“本帧已绘制”去重时间戳绑定到真实渲染帧号（DrawFrameId）。
/// 在高刷解耦模式（DoUpdate 60 Hz、DoDraw 90/120+ Hz）下，同一 Game1.ticks 内可能连续执行多次 DoDraw：
/// 同帧内返回记录的 tick 继续防止重复绘制；跨入下一渲染帧后返回 -1，避免回退绘制器隔帧漏画频闪。
/// </summary>
public sealed class PcDrawFrameStamp
{
    private long _tick = -1;
    private long _drawFrame = -1;

    public void Record(long tick, long currentDrawFrame)
    {
        _tick = tick;
        _drawFrame = currentDrawFrame;
    }

    public long ReadForFrame(long currentDrawFrame) =>
        _drawFrame == currentDrawFrame ? _tick : -1;
}
