namespace SVL.Core.Platform.Services;

public enum PcFpsTier
{
    Good,
    Fair,
    Low
}

public readonly record struct PcFpsSnapshot(
    double CurrentFps,
    double AvgFps,
    double MinFps,
    double FrameTimeMs,
    int SampleCount,
    bool IsStale);

/// <summary>
/// 零分配环形缓冲帧率统计器，提供 Sodium Extra 风格的实时 FPS / 最低 FPS / 均帧 / 帧耗时快照。
/// </summary>
public sealed class PcFpsTracker
{
    private const double MinValidIntervalMs = 0.1;
    private const double MaxValidIntervalMs = 500.0;
    private const double StaleThresholdMs = 1500.0;
    private const double RecentWindowMs = 500.0;
    private const int MaxRecentSamples = 60;

    private readonly double[] _intervalsMs = new double[120];
    private readonly object _sync = new();
    private long _lastTimestamp;
    private int _writeIndex;
    private int _count;

    public void RecordFrame(long nowTimestamp, long frequency)
    {
        if (frequency <= 0) return;

        lock (_sync)
        {
            if (_lastTimestamp != 0 && nowTimestamp > _lastTimestamp)
            {
                var dtMs = (nowTimestamp - _lastTimestamp) * 1000.0 / frequency;
                if (double.IsFinite(dtMs) && dtMs > MinValidIntervalMs && dtMs <= MaxValidIntervalMs)
                {
                    _intervalsMs[_writeIndex] = dtMs;
                    _writeIndex++;
                    if (_writeIndex >= _intervalsMs.Length)
                        _writeIndex = 0;
                    if (_count < _intervalsMs.Length)
                        _count++;
                }
            }

            _lastTimestamp = nowTimestamp;
        }
    }

    public PcFpsSnapshot GetSnapshot(long nowTimestamp, long frequency)
    {
        lock (_sync)
        {
            var safeFreq = Math.Max(1L, frequency);
            if (_count == 0 || _lastTimestamp == 0)
                return new PcFpsSnapshot(0, 0, 0, 0, _count, IsStale: true);

            if (nowTimestamp > _lastTimestamp)
            {
                var idleMs = (nowTimestamp - _lastTimestamp) * 1000.0 / safeFreq;
                if (idleMs > StaleThresholdMs)
                    return new PcFpsSnapshot(0, 0, 0, 0, _count, IsStale: true);
            }

            var totalMs = 0.0;
            var maxDtMs = 0.0;
            for (var i = 0; i < _count; i++)
            {
                var dt = _intervalsMs[i];
                totalMs += dt;
                if (dt > maxDtMs)
                    maxDtMs = dt;
            }

            var avgMs = totalMs / _count;
            var avgFps = avgMs > 0 ? 1000.0 / avgMs : 0;

            var recentSum = 0.0;
            var recentCount = 0;
            var idx = _writeIndex;
            var maxWalk = Math.Min(_count, MaxRecentSamples);
            for (var i = 0; i < maxWalk; i++)
            {
                idx--;
                if (idx < 0)
                    idx = _intervalsMs.Length - 1;
                recentSum += _intervalsMs[idx];
                recentCount++;
                if (recentSum >= RecentWindowMs)
                    break;
            }

            var recentAvgMs = recentCount > 0 ? recentSum / recentCount : avgMs;
            var currentFps = recentAvgMs > 0 ? 1000.0 / recentAvgMs : 0;
            var minFps = maxDtMs > 0 ? Math.Clamp(1000.0 / maxDtMs, 0, avgFps) : 0;

            return new PcFpsSnapshot(currentFps, avgFps, minFps, recentAvgMs, _count, IsStale: false);
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _lastTimestamp = 0;
            _writeIndex = 0;
            _count = 0;
        }
    }

    public static PcFpsTier ClassifyTier(double fps) => fps switch
    {
        >= 55.0 => PcFpsTier.Good,
        >= 35.0 => PcFpsTier.Fair,
        _ => PcFpsTier.Low
    };

    public static PcFpsTier ClassifyTier(double fps, int maxFps)
    {
        if (maxFps is > 0 and < 60)
        {
            if (fps >= maxFps * 0.90) return PcFpsTier.Good;
            if (fps >= maxFps * 0.70) return PcFpsTier.Fair;
            return PcFpsTier.Low;
        }
        return ClassifyTier(fps);
    }

    public static string FormatSodiumCompact(in PcFpsSnapshot s)
    {
        if (s.IsStale || s.SampleCount == 0)
            return "-- FPS";

        return $"{Math.Round(s.CurrentFps):0} FPS  最低 {Math.Round(s.MinFps):0} · 均 {Math.Round(s.AvgFps):0}  {s.FrameTimeMs:0.0}ms";
    }

    public static string FormatDetailLine(int width, int height, int scalePercent, long managedBytes)
    {
        var mb = Math.Max(0, managedBytes / (1024d * 1024d));
        return $"{width}×{height} ({scalePercent}%) · {mb:0} MB";
    }
}
