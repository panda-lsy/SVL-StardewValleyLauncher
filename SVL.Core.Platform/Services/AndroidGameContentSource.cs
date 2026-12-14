using System.IO.Compression;

namespace SVL.Core.Platform.Services;

/// <summary>Read-only view over the Content trees in the installed base and split APKs.</summary>
public sealed class AndroidGameContentSource : IDisposable
{
    private const string Prefix = "assets/Content/";
    private readonly List<ZipArchive> _archives = [];
    private readonly Dictionary<string, ZipArchiveEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    public int Count => _entries.Count;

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
                    if (!entry.FullName.StartsWith(Prefix, StringComparison.Ordinal) ||
                        !entry.FullName.EndsWith(".xnb", StringComparison.OrdinalIgnoreCase) || entry.Length == 0)
                        continue;
                    var name = entry.FullName[Prefix.Length..^4];
                    if (name.Length == 0 || name.Contains('\\') || name.Contains(':') || name.Any(char.IsControl)
                        || name.Split('/').Any(part => part is "" or "." or "..") || !_entries.TryAdd(name, entry))
                        throw new InvalidDataException("游戏分包中有重复或无效的 XNB 资源名。");
                }
            }
        }
        catch { Dispose(); throw; }
    }

    public SvlXnbHeader CheckSample()
    {
        var entry = _entries.Values.FirstOrDefault() ?? throw new InvalidDataException("未找到游戏 XNB 资源。");
        using var stream = entry.Open();
        return SvlPcGameContentSource.ParseHeader(stream, entry.Length);
    }

    // MonoGame expects seekable streams. Only expand the requested resource, not the whole game.
    public Stream OpenXnb(string asset)
    {
        if (!_entries.TryGetValue(SvlPcGameContentSource.NormalizeAssetName(asset), out var entry))
            throw new FileNotFoundException("找不到 Android 游戏资源：" + asset);
        if (entry.Length > 64 * 1024 * 1024) throw new InvalidDataException("XNB 资源过大。");
        using var input = entry.Open();
        var data = new byte[(int)entry.Length];
        input.ReadExactly(data);
        if (input.ReadByte() != -1) throw new InvalidDataException("XNB 资源大小不符。");
        var stream = new MemoryStream(data, writable: false);
        SvlPcGameContentSource.ParseHeader(stream);
        stream.Position = 0;
        return stream;
    }

    public void Dispose()
    {
        _entries.Clear();
        foreach (var archive in _archives) archive.Dispose();
        _archives.Clear();
    }
}
