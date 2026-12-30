using System.Diagnostics;
using SVL.Core.Platform.Services;

namespace SVL.Avalonia.Services;

// Bound to a single Process. There is no global console subscription or polling.
internal sealed class DesktopStartupTrace(string instance, bool smapi, StartupMode mode, Stopwatch? preparation = null)
{
    private readonly Stopwatch _clock = preparation ?? Stopwatch.StartNew();
    private readonly DateTimeOffset _start = DateTimeOffset.UtcNow - (preparation?.Elapsed ?? TimeSpan.Zero);
    private readonly Guid _id = Guid.NewGuid();
    private readonly Dictionary<StartupPoint, long> _marks = new();
    private int _mods = -1, _packs = -1;
    private volatile bool _ready;
    private StartupModCost[]? _costs;
    private int? _exit;
    private string? _expectedMods;
    private bool _sampling;

    internal void Exited(int code)
    {
        lock (_marks)
        {
            _exit = code;
            _ready = true;
            Snapshot().QueueSave(instance);
        }
    }

    private async Task MeasureLoadsAsync(string mods)
    {
        try
        {
            var costs = await SmapiLoadSampler.ReadAsync(mods, _start, () => _ready).ConfigureAwait(false);
            if (costs.Length == 0) return;
            lock (_marks)
            {
                _costs = costs;
                if (_ready) Snapshot().QueueSave(instance);
            }
        }
        catch (Exception e) { Debug.WriteLine("SMAPI 计时不可用 " + e.GetType().Name); }
    }

    internal Process? Start(ExternalProcessService launcher, string executable, string arguments, string? directory, string? mods = null)
    {
        if (smapi && !string.IsNullOrWhiteSpace(instance))
            _expectedMods = mods ?? Path.Combine(instance, "Mods");
        Mark(StartupPoint.Prepared);
        var process = launcher.TryStartProcess(executable, arguments, directory, Observe);
        if (process != null) Mark(StartupPoint.Process);
        return process;
    }

    internal void Mark(StartupPoint point)
    {
        lock (_marks)
        {
            if (!_marks.TryAdd(point, _clock.ElapsedMilliseconds)) return;
            if (!_sampling && _expectedMods is { } mods && point is StartupPoint.Metadata or StartupPoint.LoadMods)
            {
                _sampling = true;
                _ = Task.Run(() => MeasureLoadsAsync(mods));
            }
            if (point == StartupPoint.ModsReady) _ready = true;
            if (point is StartupPoint.ModsReady or StartupPoint.Process or StartupPoint.Window)
                Snapshot().QueueSave(instance);
        }
    }

    internal StartupSample Snapshot()
    {
        lock (_marks) return new(_id, _start, false, smapi, mode, new(_marks), _mods, _packs, ModCosts: _costs, ExitCode: _exit);
    }

    // A Mod can have spaces in its display name, including a trailing " SMAPI".
    internal static ReadOnlySpan<char> SmapiMessage(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty || text[0] != '[') return default;
        int end = text.IndexOf(']');
        if (end < 1) return default;
        var source = text[1..end].Trim();
        if (source is not "SMAPI")
        {
            if (source.Length < 15 || source[8] != ' ' ||
                !TimeOnly.TryParseExact(source[..8], "HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out _)) return default;
            var fields = source[9..].TrimStart();
            int split = fields.IndexOf(' ');
            if (split <= 0 || fields[..split] is not ("TRACE" or "DEBUG" or "INFO" or "ALERT" or "WARN" or "ERROR") ||
                fields[split..].TrimStart() is not "SMAPI") return default;
        }
        return text[(end + 1)..].Trim();
    }

    internal void Observe(string line)
    {
        if (_ready || !smapi || line.Length > 2048) return;
        var text = DebugConsoleService.StripSmapiColors(line).AsSpan().Trim();
        var message = SmapiMessage(text);
        if (message.IsEmpty) return;
        lock (_marks)
        {
            if (_ready) return;
            switch (message)
            {
                case "Scanning for malicious files...": Mark(StartupPoint.Scan); break;
                case "Loading mod metadata...": Mark(StartupPoint.Metadata); break;
                case "Loading mods...": Mark(StartupPoint.LoadMods); break;
                case "Launching mods...": Mark(StartupPoint.LaunchMods); break;
                case "Mods loaded and ready!": Mark(StartupPoint.ModsReady); break;
                default:
                    if (!message.StartsWith("Loaded ", StringComparison.Ordinal)) return;
                    var rest = message[7..];
                    int index = rest.IndexOf(' ');
                    if (index <= 0 || !int.TryParse(rest[..index], out int count) || count < 0) return;
                    switch (rest[(index + 1)..].TrimEnd(':'))
                    {
                        case "mod": case "mods": _mods = count; Mark(StartupPoint.ModsListed); break;
                        case "content pack": case "content packs": _packs = count; Mark(StartupPoint.PacksListed); break;
                    }
                    break;
            }
        }
    }
}
