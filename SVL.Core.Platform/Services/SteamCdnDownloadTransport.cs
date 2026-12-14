using System.Buffers;
using System.Net;
using System.Net.Http.Headers;

namespace SVL.Core.Platform.Services;

/// <summary>Counts incoming CDN response bytes independently of decompression, disk reads and writes.</summary>
public sealed class SteamCdnTransferMeter
{
    private static readonly TimeSpan SamplingWindow = TimeSpan.FromSeconds(2);
    private readonly TimeProvider _clock;
    private readonly Queue<(long Timestamp, long Bytes)> _samples = new();
    private long _bytes;
    private int _active;

    public SteamCdnTransferMeter(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _samples.Enqueue((_clock.GetTimestamp(), 0));
    }

    internal void Started() => Interlocked.Increment(ref _active);
    internal void Finished() => Interlocked.Decrement(ref _active);
    internal void Received(int bytes) => Interlocked.Add(ref _bytes, bytes);

    public (int ActiveTransfers, double NetworkBytesPerSecond) Sample()
    {
        lock (_samples)
        {
            var now = _clock.GetTimestamp();
            var bytes = Interlocked.Read(ref _bytes);
            while (_samples.Count > 0 && _clock.GetElapsedTime(_samples.Peek().Timestamp, now) > SamplingWindow)
                _samples.Dequeue();

            var speed = 0d;
            if (_samples.TryPeek(out var first))
            {
                var elapsed = _clock.GetElapsedTime(first.Timestamp, now).TotalSeconds;
                if (elapsed > 0) speed = (bytes - first.Bytes) / elapsed;
            }
            if (_samples.Count == 0 || _clock.GetElapsedTime(_samples.Last().Timestamp, now) >= TimeSpan.FromMilliseconds(150))
                _samples.Enqueue((now, bytes));
            return (Volatile.Read(ref _active), speed);
        }
    }
}

/// <summary>Preserves SteamKit's HTTP handling and adds operation cancellation and body byte counting.</summary>
public sealed class SteamCdnDownloadHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
{
    private static readonly AsyncLocal<RequestScope?> Current = new();

    // SteamKit 3.5 owns the requests and passes its own timeout token. The caller's scope flows
    // into the handler and response-body reads, where an independent pause token is also needed.
    public static IDisposable TrackRequest(CancellationToken token, SteamCdnTransferMeter? meter = null) =>
        new RequestScope(token, meter);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var scope = Current.Value;
        if (scope is null) return await base.SendAsync(request, token).ConfigureAwait(false);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, scope.Token);
        scope.Start();
        try
        {
            var response = await base.SendAsync(request, cancellation.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                response.Content = new ObservedContent(response.Content, scope);
            else
                scope.Finish();
            return response;
        }
        catch
        {
            scope.Finish();
            throw;
        }
    }

    private sealed class RequestScope : IDisposable
    {
        private readonly RequestScope? _previous = Current.Value;
        private int _active;
        private bool _disposed;
        public CancellationToken Token { get; }
        public SteamCdnTransferMeter? Meter { get; }

        public RequestScope(CancellationToken token, SteamCdnTransferMeter? meter)
        {
            Token = token;
            Meter = meter;
            Current.Value = this;
        }

        public void Start()
        {
            if (Interlocked.Exchange(ref _active, 1) == 0) Meter?.Started();
        }

        public void Finish()
        {
            if (Interlocked.Exchange(ref _active, 0) == 1) Meter?.Finished();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Finish();
            Current.Value = _previous;
        }
    }

    private sealed class ObservedContent : HttpContent
    {
        private readonly HttpContent _content;
        private readonly RequestScope _scope;

        public ObservedContent(HttpContent content, RequestScope scope)
        {
            _content = content;
            _scope = scope;
            foreach (var header in content.Headers)
                Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        protected override bool TryComputeLength(out long length)
        {
            var known = _content.Headers.ContentLength;
            length = known.GetValueOrDefault();
            return known.HasValue;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, _scope.Token);
            var idleTimeout = TimeSpan.FromSeconds(20);
            cancellation.CancelAfter(idleTimeout);
            var bodyToken = cancellation.Token;
            var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
            try
            {
                await using var source = await _content.ReadAsStreamAsync(bodyToken).ConfigureAwait(false);
                int count;
                while ((count = await source.ReadAsync(buffer.AsMemory(), bodyToken).ConfigureAwait(false)) > 0)
                {
                    cancellation.CancelAfter(idleTimeout);
                    _scope.Meter?.Received(count);
                    await stream.WriteAsync(buffer.AsMemory(0, count), bodyToken).ConfigureAwait(false);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
                _scope.Finish();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _content.Dispose();
            base.Dispose(disposing);
        }
    }
}

public sealed class SteamCdnRateLimitException(string message) : IOException(message);

/// <summary>One shared cooldown for all workers in a CDN operation.</summary>
public sealed class SteamCdnRetryPolicy(TimeProvider? clock = null)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(30);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private long _blockedUntilUtcTicks;

    public TimeSpan RemainingCooldown => TimeSpan.FromTicks(Math.Max(0,
        Volatile.Read(ref _blockedUntilUtcTicks) - _clock.GetUtcNow().UtcTicks));

    public void ApplyRateLimit(RetryConditionHeaderValue? retryAfter, int attempt)
    {
        var now = _clock.GetUtcNow();
        var requested = retryAfter?.Delta ?? retryAfter?.Date - now ?? TimeSpan.Zero;
        var fallback = TimeSpan.FromSeconds(Math.Pow(2, Math.Clamp(attempt, 0, 4)));
        var delay = requested > fallback ? requested : fallback;
        var until = now.UtcTicks + Math.Min(delay.Ticks, DateTime.MaxValue.Ticks - now.UtcTicks);
        long previous;
        do
        {
            previous = Volatile.Read(ref _blockedUntilUtcTicks);
            if (previous >= until) return;
        } while (Interlocked.CompareExchange(ref _blockedUntilUtcTicks, until, previous) != previous);
    }

    public async Task WaitForDispatchAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var remaining = RemainingCooldown;
            if (remaining <= TimeSpan.Zero) return;
            if (remaining > MaxWait)
                throw new SteamCdnRateLimitException($"Steam CDN 暂时限流（429），请至少等待 {Math.Ceiling(remaining.TotalSeconds)} 秒后继续。");
            await Task.Delay(remaining, _clock, token).ConfigureAwait(false);
        }
    }

    public Task BackoffTransientAsync(int attempt, CancellationToken token) =>
        Task.Delay(TimeSpan.FromMilliseconds(350 * (1 << Math.Clamp(attempt, 0, 3)) + Random.Shared.Next(180)), _clock, token);
}
