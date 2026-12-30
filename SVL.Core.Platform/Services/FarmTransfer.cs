using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;

namespace SVL.Core.Platform.Services;

public static partial class FarmLan
{
    // Profile exchange uses the same transport and retries, but no save
    // credentials, legacy fallback or persistent save-download checkpoints.
    private static readonly SslApplicationProtocol ProfileProtocol = new("svl-modprofile/1");
    // Only two paired v4 peers may negotiate a prefix from an earlier invitation.
    private static readonly SslApplicationProtocol RestartProtocol = new("svl-farm/4");
    private static List<SslApplicationProtocol> Protocols(bool paired) => paired
        ? [RestartProtocol, CheckpointProtocol, TransferProtocol] : [CheckpointProtocol, TransferProtocol];
    private static readonly SslApplicationProtocol CheckpointProtocol = new("svl-farm/3");
    private static readonly SslApplicationProtocol TransferProtocol = new("svl-farm/2");
    public const int Reconnecting = -1;
    private sealed class TransferException(string message, Exception cause) : IOException(message, cause);
    private static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(18);
    private static bool Modern(SslStream tls) => tls.NegotiatedApplicationProtocol == ProfileProtocol ||
        tls.NegotiatedApplicationProtocol == TransferProtocol ||
        tls.NegotiatedApplicationProtocol == CheckpointProtocol || tls.NegotiatedApplicationProtocol == RestartProtocol;

    private sealed class TransferProgress(IProgress<int>? sink)
    {
        private int last = -1;
        private bool interrupted;
        public long HighWaterMark { get; private set; }

        public void Interrupt()
        {
            interrupted = true;
            sink?.Report(Reconnecting);
        }

        public void Advance(long bytes, long length)
        {
            // Legacy peers may resume behind a buffered write. Never display a lower percentage.
            HighWaterMark = Math.Max(HighWaterMark, bytes);
            int percent = Math.Min((int)(HighWaterMark * 100 / length), 99);
            if (percent == last && !interrupted) return;
            interrupted = false;
            sink?.Report(last = percent);
        }

