using System.Diagnostics;

namespace SVL.Android;

/// <summary>启动期独立心跳记录；即使 UI 线程卡住，仍可定位最后一个阶段。不干预游戏线程。</summary>
internal sealed class PcLaunchDiagnostics : IDisposable
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly string _path;
    private readonly object _gate = new();
    private readonly Queue<string> _events = new();
    private readonly Timer _timer;
    private long _pulse;
    private bool _foreground, _warned, _closed;
    private string _stage = "准备";

    public PcLaunchDiagnostics(string cacheDirectory)
    {
        _path = Path.Combine(cacheDirectory, "pc-launch-timeline.txt");
        Record("启动");
        _timer = new Timer(Sample, null, 1000, 1000);
    }

    public void SetForeground(bool foreground)
    {
        lock (_gate)
        {
            _foreground = foreground;
            _pulse = _clock.ElapsedMilliseconds;
            _warned = false;
        }
    }

    public void Pulse()
    {
        lock (_gate)
        {
            if (_warned) Add("UI 心跳恢复");
            _pulse = _clock.ElapsedMilliseconds;
            _warned = false;
        }
    }

    public void Record(string stage)
    {
        lock (_gate)
        {
            if (_closed) return;
            _stage = stage;
            Add(stage);
        }
    }

    private void Add(string value)
    {
        if (_events.Count == 64) _events.Dequeue();
        _events.Enqueue($"[{_clock.Elapsed.TotalSeconds:F3}s] {value}");
    }

    private void Sample(object? state)
    {
        lock (_gate)
        {
            if (_closed) return;
            var delay = _clock.ElapsedMilliseconds - _pulse;
            if (_foreground && delay >= 5000 && !_warned)
            {
                _warned = true;
                Add($"UI 心跳延迟 {delay / 1000d:F1}s；阶段：{_stage}");
            }
            Save();
        }
    }

    private void Save()
    {
        try { File.WriteAllLines(_path, _events); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            Add("启动监测结束");
            Save();
        }
        _timer.Dispose();
    }
}
