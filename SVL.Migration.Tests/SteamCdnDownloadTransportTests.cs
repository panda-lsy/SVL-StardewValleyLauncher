using System.Net;
using System.Net.Http.Headers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;
using SteamKit2.CDN;
using SVL.Android;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class SteamCdnDownloadTransportTests
{
    [TestMethod]
    public async Task EmptyOrUnavailableRegionFallsBackWithoutAcceptingHttpOrRestrictedHosts()
    {
        Server Endpoint(string name, int port, uint[] ids)
        {
            Server server = new DnsEndPoint(name, port);
            typeof(Server).GetProperty(nameof(Server.Type))!.SetValue(server, "SteamCache");
            typeof(Server).GetProperty(nameof(Server.AllowedAppIds))!.SetValue(server, ids);
            return server;
        }
        var allowed = Endpoint("one.invalid", 443, [413150]);
        var servers = await SteamMobileCdnDirectory.ResolveAsync(413150,
            _ => throw new TimeoutException(),
            (cell, _) => Task.FromResult<IReadOnlyCollection<Server>>(cell == 32 ? [allowed, allowed] :
                [Endpoint("http.invalid", 80, []), Endpoint("other.invalid", 443, [42])]),
            _ => { }, default);
        CollectionAssert.AreEqual(new[] { allowed }, servers);
        var error = await Assert.ThrowsExceptionAsync<IOException>(() => SteamMobileCdnDirectory.ResolveAsync(413150,
            _ => Task.FromResult<IReadOnlyCollection<Server>>([]),
            (_, _) => Task.FromResult<IReadOnlyCollection<Server>>([Endpoint("http.invalid", 80, [])]),
            _ => { }, default));
        StringAssert.Contains(error.Message, "Web 目录：返回 1，HTTPS 0");
    }

    [TestMethod]
    public void DistributesSixTransfersAndQuarantinesBrokenNodesWithoutChangingPinnedRoutes()
    {
        var clock = new ManualClock();
        var routes = new SteamDepotRoutes(6, clock);
        var active = Enumerable.Range(0, 6).Select(_ => routes.Acquire()).ToArray();
        CollectionAssert.AreEqual(new[] { 0, 1, 2, 0, 1, 2 }, active);
        foreach (var index in active) routes.Release(index, failed: index == 0);
        CollectionAssert.AreEqual(new[] { 1, 2, 3 }, new[] { routes.Acquire(), routes.Acquire(), routes.Acquire() });
        Assert.AreEqual(0, routes.Acquire(pinned: 0));
        routes.Release(0, false);
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.AreEqual(0, routes.Acquire());
    }

    [TestMethod]
    public void SlowerRouteYieldsToFasterRouteForSameChunkSize()
    {
        var routes = new SteamDepotRoutes(2);
        routes.Release(routes.Acquire(), false, TimeSpan.FromSeconds(3), 128 * 1024);
        routes.Release(routes.Acquire(), false, TimeSpan.FromMilliseconds(40), 128 * 1024);
        Assert.AreEqual(1, routes.Acquire());
    }

    [TestMethod]
    public async Task SixWorkersShareOneCmRestoreAndPauseCancelsWaiter()
    {
        var connected = false;
        var count = 0;
        var restored = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var recovery = new SteamDepotSessionRecovery(() => connected, async token =>
        {
            Interlocked.Increment(ref count);
            return connected = await restored.Task.WaitAsync(token);
        });
        var tasks = Enumerable.Range(0, 6).Select(_ => recovery.EnsureAsync(default)).ToArray();
        Assert.IsTrue(recovery.IsRecovering);
        using var pause = new CancellationTokenSource();
        var waiter = recovery.EnsureAsync(pause.Token);
        pause.Cancel();
        try { await waiter; Assert.Fail("A paused worker should exit the CM queue."); }
        catch (OperationCanceledException) { }
        restored.SetResult(true);
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(1, count);
        Assert.IsFalse(recovery.IsRecovering);
    }

    [TestMethod]
    public async Task RevokedSessionCannotBeUsedForNewAuthorization()
    {
        using var recovery = new SteamDepotSessionRecovery(() => false, _ => Task.FromResult(false));
        await Assert.ThrowsExceptionAsync<UnauthorizedAccessException>(() => recovery.EnsureAsync(default));
        Assert.IsFalse(recovery.IsRecovering);
    }

    [TestMethod]
    public async Task CountsOnlyIncomingResponseBytesAndAgesOutTheRate()
    {
        var clock = new ManualClock();
        var meter = new SteamCdnTransferMeter(clock);
        using var client = new HttpClient(new SteamCdnDownloadHandler(new FixtureHandler(
            () => new StreamContent(new MemoryStream(new byte[1024])))));
        using var scope = SteamCdnDownloadHandler.TrackRequest(CancellationToken.None, meter);
        using var response = await client.GetAsync("https://fixture.invalid/chunk", HttpCompletionOption.ResponseHeadersRead);
        Assert.AreEqual(1024L, response.Content.Headers.ContentLength);
        Assert.AreEqual(1, meter.Sample().ActiveTransfers);
        Assert.AreEqual(0d, meter.Sample().NetworkBytesPerSecond);
        using var buffer = new MemoryStream();
        await response.Content.CopyToAsync(buffer);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual((0, 1024d), meter.Sample());
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.AreEqual((0, 0d), meter.Sample());
    }

    [TestMethod]
    public async Task PauseCancelsBodyReadEvenWhenSdkDidNotPassAToken()
    {
        var meter = new SteamCdnTransferMeter();
        using var pause = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var slowBody = new BlockingBody();
        using var client = new HttpClient(new SteamCdnDownloadHandler(new FixtureHandler(() => new StreamContent(slowBody))));
        using var scope = SteamCdnDownloadHandler.TrackRequest(pause.Token, meter);
        using var response = await client.GetAsync("https://fixture.invalid/chunk", HttpCompletionOption.ResponseHeadersRead);
        using var destination = new MemoryStream();
        var read = response.Content.CopyToAsync(destination);
        await slowBody.ReadStarted.Task.WaitAsync(pause.Token);
        Assert.AreEqual(1, meter.Sample().ActiveTransfers);

        pause.Cancel();
        try
        {
            await read.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Fail("The canceled operation must stop the body read.");
        }
        catch (OperationCanceledException) { }
        Assert.AreEqual(0, meter.Sample().ActiveTransfers);
    }

    [TestMethod]
    public async Task LongRetryAfterBlocksAllSubsequentRequestsThroughTheDeadline()
    {
        var clock = new ManualClock();
        var policy = new SteamCdnRetryPolicy(clock);
        policy.ApplyRateLimit(new RetryConditionHeaderValue(TimeSpan.FromSeconds(100)), 0);
        policy.ApplyRateLimit(new RetryConditionHeaderValue(TimeSpan.FromSeconds(10)), 0);
        Assert.AreEqual(TimeSpan.FromSeconds(100), policy.RemainingCooldown);
        await Assert.ThrowsExceptionAsync<SteamCdnRateLimitException>(() => policy.WaitForDispatchAsync(CancellationToken.None));
        clock.Advance(TimeSpan.FromSeconds(60));
        await Assert.ThrowsExceptionAsync<SteamCdnRateLimitException>(() => policy.WaitForDispatchAsync(CancellationToken.None));
        clock.Advance(TimeSpan.FromSeconds(40));
        await policy.WaitForDispatchAsync(CancellationToken.None);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _elapsedTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _elapsedTicks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_elapsedTicks);
        public void Advance(TimeSpan elapsed) => _elapsedTicks += elapsed.Ticks;
    }

    private sealed class FixtureHandler(Func<HttpContent> content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content() });
    }

    private sealed class BlockingBody : MemoryStream
    {
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