        public void Complete() => sink?.Report(100);
    }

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
                        throw new TransferException("确认期间连接已中断，未发送文件。请在电脑重新开启同步。", e);
                    }
                    if (pong[0] != 4) throw new InvalidDataException("电脑未正确响应，请重新连接。");
                }
            }
            return await response.WaitAsync(lifetime.Token);
        }
        catch (OperationCanceledException e) when (!token.IsCancellationRequested)
        {
            throw new TransferException("确认期间连接已中断或超时，未发送文件。请在电脑重新开启同步。", e);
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

    private static SslClientAuthenticationOptions ClientOptions(bool paired, bool modProfile = false) => new()
    {
        TargetHost = "svl-farm.local", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
        ApplicationProtocols = modProfile ? [ProfileProtocol] : Protocols(paired)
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
        byte[] ticket, SslApplicationProtocol protocol, CancellationToken ct)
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
            await tls.AuthenticateAsClientAsync(ClientOptions(protocol == RestartProtocol, protocol == ProfileProtocol), ct);
            if (tls.NegotiatedApplicationProtocol != protocol) throw new AuthenticationException("对方不支持本次续传。");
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

    // v3: an eight-byte absolute offset after each complete block (including a short tail).
    // Pipeline blocks so a WAN round trip isn't required for every TLS record. Never let a
    // relay's local send buffer keep the timer alive when the receiver has gone away.
    private const int BlockSize = 16 * 1024;
    private const int SendWindow = 32 * BlockSize;
    private static readonly TimeSpan CheckpointTimeout = TimeSpan.FromSeconds(5);

    private static async Task SendConfirmedAsync(FileStream file, Stream wire, long length,
        TransferProgress progress, CancellationTokenSource stall)
    {
        var ct = stall.Token;
        long start = file.Position;
        // A socket's send buffer may be much smaller than our window. Drain ACKs
        // while writes are blocked so confirmed progress keeps the timer alive.
        using var slots = new SemaphoreSlim(SendWindow / BlockSize);
        using var sent = new SemaphoreSlim(0);
        stall.CancelAfter(CheckpointTimeout);
        await Task.WhenAll(DrainAcksAsync(), WriteBlocksAsync()).ConfigureAwait(false);
        stall.CancelAfter(StallLimit);

        async Task WriteBlocksAsync()
        {
            var block = new byte[BlockSize];
            try
            {
                while (file.Position < length)
                {
                    await slots.WaitAsync(ct).ConfigureAwait(false);
                    var chunk = block.AsMemory(0, (int)Math.Min(BlockSize, length - file.Position));
                    try { await file.ReadExactlyAsync(chunk, ct).ConfigureAwait(false); }
                    catch (IOException ex) { throw new TransferException("无法读取本机待传文件，请重新准备传输。", ex); }
                    await wire.WriteAsync(chunk, ct).ConfigureAwait(false);
                    sent.Release();
                }
            }
            catch { stall.Cancel(); throw; }
        }

        async Task DrainAcksAsync()
        {
            var ack = new byte[8];
            try
            {
                for (long confirmed = start; confirmed < length;)
                {
                    await sent.WaitAsync(ct).ConfigureAwait(false);
                    await wire.ReadExactlyAsync(ack, ct).ConfigureAwait(false);
                    confirmed = Math.Min(confirmed + BlockSize, length);
                    if (BinaryPrimitives.ReadInt64BigEndian(ack) != confirmed)
                        throw new InvalidDataException("接收端返回的传输确认位置无效。");
                    stall.CancelAfter(CheckpointTimeout);
                    slots.Release();
                    progress.Advance(confirmed, length);
                }
            }
            catch { stall.Cancel(); throw; }
        }
    }

    private static async Task ReceiveConfirmedAsync(FileStream file, Stream wire, long length,
        TransferProgress progress, CancellationTokenSource stall, CancellationToken lifetime)
    {
        var ct = stall.Token;
        var block = new byte[BlockSize];
        var ack = new byte[8];
        stall.CancelAfter(CheckpointTimeout);
        while (file.Position < length)
        {
            var chunk = block.AsMemory(0, (int)Math.Min(BlockSize, length - file.Position));
            await wire.ReadExactlyAsync(chunk, ct).ConfigureAwait(false);
            // A new connection may interrupt network I/O, but never split a local checkpoint.
            try { await file.WriteAsync(chunk, lifetime).ConfigureAwait(false); }
            catch (IOException ex) { throw new TransferException("无法写入临时文件，请检查本机可用空间和文件权限。", ex); }
            BinaryPrimitives.WriteInt64BigEndian(ack, file.Position);
            await wire.WriteAsync(ack, ct).ConfigureAwait(false);
            stall.CancelAfter(CheckpointTimeout);
            progress.Advance(file.Position, length);
        }
        // Keep the longer budget for whole-file verification and the final receipt.
        stall.CancelAfter(StallLimit);
    }

    // A relay can keep the old connection half-open after the phone changes networks.
    // Only a fully authenticated rejoin may interrupt that connection. The transfer
    // loop remains the sole owner of the file and chooses the offset after old I/O stops.
    private static async Task<Stream> ListenForResumeAsync(Func<CancellationToken, Task<Stream>> reconnect,
        CancellationTokenSource stall, CancellationToken token)
    {
        while (true)
        {
            Stream next;
            try { next = await reconnect(token).ConfigureAwait(false); }
            catch (Exception e) when (Transient(e) && !token.IsCancellationRequested)
            {
                await Task.Delay(250, token).ConfigureAwait(false);
                continue;
            }
            stall.Cancel();
            return next;
        }
    }

    private static async Task<byte[]> PrefixHashAsync(FileStream file, long count, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        file.Position = 0;
        while (count > 0)
        {
            int n = (int)Math.Min(count, buffer.Length);
            await file.ReadExactlyAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            hash.AppendData(buffer, 0, n);
            count -= n;
        }
        return hash.GetHashAndReset();
    }

    internal static async Task TransferAsync(Stream initial, bool send, string path, IProgress<int>? progress,
        Func<CancellationToken, Task<Stream>> reconnect, bool checkpoints, CancellationToken token, bool isHost = false,
        FarmPairing? persistent = null, byte[]? pin = null, bool modProfile = false)
    {
        var meter = new TransferProgress(progress);
        bool verified = false, created = false, done = false, haveHeader = false;
        Stream current = initial;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(30));
        using var download = send ? null : persistent?.OpenDownload();
        bool keep = false, agreedStart = false;
        FileStream? file = null;
        try
        {
            if (download == null)
            {
                file = new FileStream(path, send ? FileMode.Open : FileMode.CreateNew,
                    send ? FileAccess.Read : FileAccess.ReadWrite, send ? FileShare.Read : FileShare.None, 65536, true);
                created = !send;
            }
            else if (File.Exists(path)) throw new IOException("存档接收目标已存在。");
            byte[] header = new byte[40];
            if (send)
            {
                CheckSize(file!.Length, modProfile);
                BinaryPrimitives.WriteInt64BigEndian(header, file.Length);
                (await SHA256.HashDataAsync(file, limit.Token)).CopyTo(header, 8);
                // If the connection breaks before the first offset, no payload has been sent.
                file.Position = 0;
                haveHeader = true;
            }
            byte[] offset = new byte[8], receipt = new byte[1];
            for (int attempt = 0; ; attempt++)
            {
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
                stall.CancelAfter(StallLimit);
                var ct = stall.Token;
                using var listening = isHost && checkpoints
                    ? CancellationTokenSource.CreateLinkedTokenSource(limit.Token) : null;
                var pending = listening == null ? null : ListenForResumeAsync(reconnect, stall, listening.Token);
                try
                {
                    if (send)
                    {
                        await current.WriteAsync(header, ct);
                        await current.ReadExactlyAsync(offset, ct);
                        long start = BinaryPrimitives.ReadInt64BigEndian(offset);
                        if (start < 0 || start > file!.Length ||
                            (persistent == null && attempt == 0 && start != 0) ||
                            ((persistent == null || agreedStart) && start > file.Position) ||
                            (checkpoints && (start < meter.HighWaterMark || start != file.Length && start % BlockSize != 0)))
                            throw new InvalidDataException("续传位置无效。");
                        if (persistent != null && start > 0)
                        {
                            byte[] proof = new byte[32];
                            await current.ReadExactlyAsync(proof, ct);
                            // Hash reads are not network writes. Preserve the sent boundary if interrupted.
                            long sentThrough = file.Position;
                            byte[] expected;
                            try { expected = await PrefixHashAsync(file, start, ct); }
                            finally { file.Position = sentThrough; }
                            if (!CryptographicOperations.FixedTimeEquals(proof, expected))
                            {
                                if (meter.HighWaterMark != 0) throw new InvalidDataException("本次接收数据已变化。");
                                start = 0;
                            }
                            await current.WriteAsync(new byte[] { start == 0 ? (byte)0 : (byte)1 }, ct);
                        }
                        file.Position = start;
                        agreedStart = true;
                        meter.Advance(start, file.Length);
                        if (checkpoints)
                            await SendConfirmedAsync(file, current, file.Length, meter, stall);
                        else
                            await CopyAsync(file, current, file.Length, meter, ct, start, stall);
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
                        CheckSize(length, modProfile);
                        if (haveHeader && !incoming.AsSpan().SequenceEqual(header))
                            throw new InvalidDataException("续传时文件内容发生变化，已停止接收。");
                        header = incoming;
                        haveHeader = true;
                        if (file == null && !verified)
                        {
                            try
                            {
                                file = download!.Open(pin!, header);
                                // A killed process can leave a partial write at the end of the last block.
                                if (file.Length > length) file.SetLength(0);
                                else if (file.Length < length) file.SetLength(file.Length / BlockSize * BlockSize);
                            }
                            catch (IOException e)
                            {
                                throw new TransferException("无法打开接收进度，请检查本机可用空间和目录权限。", e);
                            }
                            persistent!.CanResumeDownload = true;
                            created = true;
                        }
                        // On a lost final receipt the verified file is already in the import staging area.
                        long start = verified ? length : file!.Length;
                        BinaryPrimitives.WriteInt64BigEndian(offset, start);
                        await current.WriteAsync(offset, ct);
                        if (download != null && start > 0)
                        {
                            await current.WriteAsync(verified ? header.AsMemory(8) : await PrefixHashAsync(file!, start, ct), ct);
                            await current.ReadExactlyAsync(receipt, ct);
                            if (receipt[0] == 0 && !verified && meter.HighWaterMark == 0)
                            {
                                file!.SetLength(0);
                                start = 0;
                            }
                            else if (receipt[0] != 1) throw new InvalidDataException("续传校验结果无效。");
                        }
                        meter.Advance(start, length);
                        if (!verified)
                        {
                            file!.Position = start;
                            if (checkpoints)
                                await ReceiveConfirmedAsync(file, current, length, meter, stall, limit.Token);
                            else
                                await CopyAsync(current, file, length, meter, ct, start, stall);
                            byte[] hash;
                            try
                            {
                                await file.FlushAsync(limit.Token);
                                file.Position = 0;
                                hash = await SHA256.HashDataAsync(file, limit.Token);
                            }
                            catch (IOException e)
                            {
                                throw new TransferException("无法校验本机临时文件，请检查可用空间和文件权限。", e);
                            }
                            if (!CryptographicOperations.FixedTimeEquals(hash, header.AsSpan(8)))
                                throw new InvalidDataException("接收文件校验失败。");
                            if (download != null)
                            {
                                try
                                {
                                    await file.DisposeAsync();
                                    file = null;
                                    download.Promote(path);
                                }
                                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                                {
                                    keep = true;
                                    throw new TransferException("无法将存档移入导入目录，请检查本机空间与权限后重新同步。", e);
                                }
                            }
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
                    meter.Interrupt();
                    if (pending == null)
                        current = await ReconnectAsync(reconnect, limit.Token);
                    else
                    {
                        listening!.CancelAfter(TimeSpan.FromSeconds(45));
                        current = await pending;
                        pending = null;
                    }
                }
                finally
                {
                    if (pending != null)
                    {
                        listening!.Cancel();
                        try { (await pending).Dispose(); }
                        catch (Exception ex) when (Transient(ex)) { }
                    }
                }
            }
        }
        catch (Exception ex) when ((created || send && haveHeader) && !token.IsCancellationRequested && Transient(ex))
        {
            if (!send && verified) { done = true; return; }
            keep = download != null && file?.Length >= BlockSize;
            throw new TransferException(send
                ? "未能确认对方收到完整文件。请先核对接收端状态，再重新同步。"
                : keep ? "连接中断，已保留接收进度。请在两端重新同步同一农场。" :
                    "连接中断且未能恢复，未导入不完整的文件。请重新开启同步。", ex);
        }
        finally
        {
            if (current != initial) current.Dispose();
            if (file != null) await file.DisposeAsync();
            if (download != null) download.Finish(done, keep ||
                token.IsCancellationRequested && persistent!.KeepDownloadOnCancel);
            else if (created && !done) File.Delete(path);
            if (done) meter.Complete();
        }
    }
}
