using System.IO.Compression;

namespace SVL.Core.Platform.Services;

/// <summary>Read-only view over the Content trees in the installed base and split APKs.</summary>
public sealed class AndroidGameContentSource : IDisposable
{
    private const string Prefix = "assets/Content/";
    private readonly List<ZipArchive> _archives = [];
    private readonly Dictionary<string, ZipArchiveEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ZipArchiveEntry> _rawEntries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _assetArchives = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _archiveGate = new();
    public int Count => _entries.Count;
    public int RawAssetCount => _rawEntries.Count;
    public int NonXnbAssetCount => _rawEntries.Count - _entries.Count;

    public AndroidGameContentSource(IReadOnlyList<string> apkPaths, CancellationToken token = default)
    {
        if (apkPaths.Count > 32) throw new InvalidDataException("APK 分包数量超限。");
        var remaining = 100_000;
        try
        {
            foreach (var path in apkPaths.Distinct(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                var file = File.OpenRead(path);
                ZipArchive archive;
                try
                {
                    remaining -= AndroidGameAssemblyStoreInspector.ValidateZipDirectory(file, remaining, token);
                    archive = new ZipArchive(file, ZipArchiveMode.Read);
                    _archives.Add(archive);
                }
                catch { file.Dispose(); throw; }
                foreach (var entry in archive.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (!entry.FullName.StartsWith(Prefix, StringComparison.Ordinal) || entry.FullName.EndsWith('/') || entry.Length == 0)
                        continue;
                    var name = entry.FullName[Prefix.Length..];
                    if (!IsSafeAssetName(name) || !_rawEntries.TryAdd(name, entry))
                        throw new InvalidDataException("游戏分包中有重复或无效的 Content 资源名。");
                    _assetArchives.Add(name, path);
                    if (name.EndsWith(".xnb", StringComparison.OrdinalIgnoreCase) &&
                        (!IsSafeAssetName(name[..^4]) || !_entries.TryAdd(name[..^4], entry)))
                        throw new InvalidDataException("游戏分包中有重复或无效的 XNB 资源名。");
                }
            }
        }
        catch { Dispose(); throw; }
    }

    public SvlXnbHeader CheckSample()
    {
        lock (_archiveGate)
        {
            var entry = _entries.Values.FirstOrDefault() ?? throw new InvalidDataException("未找到游戏 XNB 资源。");
            using var stream = entry.Open();
            return SvlPcGameContentSource.ParseHeader(stream, entry.Length);
        }
    }

    private static bool IsSafeAssetName(string name) => name.Length != 0 &&
        !name.Contains('\\') && !name.Contains(':') && !name.Any(char.IsControl) &&
        !name.Split('/').Any(part => part is "" or "." or "..");

    // Validate the original spelling before framework normalization.
    public static bool TryGetTitleContentPath(string name, out string relative)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var normalized = name.Replace('\\', '/');
        if (!IsSafeAssetName(normalized))
            throw new ArgumentException("Invalid TitleContainer relative path.", nameof(name));
        const string content = "Content/";
        if (normalized.StartsWith(content, StringComparison.OrdinalIgnoreCase))
        {
            relative = normalized[content.Length..];
            return true;
        }
        relative = string.Empty;
        return false;
    }

    public bool ContainsRawAsset(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        if (!IsSafeAssetName(relativePath)) throw new ArgumentException("Invalid Content path.");
        lock (_archiveGate) return _rawEntries.ContainsKey(relativePath);
    }

    // Raw assets are explicit Content-relative paths, including the original extension.
    // No fallback to the filesystem, launcher assets, or another app's private data.
    public Stream OpenAsset(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        if (!IsSafeAssetName(relativePath)) throw new ArgumentException("无效的 Content 相对资源名。", nameof(relativePath));
        lock (_archiveGate)
        {
            if (!_rawEntries.TryGetValue(relativePath, out var entry))
                throw new FileNotFoundException("找不到 Android 游戏资源：" + relativePath);
            return ReadEntry(entry, validateXnb: relativePath.EndsWith(".xnb", StringComparison.OrdinalIgnoreCase));
        }
    }

