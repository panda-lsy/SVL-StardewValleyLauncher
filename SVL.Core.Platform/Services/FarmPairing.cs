using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SVL.Core.Platform.Services;

// One explicitly linked computer/phone at a time. No keys in the save, backup, logs or QR.
public sealed class FarmPairing(string directory)
{
    public static string PrivateDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SVL", "FarmLink");
    private string PathName => Path.Combine(directory, "peer.bin");
    public bool Exists => File.Exists(PathName);
    public void Forget() => ClearDownload(forget: true);
    public void DiscardDownload() => ClearDownload(forget: false);
    private void ClearDownload(bool forget)
    {
        if (!Directory.Exists(directory)) return;
        using var slot = new FarmDownload(directory);
        slot.Discard();
        if (forget) File.Delete(PathName);
    }

    public bool HasPendingDownload
    {
        get
        {
            if (!Directory.Exists(directory)) return false;
            using var slot = new FarmDownload(directory);
            return slot.Pending(Exists);
        }
    }
    public bool KeepDownloadOnCancel { get; set; }
    public bool CanResumeDownload { get; internal set; }
    internal FarmDownload OpenDownload()
    {
        // Check the trust record under the same lock as Forget, before any network retries.
        var slot = new FarmDownload(directory);
        if (Exists) return slot;
        slot.Dispose();
        throw new IOException("当前配对已解除，请重新连接。");
    }

    // Files are in the current user's local profile or Android's private no-backup directory.
    // Publish a new trust record only once; a second pairing cannot silently replace a peer.
    private void Save(bool host, byte[] identity, byte[] credential, string endpoint)
    {
        if (!Path.IsPathFullyQualified(directory)) throw new IOException("无法访问本机设备目录。");
        Directory.CreateDirectory(directory);
        PcSaveArchive.CheckPath(directory);
        var temp = Path.Combine(directory, Guid.NewGuid().ToString("N"));
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(host ? "SVL-H1" : "SVL-C1");
                writer.Write(credential);
                writer.Write(endpoint);
                writer.Write(identity);
                writer.Flush();
                stream.Flush(true);
            }
            File.Move(temp, PathName);
        }
        finally { File.Delete(temp); }
    }

    internal void SavePC(X509Certificate2 certificate, byte[] token)
    {
        var pfx = certificate.Export(X509ContentType.Pfx);
        try { Save(true, pfx, SHA256.HashData(token), ""); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }
    internal void SavePhone(byte[] pin, byte[] token, string endpoint) => Save(false, pin, token, endpoint);

    internal (byte[] Identity, byte[] Credential, string Endpoint) Load(bool host)
    {
        PcSaveArchive.CheckPath(directory);
        PcSaveArchive.CheckPath(PathName);
        using var stream = File.OpenRead(PathName);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        if (stream.Length > 32768 || reader.ReadString() != (host ? "SVL-H1" : "SVL-C1"))
            throw new InvalidDataException("配对记录异常，请解除配对后重试。");
        byte[] credential = reader.ReadBytes(32);
        string endpoint = reader.ReadString();
        byte[] identity = reader.ReadBytes((int)(stream.Length - stream.Position));
        if (credential.Length != 32 || (!host && identity.Length != 32) || endpoint.Length > 260)
            throw new InvalidDataException("配对记录不完整，请解除配对后重试。");
        return (identity, credential, endpoint);
    }

    public string SavedAddress => Exists ? Load(false).Endpoint : "";
}

public readonly record struct FarmEndpoint(string Host, int Port)
{
    public override string ToString() => Port == FarmLan.Port ? Host : $"{Host}:{Port}";

    public static FarmEndpoint Parse(string text)
    {
        static InvalidDataException Invalid() => new("请输入 IPv4 或域名，可附端口，例如 farm.example.com:43871。");
        if (string.IsNullOrWhiteSpace(text) || text.Length > 264 || text.Any(char.IsControl)) throw Invalid();
        // Some Android keyboards emit a full-width colon or append a space after ':'.
        var parts = text.Replace('：', ':').Split(':', StringSplitOptions.TrimEntries);
        var port = FarmLan.Port;
        if (parts.Length > 2 || parts.Length == 2 &&
            (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535))
            throw Invalid();
        var host = parts[0];
        if (IPAddress.TryParse(host, out var ip))
        {
            if (!Allowed(ip) || host != ip.ToString()) throw Invalid();
        }
        else
        {
            if (host.Length > 253 || !host.Contains('.') || host.All(c => char.IsAsciiDigit(c) || c == '.') ||
                host.Split('.').Any(s => s.Length is 0 or > 63 || s[0] == '-' || s[^1] == '-' ||
                    s.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))) throw Invalid();
        }
        return new(host.ToLowerInvariant(), port);
    }

    private static bool Allowed(IPAddress ip)
    {
        byte[] b = ip.GetAddressBytes();
        return b.Length == 4 && b[0] is > 0 and < 224 and not 127 && !(b[0] == 169 && b[1] == 254);
    }

    internal async Task<IPAddress[]> ResolveAsync(CancellationToken ct)
    {
        if (IPAddress.TryParse(Host, out var ip) && Allowed(ip)) return [ip];
        var addresses = (await Dns.GetHostAddressesAsync(Host, AddressFamily.InterNetwork, ct)).Where(Allowed).ToArray();
        return addresses.Length == 0 ? throw new IOException("域名未解析到可连接的 IPv4 地址。") : addresses;
    }
}
