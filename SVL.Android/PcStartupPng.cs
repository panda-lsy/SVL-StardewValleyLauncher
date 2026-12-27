#nullable enable
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace SVL.Android;

/// <summary>Read-only startup data, released on first draw or memory pressure. Disk hints contain only path fingerprints;
/// never open paths from the hint file or reuse bytes across launches.</summary>
internal sealed class PcStartupPng : IDisposable
{
    private sealed record Entry(DateTime Modified, byte[] Data)
    {
        public int Served;
        public Decoded? Pixels;
    }
    private sealed record Decoded(int Width, int Height, Array Data);
    private sealed class ReadyStream(Entry entry) : MemoryStream(entry.Data, writable: false)
    {
        internal Entry Origin { get; } = entry;
    }
    private const int PixelBudget = 8 * 1024 * 1024;
    private int _pixelBytes, _pixelHits;
    private const int MaxFiles = 8192, MaxSize = 64 * 1024, Budget = 20 * 1024 * 1024;
    private readonly ConcurrentDictionary<string, Entry> _ready = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _requested = new(StringComparer.Ordinal);
    private readonly string _root;
    private readonly string _history;
    private readonly bool _compactReads;
    private readonly bool _cachePixels;
    private int _stopped, _bytes, _prepared, _hits, _stale, _reuses, _paths;
    internal Task Completion { get; }
    internal string Summary => $"pngHits={_hits}/{_prepared}; pngBytes={_bytes}; pngStale={_stale}; " +
        $"pngReuses={_reuses}; pngPaths={_paths}; pixelHits={_pixelHits}; pixelBytes={_pixelBytes}";

    internal PcStartupPng(string root, string cacheDir, List<string> scanned,
        bool compactReads = false, bool cachePixels = false)
    {
        _compactReads = compactReads;
        _cachePixels = cachePixels;
        _root = Path.TrimEndingDirectorySeparator(root);
        _history = Path.Combine(cacheDir, $"svl-png-{Fingerprint(_root):x16}.bin");
        Completion = Task.Run(() => Prepare(scanned));
    }

    private ulong Fingerprint(string name)
    {
        // Preserve the existing hint format. Avoid allocating two arrays for
        // each path in the walk; long or non-ASCII paths can still fall back.
        if (_compactReads)
        {
            Span<byte> path = stackalloc byte[512];
            if (Encoding.UTF8.TryGetBytes(name.AsSpan(), path, out int used))
            {
                Span<byte> hash = stackalloc byte[32];
                SHA256.HashData(path[..used], hash);
                return BitConverter.ToUInt64(hash);
            }
        }
        return BitConverter.ToUInt64(SHA256.HashData(Encoding.UTF8.GetBytes(name)));
    }

    private static bool OptionalFailure(Exception e) =>
        e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException;

    private HashSet<ulong> ReadHistory()
    {
        var ids = new HashSet<ulong>();
        try
        {
            using var reader = new BinaryReader(File.OpenRead(_history));
            long size = reader.BaseStream.Length;
            if (size % 8 == 0 && size <= MaxFiles * 8)
                for (long i = 0; i < size; i += 8) ids.Add(reader.ReadUInt64());
        }
        catch (Exception e) when (OptionalFailure(e)) { ids.Clear(); }
        return ids;
    }

    // Only consider names supplied by this launch's complete walk, inside the
    // active instance. No speculative traversal through linked directories.
    internal static bool OrdinaryDirectory(string root, string? dir, Dictionary<string, bool> checkedDirs)
    {
        if (dir == null) return false;
        if (checkedDirs.TryGetValue(dir, out var ok)) return ok;
        if (dir != root && !OrdinaryDirectory(root, Path.GetDirectoryName(dir), checkedDirs)) return false;
        return checkedDirs[dir] = (File.GetAttributes(dir) & (FileAttributes.ReparsePoint | FileAttributes.Directory))
            == FileAttributes.Directory;
    }

