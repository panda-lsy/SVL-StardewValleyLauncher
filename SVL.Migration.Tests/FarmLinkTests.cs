#nullable enable
using System.Net;
using System.Security.Authentication;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass, DoNotParallelize]
public class FarmLinkTests
{
    private readonly string root = Directory.CreateTempSubdirectory("svl-test-pair-").FullName;
    [TestCleanup] public void Cleanup() => Directory.Delete(root, true);

    [TestMethod]
    public async Task TrustedPairSurvivesRestartRejectsOtherPhonesAndCannotDowngrade()
    {
        var pc = Path.Combine(root, "pc");
        var phone = Path.Combine(root, "phone");
        var archive = Path.Combine(root, "source");
        File.WriteAllText(archive, "temporary archive");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(28));
        var token = stop.Token;
        Task<bool> Connect(string name, string code, FarmPairing? p, bool first = false) =>
            FarmLan.ConnectAsync("127.0.0.1", code, null, Path.Combine(root, name),
                _ => first ? Task.FromResult(true) : throw new AssertFailedException("unexpected manual approval"),
                () => Task.FromResult(false), null, token, p);

        using (var host = new FarmLan.Host(IPAddress.Loopback, new FarmPairing(pc), null))
        {
            var run = host.RunAsync(true, archive, null, token);
            await Assert.ThrowsExceptionAsync<IOException>(() => Connect("one-sided", host.Code, null, true));
            Assert.IsFalse(new FarmPairing(pc).Exists);
            await Connect("initial", host.Code, new FarmPairing(phone), true);
            await run;
        }
        Assert.IsTrue(new FarmPairing(pc).Exists);
        Assert.IsTrue(new FarmPairing(phone).Exists);
        using (var host = new FarmLan.Host(IPAddress.Loopback, new FarmPairing(pc), null))
        {
            var run = host.RunAsync(true, archive, null, token);
            await Assert.ThrowsExceptionAsync<IOException>(() => Connect("other", host.Code, null, true));
            await Connect("reconnected", "", new FarmPairing(phone));
            await run;
        }
        Assert.AreEqual(File.ReadAllText(archive), File.ReadAllText(Path.Combine(root, "reconnected")));
        Assert.IsFalse(File.Exists(Path.Combine(root, "other")));
        new FarmPairing(pc).Forget();
        using (var host = new FarmLan.Host(IPAddress.Loopback))
        {
            var run = host.RunAsync(true, archive, null, token);
            await Assert.ThrowsExceptionAsync<AuthenticationException>(() => Connect("changed-pc", "", new FarmPairing(phone)));
            stop.Cancel();
            try { await run; Assert.Fail(); } catch (OperationCanceledException) { }
        }
        new FarmPairing(phone).Forget();
        Assert.IsFalse(new FarmPairing(phone).Exists);
    }

    [TestMethod]
    public void TunnelQrRequiresExplicitOptInAndKeepsExternalPort()
    {
        using var host = new FarmLan.Host(IPAddress.Loopback, null, "Tunnel.Example.com:45327");
        Assert.ThrowsException<InvalidDataException>(() => FarmLan.ReadQr(host.Qr));
        var qr = FarmLan.ReadQr(host.Qr, true);
        Assert.AreEqual("tunnel.example.com:45327", qr.Address);
        Assert.AreEqual(host.Code, qr.Code);
        Assert.AreEqual(host.Check, FarmLan.Fingerprint(qr.Pin));
        Assert.AreEqual(43871, FarmEndpoint.Parse("203.0.113.7").Port);
        Assert.AreEqual("203.0.113.7:45678", FarmEndpoint.Parse("203.0.113.7： 45678").ToString());
    }

    [DataTestMethod]
    [DataRow("https://server.example")]
    [DataRow("127.0.0.1:80")]
    [DataRow("169.254.169.254")]
    [DataRow("10.1")]
    [DataRow("1.2.3.4:0")]
    [DataRow("user@host.example:33")]
    [DataRow("host.example:65536")]
    [DataRow("host.example:3/abc")]
    public void RejectInvalidEndpoint(string value) =>
        Assert.ThrowsException<InvalidDataException>(() => FarmEndpoint.Parse(value));

    private const string Slot = "Link_700";
    [TestMethod]
    public void CancelingSnapshotRemovesOnlyItsOwnFile()
    {
        Write(root, 2);
        string path = Path.Combine(root, "transfer.zip");
        using var cancel = new CancellationTokenSource();
        bool cancelDuringPreparation = false;
        using var sender = new PcSaveLibrary(root, () =>
        {
            if (cancelDuringPreparation) cancel.Cancel();
            return false;
        });
        cancelDuringPreparation = true;
        Assert.ThrowsException<OperationCanceledException>(() => sender.WriteTransfer(Slot, path, cancel.Token));
        Assert.IsFalse(File.Exists(path));
        cancelDuringPreparation = false;
        File.WriteAllText(path, "existing");
        Assert.ThrowsException<IOException>(() => sender.WriteTransfer(Slot, path));
        Assert.AreEqual("existing", File.ReadAllText(path));
    }

    [TestMethod]
    public void OnlySuccessfulImportChangesSelection()
    {
        Write(root, 2);
        var path = Path.Combine(root, "transfer.zip");
        using (var sender = new PcSaveLibrary(root)) sender.WriteTransfer(Slot, path);
        using var receiver = new PcSaveLibrary(Path.Combine(root, "other"));
        var preview = receiver.PreviewImport(path);
        Assert.IsNull(receiver.AppliedSlot);
        receiver.Apply(preview);
        Assert.AreEqual(Slot, receiver.AppliedSlot);
    }

    private void Write(string data, int day, string season = "spring", int year = 2)
    {
        var dir = Directory.CreateDirectory(Path.Combine(data, "Saves", Slot)).FullName;
        File.WriteAllText(Path.Combine(dir, "SaveGameInfo"), "<Farmer><name>测试</name></Farmer>");
        File.WriteAllText(Path.Combine(dir, Slot), $"<SaveGame><player><name>测试</name></player><year>{year}</year><currentSeason>{season}</currentSeason><dayOfMonth>{day}</dayOfMonth></SaveGame>");
    }

    [DataTestMethod]
    [DataRow(1,"spring",2,FarmDifference.LocalNewer)]
    [DataRow(28,"winter",1,FarmDifference.LocalNewer)]
    [DataRow(2,"spring",2,FarmDifference.SameDay)]
    [DataRow(1,"summer",2,FarmDifference.IncomingNewer)]
    [DataRow(1,"spring",3,FarmDifference.IncomingNewer)]
    [DataRow(30,"spring",2,FarmDifference.Unknown)]
    [DataRow(2,"unknown",2,FarmDifference.Unknown)]
    public void ComparesInGameDatesAndSidecars(int day, string season, int year, FarmDifference expected)
    {
        string other = Path.Combine(root, "other"), zip = Path.Combine(root, "file.zip");
        Write(root, 2);
        Write(other, day, season, year);
        File.WriteAllText(Path.Combine(other, "Saves", Slot, "mod.json"), "{}");
        using (var source = new PcSaveLibrary(other)) source.WriteTransfer(Slot, zip);
        using var target = new PcSaveLibrary(root);
        var view = target.PreviewImport(zip);
        Assert.AreEqual(expected, view.Difference);
        Assert.AreEqual(expected != FarmDifference.IncomingNewer, view.Risk);
        Assert.IsFalse(File.Exists(Path.Combine(root, "Saves", Slot, "mod.json")));
    }

    [TestMethod]
    public void ExitReminderIsOptOutOneShotAndIndependentOfBackup()
    {
        using (var session = new PcSaveLibrary(root))
        {
            session.AutoEnabled = false;
            session.BeforeGame();
            Write(root, 3);
        }
        Assert.IsTrue(PcSaveLibrary.HasSession(root));
        using var reader = new PcSaveLibrary(root);
        CollectionAssert.AreEqual(new[] { Slot }, reader.TakeChangedFarms().ToArray());
        Assert.AreEqual(0, reader.TakeChangedFarms().Count);
        reader.BeforeGame();
        Assert.AreEqual(0, reader.TakeChangedFarms().Count);
        reader.BeforeGame();
        File.WriteAllText(Path.Combine(root, "Saves", Slot, "moddata"), "123");
        Assert.AreEqual(1, reader.TakeChangedFarms().Count);
        reader.RemindAfterGame = false;
        reader.BeforeGame();
        Write(root, 4);
        Assert.IsFalse(PcSaveLibrary.HasSession(root));
        Assert.AreEqual(0, reader.TakeChangedFarms().Count);
    }
}
