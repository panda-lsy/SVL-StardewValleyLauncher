using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class SteamAuthSessionRecoveryTests
{
    [TestMethod]
    public async Task ReconnectsAndContinuesTheOriginalApprovalSession()
    {
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnects = 0;
        var polls = 0;
        lost.SetResult();
        var sessionIdentity = new object();
        var result = await SteamAuthSessionRecovery.WaitForResultAsync(
            token => ++polls == 1 ? WaitUntilCancelled(token) : Task.FromResult(sessionIdentity),
            () => lost.Task,
            () => reconnects > 0,
            ex => ex is IOException,
            (_, _) =>
            {
                reconnects++;
                lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return Task.CompletedTask;
            }, CancellationToken.None);
        Assert.AreSame(sessionIdentity, result);
        Assert.AreEqual(1, reconnects);
        Assert.AreEqual(2, polls);
    }

    [TestMethod]
    public async Task KeepsApprovalWhenConnectionIsLostAtTheSameTime()
    {
        var reconnects = 0;
        var result = await SteamAuthSessionRecovery.WaitForResultAsync(
            _ => Task.FromResult("approved"), () => Task.CompletedTask, () => false,
            ex => ex is IOException, (_, _) => { reconnects++; return Task.CompletedTask; },
            CancellationToken.None);
        Assert.AreEqual("approved", result);
        Assert.AreEqual(0, reconnects);
    }

    [TestMethod]
    public async Task KeepsAnApprovalAlreadyInFlightWhenConnectionDrops()
    {
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnects = 0;
        var wait = SteamAuthSessionRecovery.WaitForResultAsync(
            token => { token.Register(() => cancelled.TrySetResult()); return pending.Task; },
            () => lost.Task, () => false, ex => ex is IOException,
            (_, _) => { reconnects++; return Task.CompletedTask; }, CancellationToken.None);
        lost.SetResult();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        pending.SetResult("approved");
        Assert.AreEqual("approved", await wait);
        Assert.AreEqual(0, reconnects);
    }

    [TestMethod]
    public async Task DoesNotRetryAnAuthenticationRejection()
    {
        var reconnects = 0;
        await Assert.ThrowsExceptionAsync<UnauthorizedAccessException>(() =>
            SteamAuthSessionRecovery.WaitForResultAsync<string>(
                _ => Task.FromException<string>(new UnauthorizedAccessException("rejected")),
                () => new TaskCompletionSource().Task, () => true, ex => ex is IOException,
                (_, _) => { reconnects++; return Task.CompletedTask; }, CancellationToken.None));
        Assert.AreEqual(0, reconnects);
    }

    [TestMethod]
    public async Task CancellationClosesTheActivePromptWithoutReconnecting()
    {
        using var cancellation = new CancellationTokenSource();
        var reconnects = 0;
        var wait = SteamAuthSessionRecovery.WaitForResultAsync(
            WaitUntilCancelled, () => new TaskCompletionSource().Task, () => true,
            ex => ex is IOException, (_, _) => { reconnects++; return Task.CompletedTask; },
            cancellation.Token);
        cancellation.Cancel();
        try { await wait; Assert.Fail("取消应结束当前验证。"); }
        catch (OperationCanceledException) { }
        Assert.AreEqual(0, reconnects);
    }

    [TestMethod]
    public async Task RetriesFailedReconnectWithoutReplacingAuthorizationSession()
    {
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lost.SetResult();
        var reconnects = 0;
        var polls = 0;
        var session = new object();
        var result = await SteamAuthSessionRecovery.WaitForResultAsync(
            token => ++polls == 1 ? WaitUntilCancelled(token) : Task.FromResult(session),
            () => lost.Task, () => reconnects >= 2, ex => ex is IOException,
            (_, _) =>
            {
                if (++reconnects == 1) throw new IOException("temporary network failure");
                lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return Task.CompletedTask;
            }, CancellationToken.None);
        Assert.AreSame(session, result);
        Assert.AreEqual(2, reconnects);
        Assert.AreEqual(2, polls);
    }

    [TestMethod]
    public async Task StopsAfterRepeatedFailedReconnects()
    {
        var reconnects = 0;
        var error = await Assert.ThrowsExceptionAsync<IOException>(() =>
            SteamAuthSessionRecovery.WaitForResultAsync(
                WaitUntilCancelled, () => Task.CompletedTask, () => false, ex => ex is IOException,
                (_, _) => { reconnects++; throw new IOException("temporary network failure"); },
                CancellationToken.None, maxReconnects: 2));
        Assert.AreEqual(2, reconnects);
        Assert.IsInstanceOfType(error.InnerException, typeof(IOException));
    }

    [TestMethod]
    public async Task StopsAfterTheConfiguredNumberOfReconnects()
    {
        var reconnects = 0;
        var error = await Assert.ThrowsExceptionAsync<IOException>(() =>
            SteamAuthSessionRecovery.WaitForResultAsync(
                WaitUntilCancelled, () => Task.CompletedTask, () => false,
                ex => ex is IOException, (_, _) => { reconnects++; return Task.CompletedTask; },
                CancellationToken.None, maxReconnects: 2));
        Assert.AreEqual(2, reconnects);
        StringAssert.Contains(error.Message, "多次中断");
    }

    private static async Task<object> WaitUntilCancelled(CancellationToken token)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
        return new object();
    }
}
