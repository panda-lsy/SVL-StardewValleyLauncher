using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;

namespace SVL.Core.Platform.Services;

/// <summary>
/// 游戏 PC 桌面版与 SVL 使用的官方 Android MonoGame 的静态 ABI 预检。
/// 仅解析 PE 元数据与 deps/runtimeconfig JSON，不加载、执行或修改商业游戏程序集。
/// 注意：仅比较可见类型和成员名称，并非完整签名/行为兼容性证明。
/// </summary>
public sealed record AndroidPcMonoGameApiAudit(
    string GameDirectory,
    string? GameVersion,
    string? TargetFramework,
    string? DesktopMonoGamePackage,
    string? PcMonoGameAssemblyVersion,
    string? AndroidMonoGameAssemblyVersion,
    int ReferencedTypeCount,
    int ReferencedMemberCount,
    IReadOnlyList<string> MissingTypes,
    IReadOnlyList<string> MissingMembers,
    IReadOnlyList<string> Warnings)
{
    public bool Audited => ReferencedTypeCount > 0 && AndroidMonoGameAssemblyVersion is not null;

    public string ToDiagnosticText(int maxDetails = 35)
    {
        var lines = new List<string>
        {
            "SVL PC→Android MonoGame 静态兼容性报告（只读；不表示游戏可运行）",
            $"PC 游戏: {GameVersion ?? "未知"} / {TargetFramework ?? "未知"}",
            $"PC MonoGame: {DesktopMonoGamePackage ?? "未知"} / 程序集 {PcMonoGameAssemblyVersion ?? "未知"}",
            $"Android MonoGame 程序集: {AndroidMonoGameAssemblyVersion ?? "未提供"}",
            $"被引用的 MonoGame 类型: {ReferencedTypeCount}；成员: {ReferencedMemberCount}",
            $"Android 实现中未匹配的类型名: {MissingTypes.Count}；成员名: {MissingMembers.Count}",
        };
        foreach (var issue in Warnings) lines.Add("注意: " + issue);
        foreach (var type in MissingTypes.Take(Math.Max(0, maxDetails)))
            lines.Add("缺失类型: " + type);
        foreach (var member in MissingMembers.Take(Math.Max(0, maxDetails)))
            lines.Add("缺失成员名: " + member);
        if (MissingTypes.Count > maxDetails || MissingMembers.Count > maxDetails)
            lines.Add("其余缺失项已省略。");
        lines.Add("该报告不能检测完整方法签名、继承/接口分派、MonoGame 行为差异、P/Invoke、图形/音频后端及内容兼容性。");
        return string.Join(Environment.NewLine, lines);
    }
}

