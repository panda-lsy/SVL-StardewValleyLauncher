using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace SVL.Core.Platform.Services;

public sealed record AndroidNativeMonoGameReport(int Types, int Members,
    IReadOnlyList<string> MissingTypes, IReadOnlyList<string> MissingMembers, string HostIdentity)
{
    public string ToDiagnosticText() => $"A6 MonoGame 名称级接口预检：{HostIdentity}；引用类型 {Types}、成员 {Members}。" +
        $"\n未匹配类型 {MissingTypes.Count}：{string.Join("、", MissingTypes.Take(12))}" +
        $"\n未匹配成员 {MissingMembers.Count}：{string.Join("、", MissingMembers.Take(12))}" +
        "\n只比较名称与成员存在性，不证明签名、继承、JNI、图形或音频兼容。";
}

/// <summary>Read native game metadata against the actual bundled host MonoGame assembly.</summary>
public static class AndroidNativeMonoGameAudit
{
    public static AndroidNativeMonoGameReport Inspect(IEnumerable<string> gameDlls, Assembly host, CancellationToken token = default)
    {
        var types = new HashSet<string>(StringComparer.Ordinal);
        var members = new HashSet<(string Type, string Member)>();
        foreach (var path in gameDlls)
        {
            token.ThrowIfCancellationRequested();
            using var file = File.OpenRead(path);
            using var pe = new PEReader(file);
            var md = pe.GetMetadataReader();
            string? TypeName(TypeReferenceHandle handle)
            {
                var type = md.GetTypeReference(handle);
                var name = md.GetString(type.Name);
                if (type.ResolutionScope.Kind == HandleKind.TypeReference)
                    return TypeName((TypeReferenceHandle)type.ResolutionScope) is { } outer ? outer + "+" + name : null;
                if (type.ResolutionScope.Kind != HandleKind.AssemblyReference ||
                    md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name) != "MonoGame.Framework")
                    return null;
                var ns = md.GetString(type.Namespace);
                return ns.Length == 0 ? name : ns + "." + name;
            }
            foreach (var handle in md.TypeReferences)
                if (TypeName(handle) is { } type) types.Add(type);
            foreach (var handle in md.MemberReferences)
            {
                var member = md.GetMemberReference(handle);
                if (member.Parent.Kind == HandleKind.TypeReference && TypeName((TypeReferenceHandle)member.Parent) is { } type)
                    members.Add((type, md.GetString(member.Name)));
            }
        }
        var missingTypes = types.Where(name => host.GetType(name, false) is null).Order().ToArray();
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        var missingMembers = new List<string>();
        foreach (var (type, member) in members)
        {
            token.ThrowIfCancellationRequested();
            var found = host.GetType(type, false);
            if (found is not null && found.GetMember(member, flags).Length == 0)
                missingMembers.Add(type + "::" + member);
        }
        return new(types.Count, members.Count, missingTypes, missingMembers.Order().ToArray(), host.FullName!);
    }
}
