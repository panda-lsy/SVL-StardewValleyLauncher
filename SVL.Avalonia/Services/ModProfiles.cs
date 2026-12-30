using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace SVL.Avalonia.Services;

internal sealed record ModProfile(Guid Key, string Name, string[] Ids, bool Archived = false)
{
    public bool IsDefault { get; init; }
    public string[] BoundSlots { get; init; } = [];
}

// Names and mod IDs are data only. No profile-supplied string is ever used as a path.
internal sealed partial class ModProfiles
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    private readonly string _root, _home;
    private readonly string? _storage;
    private string Catalog => Path.Combine(_home, "profiles.json");
    private string Current => Path.Combine(_home, "current.json");
    private sealed record Ticket(Guid Run, Guid Profile);

    internal ModProfiles(string root, string? storage = null)
    {
        _root = Path.GetFullPath(root);
        _storage = storage;
        _home = Path.Combine(storage ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SVL", "ModProfiles", ModRescueLog.InstanceMarker(_root).Split('=')[1]);
    }

    private static void Plain(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("方案目录含有链接，已停止操作。");
    }

    private void EnsureHome()
    {
        var parent = Path.GetDirectoryName(_home)!;
        Directory.CreateDirectory(parent);
        Plain(parent);
        Directory.CreateDirectory(_home);
        Plain(_home);
    }

    private static readonly JsonSerializerOptions StrictJson = new() { AllowDuplicateProperties = false };

    private static T Load<T>(string path, int limit = 4 * 1024 * 1024) where T : class
    {
        Plain(path);
        using var stream = File.OpenRead(path);
        if (stream.Length > limit) throw new InvalidDataException("配置方案记录过大。");
        return JsonSerializer.Deserialize<T>(stream, StrictJson) ?? throw new InvalidDataException("无法读取配置方案。");
    }

    private static void Save<T>(string path, T value, int limit = 4 * 1024 * 1024)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value);
                if (stream.Length > limit) throw new IOException("配置方案记录过大。");
                stream.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    internal ModProfile[] Read()
    {
        EnsureHome();
        if (!File.Exists(Catalog)) return [];
        var rows = Load<ModProfile[]>(Catalog);
        if (rows.Any(p => p == null || p.Key == Guid.Empty || string.IsNullOrWhiteSpace(p.Name)
            || p.Ids is not { Length: > 0 } || p.Ids.Any(string.IsNullOrWhiteSpace))
            || rows.Any(p => p.BoundSlots == null || p.BoundSlots.Any(string.IsNullOrWhiteSpace)
                || p.Archived && p.BoundSlots.Length != 0)
            || rows.SelectMany(p => p.BoundSlots).Distinct(StringComparer.Ordinal).Count() != rows.Sum(p => p.BoundSlots.Length)
            || rows.Count(p => p.IsDefault) > 1 || rows.Any(p => p.IsDefault && p.Archived)
            || rows.Select(p => p.Key).Distinct().Count() != rows.Length)
            throw new InvalidDataException("方案索引损坏，已保留原文件。");
        return rows;
    }

    // The default belongs to this instance, never to an exported profile.
    internal ModProfile[] SetDefault(Guid? key)
    {
        using var writer = LockCatalog();
        var rows = Read();
        if (key.HasValue && !rows.Any(row => row.Key == key && !row.Archived))
            throw new IOException("方案已归档或不存在，请刷新后重新选择。");
        for (var i = 0; i < rows.Length; i++)
            rows[i] = rows[i] with { IsDefault = rows[i].Key == key };
        Save(Catalog, rows);
        return rows;
    }

    internal bool HasCatalog => File.Exists(Catalog);

    private static string NameOf(string name, IEnumerable<ModProfile> profiles)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 48 || name.Any(char.IsControl))
            throw new IOException("请输入 1 至 48 个字符的方案名称。");
        if (profiles.Any(p => Ids.Equals(p.Name, name))) throw new IOException("该名称已使用，请检查现有和已归档的方案。");
        return name;
    }

    // Atomic replacement prevents partial JSON, but two writers reading the same
    // catalog could still lose one another's edits when a panel is reopened.
    private FileStream LockCatalog()
    {
        EnsureHome();
        var path = Path.Combine(_home, "catalog.lock");
        if (File.Exists(path)) Plain(path);
        try { return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new IOException("配置方案正在写入，请稍后重试。", ex); }
    }

    internal ModProfile Create(string name, RescueMod[] mods, IEnumerable<string> requested, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var selected = Select(mods, requested);
        token.ThrowIfCancellationRequested();
        using var writer = LockCatalog();
        var rows = Read();
        var checkedName = NameOf(name, rows);
        var profile = new ModProfile(Guid.NewGuid(), checkedName, selected.Select(m => m.Id).ToArray());
        token.ThrowIfCancellationRequested();
        var sources = CaptureSources(profile.Ids, selected, token);
        try
        {
            SaveSources(profile.Key, sources);
            token.ThrowIfCancellationRequested();
            Save(Catalog, rows.Append(profile).ToArray());
        }
        catch
        {
            File.Delete(SourceFile(profile.Key));
            throw;
        }
        return profile;
    }

    internal ModProfile Edit(Guid key, string? name = null, bool? archive = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var writer = LockCatalog();
        var rows = Read();
        int i = Array.FindIndex(rows, r => r.Key == key);
        if (i < 0) throw new IOException("方案已变化，请重新打开。");
        var current = rows[i];
        rows[i] = current with
        {
            Name = name == null ? current.Name : NameOf(name, rows.Where(p => p.Key != key)),
            Archived = archive ?? current.Archived,
            IsDefault = current.IsDefault && archive != true,
            BoundSlots = archive == true ? [] : current.BoundSlots
        };
        token.ThrowIfCancellationRequested();
        Save(Catalog, rows);
        return rows[i];
    }

    // Follow required edges only. Reuse the same indivisible groups as rescue, but
    // never include unrelated groups just because they occur earlier in the order.
    internal RescueMod[] Select(RescueMod[] mods, IEnumerable<string> requested)
        => Resolve(mods, requested, null, null);

    private RescueMod[] Resolve(RescueMod[] mods, IEnumerable<string> requested, string? extra, HashSet<string>? missing)
    {
        var active = mods.Where(m => m.Enabled && !ModRescue.HasDisabledParent(ModTrial.SourceRoot(_root, extra, m.Path), m.Path))
            .OrderBy(m => m.Path, StringComparer.Ordinal).ToArray();
        var groups = ModTrialGroups.Order(active, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var providers = active.ToLookup(m => m.Id, Ids);
        var units = groups.SelectMany(group => group.Select(m => (m.Id, group))).ToLookup(x => x.Id, Ids);
        var needed = new Queue<string>(requested);
        var chosen = new HashSet<RescueMod[]>();
        while (needed.TryDequeue(out var id))
        {
            if (string.IsNullOrWhiteSpace(id)) throw new IOException("所选 Mod 缺少 UniqueID。");
            var group = units[id].FirstOrDefault().group;
            if (group == null && missing != null) { missing.Add(id); continue; }
            if (group == null) throw new IOException($"未安装或未启用 {id}，请检查后刷新。");
            if (!chosen.Add(group)) continue;
            foreach (var mod in group)
            {
                if (string.IsNullOrWhiteSpace(mod.Id) || providers[mod.Id].Count() != 1)
                    throw new IOException($"「{mod.Name}」缺少 ID 或重复安装。");
                foreach (var dep in mod.Requires) needed.Enqueue(dep.Id);
            }
        }
        if (missing is { Count: > 0 }) return [];
        if (chosen.Count == 0) throw new IOException("请选择已启用的 Mod。");
        var selected = groups.Where(chosen.Contains).ToArray();
        ModTrialGroups.CheckSelection(selected, selected.Length);
        return selected.SelectMany(g => g).ToArray();
    }

    internal Guid Prepare(Guid key, RescueMod[] mods, CancellationToken token, Action<int,int>? progress = null)
    {
        using var writer = LockCatalog();
        var profile = Read().SingleOrDefault(p => p.Key == key && !p.Archived)
            ?? throw new IOException("请先选择未归档的方案。");
        var extra = Addons(key);
        mods = WithAddons(extra, mods, token);
        var selection = Resolve(mods, profile.Ids, extra, null);
        if (selection.Length != profile.Ids.Length || !selection.Select(m => m.Id).ToHashSet(Ids).SetEquals(profile.Ids))
            throw new IOException("配套组件或前置已变化，请重新保存方案。");
        var paths = selection.Select(m => m.Path).ToHashSet(StringComparer.Ordinal);
        // Keep all manifests in the traversal exclusion set, including unselected nested mods.
        var plan = new ModTrial(_root, mods.Select(m => paths.Contains(m.Path) ? m : m with { Enabled = false }).ToArray(), _storage, extra);
        var home = Path.Combine(_home, key.ToString("N"));
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(home))
        {
            var stage = Path.Combine(_home, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                plan.CopyProfile(stage, token, progress);
                RestoreConfigs(stage, selection, key, token);
                File.WriteAllText(Path.Combine(stage, "source"), plan.Start(false).Signature);
                token.ThrowIfCancellationRequested();
                Directory.Move(stage, home);
            }
            finally
            {
                if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
            }
        }
        Plain(home);
        var stamp = Path.Combine(home, "source");
        Plain(stamp);
        if (File.ReadAllText(stamp) != plan.Start(false).Signature)
            throw new IOException("原 Mod 清单有变化，已保留旧方案及配置。请载入勾选后另存新方案。");
        var privateMods = Path.Combine(home, "Mods");
        Plain(privateMods);
        foreach (var entry in new DirectoryInfo(privateMods).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("方案副本含有链接。");
        }
        foreach (var mod in selection)
        {
            token.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(ModTrial.SourceRoot(_root, extra, mod.Path), mod.Path);
            var dest = Path.Combine(privateMods, relative);
            Plain(dest);
            if (!Directory.EnumerateFiles(dest).Any(p => Ids.Equals(Path.GetFileName(p), "manifest.json")))
                throw new IOException($"方案副本不完整，缺少 {mod.Name} 的清单。");
        }
        token.ThrowIfCancellationRequested();
        var ticket = new Ticket(Guid.NewGuid(), key);
        Save(Current, ticket);
        return ticket.Run;
    }

    // Only a random launch ID crosses the Android process boundary.
    internal string? TryResolve(Guid run)
    {
        if (run == Guid.Empty || !File.Exists(Current)) return null;
        Plain(Path.GetDirectoryName(_home)!);
        Plain(_home);
        var ticket = Load<Ticket>(Current);
        if (ticket.Run != run) return null;
        if (!Read().Any(p => p.Key == ticket.Profile && !p.Archived))
            throw new IOException("当前配置方案已失效。");
        var path = Path.Combine(_home, ticket.Profile.ToString("N"));
        Plain(path);
        var mods = Path.Combine(path, "Mods");
        Plain(mods);
        return mods;
    }
}
