using System.IO.Compression;
using System.Text.Json;

namespace SVL.Avalonia.Services;

internal enum PackDelta { SameFile, Add, Replace, Review }
internal sealed record PackDeltaRow(PackDelta Kind, string Name, string Reason, PackTarget? Target = null);
internal sealed record PackTarget(string Platform, long Project, long File, string Id, string Version,
    string? Directory, long InstalledFile)
{
    public PackChild[] Children { get; init; } = [];
}
internal sealed record PackChild(string Id,string Directory);

internal sealed record PackPreview(string Format, PackDeltaRow[] Rows, int Skipped, int Unlisted)
{
    internal HashSet<string> Overlays { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    internal int ProtectedCount { get; init; }
    internal PackTarget[] Targets => Rows.Select(r => r.Target).OfType<PackTarget>().ToArray();
    public string Summary => $"{Format} · 清单相同 {Count(PackDelta.SameFile)} · 新增候选 {Count(PackDelta.Add)} · 版本变更 {Count(PackDelta.Replace)} · 待核对 {Count(PackDelta.Review)}";

    private int Count(PackDelta kind) => Rows.Count(r => r.Kind == kind);
    public string Details
    {
        get
        {
            var changes = Rows.Where(r => r.Kind != PackDelta.SameFile).OrderByDescending(r => r.Kind).ToArray();
            var lines = changes.Take(12).Select(r =>
                $"{(r.Kind == PackDelta.Add ? "新增候选" : r.Kind == PackDelta.Replace ? "版本变更" : "待核对")} · {r.Name}　{r.Reason}");
            string suffix = changes.Length > 12 ? $"\n另有 {changes.Length - 12} 项差异。" : "";
            return $"仅比较 Mod 清单和本地来源凭证，尚未核验文件内容。跳过 {Skipped} 个可选、继承或加载器条目。本地未匹配 {Unlisted} 项，全部保留。\n" +
                $"跳过覆盖区 {ProtectedCount} 个文件，不写入游戏、存档或全局设置。已匹配的本地覆盖文件及配置将保留。\n" +
                string.Join("\n", lines) + suffix + "\n预览不会下载、覆盖配置或删除 Mod。";
        }
    }
}

public sealed partial class ModpackInstallService
{
    private sealed record PackKey(string Platform, long Project);
    private sealed record PackItem(string Name, string Id, PackKey? Project, long File, string Version, bool Enabled = true);

