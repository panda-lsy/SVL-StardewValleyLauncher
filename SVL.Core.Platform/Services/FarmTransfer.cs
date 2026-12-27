using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;

namespace SVL.Core.Platform.Services;

public static partial class FarmLan
{
    // Both ends have to negotiate v2. Older builds keep the original on-wire format.
    private static readonly SslApplicationProtocol TransferProtocol = new("svl-farm/2");
    public const int Reconnecting = -1;
    private sealed class TransferException(string message, Exception cause) : IOException(message, cause);
    private static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(18);
    private static bool Modern(SslStream tls) => tls.NegotiatedApplicationProtocol == TransferProtocol;

    private static async Task ReadPromptAsync(SslStream tls, byte[] first, CancellationToken ct)
    {
        while (true)
        {
            await tls.ReadExactlyAsync(first, ct);
            if (!Modern(tls) || !first.AsSpan().SequenceEqual("SVLWAIT!"u8)) return;
            await tls.WriteAsync(new byte[] { 4 }, ct);
        }
    }

    // Only one read/write owner at a time. Finish a pending ping before sending credentials or the ZIP.
    private static async Task<bool> PromptAsync(SslStream tls, Func<CancellationToken, Task<bool>> show,
        CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(85));
        var response = show(lifetime.Token);
        try
        {
            if (Modern(tls))
            {
                byte[] pong = new byte[1];
                while (!response.IsCompleted)
                {
                    if (await Task.WhenAny(response, Task.Delay(1500, lifetime.Token)) == response) break;
                    lifetime.Token.ThrowIfCancellationRequested();
                    using var pulse = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    pulse.CancelAfter(6500);
                    try
                    {
                        await tls.WriteAsync("SVLWAIT!"u8.ToArray(), pulse.Token);
                        await tls.ReadExactlyAsync(pong, pulse.Token);
                    }
                    catch (IOException e) when (!token.IsCancellationRequested)
                    {
                        throw new TransferException("确认期间连接已中断，未发送存档。请在电脑重新开启同步。", e);
                    }
                    if (pong[0] != 4) throw new InvalidDataException("电脑未正确响应，请重新连接。");
                }
            }
            return await response.WaitAsync(lifetime.Token);
        }
        catch (OperationCanceledException e) when (!token.IsCancellationRequested)
        {
            throw new TransferException("确认期间连接已中断或超时，未发送存档。请在电脑重新开启同步。", e);
        }
        finally
        {
            lifetime.Cancel();
            // A snapshot could still own the temporary file when a ping fails.
            if (!response.IsCompleted)
            {
                try { await response.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception) { /* Preserve the original connection error. */ }
            }
        }
    }

    private static SslClientAuthenticationOptions ClientOptions() => new()
    {
        TargetHost = "svl-farm.local", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
        ApplicationProtocols = [TransferProtocol]
    };

    private static async Task ConnectSocketAsync(TcpClient client, string address, bool external, CancellationToken token)
    {
        if (external)
        {
            var endpoint = FarmEndpoint.Parse(address);
            await client.ConnectAsync(await endpoint.ResolveAsync(token), endpoint.Port, token);
        }
        else await client.ConnectAsync(IPAddress.Parse(address), Port, token);
    }

    private static SslStream ClientStream(TcpClient client, byte[] pin) =>
        new(client.GetStream(), false, (_, certificate, _, _) => certificate != null &&
            CryptographicOperations.FixedTimeEquals(pin, certificate.GetCertHash(HashAlgorithmName.SHA256)));

    // Resume tickets live only for this host invocation. No PIN fallback and no re-prompt
    // on reconnect: the original identity, direction, approved snapshot and header stay fixed.
    private static async Task<Stream> RejoinPhoneAsync(string address, bool external, byte[] pin,
        byte[] ticket, CancellationToken ct)
    {
        var client = new TcpClient(AddressFamily.InterNetwork);
        SslStream? tls = null;
        try
        {
            await ConnectSocketAsync(client, address, external, ct);
            var presented = new byte[pin.Length];
            await client.GetStream().ReadExactlyAsync(presented, ct);
            if (!CryptographicOperations.FixedTimeEquals(presented, pin))
                throw new AuthenticationException("电脑身份已变化，已停止续传。");
            tls = ClientStream(client, pin);
            await tls.AuthenticateAsClientAsync(ClientOptions(), ct);
            if (!Modern(tls)) throw new AuthenticationException("对方不支持本次续传。");
            await tls.WriteAsync(ticket, ct);
            var ok = new byte[1];
            await tls.ReadExactlyAsync(ok, ct);
            if (ok[0] != 5) throw new AuthenticationException("本次续传凭据已失效。");
            return tls;
        }
        catch { tls?.Dispose(); client.Dispose(); throw; }
    }

    private static bool Transient(Exception error) =>
        error is OperationCanceledException or SocketException or EndOfStreamException
            || error.GetType() == typeof(IOException);

    private static async Task<Stream> ReconnectAsync(Func<CancellationToken, Task<Stream>> reconnect,
        CancellationToken token)
    {
        using var window = CancellationTokenSource.CreateLinkedTokenSource(token);
        window.CancelAfter(TimeSpan.FromSeconds(45));
        while (true)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(window.Token);
            attempt.CancelAfter(TimeSpan.FromSeconds(8));
            try { return await reconnect(attempt.Token); }
            catch (Exception e) when (Transient(e) && !window.IsCancellationRequested)
            {
                await Task.Delay(750, window.Token);
            }
        }
    }

    internal static async Task TransferV2Async(Stream initial, bool send, string path, IProgress<int>? progress,
        Func<CancellationToken, Task<Stream>> reconnect, CancellationToken token)
    {
        bool verified = false, created = false, done = false, haveHeader = false;
        Stream current = initial;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(30));
        try
        {
            // Keep the same private stream open across retries. Never append to an earlier session.
            await using var file = new FileStream(path, send ? FileMode.Open : FileMode.CreateNew,
                send ? FileAccess.Read : FileAccess.ReadWrite, send ? FileShare.Read : FileShare.None, 65536, true);
            created = !send;
            byte[] header = new byte[40];
            if (send)
            {
                CheckSize(file.Length);
                BinaryPrimitives.WriteInt64BigEndian(header, file.Length);
                (await SHA256.HashDataAsync(file, limit.Token)).CopyTo(header, 8);
                haveHeader = true;
            }
            byte[] offset = new byte[8], receipt = new byte[1];
            for (int attempt = 0; ; attempt++)
            {
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
                stall.CancelAfter(StallLimit);
                var ct = stall.Token;
                try
                {
                    if (send)
                    {
                        await current.WriteAsync(header, ct);
                        await current.ReadExactlyAsync(offset, ct);
                        long start = BinaryPrimitives.ReadInt64BigEndian(offset);
                        // The receiver creates a new file for each invitation. Only a rejoin can have a prefix.
                        if (start < 0 || start > file.Length || (attempt == 0 && start != 0))
                            throw new InvalidDataException("续传位置无效。");
                        file.Position = start;
                        await CopyAsync(file, current, file.Length, progress, ct, start, stall);
                        await current.ReadExactlyAsync(receipt, ct);
                        if (receipt[0] != 1) throw new InvalidDataException("接收端未通过完整性校验。");
                        verified = true;
                        await current.WriteAsync(new byte[] { 2 }, ct);
                    }
                    else
                    {
                        var incoming = new byte[40];
                        await current.ReadExactlyAsync(incoming, ct);
                        long length = BinaryPrimitives.ReadInt64BigEndian(incoming);
                        CheckSize(length);
                        if (haveHeader && !incoming.AsSpan().SequenceEqual(header))
                            throw new InvalidDataException("续传时存档内容发生变化，已停止接收。");
                        header = incoming;
                        haveHeader = true;
                        long start = file.Length;
                        BinaryPrimitives.WriteInt64BigEndian(offset, start);
                        await current.WriteAsync(offset, ct);
                        file.Position = start;
                        await CopyAsync(current, file, length, progress, ct, start, stall);
                        if (!verified)
                        {
                            byte[] hash;
                            try
                            {
                                await file.FlushAsync(limit.Token);
                                file.Position = 0;
                                hash = await SHA256.HashDataAsync(file, limit.Token);
                            }
                            catch (IOException e)
                            {
                                throw new TransferException("无法校验本机临时存档，请检查可用空间和文件权限。", e);
                            }
                            if (!CryptographicOperations.FixedTimeEquals(hash, header.AsSpan(8)))
                                throw new InvalidDataException("存档接收校验失败。");
                            verified = true;
                        }
                        stall.CancelAfter(StallLimit);
                        await current.WriteAsync(new byte[] { 1 }, ct);
                        // Don't tear down the relay as soon as the receipt enters its local send buffer.
                        await current.ReadExactlyAsync(receipt, ct);
                        if (receipt[0] != 2) throw new InvalidDataException("对方未正确响应接收回执。");
                    }
                    done = true;
                    return;
                }
                catch (Exception error) when (Transient(error) && !limit.IsCancellationRequested)
                {
                    current.Dispose();
                    if (send && verified) { done = true; return; }
                    if (attempt >= 3) throw new IOException("连接多次中断，请检查网络后重新同步。", error);
                    progress?.Report(Reconnecting);
                    current = await ReconnectAsync(reconnect, limit.Token);
                }
            }
        }
        catch (Exception ex) when ((created || send && haveHeader) && !token.IsCancellationRequested && Transient(ex))
        {
            if (!send && verified) { done = true; return; }
            throw new TransferException(send
                ? "未能确认对方收到完整存档。请先核对接收端状态，再重新同步。"
                : "连接中断且未能恢复，未导入不完整的存档。请重新开启同步。", ex);
        }
        finally
        {
            if (current != initial) current.Dispose();
            if (created && !done) File.Delete(path);
        }
    }
}
