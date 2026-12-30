using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SVL.Avalonia.Services;

// Offsets since the beginning of one launch. Never serialize command lines, paths or log text.
public enum StartupPoint
{
    Prepared, Process, Window, GameCache, EntryAdapted, HarmonyStart, HarmonyEnd, CoreReady, Runner,
    ComponentInit, ComponentContent, Scan, Metadata, LoadMods, ModsListed, PacksListed, LaunchMods,
    ModsReady, FirstUpdate, FirstDraw
}

public enum StartupMode { Normal, Profile, Trial, Safe, SafeProfile }

// Persist only a bounded set of validated manifest IDs, not the source lines.
public sealed record StartupModCost(string Id, long LoadUs, long EntryUs, long LaunchUs, long TickUs, long JsonUs = 0)
{
    internal long TotalUs => LoadUs + EntryUs + LaunchUs + TickUs;
    internal static bool SafeId(string? id) => id is { Length: > 0 and <= 96 } && id != "other" &&
        id.Any(char.IsAsciiLetterOrDigit) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
    internal bool Valid => SafeId(Id) && LoadUs >= 0 && EntryUs >= 0 && LaunchUs >= 0 && TickUs >= 0 &&
        LoadUs <= 86400000000 && EntryUs <= 86400000000 && LaunchUs <= 86400000000 && TickUs <= 86400000000 &&
        TotalUs is > 0 and <= 86400000000 && JsonUs >= 0 && JsonUs <= TotalUs;

    internal static StartupModCost[] Top(IEnumerable<StartupModCost> rows) =>
        rows.Where(r => r.Valid).GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => new StartupModCost(g.Key, g.Sum(r => r.LoadUs), g.Sum(r => r.EntryUs),
                g.Sum(r => r.LaunchUs), g.Sum(r => r.TickUs), g.Sum(r => r.JsonUs)))
            .Where(r => r.Valid).OrderByDescending(r => r.TotalUs).ThenBy(r => r.Id, StringComparer.Ordinal)
            .Take(8).ToArray();
}

public sealed record StartupSample(Guid Id, DateTimeOffset Started, bool Android, bool Smapi, StartupMode Mode,
    Dictionary<StartupPoint, long> Offsets, int Mods = -1, int Packs = -1, long GcPauseMs = -1, long ManagedBytes = -1,
    StartupModCost[]? ModCosts = null, int? ExitCode = null)
{
    internal StartupPoint Endpoint => Android ? StartupPoint.FirstDraw :
        Smapi && Offsets.ContainsKey(StartupPoint.ModsReady) ? StartupPoint.ModsReady :
        Offsets.ContainsKey(StartupPoint.Window) ? StartupPoint.Window : StartupPoint.Process;

    internal bool Abnormal => ExitCode is not null and not 0;
    internal bool Valid => (ModCosts == null || (ModCosts.Length <= 8 && ModCosts.All(m => m is { Valid: true }))) &&
        Id != Guid.Empty && Started != default && Enum.IsDefined(Mode) &&
        Offsets is { Count: > 0 and <= 32 } && Offsets.ContainsKey(Endpoint) &&
        Offsets.All(x => Enum.IsDefined(x.Key) && x.Value is >= 0 and <= 86_400_000);

    internal long Total => Offsets[Endpoint];
    internal bool Comparable(StartupSample other) => Android == other.Android && Smapi == other.Smapi &&
        Mode == other.Mode && Endpoint == other.Endpoint && Id != other.Id && !Abnormal && !other.Abnormal &&
        (!Smapi || (Mods == other.Mods && Packs == other.Packs));

    public void QueueSave(string instance)
    {
        if (string.IsNullOrWhiteSpace(instance) || !Valid) return;
        var snapshot = this with { Offsets = new(Offsets) };
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try { StartupHistory.Save(instance, snapshot); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("启动统计保存失败 " + ex.GetType().Name); }
        });
    }
}

internal static class StartupHistory
{
    private static readonly object Gate = new();
    private const int Limit = 10;

    private static string FileFor(string instance, string? storage)
    {
        string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(instance));
        if (OperatingSystem.IsWindows()) normalized = normalized.ToUpperInvariant();
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        return Path.Combine(storage ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SVL", "StartupReports", id + ".json");
    }

    internal static StartupSample[] Read(string instance, string? storage = null)
    {
        if (string.IsNullOrWhiteSpace(instance)) return [];
        lock (Gate)
        {
            var file = FileFor(instance, storage);
            if (!File.Exists(file) || new FileInfo(file).Length > 131072) return [];
            try
            {
                var rows = JsonSerializer.Deserialize<StartupSample[]>(File.ReadAllBytes(file));
                return (rows ?? []).Where(r => r is { Valid: true }).OrderByDescending(r => r.Started).Take(Limit).ToArray();
            }
            catch (JsonException) { return []; }
        }
    }

    internal static void Save(string instance, StartupSample sample, string? storage = null)
    {
        if (!sample.Valid || string.IsNullOrWhiteSpace(instance)) return;
        lock (Gate)
        {
            var file = FileFor(instance, storage);
            var rows = Read(instance, storage);
            // The console, process and window notifications can arrive on different threads.
            if (rows.FirstOrDefault(r => r.Id == sample.Id) is { } prior)
            {
                var all = new Dictionary<StartupPoint, long>(prior.Offsets);
                foreach (var (key, value) in sample.Offsets) all.TryAdd(key, value);
                sample = sample with
                {
                    Offsets = all, Mods = Math.Max(prior.Mods, sample.Mods), Packs = Math.Max(prior.Packs, sample.Packs),
                    ModCosts = sample.ModCosts is { Length: > 0 } ? sample.ModCosts : prior.ModCosts,
                    ExitCode = sample.ExitCode ?? prior.ExitCode
                };
            }
            var history = rows.Where(r => r.Id != sample.Id).Append(sample).OrderByDescending(r => r.Started).Take(Limit).ToArray();
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var tmp = file + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(history));
                File.Move(tmp, file, true);
            }
            finally { File.Delete(tmp); }
        }
    }
}
