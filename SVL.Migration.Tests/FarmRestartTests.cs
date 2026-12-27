using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass, DoNotParallelize]
public class FarmRestartTests
{
    private readonly string root = Directory.CreateTempSubdirectory("svl-restart-").FullName;
    [TestCleanup] public void Cleanup() => Directory.Delete(root, true);

    private class Meter : List<int>, IProgress<int>
    {
        public void Report(int value) => Add(value);
    }

    private static byte[] Header(byte[] data)
    {
        byte[] header = new byte[40];
        BinaryPrimitives.WriteInt64BigEndian(header, data.Length);
        SHA256.HashData(data, header.AsSpan(8));
        return header;
    }

    private static void Seed(FarmPairing peer, byte[] pin, byte[] data, byte[] bytes)
    {
        using var snapshot = peer.OpenDownload();
        using var file = snapshot.Open(pin, Header(data));
        file.Write(bytes);
    }

    [TestMethod]
    [DataRow(true, "ok", 25)]
    [DataRow(false, "ok", 25)]
    [DataRow(true, "corrupt", 0)]
    [DataRow(false, "different", 0)]
    [DataRow(true, "identity", 0)]
    [DataRow(false, "expired", 0)]
    [DataRow(true, "complete", 99)]
    public async Task OnlyReuseProvenWholeBlocksAfterNewInvitation(bool toPhone, string variant, int initial)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var src = Path.Combine(root, "source");
        var dst = Path.Combine(root, "target");
        var pc = Path.Combine(root, "pc");
        var phone = Path.Combine(root, "phone");
        var bytes = RandomNumberGenerator.GetBytes(256 * 1024);
        File.WriteAllBytes(src, bytes);
        byte[] pin;
        using (var host = new FarmLan.Host(IPAddress.Loopback, new FarmPairing(pc), null))
        {
            pin = Convert.FromHexString(host.Qr.Split('|')[3]);
            var run = host.RunAsync(true, src, null, ct);
            await FarmLan.ConnectAsync("127.0.0.1", host.Code, pin, dst, _ => Task.FromResult(false),
                () => Task.FromResult(false), null, ct, new FarmPairing(phone));
            await run;
        }
        File.Delete(dst);
        var receiver = new FarmPairing(toPhone ? phone : pc);
        var slice = variant == "complete" ? bytes : bytes[..(65536 + 97)];
        if (variant == "corrupt") slice[519] ^= 3;
        Seed(receiver, variant == "identity" ? new byte[32] : pin,
            variant == "different" ? new byte[bytes.Length] : bytes, slice);
        if (variant == "expired")
            File.SetLastWriteTimeUtc(Directory.GetFiles(pc, "*.part").Single(), DateTime.UtcNow.AddDays(-2));

