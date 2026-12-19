#nullable enable
using System.Diagnostics;
using System.Globalization;

namespace SVL.Android;

/// <summary>One PC host run. Never retain a Mod message, filename or user data.</summary>
internal sealed class PcSessionMetrics
{
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private readonly string _run = Guid.NewGuid().ToString("N")[..10];
    private int _mods = -1, _packs = -1, _errors, _reportedSmapiError, _reportedSteamBoundary;
    private ErrorGroups? _groups;
    internal void EnableErrorGroups() => _groups ??= new();
    internal bool HasPreviewSummary => _groups is not null;
    private long _firstFrameMs = -1, _peakManaged;
    private string? _lastDrawSample;
    // Publish an immutable sample to the Activity. Reading must never simulate a Draw.
    internal string? LastDrawSample => Volatile.Read(ref _lastDrawSample);
    internal string Harmony { get; private set; } = "not-observed";
    internal long ConstructorMs { get; set; } = -1;

    internal void SetHarmony(Version? version, bool compiled) =>
        Harmony = $"{version}; compiled={compiled}";

    internal string? Observe(string? source, string? message, int level)
    {
        if (level == 4)
        {
            if (_groups is { } groups) groups.Add(source, message);
            else Interlocked.Increment(ref _errors);
            if (source == "game" && ErrorGroups.IsMissingSteamApi(message.AsSpan()) &&
                Interlocked.Exchange(ref _reportedSteamBoundary, 1) == 0)
                return "当前为单机模式，桌面 Steam 联机和成就不可用";
            // Only the first SMAPI error needs a UI dispatch. Never suppress the
            // original Monitor.Log call or remove repeats from the counters.
            return source == "SMAPI" && Interlocked.Exchange(ref _reportedSmapiError, 1) == 0
                ? "SMAPI 报告错误，请查看 SMAPI 日志" : null;
        }
        if (source != "SMAPI" || message is null) return null;
        if (message.StartsWith("Loading mod", StringComparison.OrdinalIgnoreCase))
            return "SMAPI 正在加载 Mod";
        if (!message.StartsWith("Loaded ", StringComparison.Ordinal)) return null;
        var rest = message.AsSpan(7);
        var split = rest.IndexOf(' ');
        if (split <= 0 || !int.TryParse(rest[..split], NumberStyles.None, CultureInfo.InvariantCulture, out int count))
            return null;
        var kind = rest[(split + 1)..].TrimEnd(':');
        if (kind is "mod" or "mods")
        {
            Volatile.Write(ref _mods, count);
            return $"SMAPI 已加载 {count} 个 Mod";
        }
        if (kind is "content pack" or "content packs")
        {
            Volatile.Write(ref _packs, count);
            return $"SMAPI 已加载 {count} 个内容包";
        }
        return null;
    }

    // Called on the render thread only, at first draw and at sparse checkpoints.
    internal string DrawSample(int openedXnb, long managedBytes, int detachedXnb = 0, int descriptors = -1,
        string audioCounters = "")
    {
        var ms = _elapsed.ElapsedMilliseconds;
        if (_firstFrameMs < 0) _firstFrameMs = ms;
        _peakManaged = Math.Max(_peakManaged, managedBytes);
        var (errors, details) = _groups?.Snapshot() ?? (Volatile.Read(ref _errors), "");
        var sample = $"PC run={_run}; elapsedMs={ms}; runnerMs={ConstructorMs}; firstDrawMs={_firstFrameMs}; " +
            $"harmony={Harmony}; mods={Volatile.Read(ref _mods)}; packs={Volatile.Read(ref _packs)}; " +
            $"observedErrors={errors}; xnbOpens={openedXnb}; " +
            $"managedBytes={managedBytes}; sampledPeakBytes={_peakManaged}";
        Volatile.Write(ref _lastDrawSample, _groups == null ? sample :
            sample + details + $"; xnbDetached={detachedXnb}; openDescriptors={descriptors}" + audioCounters);
        return sample;
    }

    // Preview only: classify known markers, never keep arbitrary text or a source name.
    private sealed class ErrorGroups
    {
        private static readonly string[] Phases =
        [
            "UpdateTicking", "UpdateTicked", "Rendering", "Rendered", "GameLaunched",
            "ButtonPressed", "CursorMoved", "AssetRequested", "update loop", "draw loop",
            "connecting to Steam", "crashed on entry", "failed in the", "loading asset", "editing asset"
        ];
        private static readonly string[] Exceptions =
        [
            "DllNotFoundException", "MissingMethodException", "MissingFieldException", "TypeLoadException",
            "FileNotFoundException", "FileLoadException", "PlatformNotSupportedException", "NullReferenceException",
            "InvalidCastException", "InvalidOperationException", "NotImplementedException", "NotSupportedException",
            "ArgumentException", "IndexOutOfRangeException", "TypeInitializationException", "TargetInvocationException"
        ];
        private readonly Dictionary<(string Source, string Phase, string Type), int> _counts = new();
        private int _total, _overflow, _steamApiMissing;

        public void Add(string? source, string? message)
        {
            var origin = source switch
            {
                "game" => "game", "SMAPI" => "SMAPI", "Content Patcher" => "CP",
                "Generic Mod Config Menu" => "GMCM", "SVL Startup Probe" => "probe", _ => "other"
            };
            var text = (message ?? "").AsSpan();
            if (text.Length > 4096) text = text[..4096];
            // ApplyLoader errors include AssetRequestedEventArgs in the stack,
            // even when the event succeeded and the deferred image load failed.
            var phase = text.StartsWith("Mod crashed when loading asset '", StringComparison.Ordinal)
                ? "loading asset" : Match(text, Phases);
            var key = (origin, phase, Match(text, Exceptions));
            var steamApiMissing = origin == "game" && IsMissingSteamApi(text);
            lock (_counts)
            {
                _total++;
                if (steamApiMissing) _steamApiMissing++;
                if (_counts.TryGetValue(key, out var count)) _counts[key] = count + 1;
                else if (_counts.Count < 12) _counts.Add(key, 1);
                else _overflow++;
            }
        }

        // Only annotate the game's own Steam init failure. Keep it in the error total.
        internal static bool IsMissingSteamApi(ReadOnlySpan<char> text)
        {
            if (!text.StartsWith("Error connecting to Steam.", StringComparison.Ordinal)) return false;
            if (text.Length > 4096) text = text[..4096];
            const string marker = "DllNotFoundException: steam_api64";
            foreach (var line in text.EnumerateLines())
                if (line.TrimEnd().EndsWith(marker, StringComparison.Ordinal)) return true;
            return false;
        }

        private static string Match(ReadOnlySpan<char> text, string[] markers)
        {
            foreach (var marker in markers)
                if (text.Contains(marker, StringComparison.OrdinalIgnoreCase)) return marker;
            return "other";
        }

        public (int, string) Snapshot()
        {
            lock (_counts)
            {
                var groups = string.Join(",", _counts.Select(p =>
                    $"{p.Key.Source}/{p.Key.Phase}/{p.Key.Type}:{p.Value}"));
                // Only one known startup event is expected. A retry loop is a regression too.
                return (_total, $"; errorGroups=[{groups}]; overflow={_overflow}; steamApiMissing={_steamApiMissing}" +
                    $"; errorsBeyondSteamInit={_total - Math.Min(1, _steamApiMissing)}");
            }
        }
    }
}
