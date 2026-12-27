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
    private sealed class Wire(byte[] reads) : MemoryStream(reads)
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

    [TestMethod]
    public async Task LegacyPhoneWithoutProtocolNegotiationCanReceiveFromNewHost()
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
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "svl-farm.local" }, ct);
        await tls.WriteAsync(Encoding.ASCII.GetBytes(host.Code), ct);
        var response = new byte[1 + 40 + data.Length];
        await tls.ReadExactlyAsync(response, ct);
        CollectionAssert.AreEqual(new byte[] { 1 }.Concat(Header(data)).Concat(data).ToArray(), response);
        await tls.WriteAsync(new byte[] { 1 }, ct);
        await run;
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
            FarmLan.TransferV2Async(invalid, true, path, null, _ => throw new InvalidOperationException(), default));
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
            FarmLan.TransferV2Async(first, false, path, null, _ => Task.FromResult<Stream>(rest), default));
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
        await FarmLan.TransferV2Async(first, false, path, null, _ => Task.FromResult(queue.Dequeue()), default);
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
        await FarmLan.TransferV2Async(first, true, path, null, _ => Task.FromResult<Stream>(retry), default);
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
            FarmLan.TransferV2Async(first, false, path, null, _ => Task.FromResult<Stream>(changed), default));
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
            await FarmLan.TransferV2Async(first, false, path, null, _ =>
            {
                cancel.Cancel();
                return Task.FromCanceled<Stream>(cancel.Token);
            }, cancel.Token);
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