        var server = new Meter();
        var client = new Meter();
        using var restarted = new FarmLan.Host(IPAddress.Loopback, new FarmPairing(pc), null);
        var task = restarted.RunAsync(toPhone, toPhone ? src : dst, server, ct);
        await FarmLan.ConnectAsync("127.0.0.1", "", null, toPhone ? dst : src,
            _ => Task.FromResult(false), () => Task.FromResult(true), client, ct, new FarmPairing(phone));
        await task;
        foreach (var meter in new[] { server, client })
        {
            Assert.AreEqual(initial, meter[0]);
            Assert.AreEqual(100, meter[^1]);
        }
        CollectionAssert.AreEqual(bytes, File.ReadAllBytes(dst));
        Assert.IsFalse(receiver.HasPendingDownload);
    }

    private sealed class RecordingWire(byte[] input) : MemoryStream(input)
    {
        public readonly MemoryStream Sent = new();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) =>
            Sent.WriteAsync(buffer, token);
    }

    [TestMethod]
    public async Task LocalPromotionFailureKeepsSnapshotWithoutAcknowledgingSuccess()
    {
        var peer = new FarmPairing(root);
        var pin = new byte[32];
        peer.SavePhone(pin, new byte[32], "");
        var data = new byte[16384];
        var target = Path.Combine(root, "missing", "farm.zip");
        using var wire = new RecordingWire([.. Header(data), .. data, 2]);
        var progress = new Meter();
        try
        {
            await FarmLan.TransferAsync(wire, false, target, progress, _ => throw new AssertFailedException(),
                true, default, persistent: peer, pin: pin);
            Assert.Fail("A missing destination must fail locally.");
        }
        catch (IOException) { }
        Assert.AreEqual(16L, wire.Sent.Length, "Only the offset and block acknowledgement may be sent.");
        Assert.IsFalse(progress.Contains(100));
        Assert.IsTrue(peer.HasPendingDownload);
        Assert.IsFalse(File.Exists(target));
    }

    [TestMethod]
    public async Task LostFinalReceiptReplaysAfterPromotionWithoutReopeningPartial()
    {
        var peer = new FarmPairing(root);
        var pin = new byte[32];
        peer.SavePhone(pin, new byte[32], "");
        var data = RandomNumberGenerator.GetBytes(16385);
        var target = Path.Combine(root, "farm.zip");
        using var first = new RecordingWire([.. Header(data), .. data]);
        using var retry = new RecordingWire([.. Header(data), 1, 2]);
        var progress = new Meter();
        await FarmLan.TransferAsync(first, false, target, progress, _ =>
        {
            Assert.IsTrue(File.Exists(target));
            return Task.FromResult<Stream>(retry);
        }, true, default, persistent: peer, pin: pin);
        CollectionAssert.AreEqual(Header(data).Append((byte)1).ToArray(), retry.Sent.ToArray());
        CollectionAssert.AreEqual(data, File.ReadAllBytes(target));
        Assert.AreEqual(1, progress.Count(x => x == 100));
        Assert.IsFalse(peer.HasPendingDownload);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PauseWhileWaitingForFinalReceiptRestoresVerifiedBytes(bool pause)
    {
        var peer = new FarmPairing(root) { KeepDownloadOnCancel = pause };
        var pin = new byte[32];
        peer.SavePhone(pin, new byte[32], "");
        var data = RandomNumberGenerator.GetBytes(16385);
        var target = Path.Combine(root, "farm.zip");
        using var wire = new RecordingWire([.. Header(data), .. data]);
        using var stop = new CancellationTokenSource();
        try
        {
            await FarmLan.TransferAsync(wire, false, target, null, _ =>
            {
                Assert.IsTrue(File.Exists(target));
                stop.Cancel();
                return Task.FromCanceled<Stream>(stop.Token);
            }, true, stop.Token, persistent: peer, pin: pin);
            Assert.Fail("Cancellation must stop the transfer.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Assert.IsFalse(File.Exists(target));
        Assert.AreEqual(pause, peer.HasPendingDownload);
        if (pause) CollectionAssert.AreEqual(data, File.ReadAllBytes(Directory.GetFiles(root, "*.part").Single()));
    }

    [TestMethod]
    public async Task BusyReceiveSlotCannotBeForgottenOrMistakenForNetworkFailure()
    {
        var peer = new FarmPairing(root);
        var pin = new byte[32];
        peer.SavePhone(pin, new byte[32], "");
        var data = new byte[16384];
        var target = Path.Combine(root, "farm.zip");
        using var wire = new RecordingWire([.. Header(data), .. data, 2]);
        using (var active = peer.OpenDownload())
        {
            using var file = active.Open(pin, Header(data));
            file.Write(data);
            Assert.ThrowsException<IOException>(peer.Forget);
            try
            {
                await FarmLan.TransferAsync(wire, false, target, null, _ => throw new AssertFailedException(),
                    true, default, persistent: peer, pin: pin);
                Assert.Fail("The receive slot must be exclusive.");
            }
            catch (IOException) { }
        }
        Assert.IsTrue(peer.Exists);
        Assert.IsTrue(peer.HasPendingDownload);
        Assert.AreEqual(0L, wire.Sent.Length);
    }

    // Cancel just after the first complete block, while its acknowledgement is being written.
    private sealed class ReceiveWire(byte[] input, CancellationTokenSource stop) : MemoryStream(input)
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            if (Position > 40) stop.Cancel();
            return ValueTask.CompletedTask;
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OnlyPauseKeepsAnInterruptedDownload(bool pause)
    {
        var peer = new FarmPairing(root) { KeepDownloadOnCancel = pause };
        var pin = new byte[32];
        peer.SavePhone(pin, new byte[32], "");
        var data = new byte[65536];
        using var stop = new CancellationTokenSource();
        using var wire = new ReceiveWire([..Header(data), ..data], stop);
        var target = Path.Combine(root, "farm.zip");
        try
        {
            await FarmLan.TransferAsync(wire, false, target, null, _ => throw new AssertFailedException(),
                true, stop.Token, persistent: peer, pin: pin);
            Assert.Fail("Cancellation must not be reported as success.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Assert.IsFalse(File.Exists(target));
        Assert.AreEqual(pause, peer.HasPendingDownload);
        if (pause) Assert.AreEqual(16384L, new FileInfo(Directory.GetFiles(root, "*.part").Single()).Length);
        peer.DiscardDownload();
        Assert.IsFalse(peer.HasPendingDownload);
        Assert.IsTrue(peer.Exists);
    }

    [TestMethod]
    public void OnlyOwnPartialIsClearedOnForget()
    {
        var phone = new FarmPairing(root);
        var pin = new byte[32];
        phone.SavePhone(pin, new byte[32], "");
        File.WriteAllText(Path.Combine(root, "other.part"), "untouched");
        Seed(phone, pin, new byte[40000], new byte[32768]);
        Assert.IsTrue(phone.HasPendingDownload);
        phone.Forget();
        Assert.IsFalse(phone.Exists);
        Assert.AreEqual(1, Directory.GetFiles(root, "*.part").Length);
        Assert.AreEqual("untouched", File.ReadAllText(Path.Combine(root, "other.part")));
    }

    [TestMethod]
    public void RepackingIdenticalSaveIsDeterministic()
    {
        const string slot = "Test_700";
        var dir = Path.Combine(root, "Saves", slot);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, slot), "<SaveGame><player><name>Test</name></player></SaveGame>");
        File.WriteAllText(Path.Combine(dir, "SaveGameInfo"), "<Farmer><name>Test</name></Farmer>");
        using var library = new PcSaveLibrary(root);
        var a = Path.Combine(root, "a.zip");
        var b = Path.Combine(root, "b.zip");
        library.WriteTransfer(slot, a);
        library.WriteTransfer(slot, b);
        using var archive = System.IO.Compression.ZipFile.OpenRead(b);
        Assert.AreEqual(2000, archive.Entries[0].LastWriteTime.Year);
        CollectionAssert.AreEqual(File.ReadAllBytes(a), File.ReadAllBytes(b));
    }
}
