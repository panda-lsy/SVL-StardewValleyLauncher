using System.Net;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Services;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass, DoNotParallelize]
public sealed class ModProfileLanTests
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("svl-profile-lan-");
    [TestCleanup] public void Cleanup() => _root.Delete(true);

    private (ModProfiles Store, RescueMod Item) Side(string side)
    {
        var root = _root.CreateSubdirectory(side);
        var mods = root.CreateSubdirectory("Mods");
        var path = mods.CreateSubdirectory("Example").FullName;
        File.WriteAllText(Path.Combine(path, "manifest.json"), """{"UniqueID":"Example"}""");
        File.WriteAllText(Path.Combine(path, "config.json"), $"{{\"device\":\"{side}\"}}");
        return (new ModProfiles(mods.FullName, root.FullName), new RescueMod(path, "Example", "Example", "Example",
            "1.0", true, "", "", []));
    }

    [DataTestMethod]
    [DataRow(true, true)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(false, false)]
    public async Task DirectionAndConfigOptInAreIndependent(bool fromPc, bool configs)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var ct = timeout.Token;
        var sender = Side("source");
        var receiver = Side("target");
        var sent = sender.Store.Create("相同名称", [sender.Item], ["Example"]);
        var kept = receiver.Store.Create("相同名称", [receiver.Item], ["Example"]);
        receiver.Store.SetDefault(kept.Key);
        var path = Path.Combine(_root.FullName, "out.json");
        var received = Path.Combine(_root.FullName, "in.json");
        sender.Store.Export(sent.Key, path, [sender.Item], configs, ct);
        using var host = new FarmLan.Host(IPAddress.Loopback, null, null, modProfile: true);
        var qr = host.Qr.Replace("127.0.0.1", "192.168.1.5");
        var invitation = FarmLan.ReadModProfileQr(qr);
        Assert.ThrowsException<InvalidDataException>(() => FarmLan.ReadQr(qr));
        Assert.ThrowsException<InvalidDataException>(() => FarmLan.ReadModProfileQr(qr.Replace("SVLMODS1", "SVLFARM1")));
        var run = host.RunAsync(fromPc, fromPc ? path : received, null, ct);
        bool checkedPin = false, askedUpload = false;
        var uploaded = await FarmLan.ConnectAsync("127.0.0.1", invitation.Code, configs ? invitation.Pin : null,
            fromPc ? received : path, (fingerprint, _) => Task.FromResult(checkedPin = fingerprint == host.Check),
            _ => Task.FromResult(askedUpload = true), null, ct, modProfile: true);
        await run;
        Assert.AreEqual(!configs, checkedPin);
        Assert.AreEqual(!fromPc, uploaded);
        Assert.AreEqual(uploaded, askedUpload);
        CollectionAssert.AreEqual(File.ReadAllBytes(path), File.ReadAllBytes(received));
        var incoming = ModProfiles.ReadExchange(received);
        Assert.AreEqual(configs ? 1 : 0, incoming.Configs?.Count ?? 0);
        Assert.AreEqual(1, receiver.Store.Read().Length);
        var saved = receiver.Store.Import(incoming, [receiver.Item], ct, allowPending: true);
        Assert.AreNotEqual(kept.Name, saved.Name);
        Assert.AreEqual(kept.Key, receiver.Store.Read().Single(p => p.IsDefault).Key);
        var runId = receiver.Store.Prepare(saved.Key, [receiver.Item], ct);
        var copy = receiver.Store.TryResolve(runId)!;
        Assert.AreEqual(configs ? """{"device":"source"}""" : """{"device":"target"}""",
            File.ReadAllText(Path.Combine(copy, "Example", "config.json")));
        Assert.AreEqual("""{"device":"target"}""", File.ReadAllText(Path.Combine(receiver.Item.Path, "config.json")));
        Assert.AreEqual("""{"device":"source"}""", File.ReadAllText(Path.Combine(sender.Item.Path, "config.json")));
    }

    [TestMethod]
    public async Task RefusingPhoneUploadDoesNotCreateReceiverFile()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var path = Path.Combine(_root.FullName, "never.json");
        using var host = new FarmLan.Host(IPAddress.Loopback, null, null, modProfile: true);
        var run = host.RunAsync(false, path, null, timeout.Token);
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => FarmLan.ConnectAsync(
            "127.0.0.1", host.Code, null, path, (check, _) => Task.FromResult(check == host.Check),
            _ => Task.FromResult(false), null, timeout.Token, modProfile: true));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => run);
        Assert.IsFalse(File.Exists(path));
    }

    [TestMethod]
    public async Task CannotReuseFarmTrustOrRemoteAddressForProfileSync()
    {
        var pairing = new FarmPairing(_root.FullName);
        Assert.ThrowsException<ArgumentException>(() => new FarmLan.Host(IPAddress.Loopback, pairing, null, true));
        await Assert.ThrowsExceptionAsync<ArgumentException>(() => FarmLan.ConnectAsync("invalid", "", null, "",
            (_, _) => Task.FromResult(true), _ => Task.FromResult(true), null, default, external: true, modProfile: true));
        Assert.IsFalse(pairing.Exists);
    }

    [TestMethod]
    public async Task OversizeHeaderIsRejectedBeforePayloadAndTemporaryFileRemoved()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var path = Path.Combine(_root.FullName, "oversize.json");
        var header = new byte[40];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(header, 16L * 1024 * 1024 + 1);
        using var stream = new MemoryStream(header);
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => FarmLan.TransferAsync(stream, false, path,
            null, _ => throw new AssertFailedException("不应重试超限方案"), false, timeout.Token, modProfile: true));
        Assert.IsFalse(File.Exists(path));
    }

    [TestMethod]
    public async Task SaveSessionCannotSendDataIntoProfileReceiver()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var path = Path.Combine(_root.FullName, "wrong.json");
        var source = Path.Combine(_root.FullName, "farm.zip");
        File.WriteAllText(source, "save fixture");
        using var host = new FarmLan.Host(IPAddress.Loopback);
        var serving = host.RunAsync(true, source, null, timeout.Token);
        try
        {
            await FarmLan.ConnectAsync("127.0.0.1", host.Code, null, path,
                (_, _) => throw new AssertFailedException("不应请求配对不同类型的同步"),
                _ => Task.FromResult(false), null, timeout.Token, modProfile: true);
            Assert.Fail("不应允许错误类型的传输");
        }
        catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException) { }
        finally
        {
            timeout.Cancel();
            try { await serving; } catch (OperationCanceledException) { }
        }
        Assert.IsFalse(File.Exists(path));
    }
}