    private void Prepare(List<string> scanned)
    {
        var ids = ReadHistory();
        var dirs = new Dictionary<string, bool>(StringComparer.Ordinal);
        int attempts = 0;
        foreach (var path in scanned)
        {
            if (Volatile.Read(ref _stopped) != 0 || attempts >= MaxFiles || _bytes >= Budget) break;
            if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) continue;
            // First run: restrict speculation to the small numbered AT variants.
            if (ids.Count != 0 ? !ids.Contains(Fingerprint(path))
                : !Path.GetFileName(path).StartsWith("texture_", StringComparison.OrdinalIgnoreCase)) continue;
            attempts++;
            try
            {
                if (_requested.ContainsKey(path) || !OrdinaryDirectory(_root, Path.GetDirectoryName(path), dirs)) continue;
                var info = new FileInfo(path);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    info.Length is <= 0 or > MaxSize || info.Length > Budget - _bytes) continue;
                using var input = OpenForPrefetch(path, _compactReads);
                var bytes = new byte[(int)info.Length];
                input.ReadExactly(bytes);
                if (input.Length != bytes.Length || File.GetLastWriteTimeUtc(input.SafeFileHandle) != info.LastWriteTimeUtc)
                    continue;
                if (Volatile.Read(ref _stopped) != 0) break;
                _ready[path] = new Entry(info.LastWriteTimeUtc, bytes);
                _bytes += bytes.Length;
                _prepared++;
                if (Volatile.Read(ref _stopped) != 0) _ready.TryRemove(path, out _);
            }
            catch (Exception e) when (OptionalFailure(e)) { /* Actual reads still use File.OpenRead. */ }
        }
    }

    // The prefetcher already owns an exact-sized array and reads the entire
    // file once. Bypass FileStream's extra 4 KiB buffer for those reads only.
    internal static FileStream OpenForPrefetch(string path, bool compact) => compact
        ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1)
        : File.OpenRead(path);

    internal Stream Open(string path)
    {
        if (Volatile.Read(ref _stopped) == 0 && path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            // ConcurrentDictionary.Count takes all stripe locks. Only count new paths.
            if (Volatile.Read(ref _paths) < MaxFiles && _requested.TryAdd(path, 0))
                Interlocked.Increment(ref _paths);
            if (_ready.TryGetValue(path, out var entry))
            {
                try
                {
                    var file = new FileInfo(path);
                    if (file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0 &&
                        file.Length == entry.Data.Length && file.LastWriteTimeUtc == entry.Modified)
                    {
                        // Multiple consumers may load a texture. Each gets an independent
                        // read-only stream, never a shared cursor, bitmap or GPU texture.
                        if (Interlocked.Exchange(ref entry.Served, 1) == 0)
                            Interlocked.Increment(ref _hits);
                        else
                            Interlocked.Increment(ref _reuses);
                        return _cachePixels ? new ReadyStream(entry) : new MemoryStream(entry.Data, writable: false);
                    }
                }
                catch (Exception e) when (OptionalFailure(e)) { }
                if (_ready.TryRemove(path, out _)) Interlocked.Increment(ref _stale);
            }
        }
        return File.OpenRead(path);
    }

    // The stream is the capability: only Open's checked, current bytes qualify.
    // Never return the cache array: RawTextureData can be changed by a Mod.
    internal T[]? Reuse<T>(Stream input, out int width, out int height) where T : unmanaged
    {
        width = height = 0;
        if (input is not ReadyStream ready || Volatile.Read(ref _stopped) != 0 ||
            Volatile.Read(ref ready.Origin.Pixels) is not { Data: T[] data } cached) return null;
        width = cached.Width;
        height = cached.Height;
        Interlocked.Increment(ref _pixelHits);
        return (T[])data.Clone();
    }

    internal void Remember<T>(Stream input, T[] pixels, int width, int height) where T : unmanaged
    {
        if (input is not ReadyStream ready || width <= 0 || height <= 0 ||
            (long)width * height != pixels.Length || Volatile.Read(ref _stopped) != 0 ||
            Volatile.Read(ref ready.Origin.Pixels) != null) return;
        long length = (long)pixels.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
        if (length > 65536) return;
        int bytes = (int)length;
        if (Interlocked.Add(ref _pixelBytes, bytes) > PixelBudget ||
            Interlocked.CompareExchange(ref ready.Origin.Pixels,
                new Decoded(width, height, (T[])pixels.Clone()), null) != null)
            Interlocked.Add(ref _pixelBytes, -bytes);
    }

    internal Task SaveHistoryAsync()
    {
        // Run after first draw; never block the render thread on cache I/O.
        return Task.Run(() =>
        {
            if (_requested.IsEmpty) return;
            try
            {
                using var file = new BinaryWriter(File.Create(_history));
                foreach (var name in _requested.Keys.Take(MaxFiles)) file.Write(Fingerprint(name));
            }
            catch (Exception e) when (OptionalFailure(e)) { }
        });
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _stopped, 1);
        _ready.Clear();
    }
}