    // Read a small, explicit raw asset range without materializing the full ZIP entry.
    // Skipping is bounded too: this is a probe, not a random-access music streaming backend.
    public (byte[] Bytes, long AssetLength) ReadAssetRange(string relativePath, long offset, int count,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        if (!IsSafeAssetName(relativePath) || offset < 0 || offset > 16L * 1024 * 1024 ||
            count < 1 || count > 1024 * 1024)
            throw new ArgumentException("资源探测范围无效或超限。");
        lock (_archiveGate)
        {
            token.ThrowIfCancellationRequested();
            if (!_rawEntries.TryGetValue(relativePath, out var entry))
                throw new FileNotFoundException("找不到 Android 游戏资源：" + relativePath);
            if (offset > entry.Length || count > entry.Length - offset)
                throw new InvalidDataException("资源探测范围越界。");
            using var input = entry.Open();
            var discard = new byte[32768];
            while (offset > 0)
            {
                token.ThrowIfCancellationRequested();
                int size = (int)Math.Min(offset, discard.Length);
                input.ReadExactly(discard.AsSpan(0, size));
                offset -= size;
            }
            var result = new byte[count];
            for (int position = 0; position < result.Length;)
            {
                token.ThrowIfCancellationRequested();
                int size = Math.Min(32768, result.Length - position);
                input.ReadExactly(result.AsSpan(position, size));
                position += size;
            }
            return (result, entry.Length);
        }
    }

    // Independent sequential reader: never reopen/decompress the entry on each audio block.
    // It owns its archive and can be closed independently of the content manager.
    public AndroidAssetSequence OpenAssetSequence(string relativePath, long offset, int count,
        long expectedAssetLength, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        if (!IsSafeAssetName(relativePath) || offset < 0 || offset > 512L * 1024 * 1024 ||
            count < 1 || count > 32 * 1024 * 1024)
            throw new ArgumentException("资源顺序读取范围无效或超限。");
        string path, entryName;
        lock (_archiveGate)
        {
            if (!_rawEntries.TryGetValue(relativePath, out var entry))
                throw new FileNotFoundException("找不到 Android 游戏资源：" + relativePath);
            if (entry.Length != expectedAssetLength || offset > entry.Length || count > entry.Length - offset)
                throw new InvalidDataException("资源长度变化或顺序读取越界。");
            path = _assetArchives[relativePath];
            entryName = entry.FullName;
        }
        return AndroidAssetSequence.Open(path, entryName, expectedAssetLength, offset, count, token);
    }

    // MonoGame expects seekable streams. Only expand the requested resource, not the whole game.
    public Stream OpenXnb(string asset)
    {
        lock (_archiveGate)
        {
            if (!_entries.TryGetValue(SvlPcGameContentSource.NormalizeAssetName(asset), out var entry))
                throw new FileNotFoundException("找不到 Android 游戏资源：" + asset);
            return ReadEntry(entry, validateXnb: true);
        }
    }

    private static Stream ReadEntry(ZipArchiveEntry entry, bool validateXnb)
    {
        if (entry.Length > 64 * 1024 * 1024) throw new InvalidDataException("Content 资源过大。");
        using var input = entry.Open();
        var data = new byte[(int)entry.Length];
        input.ReadExactly(data);
        if (input.ReadByte() != -1) throw new InvalidDataException("Content 资源大小不符。");
        var stream = new MemoryStream(data, writable: false);
        if (validateXnb)
        {
            SvlPcGameContentSource.ParseHeader(stream);
            stream.Position = 0;
        }
        return stream;
    }

    public void Dispose()
    {
        lock (_archiveGate)
        {
            _entries.Clear();
            _rawEntries.Clear();
            _assetArchives.Clear();
            foreach (var archive in _archives) archive.Dispose();
            _archives.Clear();
        }
    }
}