public static class AndroidPcMonoGameApiAuditor
{
    public static AndroidPcMonoGameApiAudit Inspect(
        string? gameDirectory, string? androidMonoGameAssemblyFile)
    {
        var root = gameDirectory ?? string.Empty;
        var errors = new List<string>();
        string? gameVersion = null;
        string? tfm = null;
        string? pcPackage = null;
        string? pcVersion = null;
        string? androidVersion = null;

        var runtimeConfig = Path.Combine(root, "Stardew Valley.runtimeconfig.json");
        if (File.Exists(runtimeConfig))
        {
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllText(runtimeConfig));
                if (json.RootElement.TryGetProperty("runtimeOptions", out var runtime) &&
                    runtime.TryGetProperty("tfm", out var target))
                    tfm = target.GetString();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                errors.Add("无法读取游戏 runtimeconfig：" + ex.Message);
            }
        }
        else
        {
            errors.Add("未找到游戏 runtimeconfig；目标运行时未知");
        }

        var deps = Path.Combine(root, "Stardew Valley.deps.json");
        if (File.Exists(deps))
        {
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllText(deps));
                if (json.RootElement.TryGetProperty("libraries", out var libs))
                {
                    foreach (var name in libs.EnumerateObject().Select(x => x.Name))
                    {
                        if (name.StartsWith("Stardew Valley/", StringComparison.OrdinalIgnoreCase))
                            gameVersion = name["Stardew Valley/".Length..];
                        else if (name.StartsWith("MonoGame.Framework.DesktopGL/", StringComparison.OrdinalIgnoreCase))
                            pcPackage = name;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                errors.Add("无法读取游戏 deps：" + ex.Message);
            }
        }
        else
        {
            errors.Add("未找到游戏 deps；桌面 MonoGame 版本未知");
        }

        var gamePath = Path.Combine(root, "Stardew Valley.dll");
        var pcMonoGamePath = Path.Combine(root, "MonoGame.Framework.dll");
        var androidPath = androidMonoGameAssemblyFile ?? string.Empty;
        pcVersion = ReadAssemblyVersion(pcMonoGamePath, "PC MonoGame", errors);
        androidVersion = ReadAssemblyVersion(androidPath, "Android MonoGame", errors);

        var requiredTypes = new HashSet<string>(StringComparer.Ordinal);
        var requiredMembers = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var stream = File.OpenRead(gamePath);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata)
                errors.Add("PC 游戏 DLL 不含托管程序集元数据");
            else
            {
                var reader = pe.GetMetadataReader();
                foreach (var handle in reader.TypeReferences)
                {
                    if (TryGetMonoGameType(reader, handle, out var fullName))
                        requiredTypes.Add(fullName);
                }

                foreach (var handle in reader.MemberReferences)
                {
                    var reference = reader.GetMemberReference(handle);
                    if (reference.Parent.Kind != HandleKind.TypeReference ||
                        !TryGetMonoGameType(reader, (TypeReferenceHandle)reference.Parent, out var type))
                        continue;
                    var kind = reference.GetKind().ToString();
                    requiredMembers.Add(type + "::" + reader.GetString(reference.Name) + " [" + kind + "]");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException)
        {
            errors.Add("无法检查游戏程序集引用：" + ex.Message);
        }

        var missingTypes = new List<string>();
        var missingMembers = new List<string>();
        if (androidVersion is not null)
        {
            try
            {
                using var stream = File.OpenRead(androidPath);
                using var pe = new PEReader(stream);
                var reader = pe.GetMetadataReader();
                var definedTypes = new HashSet<string>(StringComparer.Ordinal);
                var definedMembers = new HashSet<string>(StringComparer.Ordinal);
                foreach (var handle in reader.TypeDefinitions)
                {
                    var type = reader.GetTypeDefinition(handle);
                    var name = GetTypeDefinitionName(reader, handle);
                    definedTypes.Add(name);
                    foreach (var methodHandle in type.GetMethods())
                    {
                        var method = reader.GetMethodDefinition(methodHandle);
                        definedMembers.Add(name + "::" + reader.GetString(method.Name) + " [Method]");
                    }
                    foreach (var fieldHandle in type.GetFields())
                    {
                        var field = reader.GetFieldDefinition(fieldHandle);
                        definedMembers.Add(name + "::" + reader.GetString(field.Name) + " [Field]");
                    }
                }

                missingTypes.AddRange(requiredTypes.Where(x => !definedTypes.Contains(x)));
                missingMembers.AddRange(requiredMembers.Where(x => !definedMembers.Contains(x)));
                missingTypes.Sort(StringComparer.Ordinal);
                missingMembers.Sort(StringComparer.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException)
            {
                errors.Add("无法读取 Android MonoGame 类型成员：" + ex.Message);
            }
        }

        if (pcVersion is not null && androidVersion is not null && pcVersion != androidVersion)
            errors.Add("MonoGame PC 与 Android 程序集版本不相同；不应直接假定二进制 ABI 兼容");
        if (requiredTypes.Count == 0)
            errors.Add("未发现游戏对 MonoGame 的直接类型引用；请检查输入是否为正版游戏程序集");
        if (missingTypes.Count > 0 || missingMembers.Count > 0)
            errors.Add("缺失名称不一定是真实缺失：部分成员可能继承自基类或依赖签名重写，需二次确认");

        return new(root, gameVersion, tfm, pcPackage, pcVersion, androidVersion,
            requiredTypes.Count, requiredMembers.Count,
            missingTypes.AsReadOnly(), missingMembers.AsReadOnly(), errors.AsReadOnly());
    }

    private static string? ReadAssemblyVersion(string path, string name, List<string> errors)
    {
        if (!File.Exists(path))
        {
            errors.Add($"缺少 {name} 程序集文件");
            return null;
        }

        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            var reader = pe.GetMetadataReader();
            if (!reader.IsAssembly) throw new BadImageFormatException("文件不是程序集");
            return reader.GetAssemblyDefinition().Version.ToString();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException)
        {
            errors.Add($"读取 {name} 程序集版本失败：" + ex.Message);
            return null;
        }
    }

    private static bool TryGetMonoGameType(MetadataReader reader, TypeReferenceHandle handle, out string fullName)
    {
        var type = reader.GetTypeReference(handle);
        var ownName = reader.GetString(type.Name);
        if (type.ResolutionScope.Kind == HandleKind.TypeReference)
        {
            if (TryGetMonoGameType(reader, (TypeReferenceHandle)type.ResolutionScope, out var enclosing))
            {
                fullName = enclosing + "+" + ownName;
                return true;
            }
        }
        else if (type.ResolutionScope.Kind == HandleKind.AssemblyReference)
        {
            var assembly = reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope);
            if (reader.GetString(assembly.Name).Equals("MonoGame.Framework", StringComparison.OrdinalIgnoreCase))
            {
                var ns = reader.GetString(type.Namespace);
                fullName = string.IsNullOrEmpty(ns) ? ownName : ns + "." + ownName;
                return true;
            }
        }

        fullName = string.Empty;
        return false;
    }

    private static string GetTypeDefinitionName(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var type = reader.GetTypeDefinition(handle);
        var name = reader.GetString(type.Name);
        var parent = type.GetDeclaringType();
        if (!parent.IsNil) return GetTypeDefinitionName(reader, parent) + "+" + name;
        var ns = reader.GetString(type.Namespace);
        return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
    }
}
