using System.Buffers.Binary;

namespace SVL.Core.Platform.Services;

/// <summary>
/// PC 版 XNB 内容资源的只读文件源。用于 SVL 独立 Android MonoGame 内容宿主，
/// 不依赖 APK AssetManager，也不复制或修改正版游戏资源。
/// </summary>
public sealed record SvlXnbHeader(
    char Platform, byte FormatVersion, byte Flags, uint DeclaredLength)
{
    public bool IsCompressed => (Flags & 0xC0) != 0;
}

public sealed class SvlPcGameContentSource
{
    // Dialogue and data files often fit within one FileStream buffer. Detach those
    // streams before decoding; never retain a cross-request cache of Mod assets.
    private const int DetachedLimit = 4096;
    private int _detached;
    public int DetachedStreams => Volatile.Read(ref _detached);
    private readonly string _root;
    private readonly IReadOnlyDictionary<string, string> _xnbAssets;

    public string ContentDirectory => _root;
    public int AssetCount => _xnbAssets.Count;
    public IReadOnlyCollection<string> AssetNames => _xnbAssets.Keys.ToArray();

    public SvlPcGameContentSource(string gameDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);
        _root = Path.GetFullPath(Path.Combine(gameDirectory, "Content"));
        if (!Directory.Exists(_root))
            throw new DirectoryNotFoundException("PC 游戏 Content 目录不存在：" + _root);

        var indexed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var enumeration = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            MatchCasing = MatchCasing.CaseInsensitive,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        foreach (var path in Directory.EnumerateFiles(_root, "*.xnb", enumeration))
        {
            var normalized = Path.GetFullPath(path);
            if (!IsInsideContentDirectory(normalized))
                throw new InvalidDataException("Content 目录中发现越界资源：" + path);

            var relative = Path.GetRelativePath(_root, normalized).Replace('\\', '/');
            if (!relative.EndsWith(".xnb", StringComparison.OrdinalIgnoreCase))
                continue;
            var key = relative[..^4];
            if (!indexed.TryAdd(key, normalized))
                throw new InvalidDataException("Content 中存在大小写不同但资源名冲突的 XNB：" + key);
        }

        _xnbAssets = indexed;
    }

    /// <summary>解析并打开一个 XNB 文件；拒绝绝对路径、父目录跳转和非 XNB 文件。</summary>
    private FileStream OpenFile(string assetName)
    {
        var key = NormalizeAssetName(assetName);
        if (!_xnbAssets.TryGetValue(key, out var path))
            throw new FileNotFoundException("未找到 PC 游戏 XNB 资源：" + key);

        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("未找到 PC 游戏 XNB 资源：" + key);
        if (!IsInsideContentDirectory(info.FullName) || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("拒绝打开指向 Content 目录外的资源：" + key);

        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: info.Length <= DetachedLimit ? 1 : 4096);
    }

    public Stream OpenXnb(string assetName)
    {
        var stream = OpenFile(assetName);
        try
        {
            var length = stream.Length;
            if (length <= DetachedLimit)
            {
                var bytes = new byte[(int)length];
                stream.ReadExactly(bytes);
                stream.Dispose();
                var snapshot = new MemoryStream(bytes, writable: false);
                _ = ParseHeader(snapshot);
                snapshot.Position = 0;
                Interlocked.Increment(ref _detached);
                return snapshot;
            }
            // 早发现损坏或伪造的资源；MonoGame ContentManager 负责后续完整解码。
            _ = ParseHeader(stream);
            stream.Position = 0;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public SvlXnbHeader ReadHeader(string assetName)
    {
        using var stream = OpenFile(assetName);
        return ParseHeader(stream);
    }

    internal static SvlXnbHeader ParseHeader(Stream stream, long? sourceLength = null)
    {
        Span<byte> header = stackalloc byte[10];
        try
        {
            stream.ReadExactly(header);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("XNB 文件小于 10 字节，资源损坏。", ex);
        }

        if (header[0] != (byte)'X' || header[1] != (byte)'N' || header[2] != (byte)'B')
            throw new InvalidDataException("资源头不是 XNB，拒绝交给 MonoGame 解码。");

        var length = BinaryPrimitives.ReadUInt32LittleEndian(header[6..]);
        if (length < 10 || length > (sourceLength ?? stream.Length))
            throw new InvalidDataException("XNB 资源长度字段无效。");

        return new((char)header[3], header[4], header[5], length);
    }

    private bool IsInsideContentDirectory(string path) =>
        path.StartsWith(_root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static string NormalizeAssetName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (Path.IsPathRooted(name) || name[0] is '/' or '\\' ||
            name.IndexOfAny([':', '\0']) >= 0)
            throw new ArgumentException("不得使用绝对路径或非法资源路径。", nameof(name));

        var normalized = name.Replace('\\', '/');
        foreach (var range in normalized.AsSpan().Split('/'))
            if (normalized.AsSpan()[range] is "" or "." or "..")
                throw new ArgumentException("资源路径含非法空段或父目录跳转。", nameof(name));
        return normalized.EndsWith(".xnb", StringComparison.OrdinalIgnoreCase)
            ? normalized[..^4] : normalized;
    }
}
