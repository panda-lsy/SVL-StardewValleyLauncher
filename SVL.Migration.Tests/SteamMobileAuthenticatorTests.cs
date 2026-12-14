using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Android;
using SVL.Avalonia.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class SteamMobileAuthenticatorTests
{
    [DataTestMethod]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public async Task SelectsAppApprovalOrGuardCode(bool preferCode, bool expectedAppApproval)
    {
        var statuses = new List<string>();
        var authenticator = new SvlSteamMobileAuthenticator(preferCode,
            (_, _) => Task.FromResult("fixture"), statuses.Add);
        authenticator.SetAttemptToken(CancellationToken.None);
        Assert.AreEqual(expectedAppApproval, await authenticator.AcceptDeviceConfirmationAsync());
        Assert.AreEqual(1, statuses.Count);
    }

    [TestMethod]
    public async Task RequestsDeviceOrEmailCodeAndReportsIncorrectCodes()
    {
        var prompts = new List<SteamMobileGuardPrompt>();
        var authenticator = new SvlSteamMobileAuthenticator(true, (prompt, _) =>
        {
            prompts.Add(prompt);
            return Task.FromResult("synthetic-code");
        }, _ => { });
        authenticator.SetAttemptToken(CancellationToken.None);
        Assert.AreEqual("synthetic-code", await authenticator.GetDeviceCodeAsync(true));
        Assert.AreEqual("synthetic-code", await authenticator.GetEmailCodeAsync("masked@example.test", false));
        Assert.IsFalse(prompts[0].IsEmail);
        Assert.IsTrue(prompts[0].PreviousCodeWasIncorrect);
        Assert.IsTrue(prompts[1].IsEmail);
        Assert.IsFalse(prompts[1].PreviousCodeWasIncorrect);
    }

    [TestMethod]
    public void DoesNotOpenAPromptAfterTheSessionIsCancelled()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var requests = 0;
        var authenticator = new SvlSteamMobileAuthenticator(true, (_, _) =>
        {
            requests++;
            return Task.FromResult("fixture");
        }, _ => { });
        authenticator.SetAttemptToken(cancellation.Token);
        Assert.ThrowsException<OperationCanceledException>(() => authenticator.GetDeviceCodeAsync(false));
        Assert.AreEqual(0, requests);
    }
}
