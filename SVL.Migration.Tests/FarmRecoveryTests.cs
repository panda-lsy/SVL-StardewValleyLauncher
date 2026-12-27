using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;
using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SVL.Migration.Tests;

[TestClass, DoNotParallelize]
public sealed class FarmRecoveryTests
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("svl-farm-resume-");

    [TestCleanup]
    public void Cleanup() => root.Delete(true);

    // Script the duplex stream after TLS authentication. Each attempt has independent wire bytes.
    private class Wire(byte[] reads) : MemoryStream(reads)
    {
        public readonly MemoryStream Sent = new();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) =>
            Sent.WriteAsync(buffer, token);
    }

    private static byte[] Offset(long value)
    {
        var b = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(b, value);
        return b;
    }

    private static byte[] Header(byte[] bytes) => [.. Offset(bytes.Length), .. SHA256.HashData(bytes)];

    private sealed class SilentRelay(byte[] reads) : Wire(reads)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (Position == Length) await Task.Delay(Timeout.Infinite, token);
            return await base.ReadAsync(buffer, token);
        }
    }

    private sealed class Meter : List<int>, IProgress<int>
    {
        public void Report(int value) => Add(value);
    }

    // Simulate a small transport buffer. The second block cannot be written until
    // the sender drains the first acknowledgement, even though its window is larger.
    private sealed class ConstrainedWire(byte[] reads) : Wire(reads)
    {
        private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            int n = await base.ReadAsync(buffer, token);
            if (Position >= 16) drained.TrySetResult();
            return n;
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            if (Sent.Length >= 40 + 16384) await drained.Task.WaitAsync(token);
            await base.WriteAsync(buffer, token);
        }
    }

    private static byte[] Confirmations(long start, long length)
    {
        var offsets = new List<byte>();
        while (start < length)
        {
            start = Math.Min(length, start + 16384);
            offsets.AddRange(Offset(start));
        }
        return offsets.ToArray();
    }

    [TestMethod]
    public async Task SenderDrainsAcknowledgementsWhileWritesAreBackpressured()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var path = Path.Combine(root.FullName, "slow.zip");
        var data = RandomNumberGenerator.GetBytes(65537);
        File.WriteAllBytes(path, data);
        using var wire = new ConstrainedWire([.. Offset(0), .. Confirmations(0, data.Length), 1]);
        await FarmLan.TransferAsync(wire, true, path, null, _ => throw new InvalidOperationException(), true, limit.Token);
        CollectionAssert.AreEqual(data, wire.Sent.ToArray()[40..^1]);
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task MultiWindowTlsTransferReportsOneVerifiedCompletionPerPeer(bool fromHost)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var data = RandomNumberGenerator.GetBytes(2 * 1024 * 1024 + 13);
        var source = Path.Combine(root.FullName, "source.zip");
        var target = Path.Combine(root.FullName, "target.zip");
        File.WriteAllBytes(source, data);
        using var host = new FarmLan.Host(IPAddress.Loopback);
        var pc = new Meter();
        var phone = new Meter();
        var run = host.RunAsync(fromHost, fromHost ? source : target, pc, limit.Token);
        var connect = FarmLan.ConnectAsync("127.0.0.1", host.Code, Convert.FromHexString(host.Qr.Split('|')[3]),
            fromHost ? target : source, _ => Task.FromResult(false), () => Task.FromResult(true), phone, limit.Token);
        await Task.WhenAll(run, connect);
        CollectionAssert.AreEqual(data, File.ReadAllBytes(target));
        foreach (var meter in new[] { pc, phone })
        {
            Assert.AreEqual(0, meter[0]);
            Assert.AreEqual(100, meter[^1]);
            CollectionAssert.AreEqual(meter.Distinct().Order().ToList(), meter);
        }
    }

    [TestMethod]
    public async Task ResumeBeforeFirstOffsetCannotSkipTheArchive()
    {
        var path = Path.Combine(root.FullName, "no-body-sent.zip");
        File.WriteAllBytes(path, new byte[32768]);
        using var beforeOffset = new Wire([]);
        using var retry = new Wire([.. Offset(32768), 1]);
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => FarmLan.TransferAsync(beforeOffset,
            true, path, null, _ => Task.FromResult<Stream>(retry), true, default));
        Assert.AreEqual(40L, retry.Sent.Length);
    }

    [TestMethod]
    public async Task RelaySilenceBoundsWritesAndOnlyConfirmedBytesAdvance()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var data = RandomNumberGenerator.GetBytes(1024 * 1024 + 7);
        var path = Path.Combine(root.FullName, "relay.zip");
        File.WriteAllBytes(path, data);
        var progress = new Meter();
        using var first = new SilentRelay([.. Offset(0), .. Offset(16384)]);
        using var next = new Wire([.. Offset(32768), .. Confirmations(32768, data.Length), 1]);
        await FarmLan.TransferAsync(first, true, path, progress, _ =>
        {
            CollectionAssert.AreEqual(new[] { 0, 1, FarmLan.Reconnecting }, progress);
            Assert.AreEqual(40L + 16384 + 512 * 1024, first.Sent.Length);
            return Task.FromResult<Stream>(next);
        }, true, limit.Token);
        Assert.AreEqual(100, progress[^1]);
        Assert.AreEqual(99, progress[^2]);
        var values = progress.Where(x => x >= 0).ToList();
        CollectionAssert.AreEqual(values.Order().ToList(), values);
        CollectionAssert.AreEqual(data[32768..], next.Sent.ToArray()[40..^1]);
    }

    [TestMethod]
    public async Task OnlyCompleteBlocksSurviveReceiveInterruptionAndLostFinalReceipt()
    {
        var data = RandomNumberGenerator.GetBytes(55001);
        var path = Path.Combine(root.FullName, "blocks.zip");
        using var first = new Wire([.. Header(data), .. data[..18500]]);
        using var next = new Wire([.. Header(data), .. data[16384..]]);
        using var last = new Wire([.. Header(data), 2]);
        var queue = new Queue<Stream>([next, last]);
        var meter = new Meter();
        await FarmLan.TransferAsync(first, false, path, meter, _ => Task.FromResult(queue.Dequeue()), true, default);
        CollectionAssert.AreEqual(Offset(0).Concat(Offset(16384)).ToArray(), first.Sent.ToArray());
        CollectionAssert.AreEqual(Offset(16384).Concat(Confirmations(16384, data.Length)).Append((byte)1).ToArray(), next.Sent.ToArray());
        CollectionAssert.AreEqual(Offset(data.Length).Append((byte)1).ToArray(), last.Sent.ToArray());
        CollectionAssert.AreEqual(data, File.ReadAllBytes(path));
        Assert.AreEqual(1, meter.Count(p => p == 100));
        Assert.AreEqual(100, meter[^1]);
    }

    [DataTestMethod]
    [DataRow(0)]
    [DataRow(16383)]
    [DataRow(32768)]
    public async Task InvalidBlockAcknowledgementCannotClaimProgress(int offset)
    {
        var path = Path.Combine(root.FullName, "invalid.zip");
        File.WriteAllBytes(path, new byte[32768]);
        using var invalid = new Wire([.. Offset(0), .. Offset(offset)]);
        var progress = new Meter();
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => FarmLan.TransferAsync(invalid, true, path,
            progress, _ => throw new InvalidOperationException(), true, default));
        CollectionAssert.AreEqual(new[] { 0 }, progress);
    }

    [TestMethod]
    public async Task BufferedLegacyWritesDoNotRegressOrCompleteBeforeReceipt()
    {
        var path = Path.Combine(root.FullName, "legacy-buffered.zip");
        File.WriteAllBytes(path, new byte[340000]);
        using var first = new Wire(Offset(0));
        using var retry = new Wire([.. Offset(1234), 1]);
        var meter = new Meter();
        await FarmLan.TransferAsync(first, true, path, meter, _ =>
        {
            Assert.AreEqual(99, meter[^2]);
            Assert.AreEqual(FarmLan.Reconnecting, meter[^1]);
            return Task.FromResult<Stream>(retry);
        }, false, default);
        CollectionAssert.AreEqual(new[] { 99, FarmLan.Reconnecting, 99, 100 }, meter.TakeLast(4).ToArray());
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LegacyPhoneCanReceiveFromNewHost(bool offerV2)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = stop.Token;
        var data = RandomNumberGenerator.GetBytes(70000);
        var path = Path.Combine(root.FullName, "legacy.zip");
        File.WriteAllBytes(path, data);
        using var host = new FarmLan.Host(IPAddress.Loopback);
        var expected = Convert.FromHexString(host.Qr.Split('|')[3]);
        var run = host.RunAsync(true, path, null, ct);
        using var peer = new TcpClient();
        await peer.ConnectAsync(IPAddress.Loopback, FarmLan.Port, ct);
        var pin = new byte[32];
        await peer.GetStream().ReadExactlyAsync(pin, ct);
        CollectionAssert.AreEqual(expected, pin);
        using var tls = new SslStream(peer.GetStream(), false, (_, cert, _, _) =>
            cert != null && expected.AsSpan().SequenceEqual(cert.GetCertHash(HashAlgorithmName.SHA256)));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "svl-farm.local",
            ApplicationProtocols = offerV2 ? [new SslApplicationProtocol("svl-farm/2")] : null
        }, ct);
        await tls.WriteAsync(Encoding.ASCII.GetBytes(host.Code), ct);
        var response = new byte[1];
        await tls.ReadExactlyAsync(response, ct);
        Assert.AreEqual((byte)1, response[0]);
        if (offerV2)
        {
            Assert.AreEqual(new SslApplicationProtocol("svl-farm/2"), tls.NegotiatedApplicationProtocol);
            await tls.ReadExactlyAsync(new byte[32], ct);
        }
        var header = new byte[40];
        await tls.ReadExactlyAsync(header, ct);
        CollectionAssert.AreEqual(Header(data), header);
        if (offerV2) await tls.WriteAsync(Offset(0), ct);
        var body = new byte[data.Length];
        await tls.ReadExactlyAsync(body, ct);
        CollectionAssert.AreEqual(data, body);
        await tls.WriteAsync(new byte[] { 1 }, ct);
        if (offerV2)
        {
            await tls.ReadExactlyAsync(response, ct);
            Assert.AreEqual((byte)2, response[0]);
        }
        await run;
    }

    [DataTestMethod]
    [DataRow(0)]
    [DataRow(16385)]
    [DataRow(600000)]
    public async Task CheckpointResumeCannotRewindOrSkipUnsentBytes(int offset)
    {
        var path = Path.Combine(root.FullName, "resume.zip");
        File.WriteAllBytes(path, new byte[600000]);
        using var first = new Wire([.. Offset(0), .. Offset(16384)]);
        using var next = new Wire(Offset(offset));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => FarmLan.TransferAsync(first, true,
            path, null, _ => Task.FromResult<Stream>(next), true, default));
        Assert.AreEqual(40L, next.Sent.Length);
    }

    [TestMethod]
    public async Task AuthenticatedRejoinPreemptsHalfOpenRelayButInvalidTicketDoesNot()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var data = RandomNumberGenerator.GetBytes(24000);
        var path = Path.Combine(root.FullName, "early.zip");
        using var host = new FarmLan.Host(IPAddress.Loopback);
        var expected = Convert.FromHexString(host.Qr.Split('|')[3]);
        var run = host.RunAsync(false, path, null, ct);
        async Task<SslStream> Connect()
        {
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, FarmLan.Port, ct);
            var pin = new byte[32];
            await client.GetStream().ReadExactlyAsync(pin, ct);
            CollectionAssert.AreEqual(expected, pin);
            var tls = new SslStream(client.GetStream(), false, (_, cert, _, _) =>
                cert != null && expected.AsSpan().SequenceEqual(cert.GetCertHash(HashAlgorithmName.SHA256)));
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "svl-farm.local",
                ApplicationProtocols = [new SslApplicationProtocol("svl-farm/3")]
            }, ct);
            return tls;
        }
        async Task Expect(Stream wire, byte[] bytes)
        {
            byte[] actual = new byte[bytes.Length];
            await wire.ReadExactlyAsync(actual, ct);
            CollectionAssert.AreEqual(bytes, actual);
        }
        using var old = await Connect();
        await old.WriteAsync(Encoding.ASCII.GetBytes(host.Code), ct);
        await Expect(old, [2]);
        await old.WriteAsync("SVLGO!!!"u8.ToArray(), ct);
        var ticket = new byte[32];
        await old.ReadExactlyAsync(ticket, ct);
        await old.WriteAsync(Header(data), ct);
        await Expect(old, Offset(0));
        using (var invalid = await Connect().WaitAsync(TimeSpan.FromSeconds(3)))
        {
            var wrong = (byte[])ticket.Clone();
            wrong[0] ^= 1;
            await invalid.WriteAsync(wrong, ct);
            Assert.AreEqual(0, await invalid.ReadAsync(new byte[1], ct));
        }
        await old.WriteAsync(data.AsMemory(0, 16384), ct);
        await Expect(old, Offset(16384));
        // Keep the previous socket open until the whole exchange on the new one has finished.
        using var next = await Connect();
        await next.WriteAsync(ticket, ct);
        await Expect(next, [5]);
        await next.WriteAsync(Header(data), ct);
        await Expect(next, Offset(16384)).WaitAsync(TimeSpan.FromSeconds(3));
        await next.WriteAsync(data.AsMemory(16384), ct);
        await Expect(next, Offset(data.Length));
        await Expect(next, [1]);
        await next.WriteAsync(new byte[] { 2 }, ct);
        await run;
        CollectionAssert.AreEqual(data, File.ReadAllBytes(path));
    }

    [DataTestMethod]
    [DataRow(-1)]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(4)]
    public async Task InitialConnectionRejectsNonzeroOffsetWithoutReconnecting(int offset)
    {
        var path = Path.Combine(root.FullName, "offset.zip");
        File.WriteAllBytes(path, [1, 2, 3]);
        using var invalid = new Wire(Offset(offset));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() =>
            FarmLan.TransferAsync(invalid, true, path, null, _ => throw new InvalidOperationException(), false, default));
        Assert.AreEqual(40L, invalid.Sent.Length);
    }

    [TestMethod]
    public async Task CorruptedTailIsDiscardedWithoutReceipt()
    {
        var path = Path.Combine(root.FullName, "broken.zip");
        var header = Header([1, 2, 3]);
        using var first = new Wire([.. header, 1]);
        using var rest = new Wire([.. header, 2, 4]);
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() =>
            FarmLan.TransferAsync(first, false, path, null, _ => Task.FromResult<Stream>(rest), false, default));
        CollectionAssert.AreEqual(Offset(1), rest.Sent.ToArray());
        Assert.IsFalse(File.Exists(path));
    }

    [TestMethod]
    public async Task InterruptedReceiveResumesFromWrittenPrefixAndReplaysReceipt()
    {
        var data = RandomNumberGenerator.GetBytes(190000);
        var header = Header(data);
        var path = Path.Combine(root.FullName, "receive.zip");
        using var first = new Wire([.. header, .. data[..82001]]);
        using var rest = new Wire([.. header, .. data[82001..]]);
        using var receipt = new Wire([.. header, 2]);
        var queue = new Queue<Stream>([rest, receipt]);
        await FarmLan.TransferAsync(first, false, path, null, _ => Task.FromResult(queue.Dequeue()), false, default);
        CollectionAssert.AreEqual(Offset(0), first.Sent.ToArray());
        CollectionAssert.AreEqual(Offset(82001).Append((byte)1).ToArray(), rest.Sent.ToArray());
        CollectionAssert.AreEqual(Offset(data.Length).Append((byte)1).ToArray(), receipt.Sent.ToArray());
        CollectionAssert.AreEqual(data, File.ReadAllBytes(path));
    }

    [TestMethod]
    public async Task LostReceiptDoesNotResendAcceptedBytes()
    {
        var path = Path.Combine(root.FullName, "send.zip");
        var data = RandomNumberGenerator.GetBytes(240000);
        File.WriteAllBytes(path, data);
        using var first = new Wire(Offset(0));
        using var retry = new Wire([.. Offset(data.Length), 1]);
        await FarmLan.TransferAsync(first, true, path, null, _ => Task.FromResult<Stream>(retry), false, default);
        Assert.AreEqual(data.Length + 40L, first.Sent.Length);
        CollectionAssert.AreEqual(Header(data).Append((byte)2).ToArray(), retry.Sent.ToArray());
    }

    [TestMethod]
    public async Task ResumeRejectsDifferentSnapshotAndRemovesPartial()
    {
        var path = Path.Combine(root.FullName, "changed.zip");
        byte[] data = [1, 2, 3, 4];
        using var first = new Wire([.. Header(data), 1, 2]);
        using var changed = new Wire([.. Header([1, 2, 4, 3]), 4, 3, 2]);
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() =>
            FarmLan.TransferAsync(first, false, path, null, _ => Task.FromResult<Stream>(changed), false, default));
        Assert.IsFalse(File.Exists(path));
        Assert.AreEqual(0L, changed.Sent.Length);
    }

    [TestMethod]
    public async Task CancelWhileOfflineRemovesPartial()
    {
        var path = Path.Combine(root.FullName, "cancel.zip");
        using var cancel = new CancellationTokenSource();
        using var first = new Wire([.. Header([1, 2, 3]), 1]);
        try
        {
            await FarmLan.TransferAsync(first, false, path, null, _ =>
            {
                cancel.Cancel();
                return Task.FromCanceled<Stream>(cancel.Token);
            }, false, cancel.Token);
            Assert.Fail("Cancellation must not succeed.");
        }
        catch (OperationCanceledException) { }
        Assert.IsFalse(File.Exists(path));
    }

    [TestMethod]
    public async Task PromptSurvivesHeartbeatAndStopsWhenPeerCloses()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var archive = Path.Combine(root.FullName, "snapshot");
        var dest = Path.Combine(root.FullName, "target");
        using var host = new FarmLan.Host(IPAddress.Loopback);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var run = host.RunAsync(false, dest, null, abort.Token);
        bool closed = false;
        try
        {
            await FarmLan.ConnectAsync("127.0.0.1", host.Code, null,
                archive, (_, _) => Task.FromResult(true), async ct =>
                {
                    await Task.Delay(2100, ct);
                    Assert.IsFalse(run.IsCompleted);
                    abort.Cancel();
                    try { await Task.Delay(Timeout.Infinite, ct); }
                    finally { closed = ct.IsCancellationRequested; }
                    return true;
                }, null, limit.Token);
            Assert.Fail("Disconnected prompt must not send.");
        }
        catch (IOException e) { StringAssert.Contains(e.Message, "确认期间"); }
        try { await run; Assert.Fail(); } catch (OperationCanceledException) { }
        Assert.IsTrue(closed);
        Assert.IsFalse(File.Exists(dest));
    }

}
