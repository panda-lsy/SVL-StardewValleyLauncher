using System.Globalization;
using System.Text;

namespace SVL.Core.Platform.Services;

public enum PcEngineBucket
{
    World = 0,
    Hud = 1,
    Batch = 2,
    Flush = 3,
    Persp = 4,
    Rt = 5,
    DrawUser = 6,
    ApplyState = 7,
    PerspDepth = 8,
    SpriteLight = 9,
    OnDrawBatch = 10,
    Count = 11
}

/// <summary>
/// 零堆分配的通用渲染引擎（CPU DrawWorld / SpriteBatch / Flush / 透视重写 / RT 切换 / 每帧堆分配）统计器。
/// </summary>
public sealed class PcEngineProfileStats
{
    private readonly long[] _frameTicks = new long[(int)PcEngineBucket.Count];
    private readonly long[] _windowSumTicks = new long[(int)PcEngineBucket.Count];
    private readonly long[] _windowMaxFrameTicks = new long[(int)PcEngineBucket.Count];

    private int _frameBatches;
    private int _frameFlushes;
    private int _frameQuads;
    private int _frameRtSwitches;

    private long _windowSumBatches;
    private long _windowSumFlushes;
    private long _windowSumQuads;
    private long _windowSumRtSwitches;

    private long _windowAllocUpdateBytes;
    private long _windowAllocWorldBytes;
    private long _windowAllocBatchBytes;
    private long _windowAllocFlushBytes;

    private int _frames;

    public int Frames => _frames;

    public bool HasAnySamples =>
        _frames > 0 &&
        (_windowSumBatches > 0 ||
         _windowSumRtSwitches > 0 ||
         _windowSumTicks[(int)PcEngineBucket.World] > 0);

    public void RecordTime(PcEngineBucket bucket, long elapsedTicks)
    {
        var index = (int)bucket;
        if ((uint)index < (uint)PcEngineBucket.Count && elapsedTicks > 0)
            _frameTicks[index] += elapsedTicks;
    }

    public void RecordTimeRange(PcEngineBucket bucket, long startTicks, long endTicks)
    {
        var elapsed = endTicks - startTicks;
        var index = (int)bucket;
        if ((uint)index < (uint)PcEngineBucket.Count && elapsed > 0)
            _frameTicks[index] += elapsed;
    }

    public void RecordUpdateAlloc(long allocatedBytes)
    {
        if (allocatedBytes > 0)
            _windowAllocUpdateBytes += allocatedBytes;
    }

    public void RecordWorld(long elapsedTicks, long allocatedBytes)
    {
        if (elapsedTicks > 0)
            _frameTicks[(int)PcEngineBucket.World] += elapsedTicks;
        if (allocatedBytes > 0)
            _windowAllocWorldBytes += allocatedBytes;
    }

    public void RecordBatch(long elapsedTicks, long allocatedBytes)
    {
        if (elapsedTicks > 0)
            _frameTicks[(int)PcEngineBucket.Batch] += elapsedTicks;
        _frameBatches++;
        if (allocatedBytes > 0)
            _windowAllocBatchBytes += allocatedBytes;
    }

    public void RecordFlush(long elapsedTicks, long allocatedBytes, int quads)
    {
        if (elapsedTicks > 0)
            _frameTicks[(int)PcEngineBucket.Flush] += elapsedTicks;
        _frameFlushes++;
        if (quads > 0)
            _frameQuads += quads;
        if (allocatedBytes > 0)
            _windowAllocFlushBytes += allocatedBytes;
    }

    public void RecordRtSwitch(long elapsedTicks)
    {
        if (elapsedTicks > 0)
            _frameTicks[(int)PcEngineBucket.Rt] += elapsedTicks;
        _frameRtSwitches++;
    }

    public void EndFrame()
    {
        for (var i = 0; i < (int)PcEngineBucket.Count; i++)
        {
            var t = _frameTicks[i];
            _windowSumTicks[i] += t;
            if (t > _windowMaxFrameTicks[i])
                _windowMaxFrameTicks[i] = t;
            _frameTicks[i] = 0;
        }

        _windowSumBatches += _frameBatches;
        _windowSumFlushes += _frameFlushes;
        _windowSumQuads += _frameQuads;
        _windowSumRtSwitches += _frameRtSwitches;

        _frameBatches = 0;
        _frameFlushes = 0;
        _frameQuads = 0;
        _frameRtSwitches = 0;
        _frames++;
    }

