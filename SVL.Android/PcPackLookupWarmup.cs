#nullable enable
using System.Collections.Concurrent;
using System.Threading.Channels;
using Index = System.Collections.Generic.Dictionary<string, string>;

namespace SVL.Android;

/// <summary>One launch only. Never touch SMAPI's Lazy.Value on a worker: Lazy
/// would permanently cache a speculative I/O error. Publish completed indexes only.</summary>
internal sealed class PcPackLookupWarmup : IDisposable
{
    private readonly Channel<(object Lookup, Func<SearchOption, Index> Build)> _queue =
        Channel.CreateBounded<(object, Func<SearchOption, Index>)>(512);
    private sealed class Slot { public Index? Result; }
    private readonly ConcurrentDictionary<object, Slot> _pending = new(ReferenceEqualityComparer.Instance);
    [ThreadStatic] private static object? _building;
    private int _queued, _used, _failed, _stopped;
    internal string Summary => $"packIndexes={_used}/{_queued}; warmFailures={_failed}";
    internal Task Completion { get; }

    public PcPackLookupWarmup() => Completion = Task.Run(RunAsync);

    internal void Enqueue(object lookup, Func<SearchOption, Index> build)
    {
        if (_queued >= 512 || Volatile.Read(ref _stopped) != 0 || !_pending.TryAdd(lookup, new Slot())) return;
        if (_queue.Writer.TryWrite((lookup, build))) Interlocked.Increment(ref _queued);
        else _pending.TryRemove(lookup, out _);
    }

    private async Task RunAsync()
    {
        await foreach (var item in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (Volatile.Read(ref _stopped) != 0) break;
            if (!_pending.TryGetValue(item.Lookup, out var slot)) continue;
            try
            {
                // The same method is hooked on demand. The worker must not consume
                // its own slot or mutate SMAPI's lazy dictionary.
                _building = item.Lookup;
                Volatile.Write(ref slot.Result, item.Build(SearchOption.AllDirectories));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The real lookup retains its original exception and retry semantics.
                Interlocked.Increment(ref _failed);
            }
            finally { _building = null; }
        }
    }

    internal bool TryTake(object lookup, SearchOption depth, out Index? index)
    {
        index = null;
        if (depth != SearchOption.AllDirectories || ReferenceEquals(lookup, _building) ||
            Volatile.Read(ref _stopped) != 0 || !_pending.TryRemove(lookup, out var slot)) return false;
        index = Volatile.Read(ref slot.Result);
        if (index == null) return false; // foreground won; discard a late result
        Interlocked.Increment(ref _used);
        return true;
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _stopped, 1);
        _queue.Writer.TryComplete();
        _pending.Clear();
    }
}
