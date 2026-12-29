using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SVL.Avalonia.Services;

// One graph per completed scan. Only required dependencies (including ContentPackFor)
// are edges. A package owner is a filesystem relationship, not a dependency.
internal sealed class ModDependencyGraph
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    private readonly Dictionary<int, HashSet<int>> _needs = new();
    private readonly Dictionary<int, List<int>> _users = new();
    private readonly Dictionary<int, string> _reason = new();
    private readonly Dictionary<int, int> _via = new();
    private readonly List<int[]> _cycles = [];
    private readonly RescueMod[] _mods;
    internal int Count => _mods.Length;
    internal int Blocked => _reason.Count + _via.Count;
    internal int CycleCount => _cycles.Count;
    internal string[] Labels => _mods.Select(m => $"{m.Name} · {m.Id}").ToArray();

    internal ModDependencyGraph(string root, IEnumerable<RescueMod> mods)
    {
        var known = mods.Where(m => !string.IsNullOrWhiteSpace(m.Id)).ToArray();
        var installed = known.Select(m => m.Id).ToHashSet(Ids);
        _mods = known.Where(m => m.Enabled && !ModRescue.HasDisabledParent(root, m.Path))
            .OrderBy(m => m.Name, Ids).ThenBy(m => m.Path, StringComparer.Ordinal).ToArray();
        var providers = Enumerable.Range(0, Count).ToLookup(i => _mods[i].Id, Ids);
        for (int i = 0; i < Count; i++) { _users[i] = []; _needs[i] = []; }
        for (int i = 0; i < Count; i++)
        {
            if (providers[_mods[i].Id].Count() > 1) _reason[i] = "重复 ID";
            foreach (var dep in _mods[i].Requires)
            {
                var matches = providers[dep.Id];
                if (matches.Count() != 1)
                {
                    var label = matches.Any() ? "重复安装" : installed.Contains(dep.Id) ? "已停用" : "缺失";
                    _reason.TryAdd(i, $"{dep.Id}（{label}）");
                    continue;
                }
                var target = matches.First();
                if (_needs[i].Add(target)) _users[target].Add(i);
                if (ModRescue.Below(_mods[target].Version, dep.Minimum))
                    _reason.TryAdd(i, $"{dep.Id}（当前 {_mods[target].Version}，需要 ≥ {dep.Minimum}）");
            }
        }

        foreach (var group in ModTrialGroups.Components(_needs, _users))
        {
            if (group.Length == 1 && !_needs[group[0]].Contains(group[0])) continue;
            _cycles.Add(group);
            foreach (var i in group) _reason.TryAdd(i, "循环依赖");
        }

        // A multi-source breadth-first search gives each affected Mod one shortest
        // explanation, even on very long dependency chains or cyclic graphs.
        var pending = new Queue<int>(_reason.Keys);
        while (pending.TryDequeue(out int provider))
            foreach (int user in _users[provider])
                if (!_reason.ContainsKey(user) && _via.TryAdd(user, provider))
                {
                    _origins.Add(user, Origin(provider));
                    pending.Enqueue(user);
                }
    }

    internal IEnumerable<RescueIssue> Issues()
    {
        foreach (var group in _cycles)
        {
            var mod = _mods[group[0]];
            yield return new(RescueKind.Dependency, $"循环依赖 · {mod.Name}",
                $"涉及 {group.Length} 项：{List(group)}。请核对配套版本与必需前置。", RescueAction.Details, mod.Path);
        }
        foreach (var group in _via.Keys.GroupBy(Origin))
        {
            var i = group.First();
            yield return new(RescueKind.Dependency, $"间接受影响 · {group.Count()} 个 Mod",
                $"示例路径：{Explain(i)}。先处理上游前置，再刷新检查。", RescueAction.Details, _mods[i].Path);
        }
    }

    private readonly Dictionary<int, int> _origins = new();
    private int Origin(int node) => _origins.GetValueOrDefault(node, node);

    private string Explain(int node)
    {
        int end = Origin(node);
        if (!_reason.TryGetValue(end, out var reason)) return "没有发现必需前置阻断";
        var names = new List<string> { _mods[node].Id };
        while (_via.TryGetValue(node, out var next))
        {
            if (names.Count == 6) { names.Add("…"); names.Add(_mods[end].Id); break; }
            names.Add(_mods[next].Id);
            node = next;
        }
        names.Add(reason);
        return string.Join(" → ", names);
    }

    private string List(IEnumerable<int> ids)
    {
        var names = ids.Select(i => _mods[i].Id).Take(13).ToArray();
        return names.Length == 0 ? "无" : string.Join("、", names.Take(12)) + (names.Length > 12 ? " 等" : "");
    }

    private HashSet<int> Reach(HashSet<int> starts, bool downstream)
    {
        var reached = new HashSet<int>(starts);
        var queue = new Queue<int>(starts);
        while (queue.TryDequeue(out int current))
        {
            IEnumerable<int> edges = downstream ? _users[current] : _needs[current];
            foreach (var other in edges)
                if (reached.Add(other)) queue.Enqueue(other);
        }
        reached.ExceptWith(starts);
        return reached;
    }

    internal string Describe(int i)
    {
        if (i < 0 || i >= Count) return "";
        var deps = _mods[i].Requires;
        var upstream = Reach([i], false);
        var downstream = Reach([i], true);
        var direct = deps.Select(d => d.Id + (d.Minimum.Length > 0 ? " ≥ " + d.Minimum : ""));
        return $"{Explain(i)}\n直接必需（{deps.Length}）  {(deps.Length == 0 ? "无" : string.Join("、", direct))}" +
            $"\n已启用的直接及间接前置（{upstream.Count}）  {List(upstream)}" +
            $"\n依赖它的 Mod（直接 {_users[i].Count}，合计 {downstream.Count}）  {List(downstream)}";
    }

    internal string RemovalWarning(IEnumerable<string> directories)
    {
        var targets = directories.Select(Path.TrimEndingDirectorySeparator)
            .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var removed = new HashSet<int>();
        for (int i = 0; i < Count; i++)
        {
            for (string? dir = Path.TrimEndingDirectorySeparator(_mods[i].Path); dir != null; dir = Path.GetDirectoryName(dir))
                if (targets.Contains(dir)) { removed.Add(i); break; }
        }
        var users = Reach(removed, true);
        return users.Count == 0 ? "" :
            $"\n\n其他 {users.Count} 个启用中的 Mod 直接或间接依赖这些目录，操作后可能无法加载：{List(users)}。";
    }
}
