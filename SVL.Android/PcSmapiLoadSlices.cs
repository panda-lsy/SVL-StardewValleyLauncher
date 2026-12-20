#nullable enable
namespace SVL.Android;

/// <summary>只在读档迭代边界让出主循环；不并行执行游戏或 Mod 代码。</summary>
internal sealed class PcSmapiLoadSlices(Func<Action, bool> post)
{
    internal enum Step { Begin, Continue, Yield }
    private WeakReference<object>? _loader;
    private bool _notified, _pending;
    private long? _started;

    internal Step BeforeStep(object loader, byte gameMode, ref bool notified, long now)
    {
        if (_loader is null || !_loader.TryGetTarget(out var current) || !ReferenceEquals(loader, current))
        {
            _loader = new(loader);
            _started = now;
            _pending = _notified = false;
            return Step.Begin;
        }

        // SMAPI 的阶段 20 去重标志本来是方法局部变量，跨帧也只应通知一次。
        notified = _notified |= notified;
        if (gameMode != 6) return Step.Continue;
        // MonoGame 可能在同一轮消息循环补跑多次 Update。直到主线程实际
        // 处理了投递的回调才允许继续，避免把多次耗时步骤又串回同一帧。
        if (_pending) return Step.Yield;
        _started ??= now;
        if (now - _started < 32) return Step.Continue;
        _started = null;
        _pending = post(() => _pending = false);
        return _pending ? Step.Yield : Step.Continue;
    }
}
