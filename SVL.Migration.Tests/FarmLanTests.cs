using System.Net;
using System.Security.Authentication;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass, DoNotParallelize]
public sealed class FarmLanTests
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("svl-lan-test-");
    [TestCleanup] public void Cleanup() => root.Delete(true);

    [DataTestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public async Task FarmRoundTripRequiresApprovalAndCanUndo(bool fromHost, bool qr)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var ct = timeout.Token;
        const string slot = "夏季_789";
        string seed = Path.Combine(root.FullName, "source");
        string target = Path.Combine(root.FullName, "target");
        string archive = Path.Combine(root.FullName, "offer.zip");
        string incoming = Path.Combine(root.FullName, "incoming.zip");
        string Farm(string folder, int day)
        {
            string path = Directory.CreateDirectory(Path.Combine(folder, "Saves", slot)).FullName;
            File.WriteAllText(Path.Combine(path, "SaveGameInfo"), "<Farmer><name>林</name></Farmer>");
            File.WriteAllText(Path.Combine(path, slot), $"<SaveGame><player><name>林</name></player><year>2</year><dayOfMonth>{day}</dayOfMonth></SaveGame>");
            return path;
        }
        var a = Farm(seed, 9);
        var b = Farm(target, 8);
        File.WriteAllBytes(Path.Combine(a, "extra"), System.Security.Cryptography.RandomNumberGenerator.GetBytes(180000));
        using (var sender = new PcSaveLibrary(seed))
        {
            sender.WriteTransfer(slot, archive);
            Assert.AreEqual(0, sender.Backups(slot).Count);
        }
        using var host = new FarmLan.Host(IPAddress.Loopback);
        var invitation = FarmLan.ReadQr(host.Qr.Replace("127.0.0.1", "192.168.1.5"));
        var run = host.RunAsync(fromHost, fromHost ? archive : incoming, null, ct);
        int manual = 0, upload = 0;
        var sent = await FarmLan.ConnectAsync("127.0.0.1", invitation.Code, qr ? invitation.Pin : null,
            fromHost ? incoming : archive,
            check => { manual++; return Task.FromResult(host.Check == check); },
            () => { upload++; return Task.FromResult(true); }, null, ct);
        await run;
        Assert.AreEqual(!fromHost, sent);
        Assert.AreEqual(qr ? 0 : 1, manual);
        Assert.AreEqual(fromHost ? 0 : 1, upload);
        CollectionAssert.AreEqual(File.ReadAllBytes(archive), File.ReadAllBytes(incoming));
        using var receiver = new PcSaveLibrary(target);
        var preview = receiver.PreviewImport(incoming);
        Assert.IsTrue(preview.Overwrites);
        Assert.IsFalse(preview.Identical);
        StringAssert.Contains(preview.CurrentDescription, "8 日");
        StringAssert.Contains(preview.Description, "9 日");
        Assert.IsFalse(File.Exists(Path.Combine(b, "extra")));
        receiver.Apply(preview);
        Assert.IsTrue(receiver.PreviewImport(incoming).Identical);
        CollectionAssert.AreEqual(File.ReadAllBytes(Path.Combine(a, "extra")), File.ReadAllBytes(Path.Combine(b, "extra")));
        receiver.Apply(receiver.PreviewBackup(receiver.Backups(slot).Single()));
        Assert.IsFalse(File.Exists(Path.Combine(b, "extra")));
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => host.RunAsync(true, archive, null, ct));
    }

    [TestMethod]
    public async Task BadPinWrongCodeAndRejectedCheckNeverReleaseFile()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var token = stop.Token;
        using var host = new FarmLan.Host(IPAddress.Loopback);
        var file = Path.Combine(root.FullName, "reject.zip");
        var run = host.RunAsync(false, file, null, token);
        int uploads = 0;
        Task<bool> Try(string code, byte[] pin, bool accept) => FarmLan.ConnectAsync("127.0.0.1", code,
            pin, file, _ => Task.FromResult(accept), () => { uploads++; return Task.FromResult(true); }, null, token);
        await Assert.ThrowsExceptionAsync<AuthenticationException>(() => Try(host.Code, new byte[32], true));
        await Assert.ThrowsExceptionAsync<IOException>(() => Try(host.Code == "11111111" ? "22222222" : "11111111", null, true));
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => Try(host.Code, null, false));
        await Assert.ThrowsExceptionAsync<IOException>(() => Try(host.Code == "11111111" ? "22222222" : "11111111", null, true));
        await Assert.ThrowsExceptionAsync<IOException>(() => run);
        Assert.AreEqual(0, uploads);
        Assert.IsFalse(File.Exists(file));
    }

    [TestMethod]
    public async Task CancellationReleasesListener()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var host = new FarmLan.Host(IPAddress.Loopback);
        var run = host.RunAsync(false, Path.Combine(root.FullName, "never.zip"), null, stop.Token);
        stop.Cancel();
        try { await run; Assert.Fail("必须取消"); } catch (OperationCanceledException) { }
        using var reopened = new FarmLan.Host(IPAddress.Loopback);
    }

    [DataTestMethod]
    [DataRow("https://example.com")]
    [DataRow("127.0.0.1")]
    [DataRow("1.1.1.1")]
    [DataRow("10.1")]
    [DataRow("192.168.1.1:123")]
    [DataRow("169.254.169.254")]
    public void QrRejectsNonLanAndAmbiguousAddresses(string ip)
    {
        Assert.ThrowsException<InvalidDataException>(() => FarmLan.ReadQr($"SVLFARM1|{ip}|09876543|{new string('A', 64)}"));
    }
}
