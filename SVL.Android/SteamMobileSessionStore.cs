#nullable enable
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using SteamKit2;

namespace SVL.Android;

internal sealed class SteamMobileRefreshSession(string accountName, string refreshToken, ulong steamId)
{
    internal string AccountName { get; } = accountName;
    internal string RefreshToken { get; } = refreshToken;
    internal ulong SteamId { get; } = steamId;

    // On a LogOn request that contains a refresh token and no password, InvalidPassword is Steam's
    // response for a rejected credential. Generic Fail, AccessDenied and transport errors are ambiguous.
    internal static bool IsInvalidTokenResult(EResult result) =>
        result is EResult.Expired or EResult.Revoked or EResult.InvalidPassword;
}

internal interface ISteamMobileSessionStore
{
    SteamMobileRefreshSession? Read();
    void Write(SteamMobileRefreshSession session);
    void Clear();
}

internal interface ISteamMobileSessionCipher
{
    byte[] Encrypt(byte[] plaintext);
    byte[] Decrypt(byte[] ciphertext);
    void ForgetKey();
}

/// <summary>Single-account storage with atomic ciphertext replacement. The caller serializes access.</summary>
internal sealed class SteamMobileSessionStore(string filePath, ISteamMobileSessionCipher cipher) : ISteamMobileSessionStore
{
    private const byte FormatVersion = 1;
    private const int HeaderLength = 1 + sizeof(ulong) + sizeof(ushort);
    private const int MaxAccountBytes = 256;
    private const int MaxTokenBytes = 8192;
    private const int MaxFileBytes = HeaderLength + MaxAccountBytes + MaxTokenBytes + 128;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private readonly string _pendingPath = filePath + ".new";

    public SteamMobileRefreshSession? Read()
    {
        try
        {
            var ciphertext = ReadCiphertext();
            if (ciphertext is null) return null;
            var plaintext = cipher.Decrypt(ciphertext);
            try { return Decode(plaintext); }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException or DecoderFallbackException)
        {
            // A damaged record or a lost device key cannot restore a login. Other I/O errors retain it.
            Clear();
            return null;
        }
    }

    public void Write(SteamMobileRefreshSession session)
    {
        var plaintext = Encode(session);
        try
        {
            var ciphertext = cipher.Encrypt(plaintext);
            if (ciphertext.Length is 0 or > MaxFileBytes) throw new CryptographicException("Steam 会话加密结果大小无效。");
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            try
            {
                using (var output = new FileStream(_pendingPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    output.Write(ciphertext);
                    output.Flush(flushToDisk: true);
                }
                File.Move(_pendingPath, filePath, overwrite: true);
            }
            finally { File.Delete(_pendingPath); }
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    public void Clear()
    {
        // Either deletion or forgetting the key makes a leftover record unusable.
        try
        {
            File.Delete(filePath);
            File.Delete(_pendingPath);
        }
        finally { cipher.ForgetKey(); }
    }

    private byte[]? ReadCiphertext()
    {
        try
        {
            using var input = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is <= 0 or > MaxFileBytes) throw new InvalidDataException("Steam 会话文件大小无效。");
            var data = new byte[(int)input.Length];
            input.ReadExactly(data);
            return data;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static byte[] Encode(SteamMobileRefreshSession session)
    {
        var accountBytes = Utf8.GetByteCount(session.AccountName);
        var tokenBytes = Utf8.GetByteCount(session.RefreshToken);
        Validate(session, accountBytes, tokenBytes);
        var data = new byte[HeaderLength + accountBytes + tokenBytes];
        data[0] = FormatVersion;
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(1), session.SteamId);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(1 + sizeof(ulong)), (ushort)accountBytes);
        Utf8.GetBytes(session.AccountName, data.AsSpan(HeaderLength, accountBytes));
        Utf8.GetBytes(session.RefreshToken, data.AsSpan(HeaderLength + accountBytes));
        return data;
    }

    private static SteamMobileRefreshSession Decode(byte[] data)
    {
        if (data.Length < HeaderLength || data[0] != FormatVersion)
            throw new InvalidDataException("Steam 会话记录格式无效。");
        var steamId = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(1));
        var accountBytes = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(1 + sizeof(ulong)));
        var tokenBytes = data.Length - HeaderLength - accountBytes;
        if (accountBytes is 0 or > MaxAccountBytes || tokenBytes is <= 0 or > MaxTokenBytes)
            throw new InvalidDataException("Steam 会话记录字段大小无效。");
        var session = new SteamMobileRefreshSession(Utf8.GetString(data, HeaderLength, accountBytes),
            Utf8.GetString(data, HeaderLength + accountBytes, tokenBytes), steamId);
        Validate(session, accountBytes, tokenBytes);
        return session;
    }

    private static void Validate(SteamMobileRefreshSession session, int accountBytes, int tokenBytes)
    {
        if (session.SteamId == 0 || accountBytes is <= 0 or > MaxAccountBytes ||
            tokenBytes is <= 0 or > MaxTokenBytes || string.IsNullOrWhiteSpace(session.AccountName) ||
            session.AccountName.Any(char.IsControl) || session.RefreshToken.Any(c => c is < '!' or > '~'))
            throw new InvalidDataException("Steam 会话记录字段无效。");
    }
}
