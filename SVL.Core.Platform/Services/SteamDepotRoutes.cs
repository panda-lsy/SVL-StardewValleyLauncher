namespace SVL.Core.Platform.Services;

/// <summary>Pool ordered by Steam's advertised load. Keep a small set of HTTPS connections warm.</summary>
public sealed class SteamDepotRoutes
{
    private readonly TimeProvider _clock;
    private readonly Route[] _routes;

    private sealed class Route
    {
        public int Active;
        public int Failures;
        public long FailedAt;
        public double Cost = 1;
    }

    public SteamDepotRoutes(int count, TimeProvider? clock = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        _clock = clock ?? TimeProvider.System;
        _routes = Enumerable.Range(0, count).Select(_ => new Route()).ToArray();
    }

    public int Acquire(int? pinned = null)
    {
        lock (_routes)
        {
            var selected = pinned ?? -1;
            if (selected < 0)
            {
                var now = _clock.GetTimestamp();
                var best = double.MaxValue;
                var earliest = double.MaxValue;
                var healthy = 0;
                for (var i = 0; i < _routes.Length && healthy < 3; i++)
                {
                    var route = _routes[i];
                    if (route.Failures > 0)
                    {
                        var remaining = (2 << Math.Min(route.Failures, 5)) -
                            _clock.GetElapsedTime(route.FailedAt, now).TotalSeconds;
                        if (remaining > 0)
                        {
                            if (healthy == 0 && remaining < earliest) (selected, earliest) = (i, remaining);
                            continue;
                        }
                    }
                    healthy++;
                    var score = (1 + route.Active) * route.Cost;
                    if (score < best) (selected, best) = (i, score);
                }
            }
            _routes[selected].Active++;
            return selected;
        }
    }

    public void Release(int index, bool failed, TimeSpan? elapsed = null, long compressedBytes = 0)
    {
        lock (_routes)
        {
            var route = _routes[index];
            route.Active--;
            if (failed)
            {
                route.Failures++;
                route.FailedAt = _clock.GetTimestamp();
            }
            else if (elapsed is { } duration && compressedBytes > 0)
            {
                // A small request pays for one RTT too. Bound the weight so an old sample
                // cannot starve an otherwise idle route for the rest of the download.
                route.Failures = 0;
                var cost = duration.TotalMilliseconds / (80 + compressedBytes / 4096d);
                route.Cost = 0.7 * route.Cost + 0.3 * Math.Clamp(cost, 0.5, 3);
            }
        }
    }
}

/// <summary>Serialize only CM recovery, not CDN transfers or per-host authorization requests.</summary>
public sealed class SteamDepotSessionRecovery(Func<bool> connected, Func<CancellationToken, Task<bool>> restore)
    : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _recovering;
    public bool IsRecovering => Volatile.Read(ref _recovering) != 0;

    public async Task EnsureAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (connected()) return;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (connected()) return;
            Volatile.Write(ref _recovering, 1);
            if (!await restore(token).ConfigureAwait(false))
                throw new UnauthorizedAccessException("Steam 会话已失效，请重新登录后继续下载。");
        }
        finally
        {
            Volatile.Write(ref _recovering, 0);
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