    public void Reset()
    {
        Array.Clear(_frameTicks);
        Array.Clear(_windowSumTicks);
        Array.Clear(_windowMaxFrameTicks);

        _frameBatches = 0;
        _frameFlushes = 0;
        _frameQuads = 0;
        _frameRtSwitches = 0;

        _windowSumBatches = 0;
        _windowSumFlushes = 0;
        _windowSumQuads = 0;
        _windowSumRtSwitches = 0;

        _windowAllocUpdateBytes = 0;
        _windowAllocWorldBytes = 0;
        _windowAllocBatchBytes = 0;
        _windowAllocFlushBytes = 0;
        _frames = 0;
    }

    public string FormatSummary(long stopwatchFrequency)
    {
        if (!HasAnySamples || stopwatchFrequency <= 0)
            return string.Empty;

        var invFrames = 1.0 / _frames;
        var msPerTick = 1000.0 / stopwatchFrequency;
        var sb = new StringBuilder(224);

        sb.Append("avgMs(");
        var wrote = false;
        for (var i = 0; i < (int)PcEngineBucket.Count; i++)
        {
            if (_windowSumTicks[i] <= 0) continue;
            if (wrote) sb.Append(' ');
            sb.Append(LabelOf((PcEngineBucket)i));
            sb.Append('=');
            sb.Append((_windowSumTicks[i] * msPerTick * invFrames).ToString("F1", CultureInfo.InvariantCulture));
            wrote = true;
        }
        sb.Append(") maxMs(");
        wrote = false;
        for (var i = 0; i < (int)PcEngineBucket.Count; i++)
        {
            if (_windowMaxFrameTicks[i] <= 0) continue;
            if (wrote) sb.Append(' ');
            sb.Append(LabelOf((PcEngineBucket)i));
            sb.Append('=');
            sb.Append((_windowMaxFrameTicks[i] * msPerTick).ToString("F1", CultureInfo.InvariantCulture));
            wrote = true;
        }
        sb.Append(") calls/f(batch=");
        sb.Append((_windowSumBatches * invFrames).ToString("F0", CultureInfo.InvariantCulture));
        sb.Append(" flush=");
        sb.Append((_windowSumFlushes * invFrames).ToString("F0", CultureInfo.InvariantCulture));
        sb.Append(" quads=");
        sb.Append((_windowSumQuads * invFrames).ToString("F0", CultureInfo.InvariantCulture));
        sb.Append(" rt=");
        sb.Append((_windowSumRtSwitches * invFrames).ToString("F0", CultureInfo.InvariantCulture));
        sb.Append(") allocKiB/f(upd=");
        sb.Append((_windowAllocUpdateBytes / 1024.0 * invFrames).ToString("F1", CultureInfo.InvariantCulture));
        sb.Append(" world=");
        sb.Append((_windowAllocWorldBytes / 1024.0 * invFrames).ToString("F1", CultureInfo.InvariantCulture));
        sb.Append(" batch=");
        sb.Append((_windowAllocBatchBytes / 1024.0 * invFrames).ToString("F1", CultureInfo.InvariantCulture));
        sb.Append(" flush=");
        sb.Append((_windowAllocFlushBytes / 1024.0 * invFrames).ToString("F1", CultureInfo.InvariantCulture));
        sb.Append(')');
        return sb.ToString();
    }

    private static string LabelOf(PcEngineBucket bucket) => bucket switch
    {
        PcEngineBucket.World => "world",
        PcEngineBucket.Hud => "hud",
        PcEngineBucket.Batch => "batch",
        PcEngineBucket.Flush => "flush",
        PcEngineBucket.Persp => "persp",
        PcEngineBucket.Rt => "rt",
        PcEngineBucket.DrawUser => "drawU",
        PcEngineBucket.ApplyState => "appSt",
        PcEngineBucket.PerspDepth => "pDepth",
        PcEngineBucket.SpriteLight => "sLight",
        PcEngineBucket.OnDrawBatch => "onBch",
        _ => "unknown"
    };
}
