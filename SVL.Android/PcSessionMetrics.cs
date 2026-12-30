#nullable enable
using System.Diagnostics;
using SVL.Avalonia.Services;
using System.Globalization;

namespace SVL.Android;

/// <summary>One PC host run. Never retain a Mod message, filename or user data.</summary>
internal sealed class PcSessionMetrics
{
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
    internal Action<PcSessionMetrics, long>? OnStartupMeasured { get; set; }

    internal StartupSample CreateStartupSample(bool smapi, StartupMode mode, long managedBytes)
    {
        var offsets = new Dictionary<StartupPoint, long>();
        for (int i = 0; i < _marks.Length; i++)
        {
            long at = Volatile.Read(ref _marks[i]);
            if (at > 0 && Enum.TryParse<StartupPoint>(((Stage)i).ToString(), out var point))
                offsets[point] = at - 1;
        }
        if (_firstFrameMs >= 0) offsets[StartupPoint.FirstDraw] = _firstFrameMs;
        long end = PauseTicks();
        return new(Guid.NewGuid(), _started, true, smapi, mode, offsets,
            Volatile.Read(ref _mods), Volatile.Read(ref _packs),
            _pauseStart < 0 || end < _pauseStart ? -1 : (end - _pauseStart) / TimeSpan.TicksPerMillisecond,
            managedBytes, StartupCosts());
    }

    private StartupModCost[] StartupCosts()
    {
        lock (_callbacks)
        {
            return StartupModCost.Top(_callbacks.Select(pair =>
            {
                long us = pair.Value.Wall * 1000000 / Stopwatch.Frequency;
                long data = Math.Min(us, pair.Value.Data * 1000000 / Stopwatch.Frequency);
                return new StartupModCost(pair.Key.Id, 0,
                    pair.Key.Phase == "Entry" ? us : 0,
                    pair.Key.Phase is "GameLaunched" or "GameLoop.GameLaunched" ? us : 0,
                    pair.Key.Phase is "UpdateTicked" or "GameLoop.UpdateTicked" ? us : 0, data);
            }));
        }
    }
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
    private readonly long[] _marks = new long[(int)Stage.Count];
    private readonly int _gc0 = GC.CollectionCount(0), _major = GC.CollectionCount(GC.MaxGeneration);
    private readonly long _pauseStart = PauseTicks();
    private long _xnbTicks;
    // SessionLog masks any occurrence of "code="; keep the PNG suffix in the log key.
    internal enum Work { Lookup, Json, OpenPng, DecodePng, Convert, Submit, GameLaunched,
        Entry, Translations, MetadataRead, Validate, Dependencies, GameUpdate, TickEvents, Ticked,
        SecondTick, Unvalidated, ModData, Count }
    private readonly long[] _workTicks = new long[(int)Work.Count];
    private readonly int[] _calls = new int[(int)Work.Count];
    private int _directCopies;
    private long _pixelCount;
    internal bool BeforeFirstDraw => Volatile.Read(ref _firstFrameMs) < 0;
    // Per-thread differences exclude the directory/IO workers. Never leave
    // an active Mod or a callback stack behind on an exceptional SMAPI exit.
    [ThreadStatic] private static long _dataTicks;
    [ThreadStatic] private static int _dataCalls;
    private sealed record Callback(string Phase, string Id, long Start, long CpuNs, long Data, int Reads);
    private readonly Dictionary<(string Phase, string Id),
        (int Calls, long Wall, long CpuNs, long Data, int Reads, long FirstWall, long FirstCpuNs)> _callbacks = new();
    internal static bool TrackedEvent(string name) => name is "Entry" or "GameLaunched" or "UpdateTicked"
        or "GameLoop.GameLaunched" or "GameLoop.UpdateTicked";

