namespace SVL.Core.Platform.Services;

public enum AndroidSmapiReferenceSource
{
    PrivateRuntime,
    HostLoadedCandidate,
    ApkStoreCandidate,
    HostOrApkCandidate,
    Missing,
    AmbiguousPrivateRuntime,
    ApkExtractedCandidate,
    AmbiguousObservedSources,
    HostPackagedCandidate
}

public sealed record AndroidSmapiReferencePlan(string Name,
    IReadOnlyList<Version> RequestedVersions, AndroidSmapiReferenceSource Source,
    IReadOnlyList<Version> KnownVersions, bool ExactVersionObserved, bool ExactIdentityObserved = false,
    bool HostPackageNameObserved = false, IReadOnlyList<string>? RequestedBy = null,
    IReadOnlyList<AndroidSmapiAssemblyReference>? RequestedIdentities = null);

/// <summary>Evidence-only dependency plan. Never loads assemblies, binds references, or approves launch.</summary>
public static class AndroidSmapiHostResolutionPlan
{
    public static IReadOnlyList<AndroidSmapiReferencePlan> Create(AndroidSmapiHostDependencyReport audit,
        IEnumerable<string> storeNames, IEnumerable<AndroidSmapiAssemblyReference> loadedHost,
        AndroidSmapiHostDependencyReport? extractedAudit = null, IEnumerable<string>? hostPackageNames = null)
    {
        var store = storeNames.Where(name => !name.Contains('/') && !name.Contains('\\') &&
            name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(name => name[..^4]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var packaged = (hostPackageNames ?? []).Where(name => !name.Contains('/') && !name.Contains('\\') &&
            name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(name => name[..^4]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var host = loadedHost.GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Distinct().ToArray(), StringComparer.OrdinalIgnoreCase);
        var local = audit.Assemblies.GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        var extracted = (extractedAudit?.Assemblies ?? []).GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        var result = new List<AndroidSmapiReferencePlan>();
        var edges = audit.Assemblies.Concat(extractedAudit?.Assemblies ?? [])
            .SelectMany(owner => owner.References.Select(reference => (Owner: owner, Reference: reference)));
        foreach (var group in edges.GroupBy(item => item.Reference.Name, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
        {
            var references = group.Select(item => item.Reference).ToArray();
            var requested = references.Select(item => item.Version).Distinct().Order().ToArray();
            AndroidSmapiReferenceSource source;
            Version[] known;
            AndroidSmapiAssemblyReference[] identities;
            if (extracted.TryGetValue(group.Key, out var extractedCandidates))
            {
                var privateCandidates = local.GetValueOrDefault(group.Key) ?? [];
                var loadedCandidates = host.GetValueOrDefault(group.Key) ?? [];
                identities = extractedCandidates.Select(item => item.Identity)
                    .Concat(privateCandidates.Select(item => item.Identity)).Concat(loadedCandidates).ToArray();
                source = identities.Length == 1 ? AndroidSmapiReferenceSource.ApkExtractedCandidate :
                    AndroidSmapiReferenceSource.AmbiguousObservedSources;
                known = identities.Select(item => item.Version).Distinct().Order().ToArray();
            }
            else if (local.TryGetValue(group.Key, out var candidates))
            {
                source = candidates.Length == 1 ? AndroidSmapiReferenceSource.PrivateRuntime :
                    AndroidSmapiReferenceSource.AmbiguousPrivateRuntime;
                identities = candidates.Select(item => item.Identity).ToArray();
                known = identities.Select(item => item.Version).Distinct().Order().ToArray();
            }
            else
            {
                var inHost = host.TryGetValue(group.Key, out var hostIdentities);
                var inStore = store.Contains(group.Key);
                source = (inHost, inStore) switch
                {
                    (true, true) => AndroidSmapiReferenceSource.HostOrApkCandidate,
                    (true, false) => AndroidSmapiReferenceSource.HostLoadedCandidate,
                    (false, true) => AndroidSmapiReferenceSource.ApkStoreCandidate,
                    _ => packaged.Contains(group.Key) ? AndroidSmapiReferenceSource.HostPackagedCandidate : AndroidSmapiReferenceSource.Missing
                };
                identities = hostIdentities ?? [];
                known = identities.Select(item => item.Version).Distinct().Order().ToArray();
            }
            var unambiguous = source is not (AndroidSmapiReferenceSource.AmbiguousPrivateRuntime or AndroidSmapiReferenceSource.AmbiguousObservedSources);
            result.Add(new(group.Key, requested, source, known,
                unambiguous && requested.All(version => known.Contains(version)),
                unambiguous && identities.Length == 1 &&
                references.All(reference => reference.MatchesIdentity(identities[0])), packaged.Contains(group.Key),
                group.Select(edge => edge.Owner.Name).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                references.Distinct().OrderBy(reference => reference.Version).ThenBy(reference => reference.Culture, StringComparer.Ordinal)
                    .ThenBy(reference => reference.PublicKeyToken, StringComparer.Ordinal).ToArray()));
        }
        return result;
    }

    public static string ToDiagnosticText(IReadOnlyList<AndroidSmapiReferencePlan> plan)
    {
        var labels = new (AndroidSmapiReferenceSource Source, string Title)[]
        {
            (AndroidSmapiReferenceSource.PrivateRuntime, "私有运行目录"),
            (AndroidSmapiReferenceSource.HostLoadedCandidate, "当前宿主已加载候选"),
            (AndroidSmapiReferenceSource.ApkStoreCandidate, "APK 内待提取候选"),
            (AndroidSmapiReferenceSource.HostOrApkCandidate, "宿主与 APK 均有候选"),
            (AndroidSmapiReferenceSource.Missing, "未找到候选"),
            (AndroidSmapiReferenceSource.AmbiguousPrivateRuntime, "私有目录重复身份"),
            (AndroidSmapiReferenceSource.ApkExtractedCandidate, "APK 临时提取元数据候选"),
            (AndroidSmapiReferenceSource.AmbiguousObservedSources, "已观察候选来源冲突"),
            (AndroidSmapiReferenceSource.HostPackagedCandidate, "SVL 自身 APK 内名称候选")
        };
        var lines = new List<string> { $"程序集解析计划（{plan.Count} 个引用名称，含版本、区域性与公钥标记证据）" };
        foreach (var (source, title) in labels)
        {
            var items = plan.Where(item => item.Source == source).ToArray();
            lines.Add($"{title}：{items.Length}" +
                (items.Length == 0 ? "" : " · " + string.Join("、", items.Take(12).Select(item => item.Name))) +
                (items.Length > 12 ? $"（另有 {items.Length - 12} 项）" : ""));
        }
        lines.Add($"SVL 自身 APK 中存在同名条目：{plan.Count(item => item.HostPackageNameObserved)} 项（仅名称，不证明身份）。");
        lines.Add($"未观察到完整精确版本匹配：{plan.Count(item => !item.ExactVersionObserved)} 项。");
        lines.Add($"未观察到唯一完整身份匹配（名称、版本、区域性、公钥标记）：{plan.Count(item => !item.ExactIdentityObserved)} 项。");
        var unresolved = plan.Where(item => !item.ExactIdentityObserved).ToArray();
        if (unresolved.Length > 0)
            lines.Add("待核对身份：" + string.Join("、", unresolved.Take(24).Select(item => item.Name)) +
                (unresolved.Length > 24 ? $"（另有 {unresolved.Length - 24} 项）" : ""));
        foreach (var item in plan.Where(item => item.Source == AndroidSmapiReferenceSource.Missing).Take(16))
        {
            var identities = (item.RequestedIdentities ?? []).Take(6).Select(reference =>
                $"{reference.Version}, Culture={DisplayIdentityPart(reference.Culture, "neutral")}, PublicKeyToken={DisplayIdentityPart(reference.PublicKeyToken, "null")}");
            var owners = item.RequestedBy ?? [];
            lines.Add($"缺失来源边：{item.Name} ← {string.Join("、", owners.Take(12))}" +
                (owners.Count > 12 ? $"（另有 {owners.Count - 12} 项）" : "") +
                " · " + string.Join(" / ", identities) +
                ((item.RequestedIdentities?.Count ?? 0) > 6 ? "（更多请求身份未显示）" : ""));
        }
        lines.Add("未提取 APK 候选仅为名称证据；临时提取和当前宿主已加载程序集也不代表游戏进程可用。不会据此自动绑定、替换框架或启用游戏启动。");
        return string.Join("\n", lines);
    }

    private static string DisplayIdentityPart(string? value, string empty) =>
        value is null ? "unknown" : value.Length == 0 ? empty : value;
}
