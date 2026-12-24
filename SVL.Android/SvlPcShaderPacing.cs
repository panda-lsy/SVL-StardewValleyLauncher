using System.Diagnostics;
using SVL.Core.Platform.Services;

namespace SVL.Android;

// Update and Draw run on the game thread. The drawer only posts a mode
// request; never change the active render passes halfway through a frame.
internal static class SvlPcShaderPacing
{
    private static readonly PcShaderFrameBudget Budget = new();
    private static readonly PcShaderStageStats StageStats = new();
    private static int _installed, _level, _reset;
    private static bool _automatic = true, _world, _previousWorld;
    private static long _last, _windowStart, _updateCost, _maxUpdate, _maxDraw, _maxGap;
    private static int _frames, _stalls, _gen0, _gen2, _lastGen0, _gcStalls;
    private static long _allocatedStart, _maxOutside;
    private static Action<string>? _log;

    internal static bool Installed => Volatile.Read(ref _installed) != 0;
    internal static bool Automatic => Volatile.Read(ref _automatic);
    internal static void SetFrameLogger(Action<string> log) => _log = log;
    internal static int Level => Volatile.Read(ref _level);
    internal static void InstalledHooks(Action<string>? log)
    {
        _log = log;
        Volatile.Write(ref _installed, 1);
    }

    internal static void Configure(bool automatic)
    {
        Volatile.Write(ref _automatic, automatic);
        Volatile.Write(ref _reset, 1);
    }

    internal static void MarkWorld() => _world = true;

    internal static void RecordUpdate(long start) => _updateCost += Stopwatch.GetTimestamp() - start;

    internal static void RecordStage(PcShaderStage stage, long startTimestamp)
    {
        var elapsed = Stopwatch.GetTimestamp() - startTimestamp;
        if (elapsed > 0)
            StageStats.Record(stage, elapsed);
    }

    internal static void BeforeDraw()
    {
        _world = false;
        if (Interlocked.Exchange(ref _reset, 0) == 0) return;
        Budget.Reset();
        Volatile.Write(ref _level, 0);
        _previousWorld = false;
    }

    internal static void AfterDraw(long start)
    {
        var now = Stopwatch.GetTimestamp();
        var last = _last;
        _last = now;
        var worldPair = _world && _previousWorld;
        _previousWorld = _world;
        var update = _updateCost;
        _updateCost = 0;
        if (last == 0 || now - last >= Stopwatch.Frequency / 2)
        {
            Budget.Record(0);
            ResetWindow(now);
            return;
        }

        var interval = Stopwatch.GetElapsedTime(last, now);
        var gen0 = GC.CollectionCount(0);
        var collected = gen0 != _lastGen0;
        _lastGen0 = gen0;
        if (Installed && Volatile.Read(ref _automatic) &&
            Budget.Record(worldPair ? interval.Ticks : 0, collected))
        {
            Volatile.Write(ref _level, Budget.Level);
            Report($"DynamicShader 稳帧：{Describe(Budget.Level)}，可在悬浮菜单选择完整光影");
        }
        _frames++;
        _maxUpdate = Math.Max(update, _maxUpdate);
        _maxDraw = Math.Max(now - start, _maxDraw);
        _maxGap = Math.Max(now - last, _maxGap);
        _maxOutside = Math.Max(start - last - update, _maxOutside);
        if (interval.TotalMilliseconds >= 50)
        {
            _stalls++;
            if (collected) _gcStalls++;
        }
        if (now - _windowStart < 8 * Stopwatch.Frequency) return;
        if (_stalls > 0 || gen0 != _gen0)
        {
            var ms = 1000d / Stopwatch.Frequency;
            var allocated = GC.GetAllocatedBytesForCurrentThread() - _allocatedStart;
            var stagesSuffix = StageStats.HasAnySamples
                ? $", stagesMs=[{StageStats.FormatMaxMs(Stopwatch.Frequency)}]"
                : string.Empty;
            Report($"PC frames={_frames}, shader={Installed}, level={Level}, >=50ms={_stalls}, withGC={_gcStalls}, maxGap={_maxGap * ms:F1}ms, " +
                $"maxUpdate={_maxUpdate * ms:F1}ms, maxDraw+present={_maxDraw * ms:F1}ms, " +
                $"maxOutside={_maxOutside * ms:F1}ms, GC0={gen0 - _gen0}, GC2={GC.CollectionCount(2) - _gen2}, " +
                $"threadAllocKiB={allocated / 1024}{stagesSuffix}");
        }
        ResetWindow(now);
    }

    internal static string Describe(int level) => level switch
    {
        1 => "暂停景深",
        2 => "暂停景深、场景光",
        3 => "暂停景深、场景光、水面反射",
        _ => "完整效果"
    };

    private static void ResetWindow(long now)
    {
        _windowStart = now;
        _frames = _stalls = _gcStalls = 0;
        _maxOutside = _maxGap = _maxUpdate = _maxDraw = 0;
        _gen0 = _lastGen0 = GC.CollectionCount(0);
        _gen2 = GC.CollectionCount(2);
        _allocatedStart = GC.GetAllocatedBytesForCurrentThread();
        StageStats.Reset();
    }

    private static void Report(string message) =>
        ThreadPool.QueueUserWorkItem(static text => _log?.Invoke(text), message, preferLocal: false);
}
