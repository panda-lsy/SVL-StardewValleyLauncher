using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SVL.Avalonia.Services;

internal enum RescueKind { Dependency, Installation, Log }
internal enum RescueAction { Details, Search, Enable, None }
internal sealed record RescueIssue(RescueKind Kind, string Title, string Detail,
    RescueAction Action = RescueAction.None, string Target = "");
internal sealed record RescueDependency(string Id, string Minimum);
internal sealed record RescueMod(string Path, string Name, string OriginalName, string Id, string Version,
    bool Enabled, string EntryDll, string MinimumApi, RescueDependency[] Requires)
{
    internal string PackageParentPath { get; init; } = "";
}
internal sealed record RescueReport(int Enabled, RescueIssue[] Issues, string LogStatus, ModDependencyGraph Graph);

internal static class ModRescue
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    // Ignore unknown and prerelease formats rather than guessing ordering from text.
    internal static bool Below(string installed, string minimum)
    {
        static Version? Parse(string value)
        {
            if (!Version.TryParse(value.Trim().TrimStart('v', 'V'), out var v)) return null;
            return new Version(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));
        }
        return !string.IsNullOrWhiteSpace(minimum) && Parse(installed) is { } have &&
            Parse(minimum) is { } need && have < need;
    }

    private static bool Disabled(string name) => name.StartsWith(".", StringComparison.Ordinal)
        || name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);

    internal static bool HasDisabledParent(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relative) || relative == ".") return true;
        var parts = relative.Split(Path.DirectorySeparatorChar);
        return parts.Take(parts.Length - 1).Any(Disabled);
    }

    internal static RescueReport Inspect(string root, string smapi, RescueMod[] mods, string? logDirectory, bool mobile, string[]? unreadable = null)
    {
        var issues = new List<RescueIssue>();
        var enabled = mods.Where(m => m.Enabled && !HasDisabledParent(root, m.Path)).ToArray();
        var active = enabled.Where(m => m.Id.Length > 0).ToLookup(m => m.Id, Ids);
        var installed = mods.Where(m => m.Id.Length > 0).ToLookup(m => m.Id, Ids);
        var needed = new Dictionary<string, List<(RescueMod Owner, string Minimum)>>(Ids);
        foreach (var mod in enabled)
        {
            var folder = Path.GetRelativePath(root, mod.Path);
            void Problem(string title, string detail) => issues.Add(new(RescueKind.Installation,
                $"{title} · {mod.Name}", $"{folder} · {detail}", RescueAction.Details, mod.Path));
            if (mod.Id.Length == 0)
            {
                Problem("清单异常", "无法读取 manifest.json 或缺少 UniqueID。请重新解压原包并核对清单。");
                continue;
            }
            if (active[mod.Id].Count() > 1)
                Problem("重复安装", $"多个启用目录使用 {mod.Id}。核对版本后只保留一份启用。");
            if (Below(smapi, mod.MinimumApi))
                Problem("SMAPI 版本过低", $"当前 {smapi}，至少需要 {mod.MinimumApi}。请先更新 SMAPI。");
            // Probe only a plain local filename. Never follow paths supplied by a manifest outside this Mod.
            if (mod.EntryDll.Length > 0 && mod.EntryDll.IndexOfAny(['/', '\\', ':']) < 0 &&
                !File.Exists(Path.Combine(mod.Path, mod.EntryDll)))
                Problem("缺少入口文件", $"未找到 {mod.EntryDll}，请核对平台、解压结果或重新安装此 Mod。");
            foreach (var dependency in mod.Requires)
            {
                if (!needed.TryGetValue(dependency.Id, out var owners)) needed[dependency.Id] = owners = [];
                owners.Add((mod, dependency.Minimum));
            }
        }

        foreach (var (id, owners) in needed)
        {
            var candidates = active[id].ToArray();
            if (candidates.Length > 1) continue; // The duplicate report above is actionable first.
            var affected = candidates.Length == 0 ? owners :
                owners.Where(o => Below(candidates[0].Version, o.Minimum)).ToList();
            if (affected.Count == 0) continue;
            var names = string.Join("、", affected.Take(3).Select(o =>
                o.Owner.Name + (o.Minimum.Length > 0 ? $"（需 ≥ {o.Minimum}）" : "")));
            var usage = affected.Count > 3 ? $"{names} 等 {affected.Count} 个 Mod 需要它。" : $"{names} 需要它。";
            var copies = installed[id].ToArray();
            if (copies.Length == 0)
                issues.Add(new(RescueKind.Dependency, $"缺少前置 · {id}", usage + " 搜索后请核对 UniqueID。",
                    RescueAction.Search, id));
            else if (candidates.Length == 1 || (copies.Length == 1 && affected.Any(o => Below(copies[0].Version, o.Minimum))))
            {
                var outdated = candidates.FirstOrDefault() ?? copies[0];
                issues.Add(new(RescueKind.Dependency, $"前置版本过低 · {outdated.Name}",
                    $"已安装 {outdated.Version}。{usage} 请在 Mod 管理中检测更新。", RescueAction.Details, outdated.Path));
            }
            else
            {
                var mod = copies[0];
                bool canEnable = copies.Length == 1 && !mod.Enabled && !HasDisabledParent(root, mod.Path)
                    && Disabled(Path.GetFileName(mod.Path));
                var hint = copies.Length > 1 ? "已安装多个副本，请核对后仅启用一份。" :
                    canEnable ? "确认来源后可以启用。" : "请先检查父目录是否被禁用。";
                issues.Add(new(RescueKind.Dependency, $"前置未启用 · {id}", usage + " " + hint,
                    canEnable ? RescueAction.Enable : RescueAction.Details, mod.Path));
            }
        }
        foreach (var path in unreadable ?? [])
        {
            if (Disabled(Path.GetFileName(path)) || HasDisabledParent(root, path)) continue;
            issues.Add(new(RescueKind.Installation, "清单异常 · " + Path.GetRelativePath(root, path),
                "无法识别 manifest.json。请检查 JSON 格式及必填字段，或从原包重新安装。"));
        }
        var graph = new ModDependencyGraph(root, mods);
        issues.AddRange(graph.Issues());
        var status = ModRescueLog.Append(root, logDirectory, mobile, enabled, issues);
        return new(enabled.Length, issues.OrderBy(i => i.Kind).ToArray(), status, graph);
    }
}
