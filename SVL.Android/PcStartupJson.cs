#nullable enable
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace SVL.Android;

// Only immutable file contents can be speculated on. SMAPI still chooses the
// paths, deserializes on the caller thread and retains its own converters.
internal sealed class PcStartupJson : IDisposable
{
    private sealed record Entry(DateTime Modified, int Length, byte[]? Bytes, string? Text, bool Data);
    private const int Budget = 8 * 1024 * 1024, MaxFiles = 3072;
    private const int DataBudget = 12 * 1024 * 1024, MaxDataSize = 4 * 1024 * 1024;
    private readonly bool _dataReads;
    private int _dataBytes, _dataHits, _textHits;
    private readonly string _root;
    private readonly bool _compactReads;
    private readonly ConcurrentDictionary<string, Entry> _ready = new(StringComparer.Ordinal);
    private int _bytes, _stopped, _prepared, _hits, _manifests, _stale;
    private long _ticks;
    internal Task Completion { get; private set; }
    internal string Summary => $"jsonHits={_hits}/{_prepared}; manifestReads={_manifests}; jsonBytes={_bytes}; " +
        $"jsonStale={_stale}; jsonReadMs={Interlocked.Read(ref _ticks) * 1000 / Stopwatch.Frequency}; " +
        $"dataHits={_dataHits}; dataBytes={_dataBytes}; textHits={_textHits}";

    public PcStartupJson(string root, bool compactReads = false, bool dataReads = false)
    {
        _dataReads = dataReads;
        _compactReads = compactReads;
        _root = Path.TrimEndingDirectorySeparator(root);
        Completion = Task.Run(PrepareManifests);
    }

    private static bool Optional(Exception e) =>
        e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException;

    private void PrepareManifests()
    {
        try
        {
            if ((File.GetAttributes(_root) & FileAttributes.ReparsePoint) != 0) return;
            var dirs = Directory.EnumerateDirectories(_root).Take(1024).ToArray();
            if (dirs.Length < 96) return;
            foreach (var dir in dirs)
            {
                if (Volatile.Read(ref _stopped) != 0) break;
                Prepare(Path.Combine(dir, "manifest.json"));
            }
        }
        catch (Exception e) when (Optional(e)) { }
    }

    internal void QueuePacks(List<string> scanned)
    {
        var first = Completion;
        Completion = Task.Run(async () =>
        {
            await first.ConfigureAwait(false);
            foreach (var path in scanned)
            {
                if (Volatile.Read(ref _stopped) != 0 || _prepared >= MaxFiles) break;
                if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                var file = Path.GetFileName(path);
                if (file is "content.json" or "texture.json" or "config.json" ||
                    Path.GetFileName(Path.GetDirectoryName(path)) == "i18n")
                    Prepare(path);
                else if (_dataReads && _dataBytes < DataBudget && Path.GetDirectoryName(path) is { } dir &&
                         Path.GetFileName(dir) == "data" && Path.GetFileName(Path.GetDirectoryName(dir)) == "assets")
                    Prepare(path, data: true);
            }
        });
    }

    private readonly Dictionary<string, bool> _directories = new(StringComparer.Ordinal);
    private void Prepare(string path, bool data = false)
    {
        try
        {
            if (!PcStartupPng.OrdinaryDirectory(_root, Path.GetDirectoryName(path), _directories)) return;
            var info = new FileInfo(path);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length <= 0) return;
            if (_dataReads && info.Length > 131072 && info.Name == "content.json") data = true;
            if (data ? info.Length > MaxDataSize || info.Length > DataBudget - _dataBytes
                     : info.Length > 131072 || info.Length > Budget - _bytes + _dataBytes) return;
            using var input = PcStartupPng.OpenForPrefetch(path, _compactReads);
            var bytes = new byte[(int)info.Length];
            input.ReadExactly(bytes);
            if (input.Length != bytes.Length || File.GetLastWriteTimeUtc(input.SafeFileHandle) != info.LastWriteTimeUtc ||
                Volatile.Read(ref _stopped) != 0) return;
            // Decode CP content and large Mod data while SMAPI loads assemblies.
            // Retain only the result, never both representations. At most 2 UTF-16
            // bytes per input byte, even with the UTF-8 replacement fallback.
            bool decode = _dataReads && (data || info.Name == "content.json");
            var text = decode ? Decode(bytes) : null;
            _ready[path] = new Entry(info.LastWriteTimeUtc, bytes.Length, decode ? null : bytes, text, data);
            if (data) _dataBytes += bytes.Length;
            _bytes += bytes.Length;
            _prepared++;
            if (Volatile.Read(ref _stopped) != 0) _ready.TryRemove(path, out _);
        }
        catch (Exception e) when (Optional(e)) { }
    }

    private string Decode(byte[] bytes)
    {
        // An ASCII first byte other than NUL rules out every BOM detected
        // by StreamReader. Still use its exact decoder for all other inputs.
        if ((_compactReads || _dataReads) && bytes.Length > 0 && bytes[0] is > 0 and < 128)
            return Encoding.UTF8.GetString(bytes);
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    public string Read(string path)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            if (Volatile.Read(ref _stopped) == 0 && _ready.TryRemove(path, out var entry))
            {
                try
                {
                    var info = new FileInfo(path);
                    if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) == 0 &&
                        info.Length == entry.Length && info.LastWriteTimeUtc == entry.Modified)
                    {
                        var text = entry.Text ?? Decode(entry.Bytes!);
                        if (entry.Text != null) Interlocked.Increment(ref _textHits);
                        if (entry.Data) Interlocked.Increment(ref _dataHits);
                        Interlocked.Increment(ref _hits);
                        if (Path.GetFileName(path.AsSpan()).SequenceEqual("manifest.json")) Interlocked.Increment(ref _manifests);
                        return text;
                    }
                }
                catch (Exception e) when (Optional(e)) { }
                Interlocked.Increment(ref _stale);
            }
            return File.ReadAllText(path);
        }
        finally { Interlocked.Add(ref _ticks, Stopwatch.GetTimestamp() - started); }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _stopped, 1);
        _ready.Clear();
    }
}
