using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SVL.Core.Platform.Services;

/// <summary>One explicit transfer per pairing. The computer is always the TLS server.</summary>
public static partial class FarmLan
{
    public const int Port = 43871;
    private const long MaxArchive = 520L * 1024 * 1024;
    private static readonly byte[] Query = "SVL-FARM/1?"u8.ToArray();
    private static readonly byte[] Reply = "SVL-FARM/1!"u8.ToArray();

    public static bool IsLanAddress(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b.Length == 4 && (b[0] == 10 || (b[0] == 192 && b[1] == 168) ||
            (b[0] == 172 && b[1] is >= 16 and <= 31));
    }

    public static string[] Addresses(bool external = false) => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Count > 0)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
        .Where(a => IsLanAddress(a) || external && a.AddressFamily == AddressFamily.InterNetwork && !a.IsIPv6LinkLocal &&
                    a.GetAddressBytes() is not [169, 254, _, _])
        .Select(a => a.ToString()).Concat(external ? ["127.0.0.1"] : Array.Empty<string>()).Distinct().ToArray();

    public static string Fingerprint(byte[] pin) => Convert.ToHexString(pin.AsSpan(0, 6));
    public static bool ValidCode(string value) => value.Length == 8 && value.All(char.IsAsciiDigit);
    public static (string Address, string Code, byte[] Pin) ReadQr(string text, bool external = false)
    {
        var parts = text.Split('|');
        if (parts[0] == "SVLREMOTE1" && !external) throw new InvalidDataException("请先在手机上开启公网连接。");
        if (text.Length > 350 || parts.Length != 4 ||
            (parts[0] == "SVLREMOTE1" ? FarmEndpoint.Parse(parts[1]).ToString() != parts[1] :
                parts[0] != "SVLFARM1" || !IPAddress.TryParse(parts[1], out var ip) || !IsLanAddress(ip) || parts[1] != ip.ToString()) ||
            !ValidCode(parts[2]) || parts[3].Length != 64 || !parts[3].All(char.IsAsciiHexDigit))
            throw new InvalidDataException("请扫描电脑 SVL 存档同步页面的二维码。");
        return (parts[1], parts[2], Convert.FromHexString(parts[3]));
    }

    // Discovery contains neither the pairing code nor any farm identifiers.
    public static (string Address, string Code, byte[] Pin) ReadModProfileQr(string text)
    {
        var parts = text.Split('|');
        if (text.Length > 128 || parts.Length != 4 || parts[0] != "SVLMODS1" ||
            !IPAddress.TryParse(parts[1], out var ip) || !IsLanAddress(ip) || ip.ToString() != parts[1] ||
            !ValidCode(parts[2]) || parts[3].Length != 64 || !parts[3].All(char.IsAsciiHexDigit))
            throw new InvalidDataException("请扫描电脑上「Mod 方案同步」的局域网二维码。");
        return (parts[1], parts[2], Convert.FromHexString(parts[3]));
    }

    private static async Task AdvertiseAsync(IPAddress address, CancellationToken token)
    {
        try
        {
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, Port));
            while (!token.IsCancellationRequested)
            {
                var request = await udp.ReceiveAsync(token);
                if (!IsLanAddress(request.RemoteEndPoint.Address) || !request.Buffer.AsSpan().SequenceEqual(Query)) continue;
                var answer = Encoding.ASCII.GetBytes($"SVL-FARM/1!{address}");
                await udp.SendAsync(answer, request.RemoteEndPoint, token);
                await Task.Delay(80, token);
            }
        }
        catch (SocketException) { /* QR and direct IP still work if UDP is blocked. */ }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public static async Task<string> DiscoverAsync(CancellationToken token)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        var candidates = new HashSet<string>();
        for (int attempt = 0; attempt < 3 && candidates.Count == 0; ++attempt)
        {
            await udp.SendAsync(Query, new IPEndPoint(IPAddress.Broadcast, Port), token);
            using var window = CancellationTokenSource.CreateLinkedTokenSource(token);
            window.CancelAfter(850);
            try
            {
                while (true)
                {
                    var response = await udp.ReceiveAsync(window.Token);
                    if (response.RemoteEndPoint.Port != Port || !IsLanAddress(response.RemoteEndPoint.Address) ||
                        !response.Buffer.AsSpan().StartsWith(Reply) || response.Buffer.Length > Reply.Length + 15) continue;
                    string address = Encoding.ASCII.GetString(response.Buffer.AsSpan(Reply.Length));
                    if (address == response.RemoteEndPoint.Address.ToString())
                        candidates.Add(address);
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
        return candidates.Count == 1 ? candidates.Single() : throw new IOException(candidates.Count > 1
            ? "发现多台电脑，请填写目标电脑的 IPv4 地址。" : "未发现电脑，请检查 Wi-Fi 和防火墙，或手动填写电脑的 IPv4 地址。");
    }

    public sealed class Host : IDisposable
    {
        private readonly X509Certificate2 cert;
        private readonly TcpListener listener;
        private readonly byte[] pin;
        private readonly IPAddress address;
        private readonly FarmPairing? pairing;
        private readonly byte[]? trustedHash;
        private readonly string? external;
        private readonly bool modProfile;
        private int used;
        public string Code { get; } = RandomNumberGenerator.GetInt32(100000000).ToString("D8", CultureInfo.InvariantCulture);
        public string Check => Fingerprint(pin);
        public string Qr => (modProfile ? $"SVLMODS1|{address}" : external == null ? $"SVLFARM1|{address}" : $"SVLREMOTE1|{external}") +
                            $"|{Code}|{Convert.ToHexString(pin)}";

        public Host(IPAddress ip) : this(ip, null, null) { }

        public Host(IPAddress ip, FarmPairing? pairing, string? external, bool modProfile = false)
        {
            if (modProfile && (pairing != null || external != null))
                throw new ArgumentException("Mod 方案仅支持局域网单次配对。");
            this.modProfile = modProfile;
            if (!IsLanAddress(ip) && !IPAddress.Loopback.Equals(ip) &&
                (external == null || FarmEndpoint.Parse(ip.ToString()).Host != ip.ToString()))
                throw new ArgumentException("请选择本机 IPv4 地址。");
            address = ip;
            this.external = external == null ? null : FarmEndpoint.Parse(external).ToString();
            this.pairing = pairing;
            if (pairing?.Exists == true)
            {
                var saved = pairing.Load(true);
                trustedHash = saved.Credential;
                try { cert = X509CertificateLoader.LoadPkcs12(saved.Identity, null); }
                finally { CryptographicOperations.ZeroMemory(saved.Identity); }
                if (cert.NotAfter <= DateTime.Now)
                {
                    cert.Dispose();
                    throw new IOException("可信设备证书已过期，请在两端解除配对后重新连接。");
                }
            }
            else cert = CreateCertificate(pairing != null);
            pin = cert.GetCertHash(HashAlgorithmName.SHA256);
            listener = new TcpListener(ip, Port);
            try { listener.Start(2); }
            catch { cert.Dispose(); throw; }
        }

        private static X509Certificate2 CreateCertificate(bool remember)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=svl-farm.local", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var issued = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5),
                remember ? DateTimeOffset.UtcNow.AddYears(2) : DateTimeOffset.UtcNow.AddHours(1));
            if (OperatingSystem.IsWindows())
            {
                // Schannel needs a key container. Import for this session only, never PersistKeySet.
                using (issued)
                {
                    var pfx = issued.Export(X509ContentType.Pfx);
                    try { return X509CertificateLoader.LoadPkcs12(pfx, null,
                        remember ? X509KeyStorageFlags.Exportable : X509KeyStorageFlags.DefaultKeySet); }
                    finally { CryptographicOperations.ZeroMemory(pfx); }
                }
            }
            return issued;
        }

        public async Task RunAsync(bool send, string path, IProgress<int>? progress, CancellationToken token)
        {
            if (Interlocked.Exchange(ref used, 1) != 0) throw new InvalidOperationException("配对已使用。");
            using var discovery = CancellationTokenSource.CreateLinkedTokenSource(token);
            var broadcast = !modProfile && external == null && IsLanAddress(address) ? AdvertiseAsync(address, discovery.Token) : Task.CompletedTask;
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
            waiting.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                for (int failures = 0; failures < 4; failures++)
                {
                    using var peer = await listener.AcceptTcpClientAsync(waiting.Token);
                    var remote = ((IPEndPoint)peer.Client.RemoteEndPoint!).Address;
                    if (external == null && !IsLanAddress(remote) &&
                        !(IPAddress.IsLoopback(address) && IPAddress.IsLoopback(remote))) continue;
                    using var auth = CancellationTokenSource.CreateLinkedTokenSource(waiting.Token);
                    auth.CancelAfter(TimeSpan.FromSeconds(90));
                    using var tls = new SslStream(peer.GetStream());
                    try
                    {
                        await peer.GetStream().WriteAsync(pin, auth.Token);
                        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                        {
                            ServerCertificate = cert, ApplicationProtocols = modProfile ? [ProfileProtocol] : Protocols(pairing != null),
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                        }, auth.Token);
                        if (modProfile && tls.NegotiatedApplicationProtocol != ProfileProtocol)
                            throw new AuthenticationException("对方未选择 Mod 方案同步。");
                        byte[] supplied = new byte[8];
                        await ReadPromptAsync(tls, supplied, auth.Token);
                        bool enroll = supplied.AsSpan().SequenceEqual("SVLPAIR!"u8);
                        bool reconnect = supplied.AsSpan().SequenceEqual("SVLLINK!"u8);
                        bool accepted;
                        if (reconnect && trustedHash != null)
                        {
                            byte[] proof = new byte[32];
                            await tls.ReadExactlyAsync(proof, auth.Token);
                            accepted = CryptographicOperations.FixedTimeEquals(SHA256.HashData(proof), trustedHash);
                            CryptographicOperations.ZeroMemory(proof);
                        }
                        else
                        {
                            if (enroll) await tls.ReadExactlyAsync(supplied, auth.Token);
                            accepted = trustedHash == null && (enroll == (pairing != null)) &&
                                CryptographicOperations.FixedTimeEquals(supplied, Encoding.ASCII.GetBytes(Code));
                        }
                        if (!accepted)
                        {
                            await tls.WriteAsync(new byte[] { 0 }, auth.Token);
                            continue;
                        }
                        if (enroll)
                        {
                            byte[] secret = RandomNumberGenerator.GetBytes(32);
                            try
                            {
                                await tls.WriteAsync(new byte[] { 3 }, auth.Token);
                                await tls.WriteAsync(secret, auth.Token);
                                var ready = new byte[1];
                                await tls.ReadExactlyAsync(ready, auth.Token);
                                if (ready[0] != 1) continue;
                                pairing!.SavePC(cert, secret);
                            }
                            finally { CryptographicOperations.ZeroMemory(secret); }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or AuthenticationException or OperationCanceledException)
                    {
                        // Cancellation can race a TLS EOF. Two opposite catch filters could both miss it.
                        if (waiting.IsCancellationRequested)
                            throw new OperationCanceledException("已停止等待配对。", ex, waiting.Token);
                        System.Diagnostics.Trace.WriteLine($"[FarmLan] handshake: {ex.GetBaseException().Message}");
                        continue;
                    }
                    waiting.Token.ThrowIfCancellationRequested();
                    discovery.Cancel();
                    await tls.WriteAsync(new byte[] { send ? (byte)1 : (byte)2 }, token);
                    if (!Modern(tls))
                    {
                        listener.Stop();
                        await ExchangeAsync(tls, send, path, progress, token);
                        return;
                    }
                    if (!send)
                    {
                        using var confirmation = CancellationTokenSource.CreateLinkedTokenSource(token);
                        confirmation.CancelAfter(TimeSpan.FromSeconds(95));
                        var answer = new byte[8];
                        await ReadPromptAsync(tls, answer, confirmation.Token);
                        if (!answer.AsSpan().SequenceEqual("SVLGO!!!"u8))
                            throw new InvalidDataException("手机已取消发送。");
                    }
                    var ticket = RandomNumberGenerator.GetBytes(32);
                    try
                    {
                        await tls.WriteAsync(ticket, token);
                        var protocol = tls.NegotiatedApplicationProtocol;
                        await TransferAsync(tls, send, path, progress, ct => RejoinHostAsync(ticket, protocol, ct),
                            protocol == ProfileProtocol || protocol == CheckpointProtocol || protocol == RestartProtocol, token, isHost: true,
                            persistent: protocol == RestartProtocol ? pairing : null, pin: pin, modProfile: modProfile);
                    }
                    finally { CryptographicOperations.ZeroMemory(ticket); }
                    return;
                }
                throw new IOException("配对失败次数过多，请重新生成配对码。");
            }
            finally
            {
                listener.Stop();
                discovery.Cancel();
                await broadcast;
            }
        }

        private async Task<Stream> RejoinHostAsync(byte[] ticket, SslApplicationProtocol protocol, CancellationToken ct)
        {
            var peer = await listener.AcceptTcpClientAsync(ct);
            SslStream? tls = null;
            try
            {
                // The listener can wait for the lifetime of the transfer. Each accepted
                // connection still has a short deadline to authenticate its resume ticket.
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
                handshake.CancelAfter(TimeSpan.FromSeconds(8));
                ct = handshake.Token;
                var remote = ((IPEndPoint)peer.Client.RemoteEndPoint!).Address;
                if (external == null && !IsLanAddress(remote) &&
                    !(IPAddress.IsLoopback(address) && IPAddress.IsLoopback(remote)))
                    throw new IOException("请在相同局域网重新连接。");
                var socket = peer.GetStream();
                await socket.WriteAsync(pin, ct);
                tls = new SslStream(socket);
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = cert, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ApplicationProtocols = [protocol]
                }, ct);
                byte[] proof = new byte[ticket.Length];
                await tls.ReadExactlyAsync(proof, ct);
                bool valid = tls.NegotiatedApplicationProtocol == protocol && CryptographicOperations.FixedTimeEquals(ticket, proof);
                CryptographicOperations.ZeroMemory(proof);
                if (!valid) throw new IOException("续传凭据无效。");
                await tls.WriteAsync(new byte[] { 5 }, ct);
                return tls;
            }
            catch (Exception e)
            {
                tls?.Dispose();
                peer.Dispose();
                if (e is AuthenticationException) throw new IOException("续传连接握手失败。", e);
                throw;
            }
        }

        public void Dispose()
        {
            listener.Stop();
            cert.Dispose();
        }
    }

    // In manual mode the user compares the fingerprint with the PC display BEFORE
    // the code is sent. QR mode pins the complete certificate digest directly.
    public static Task<bool> ConnectAsync(string address, string code, byte[]? qrPin, string path,
        Func<string, Task<bool>> approvePin, Func<Task<bool>> prepareUpload, IProgress<int>? progress, CancellationToken token,
        FarmPairing? pairing = null, bool external = false) =>
        ConnectAsync(address, code, qrPin, path, (check, _) => approvePin(check), _ => prepareUpload(),
            progress, token, pairing, external);

    public static async Task<bool> ConnectAsync(string address, string code, byte[]? qrPin, string path,
        Func<string, CancellationToken, Task<bool>> approvePin, Func<CancellationToken, Task<bool>> prepareUpload,
        IProgress<int>? progress, CancellationToken token, FarmPairing? pairing = null, bool external = false,
        bool modProfile = false)
    {
        if (modProfile && (pairing != null || external))
            throw new ArgumentException("Mod 方案仅支持局域网单次配对。");
        var trusted = pairing?.Exists == true;
        if (!trusted && !ValidCode(code)) throw new InvalidDataException("请输入电脑上的 8 位配对码。");
        if (!external && (!IPAddress.TryParse(address, out var ip) || ip.ToString() != address ||
            (!IsLanAddress(ip) && !IPAddress.Loopback.Equals(ip)))) throw new InvalidDataException("请填写电脑的局域网 IPv4 地址。");
        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var auth = CancellationTokenSource.CreateLinkedTokenSource(token);
        auth.CancelAfter(TimeSpan.FromSeconds(12));
        await ConnectSocketAsync(client, address, external, auth.Token);
        byte[] pin = new byte[32];
        await client.GetStream().ReadExactlyAsync(pin, auth.Token);
        var saved = trusted ? pairing!.Load(false) : default;
        if (trusted && !CryptographicOperations.FixedTimeEquals(saved.Identity, pin))
            throw new AuthenticationException("电脑身份与可信记录不符，已停止连接。请核对地址或在两端解除配对。");
        if (qrPin != null && !CryptographicOperations.FixedTimeEquals(qrPin, pin))
            throw new AuthenticationException("二维码已失效或电脑不匹配，请重新扫码。");
        using var tls = ClientStream(client, pin);
        await tls.AuthenticateAsClientAsync(ClientOptions(pairing != null, modProfile), auth.Token);
        if (modProfile && tls.NegotiatedApplicationProtocol != ProfileProtocol)
            throw new AuthenticationException("请先在电脑打开 Mod 方案同步。");
        // Human verification has its own window. A CTS that already fired during
        // the prompt cannot be reset with CancelAfter.
        auth.CancelAfter(Timeout.InfiniteTimeSpan);
        if (!trusted && qrPin == null && !await PromptAsync(tls, ct => approvePin(Fingerprint(pin), ct), token)) throw new OperationCanceledException("已取消核对。");
        auth.CancelAfter(TimeSpan.FromSeconds(15));
        if (trusted)
        {
            await tls.WriteAsync("SVLLINK!"u8.ToArray(), auth.Token);
            try { await tls.WriteAsync(saved.Credential, auth.Token); }
            finally { CryptographicOperations.ZeroMemory(saved.Credential); }
        }
        else
        {
            if (pairing != null) await tls.WriteAsync("SVLPAIR!"u8.ToArray(), auth.Token);
            await tls.WriteAsync(Encoding.ASCII.GetBytes(code), auth.Token);
        }
        var result = new byte[1];
        await tls.ReadExactlyAsync(result, auth.Token);
        if (!trusted && pairing != null && result[0] == 3)
        {
            byte[] secret = new byte[32];
            try
            {
                await tls.ReadExactlyAsync(secret, auth.Token);
                pairing.SavePhone(pin, secret, external ? address : "");
            }
            finally { CryptographicOperations.ZeroMemory(secret); }
            await tls.WriteAsync(new byte[] { 1 }, auth.Token);
            await tls.ReadExactlyAsync(result, auth.Token);
        }
        if (result[0] is not (1 or 2)) throw new IOException("请核对配对码，确保两端的「记住设备」选项一致。更换设备请先在两端解除配对。");
        bool uploading = result[0] == 2;
        if (uploading && !await PromptAsync(tls, prepareUpload, token))
        {
            if (Modern(tls)) await tls.WriteAsync("SVLSTOP!"u8.ToArray(), token);
            throw new OperationCanceledException("已取消发送。");
        }
        if (!Modern(tls))
        {
            await ExchangeAsync(tls, uploading, path, progress, token);
            return uploading;
        }
        using var start = CancellationTokenSource.CreateLinkedTokenSource(token);
        start.CancelAfter(StallLimit);
        if (uploading) await tls.WriteAsync("SVLGO!!!"u8.ToArray(), start.Token);
        var ticket = new byte[32];
        try
        {
            await tls.ReadExactlyAsync(ticket, start.Token);
            var protocol = tls.NegotiatedApplicationProtocol;
            await TransferAsync(tls, uploading, path, progress,
                ct => RejoinPhoneAsync(address, external, pin, ticket, protocol, ct),
                protocol == ProfileProtocol || protocol == CheckpointProtocol || protocol == RestartProtocol, token,
                persistent: protocol == RestartProtocol ? pairing : null, pin: pin, modProfile: modProfile);
        }
        finally { CryptographicOperations.ZeroMemory(ticket); }
        return uploading;
    }

    private static async Task ExchangeAsync(Stream tls, bool send, string path, IProgress<int>? progress, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        var ct = timeout.Token;
        var meter = new TransferProgress(progress);
        byte[] header = new byte[40];
        if (send)
        {
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            CheckSize(input.Length);
            BinaryPrimitives.WriteInt64BigEndian(header, input.Length);
            (await SHA256.HashDataAsync(input, ct)).CopyTo(header, 8);
            input.Position = 0;
            await tls.WriteAsync(header, ct);
            await CopyAsync(input, tls, input.Length, meter, ct);
            byte[] ack = new byte[1];
            await tls.ReadExactlyAsync(ack, ct);
            if (ack[0] != 1) throw new IOException("对方未确认接收。");
        }
        else
        {
            await tls.ReadExactlyAsync(header, ct);
            long length = BinaryPrimitives.ReadInt64BigEndian(header);
            CheckSize(length);
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, true))
            {
                await CopyAsync(tls, output, length, meter, ct);
                output.Position = 0;
                var received = await SHA256.HashDataAsync(output, ct);
                if (!CryptographicOperations.FixedTimeEquals(received, header.AsSpan(8)))
                    throw new InvalidDataException("存档接收校验失败。");
            }
            await tls.WriteAsync(new byte[] { 1 }, ct);
        }
        meter.Complete();
    }

    private static void CheckSize(long length, bool modProfile = false)
    {
        if (modProfile && (length <= 0 || length > 16L * 1024 * 1024))
            throw new InvalidDataException("Mod 方案为空或超过 16 MiB。");
        if (length <= 0 || length > MaxArchive) throw new InvalidDataException("存档 ZIP 为空或超过传输上限。");
    }

    private static async Task CopyAsync(Stream input, Stream output, long length, TransferProgress progress, CancellationToken token,
        long offset = 0, CancellationTokenSource? stall = null)
    {
        byte[] buffer = new byte[65536];
        for (long copied = offset; copied < length;)
        {
            int count;
            try { count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(length - copied, buffer.Length)), token); }
            catch (IOException ex) when (input is FileStream)
            {
                throw new TransferException("无法读取本机存档快照，请重新准备传输。", ex);
            }
            if (count == 0 && input is FileStream) throw new InvalidDataException("本机存档快照不完整。");
            if (count == 0) throw new EndOfStreamException("连接中断，未接收完整存档。");
            try { await output.WriteAsync(buffer.AsMemory(0, count), token); }
            catch (IOException ex) when (output is FileStream)
            {
                throw new TransferException("无法写入临时存档，请检查本机可用空间和文件权限。", ex);
            }
            stall?.CancelAfter(StallLimit);
            copied += count;
            progress.Advance(copied, length);
        }
    }
}