    // Compare immutable upstream IDs; folder and display names alone never authorize replacement.
    internal static PackPreview PreviewIncrement(string archive, string modsRoot, RescueMod[] installed, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var zip = ZipFile.OpenRead(archive);
        if (zip.Entries.Count > 100_000) throw new InvalidDataException("压缩包文件过多。");
        var entries = zip.Entries.Where(e => !e.FullName.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase))
            .Select(e => (Entry: e, Path: e.FullName.Replace('\\','/').TrimStart('/'))).ToArray();
        var ids = StringComparer.OrdinalIgnoreCase;
        var plans = new List<PackItem>();
        int skipped = 0;
        var anchors = entries.Where(p => ids.Equals(Path.GetFileName(p.Path), "modpack.json") ||
            ids.Equals(Path.GetFileName(p.Path), "manifest.json") || ids.Equals(Path.GetFileName(p.Path), "sources.json")).ToArray();
        if (anchors.Length == 0) throw new InvalidDataException("未找到整合包清单。");
        int depth = anchors.Min(p => p.Path.Count(c => c == '/'));
        var roots = anchors.Where(p => p.Path.Count(c => c == '/') == depth).ToArray();
        if (roots.Select(p => p.Path[..(p.Path.LastIndexOf('/') + 1)]).Distinct(ids).Count() != 1 ||
            roots.Select(p => p.Path).Distinct(ids).Count() != roots.Length)
            throw new InvalidDataException("无法确定唯一的整合包根目录。");
        ZipArchiveEntry? Get(string name) => roots.FirstOrDefault(p => ids.Equals(Path.GetFileName(p.Path), name)).Entry;
        JsonElement Read(ZipArchiveEntry entry)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Length is <= 0 or > 8_388_608) throw new InvalidDataException("整合包清单大小异常。");
            using var input = entry.Open();
            var bytes = new byte[(int)entry.Length];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1) throw new InvalidDataException("清单长度异常。");
            using var doc = JsonDocument.Parse(System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'), ManifestJsonOptions);
            return doc.RootElement.Clone();
        }

        var overlays = new HashSet<string>(ids);
        int protectedCount = 0;
        string overrideRoot = "overrides";
        string format;
        var metadata = Get("modpack.json");
        var sources = Get("sources.json");
        if (metadata != null || sources != null)
        {
            format = "SVL";
            List<JsonElement> declared = [];
            if (metadata != null)
            {
                var json = Read(metadata);
                if (json.ValueKind == JsonValueKind.Object && TryGetJsonPropertyIgnoreCase(json,"mods",out var items) &&
                    items.ValueKind == JsonValueKind.Array) declared = ParseSourceEntries(items);
            }
            var rows = sources == null ? [] : ParseSourceEntries(Read(sources));
            if (rows.Count == 0) rows = declared;
            else if (declared.Count > 0) rows = MergeSourceEntriesWithManifest(rows, declared);
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                if ((IsInheritedCompositeSourceEntry(row) && !IsTargetedInheritedArchiveEntry(row)) ||
                    (TryGetJsonPropertyIgnoreCase(row, "enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False))
                {
                    skipped++;
                    continue;
                }
                string id = GetJsonString(row, "installTargetUniqueId","uniqueID","unique_id")?.Trim() ?? "";
                var (project, file) = ReadPackIdentity(row);
                plans.Add(new(GetJsonString(row, "name","modName","directoryName") ?? (id.Length > 0 ? id : "未知条目"),
                    id, project, file, GetJsonString(row, "version","modVersion") ?? ""));
            }
        }
        else
        {
            format = "CurseForge";
            var json = Read(Get("manifest.json") ?? throw new InvalidDataException("未找到 manifest.json。"));
            if (json.ValueKind != JsonValueKind.Object || !TryGetJsonPropertyIgnoreCase(json, "files", out var files) ||
                files.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("所选 ZIP 不含 CurseForge 整合包文件列表。");
            var parsed = json.Deserialize<CurseforgeManifest>(CurseforgeManifestJsonOptions)
                ?? throw new InvalidDataException("清单解析失败。");
            if (!string.IsNullOrWhiteSpace(parsed.Overrides)) overrideRoot = parsed.Overrides;
            foreach (var entry in parsed.Files)
            {
                token.ThrowIfCancellationRequested();
                if (entry == null) throw new InvalidDataException("清单包含空条目。");
                if (!entry.Required || entry.ProjectId == 898372) { skipped++; continue; }
                plans.Add(new($"CurseForge #{entry.ProjectId}", "",
                    entry.ProjectId > 0 ? new("Curseforge", entry.ProjectId) : null, entry.FileId, ""));
            }
        }
        if (plans.Count == 0 || plans.Count > 10000)
            throw new InvalidDataException("没有可比较的 Mod 条目，或清单超过 10000 项。");

        string prefix = roots[0].Path[..(roots[0].Path.LastIndexOf('/') + 1)];
        overrideRoot = overrideRoot.Replace('\\','/').TrimEnd('/');
        SafeParts(overrideRoot);
        foreach (var (_,path) in entries)
        {
            token.ThrowIfCancellationRequested();
            if (!path.StartsWith(prefix,StringComparison.OrdinalIgnoreCase) || path.EndsWith('/')) continue;
            var relative = path[prefix.Length..];
            var section = new[] {overrideRoot,"overrides","settings"}.FirstOrDefault(section =>
                relative.StartsWith(section + "/",StringComparison.OrdinalIgnoreCase));
            if (section == null && !relative.StartsWith("Mods/",StringComparison.OrdinalIgnoreCase)) continue;
            SafeParts(relative);
            protectedCount++;
            if (section != null && !ids.Equals(section, "Mods")) relative = relative[(section.Length + 1)..];
            if (relative.StartsWith("Mods/",StringComparison.OrdinalIgnoreCase)) overlays.Add(relative[5..]);
        }
        var children = new Dictionary<int,List<string>>();
        var inherited = new Dictionary<string,List<int>>(ids);
        var local = new List<PackItem>();
        foreach (var mod in installed)
        {
            token.ThrowIfCancellationRequested();
            PackKey? project = null;
            long file = 0;
            var path = Path.Combine(mod.Path, "svl-source.json");
            if (!File.Exists(path)) path = Path.Combine(mod.Path, ".source.json");
            try
            {
                if (File.Exists(path) && new FileInfo(path) is { Length: <= 1048576, LinkTarget: null })
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(path), ManifestJsonOptions);
                    var record = doc.RootElement;
                    (project, file) = ReadPackIdentity(record);
                    children[local.Count] = DeclaredChildIds(record);
                    if (TryGetSourceRelationProperty(record,"parentMod",out var parent) &&
                        GetJsonString(parent,"id","uniqueId") is { Length: > 0 } parentId)
                    {
                        if (!inherited.TryGetValue(parentId,out var links)) inherited[parentId] = links = [];
                        links.Add(local.Count);
                    }
                }
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
            local.Add(new(mod.Name, mod.Id, project, file, mod.Version, mod.Enabled && !ModRescue.HasDisabledParent(modsRoot, mod.Path)));
        }

        var byId = local.Select((m,i) => (m,i)).ToLookup(p => p.m.Id, p => p.i, ids);
        var byProject = local.Select((m,i) => (m,i)).ToLookup(p => p.m.Project, p => p.i);
        var seenId = plans.ToLookup(p => p.Id, ids);
        var seenProject = plans.ToLookup(p => p.Project);
        var linked = new HashSet<int>();
        int unlisted = local.Count(m => (m.Id.Length == 0 || !seenId.Contains(m.Id)) &&
            (m.Project == null || !seenProject.Contains(m.Project)));
        var results = new List<PackDeltaRow>();
        foreach (var entry in plans)
        {
            token.ThrowIfCancellationRequested();
            // Only need to distinguish zero, one and multiple matches, even for a large repeated archive.
            IEnumerable<int> sameId = entry.Id.Length > 0 ? byId[entry.Id] : [];
            IEnumerable<int> sameProject = entry.Project == null ? [] : byProject[entry.Project];
            var hits = sameId.Concat(sameProject).Distinct().Take(2).ToArray();
            void Mark(PackDelta kind, string reason, PackTarget? target = null) =>
                results.Add(new(kind, entry.Name, reason, target));
            if ((entry.Id.Length > 0 && seenId[entry.Id].Count() > 1) ||
                (entry.Project != null && seenProject[entry.Project].Count() > 1) || hits.Length > 1)
                Mark(PackDelta.Review,"多个条目对应同一身份");
            else if (entry.Project == null && entry.Id.Length == 0)
                Mark(PackDelta.Review,"缺少稳定身份");
            else if (entry.Project == null || entry.File <= 0)
                Mark(PackDelta.Review,"缺少可核对的来源项目或文件 ID");
            else if (hits.Length == 0)
                Mark(PackDelta.Add,"未找到对应的本地身份",
                    new(entry.Project.Platform,entry.Project.Project,entry.File,entry.Id,entry.Version,null,0));
            else
            {
                var current = local[hits[0]];
                var members = new List<PackChild>();
                bool uncertain = false;
                if (children.TryGetValue(hits[0],out var declared))
                {
                    foreach (var childId in declared)
                    {
                        var matches = byId[childId].Take(2).ToArray();
                        if (childId.Length == 0 || matches.Length != 1 || !local[matches[0]].Enabled ||
                            !inherited.TryGetValue(current.Id,out var links) || !links.Contains(matches[0]) ||
                            local[matches[0]].Project != null || seenId.Contains(childId) ||
                            !ids.Equals(Path.GetDirectoryName(installed[matches[0]].Path),Path.TrimEndingDirectorySeparator(modsRoot)))
                        { uncertain = true; break; }
                        members.Add(new(childId,installed[matches[0]].Path));
                        linked.Add(matches[0]);
                    }
                }
                if (uncertain || members.Count != (inherited.GetValueOrDefault(current.Id)?.Count ?? 0) ||
                    members.Select(c => c.Id).Distinct(ids).Count() != members.Count)
                    Mark(PackDelta.Review,"配套组件缺失、停用或来源不明确");
                else if (!current.Enabled) Mark(PackDelta.Review,"本地已停用");
                else if (entry.Id.Length > 0 && !ids.Equals(entry.Id,current.Id)) Mark(PackDelta.Review,"UniqueID 不一致");
                else if (current.Project != entry.Project || current.File <= 0)
                    Mark(PackDelta.Review,"来源不一致或缺少文件 ID");
                else if (entry.File != current.File)
                {
                    var target = installed[hits[0]];
                    if (string.IsNullOrWhiteSpace(target.Id) || !string.IsNullOrWhiteSpace(target.PackageParentPath) ||
                        !string.Equals(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(target.Path)),
                            Path.TrimEndingDirectorySeparator(modsRoot), OperatingSystem.IsWindows() ?
                                StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                        Mark(PackDelta.Review,"配套组件或非独立目录，请手动核对");
                    else Mark(PackDelta.Replace,$"{current.Name} · 文件 {current.File} → {entry.File}",
                        new(entry.Project.Platform,entry.Project.Project,entry.File,current.Id,entry.Version,target.Path,current.File) { Children = members.ToArray() });
                }
                else if (entry.Version.Length > 0 && !ids.Equals(entry.Version, current.Version)) Mark(PackDelta.Review,"文件 ID 相同但版本不同");
                else Mark(PackDelta.SameFile,"来源项目及文件 ID 一致");
            }
        }
        return new(format, results.ToArray(), skipped, unlisted - linked.Count)
            { Overlays = overlays, ProtectedCount = protectedCount };
    }

    // A malformed child list must never be interpreted as an independent download.
    private static List<string> DeclaredChildIds(JsonElement source)
    {
        if (!TryGetSourceRelationProperty(source, "childMods", out var children)) return [];
        if (children.ValueKind != JsonValueKind.Array) return [""];
        return children.EnumerateArray().Select(child => child.ValueKind == JsonValueKind.Object
            ? GetJsonString(child, "uniqueId", "id") ?? "" : "").ToList();
    }

    private static (PackKey? Key, long File) ReadPackIdentity(JsonElement source)
    {
        if (!TryGetModSourceDescriptor(source, out var info) ||
            !TryParsePositiveLong(info.ProjectId, out long project)) return (null, 0);
        var platform = NormalizeSourcePlatform(info.Platform ?? "");
        if (platform is not ("NexusMods" or "Curseforge")) return (null, 0);
        TryParsePositiveLong(info.FileId, out long file);
        return (new(platform,project), file);
    }
}