    internal object? BeginCallback(string phase, string? id, long cpuNs)
    {
        if (!BeforeFirstDraw || !TrackedEvent(phase)) return null;
        if (id is not { Length: > 0 and <= 96 } ||
            id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))) id = "other";
        return new Callback(phase, id, Stopwatch.GetTimestamp(), cpuNs, _dataTicks, _dataCalls);
    }

    internal void EndCallback(object? state, long cpuNs)
    {
        if (state is not Callback t || !BeforeFirstDraw) return;
        long wall = Stopwatch.GetTimestamp() - t.Start;
        lock (_callbacks)
        {
            var key = (t.Phase, t.Id);
            if (!_callbacks.TryGetValue(key, out var sum) && _callbacks.Count >= 512) return;
            long cpu = cpuNs >= t.CpuNs && t.CpuNs >= 0 && sum.CpuNs >= 0 ? sum.CpuNs + cpuNs - t.CpuNs : -1;
            _callbacks[key] = (sum.Calls + 1, sum.Wall + wall, cpu,
                sum.Data + _dataTicks - t.Data, sum.Reads + _dataCalls - t.Reads,
                sum.Calls == 0 ? wall : sum.FirstWall, sum.Calls == 0 ? cpu : sum.FirstCpuNs);
        }
    }

    // No disk I/O in a callback; emit only successful, inclusive calls at first draw.
    internal string[] CallbackSummary()
    {
        lock (_callbacks)
            return _callbacks.OrderByDescending(x => x.Value.Wall).Select(x =>
                $"PC mod run={_run}; phase={x.Key.Phase}; mod={x.Key.Id}; calls={x.Value.Calls}; " +
                $"wallUs={x.Value.Wall * 1000000 / Stopwatch.Frequency}; cpuUs={(x.Value.CpuNs < 0 ? -1 : x.Value.CpuNs / 1000)}" +
                $"; jsonCalls={x.Value.Reads}; jsonUs={x.Value.Data * 1000000 / Stopwatch.Frequency}" +
                $"; firstWallUs={x.Value.FirstWall * 1000000 / Stopwatch.Frequency}" +
                $"; firstCpuUs={(x.Value.FirstCpuNs < 0 ? -1 : x.Value.FirstCpuNs / 1000)}").ToArray();
    }
    internal long BeginWork() => BeforeFirstDraw ? Stopwatch.GetTimestamp() : 0;
    internal void EndWork(long start, Work phase)
    {
        if (start == 0 || Volatile.Read(ref _firstFrameMs) >= 0) return;
        long ticks = Stopwatch.GetTimestamp() - start;
        if (phase is Work.Json or Work.ModData)
        {
            _dataTicks += ticks;
            _dataCalls++;
        }
        Interlocked.Add(ref _workTicks[(int)phase], ticks);
        Interlocked.Increment(ref _calls[(int)phase]);
    }
    internal void RecordCopy(int pixels)
    {
        if (Volatile.Read(ref _firstFrameMs) >= 0) return;
        Interlocked.Increment(ref _directCopies);
        Interlocked.Add(ref _pixelCount, pixels);
    }

    // Inclusive wall times. GameLaunched includes nested asset loads; don't sum the columns.
    internal string WorkSummary()
    {
        var stages = new List<string>();
        for (int i = 0; i < _calls.Length; i++)
        {
            int count = Volatile.Read(ref _calls[i]);
            if (count > 0)
                stages.Add($"{(Work)i}={count}/{Interlocked.Read(ref _workTicks[i]) * 1000 / Stopwatch.Frequency}");
        }
        return $"PC assets run={_run}; calls/inclusiveMs=[{string.Join(",", stages)}]; " +
               $"directCopies={_directCopies}; pixels={Interlocked.Read(ref _pixelCount)}";
    }
    private int _manifestHits;
    internal void RecordManifestHit() => Interlocked.Increment(ref _manifestHits);
    internal bool LargeModList => Volatile.Read(ref _manifestHits) >= 128;
    internal enum Stage
    {
        GameCache, EntryAdapted, HarmonyStart, HarmonyEnd, CoreReady, Runner, ComponentInit,
        ComponentContent, Scan, Metadata, LoadMods, ModsListed, PacksListed, LaunchMods, ModsReady,
        FirstUpdate, FirstDraw, Count
    }

    // Monotonic first-seen offsets, not additive durations. Never retain Mod text.
    internal void Mark(Stage stage) =>
        Interlocked.CompareExchange(ref _marks[(int)stage], _elapsed.ElapsedMilliseconds + 1, 0);

    internal void RecordXnbOpen(long started) =>
        Interlocked.Add(ref _xnbTicks, Stopwatch.GetTimestamp() - started);

    private static long PauseTicks()
    {
        try { return GC.GetTotalPauseDuration().Ticks; }
        catch (NotSupportedException) { return -1; }
    }

    internal string StartupSummary()
    {
        var stages = new List<string>();
        for (int i = 0; i < _marks.Length; i++)
        {
            var stamp = Volatile.Read(ref _marks[i]);
            if (stamp != 0) stages.Add($"{(Stage)i}={stamp - 1}");
        }
        var pauses = PauseTicks();
        var pauseMs = _pauseStart < 0 || pauses < 0 ? -1 : (pauses - _pauseStart) / TimeSpan.TicksPerMillisecond;
        return $"PC startup run={_run}; offsetsMs=[{string.Join(",", stages)}]; " +
            $"manifestHits={Volatile.Read(ref _manifestHits)}; xnbOpenMs={Interlocked.Read(ref _xnbTicks) * 1000 / Stopwatch.Frequency}; " +
            $"gc0={GC.CollectionCount(0) - _gc0}; gcMajor={GC.CollectionCount(GC.MaxGeneration) - _major}; gcPauseMs={pauseMs}";
    }

    internal void SetHarmony(Version? version, bool compiled) =>
        Harmony = $"{version}; compiled={compiled}";

    // A Mono type error can contain assembly PublicKeyToken metadata. Keep
    // SessionLog's redaction intact and log only bounded CLR identifiers.
    private int _typeReports;
    internal string? StartupTypeFailure(string? message)
    {
        if (!HasPreviewSummary || Volatile.Read(ref _firstFrameMs) >= 0 || message is null ||
            Volatile.Read(ref _typeReports) >= 8) return null;
        var text = message.AsSpan(0, Math.Min(message.Length, 8192));
        var start = text.IndexOf("TypeLoadException:", StringComparison.Ordinal);
        if (start < 0 || Interlocked.Increment(ref _typeReports) > 8) return null;
        string phase = text.Contains("crashed on entry", StringComparison.Ordinal) ? "Entry" :
            text.Contains("GameLaunched", StringComparison.Ordinal) ? "GameLaunched" : "other";
        var names = new List<string>(6);
        foreach (var line in text[start..].EnumerateLines())
        {
            var s = line.TrimStart();
            if (s.StartsWith("at ", StringComparison.Ordinal))
            {
                var stop = s.IndexOf('(');
                if (stop > 3) Add(s[3..stop].TrimEnd());
            }
            else if (s.Contains("TypeLoadException:", StringComparison.Ordinal))
            {
                while (s.IndexOf('\'') is >= 0 and var open)
                {
                    s = s[(open + 1)..];
                    int close = s.IndexOf('\'');
                    if (close < 0) break;
                    Add(s[..close]);
                    s = s[(close + 1)..];
                }
            }
            if (names.Count >= 6) break;
        }
        return $"PC TypeLoadException phase={phase}; symbols=[{string.Join(",", names)}]";

        void Add(ReadOnlySpan<char> name)
        {
            if (names.Count >= 6 || name.Length is < 3 or > 160 || !name.Contains('.')) return;
            foreach (char c in name)
                if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '+' or '`')) return;
            names.Add(name.ToString());
        }
    }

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
        if (Volatile.Read(ref _firstFrameMs) < 0)
        {
            switch (message)
            {
                case "Scanning for malicious files...": Mark(Stage.Scan); break;
                case "Loading mod metadata...": Mark(Stage.Metadata); break;
                case "Loading mods...": Mark(Stage.LoadMods); break;
                case "Launching mods...": Mark(Stage.LaunchMods); break;
                case "Mods loaded and ready!": Mark(Stage.ModsReady); break;
            }
        }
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
            Mark(Stage.ModsListed);
            return $"SMAPI 已加载 {count} 个 Mod";
        }
        if (kind is "content pack" or "content packs")
        {
            Volatile.Write(ref _packs, count);
            Mark(Stage.PacksListed);
            return $"SMAPI 已加载 {count} 个内容包";
        }
        return null;
    }

    // Called on the render thread only, at first draw and at sparse checkpoints.
    internal string DrawSample(int openedXnb, long managedBytes, int detachedXnb = 0, int descriptors = -1,
        string audioCounters = "")
    {
        var ms = _elapsed.ElapsedMilliseconds;
        if (_firstFrameMs < 0)
        {
            Mark(Stage.FirstDraw);
            Volatile.Write(ref _firstFrameMs, ms);
            var observer = OnStartupMeasured;
            OnStartupMeasured = null;
            try { observer?.Invoke(this, managedBytes); }
            catch (Exception ex) { Debug.WriteLine(ex.GetType().Name); }
        }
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
