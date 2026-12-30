using System.Diagnostics;
using System.Text;

namespace SVL.Avalonia.Services;

// SMAPI writes per-Mod load markers at TRACE level even when the console hides them.
// Measure receipt intervals, never divide a phase total among installed mods.
internal sealed class SmapiLoadSampler
{
    private readonly List<StartupModCost> _costs = new();
    private string? _lastId;
    private long _lastUs;
    private bool _loading;
    internal bool Finished { get; private set; }

    internal void Observe(ReadOnlySpan<char> line, long nowUs)
    {
        if (Finished) return;
        var message = DesktopStartupTrace.SmapiMessage(line);
        if (message.IsEmpty) return;
        if (message is "Loading mods...") { _loading = true; return; }
        if (!_loading) return;
        if (message.StartsWith("Loaded ", StringComparison.Ordinal) || message is "Launching mods...")
        {
            // The tail can include validation and sorting. Do not charge it to the last Mod.
            Finished = true;
            return;
        }
        if (!message.Contains(" (from ", StringComparison.Ordinal)) return;
        if (_lastId != null && nowUs - _lastUs >= 30000 && _costs.Count < 512)
            _costs.Add(new(_lastId, nowUs - _lastUs, 0, 0, 0));
        _lastUs = nowUs;
        _lastId = null;
        int start = message.LastIndexOf(", ID: ", StringComparison.Ordinal);
        if (start < 0) return;
        var id = message[(start + 6)..];
        int stop = id.IndexOfAny(',', ')');
        if (stop is <= 0 or > 96) return;
        var candidate = id[..stop].ToString();
        if (StartupModCost.SafeId(candidate)) _lastId = candidate;
    }

    internal StartupModCost[] Result() => StartupModCost.Top(_costs);

    internal static async Task<StartupModCost[]> ReadAsync(string mods, DateTimeOffset started, Func<bool> stop)
    {
        var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "StardewValley", "ErrorLogs", "SMAPI-latest.txt");
        var clock = Stopwatch.StartNew();
        // Bounded, read-only, short-lived. Never store or forward raw trace text.
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 8192, FileOptions.SequentialScan);
        using var reader = new StreamReader(input, Encoding.UTF8);
        var parser = new SmapiLoadSampler();
        var buffer = new char[8192];
        var line = new StringBuilder();
        bool matched = false, fresh = false;
        int total = 0;
        while (!parser.Finished && !stop() && clock.Elapsed.TotalSeconds < 90 && total < 8 * 1024 * 1024)
        {
            var count = reader.Read(buffer, 0, buffer.Length);
            if (count == 0)
            {
                await Task.Delay(12).ConfigureAwait(false);
                continue;
            }
            total += count;
            long us = clock.Elapsed.Ticks / 10;
            for (int i = 0; i < count; i++)
            {
                if (buffer[i] != '\n')
                {
                    if (line.Length < 4097 && buffer[i] != '\r') line.Append(buffer[i]);
                    continue;
                }
                var text = line.Length <= 4096 ? line.ToString() : "";
                line.Clear();
                if (matched && fresh) { parser.Observe(text, us); continue; }
                const string header = "Mods go here: ";
                const string stamp = "Log started at ";
                var body = DesktopStartupTrace.SmapiMessage(text);
                if (body.StartsWith(header, StringComparison.Ordinal))
                {
                    if (!string.Equals(Path.TrimEndingDirectorySeparator(mods), Path.TrimEndingDirectorySeparator(body[header.Length..].ToString()),
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return [];
                    matched = true;
                }
                if (body.StartsWith(stamp, StringComparison.Ordinal) && DateTimeOffset.TryParseExact(body[stamp.Length..], "yyyy-MM-ddTHH:mm:ss 'UTC'",
                    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var time))
                {
                    if (time < started.AddSeconds(-1) || time > DateTimeOffset.UtcNow.AddSeconds(1)) return [];
                    fresh = true;
                }
                if ((!matched || !fresh) && total > 65536) return [];
            }
        }
        return matched && fresh ? parser.Result() : [];
    }
}
