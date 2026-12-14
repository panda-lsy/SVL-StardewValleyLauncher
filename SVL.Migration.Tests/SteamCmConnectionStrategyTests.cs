using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class SteamCmConnectionStrategyTests
{
    private static readonly Uri[] Candidates =
    [
        new("wss://first.steamserver.net:443/cmsocket/"),
        new("wss://second.steamserver.net:27025/cmsocket/")
    ];

    [TestMethod]
    public async Task RetriesConnectionOrChallengeFailureAndReturnsSuccessfulSession()
    {
        var attempts = new List<Uri>();
        var result = await SteamCmConnectionStrategy.ConnectAsync(
            Candidates,
            (uri, _) =>
            {
                attempts.Add(uri);
                return attempts.Count == 1
                    ? Task.FromException<string>(new IOException("connection closed"))
                    : Task.FromResult("challenge ready");
            }, null, CancellationToken.None);

        Assert.AreEqual("challenge ready", result);
        CollectionAssert.AreEqual(Candidates, attempts);
    }

    [TestMethod]
    public async Task CancellationStopsFurtherAttempts()
    {
        using var cancellation = new CancellationTokenSource();
        var attempts = 0;
        try
        {
            await SteamCmConnectionStrategy.ConnectAsync<string>(Candidates, (_, token) =>
            {
                attempts++;
                cancellation.Cancel();
                throw new OperationCanceledException(token);
            }, null, cancellation.Token);
            Assert.Fail("取消应中断节点连接。");
        }
        catch (OperationCanceledException) { }
        Assert.AreEqual(1, attempts);
    }

    [TestMethod]
    public async Task ProgrammingErrorsAreNotRetried()
    {
        var attempts = 0;
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
            SteamCmConnectionStrategy.ConnectAsync<string>(Candidates, (_, _) =>
            {
                attempts++;
                throw new InvalidOperationException("unexpected state");
            }, null, CancellationToken.None));
        Assert.AreEqual(1, attempts);
    }

    [TestMethod]
    public async Task ReportsFailureAfterAllCandidatesHaveBeenTried()
    {
        var attempts = 0;
        var failure = await Assert.ThrowsExceptionAsync<IOException>(() =>
            SteamCmConnectionStrategy.ConnectAsync<string>(Candidates, (_, _) =>
            {
                attempts++;
                return Task.FromException<string>(new IOException("connection closed"));
            }, null, CancellationToken.None));
        Assert.AreEqual(2, attempts);
        StringAssert.Contains(failure.Message, "2 个候选节点");
    }
}
