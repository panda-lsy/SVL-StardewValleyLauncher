using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SVL.Avalonia.Services;

internal static class ModTrialGroups
{
    // Input is sorted by physical path. Only explicit source relationships and duplicate
    // IDs bind folders together. ContentPackFor is a directed requirement, not ownership.
    internal static RescueMod[][] Order(RescueMod[] active, StringComparer paths)
    {
        var ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var folders = new Dictionary<string, int>(paths);
        var roots = Enumerable.Range(0, active.Length).ToArray();
        int Root(int i)
        {
            while (i != roots[i])
            {
                roots[i] = roots[roots[i]];
                i = roots[i];
            }
            return i;
        }
        void Bind(Dictionary<string, int> index, string key, int i)
        {
            if (key.Length == 0 || index.TryAdd(key, i)) return;
            var a = Root(index[key]);
            var b = Root(i);
            roots[Math.Max(a, b)] = Math.Min(a, b);
        }
        for (var i = 0; i < active.Length; i++)
        {
            var mod = active[i];
            Bind(ids, mod.Id, i);
            Bind(folders, mod.Path, i);
            // Siblings can share a virtual or disabled parent. Never add it to active.
            Bind(folders, mod.PackageParentPath, i);
        }

        var units = Enumerable.Range(0, active.Length).GroupBy(Root)
            .ToDictionary(g => g.Key, g => g.Select(i => active[i]).ToArray());
        var requires = units.Keys.ToDictionary(k => k, _ => new HashSet<int>());
        var dependants = units.Keys.ToDictionary(k => k, _ => new List<int>());
        foreach (var (key, members) in units)
        foreach (var dep in members.SelectMany(m => m.Requires))
        {
            if (!ids.TryGetValue(dep.Id, out var provider)) continue; // Report on selection.
            var other = Root(provider);
            if (other != key && requires[key].Add(other)) dependants[other].Add(key);
        }

        // Preserve path order within each dependency layer, including across refreshes.
        var result = new List<RescueMod[]>(units.Count);
        var ready = units.Keys.Where(k => requires[k].Count == 0).Order().ToArray();
        while (ready.Length > 0)
        {
            var next = new List<int>();
            foreach (var key in ready)
            {
                result.Add(units[key]);
                requires.Remove(key);
                foreach (var user in dependants[key])
                    if (requires[user].Remove(key) && requires[user].Count == 0) next.Add(user);
            }
            ready = next.Order().ToArray();
        }

        // Only cycles and their downstream users remain. Keep separate cycles and
        // dependants independently testable, in dependency-first order.
        if (requires.Count > 0)
            foreach (var component in Components(requires, dependants))
                result.Add(component.SelectMany(k => units[k]).ToArray());
        return result.ToArray();
    }

    // Iterative Kosaraju. Visit users first so the reverse pass emits providers first.
    internal static IEnumerable<int[]> Components(Dictionary<int, HashSet<int>> requires,
        Dictionary<int, List<int>> dependants)
    {
        var seen = new HashSet<int>();
        var finish = new Stack<int>();
        var stack = new Stack<(int Key, bool Leaving)>();
        foreach (var start in requires.Keys.OrderDescending())
        {
            stack.Push((start, false));
            while (stack.TryPop(out var step))
            {
                if (step.Leaving) { finish.Push(step.Key); continue; }
                if (!seen.Add(step.Key)) continue;
                stack.Push((step.Key, true));
                foreach (var user in dependants[step.Key]) stack.Push((user, false));
            }
        }
        var pending = new Stack<int>();
        while (finish.TryPop(out var key))
        {
            if (!seen.Remove(key)) continue;
            var component = new List<int>();
            pending.Push(key);
            while (pending.TryPop(out var current))
            {
                component.Add(current);
                foreach (var provider in requires[current])
                    if (seen.Remove(provider)) pending.Push(provider);
            }
            yield return component.Order().ToArray();
        }
    }

    internal static void CheckSelection(RescueMod[][] groups, int count)
    {
        var selected = groups.Take(count).SelectMany(g => g).ToArray();
        var providers = selected.Where(m => m.Id.Length > 0).ToLookup(m => m.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var mod in selected)
        foreach (var dep in mod.Requires)
        {
            if (!providers.Contains(dep.Id))
                throw new IOException($"「{mod.Name}」缺少已启用的必需前置 {dep.Id}，请先检查前置并刷新。");
            if (providers[dep.Id].All(p => ModRescue.Below(p.Version, dep.Minimum)))
                throw new IOException($"「{mod.Name}」需要 {dep.Id} ≥ {dep.Minimum}，请先更新前置并刷新。");
        }
    }
}
