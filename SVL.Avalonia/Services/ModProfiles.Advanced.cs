using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using SVL.Avalonia.ViewModels;

namespace SVL.Avalonia.Services;

internal sealed record ProfileDiff(string[] LeftOnly, string[] RightOnly, int Shared,
    string[] ChangedConfigs, string[] MissingLeft, string[] MissingRight, bool ConfigsComplete, string[] Issues);

internal sealed partial class ModProfiles
{
    // The slot is an opaque key scoped to this instance. It is never used for file I/O.
    internal void BindFarm(string slot, Guid? key)
    {
        if (string.IsNullOrWhiteSpace(slot)) throw new IOException("请先选择存档。");
        using var writer = LockCatalog();
        var rows = Read();
        if (key.HasValue && !rows.Any(p => p.Key == key && !p.Archived))
            throw new IOException("方案已归档或不存在，请刷新后重新选择。");
        for (int i = 0; i < rows.Length; i++)
        {
            var slots = rows[i].BoundSlots.Where(s => s != slot);
            rows[i] = rows[i] with { BoundSlots = (rows[i].Key == key ? slots.Append(slot) : slots).ToArray() };
        }
        Save(Catalog, rows);
    }

    private string Addons(Guid key) => CopyRoot(key) + ".addons";

    private static RescueMod[] WithAddons(string extra, RescueMod[] mods, CancellationToken token)
    {
        if (!Directory.Exists(extra)) return mods;
        foreach (var _ in Files(extra, token)) { } // Reject links before scanning any manifests.
        var local = mods.Select(m => m.Id).ToHashSet(Ids);
        var supplements = VersionSettingsPageViewModel.ScanForHomeProfile(extra, token);
        // A subsequent regular installation takes priority, including explicit disables.
        // Keep the shadowed manifest paths so the copier still skips their subtrees.
        return mods.Concat(supplements.Select(m => local.Contains(m.Id) ? m with { Enabled = false } : m)).ToArray();
    }

    internal ProfileDiff Compare(Guid left, Guid right, RescueMod[] mods, CancellationToken token)
    {
        using var writer = LockCatalog();
        var rows = Read();
        ModProfile Get(Guid id) => Array.Find(rows, p => p.Key == id) ?? throw new IOException("方案已变化。");
        var a = Get(left);
        var b = Get(right);
        if (left == right) throw new IOException("请选择另一个方案进行对比。");
        string[] Sorted(IEnumerable<string> ids) => ids.OrderBy(id => id, Ids).ToArray();
        var common = Sorted(a.Ids.Intersect(b.Ids, Ids));
        bool complete = true;
        var issues = new List<string>();
        Dictionary<string, byte[]> Effective(ModProfile row, out string[] absent)
        {
            token.ThrowIfCancellationRequested();
            var extra = Addons(row.Key);
            var missing = new HashSet<string>(Ids);
            var available = WithAddons(extra, mods, token);
            RescueMod[] selection;
            try { selection = Resolve(available, row.Ids, extra, missing); }
            catch (IOException e)
            {
                // An outdated dependency or ambiguous installation must block launch,
                // but should not prevent inspecting the two saved lists.
                var active = available.Where(m => m.Enabled &&
                    !ModRescue.HasDisabledParent(ModTrial.SourceRoot(_root, extra, m.Path), m.Path));
                absent = Sorted(row.Ids.Except(active.Select(m => m.Id), Ids));
                issues.Add($"「{row.Name}」{e.Message}");
                complete = false;
                return new(Ids);
            }
            absent = Sorted(missing);
            try
            {
                if (Directory.Exists(CopyRoot(row.Key))) return Snapshot(row, mods, token);
                var data = File.Exists(ConfigFile(row.Key))
                    ? ValidateConfigs(Load<Dictionary<string, byte[]>>(ConfigFile(row.Key), MaxFile), row.Ids)
                    : new Dictionary<string, byte[]>(Ids);
                // Before first launch, an imported config overrides just that Mod's original.
                var candidates = missing.Count == 0 ? selection : available.Where(m => m.Enabled &&
                    !ModRescue.HasDisabledParent(ModTrial.SourceRoot(_root, extra, m.Path), m.Path)).ToArray();
                long size = 0;
                var wanted = common.ToHashSet(Ids);
                foreach (var mod in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    if (!wanted.Contains(mod.Id) || data.ContainsKey(mod.Id)) continue;
                    var dir = ModFolder(ModTrial.SourceRoot(_root, extra, mod.Path), mod.Path, extra);
                    if (ConfigPath(dir) is not { } path) continue;
                    Plain(path);
                    using var stream = File.OpenRead(path);
                    if (stream.Length > MaxConfig || (size += stream.Length) > MaxTotal) throw new IOException();
                    var bytes = new byte[stream.Length];
                    stream.ReadExactly(bytes);
                    data.Add(mod.Id, bytes);
                }
                return data;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
                complete = false;
                return new(Ids);
            }
        }
        var ac = Effective(a, out var ma);
        var bc = Effective(b, out var mb);
        bool Changed(string id)
        {
            var hasA = ac.TryGetValue(id, out var x);
            var hasB = bc.TryGetValue(id, out var y);
            return hasA != hasB || (hasA && !x.AsSpan().SequenceEqual(y));
        }
        return new(Sorted(a.Ids.Except(b.Ids, Ids)), Sorted(b.Ids.Except(a.Ids, Ids)), common.Length,
            complete ? common.Where(Changed).ToArray() : [], ma, mb, complete, issues.ToArray());
    }
}
