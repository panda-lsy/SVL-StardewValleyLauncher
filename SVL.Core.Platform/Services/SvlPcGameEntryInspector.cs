using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace SVL.Core.Platform.Services;

/// <summary>
/// 基于托管元数据确定 PC 游戏的真实入口；不执行 Program.Main 或 GameRunner。
/// Android 宿主会创建自己的 Activity，因此不能原样调用 Windows/Linux 的 Program.Main。
/// </summary>
public sealed record SvlPcGameEntryReport(
    string AssemblyFile,
    bool HasProgramMain,
    string? GameTypeName,
    string? GameTypeBaseName,
    bool HasGamePublicParameterlessConstructor,
    IReadOnlyList<string> DetectedGameTypes,
    IReadOnlyList<string> Problems)
{
    public bool HasAndroidHostEntryCandidate =>
        HasProgramMain && GameTypeName is not null &&
        HasGamePublicParameterlessConstructor && Problems.Count == 0;
}

public static class SvlPcGameEntryInspector
{
    public static SvlPcGameEntryReport Inspect(string? gameDirectory)
    {
        var path = Path.Combine(gameDirectory ?? "", "Stardew Valley.dll");
        var problems = new List<string>();
        var found = new List<(string Name, string? BaseType, bool HasPublicConstructor)>();
        var hasMain = false;

        if (!File.Exists(path))
            return new(path, false, null, null, false, [], ["缺少 PC 游戏 Stardew Valley.dll"]);

        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata || !pe.GetMetadataReader().IsAssembly)
                return new(path, false, null, null, false, [], ["目标文件不是托管程序集"]);

            var reader = pe.GetMetadataReader();
            foreach (var typeHandle in reader.TypeDefinitions)
            {
                var type = reader.GetTypeDefinition(typeHandle);
                var name = GetTypeName(reader, typeHandle);
                if (name == "StardewValley.Program")
                    hasMain = type.GetMethods().Any(handle =>
                    {
                        var method = reader.GetMethodDefinition(handle);
                        return reader.GetString(method.Name) == "Main"
                            && (method.Attributes & MethodAttributes.Static) != 0;
                    });

                if (name != "StardewValley.Game1" && name != "StardewValley.GameRunner")
                    continue;

                string? baseName = type.BaseType.Kind switch
                {
                    HandleKind.TypeReference => GetTypeName(reader, (TypeReferenceHandle)type.BaseType),
                    HandleKind.TypeDefinition => GetTypeName(reader, (TypeDefinitionHandle)type.BaseType),
                    _ => null
                };

                var hasCtor = type.GetMethods().Any(handle =>
                {
                    var method = reader.GetMethodDefinition(handle);
                    if (reader.GetString(method.Name) != ".ctor" ||
                        (method.Attributes & MethodAttributes.Public) == 0)
                        return false;
                    return method.GetParameters().All(parameter =>
                        reader.GetParameter(parameter).SequenceNumber == 0);
                });
                found.Add((name, baseName, hasCtor));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException)
        {
            problems.Add("游戏入口元数据读取失败：" + ex.Message);
        }

        var candidate = found.FirstOrDefault(x =>
            x.Name == "StardewValley.GameRunner" && x.HasPublicConstructor);
        if (string.IsNullOrEmpty(candidate.Name))
            candidate = found.FirstOrDefault(x =>
                x.Name == "StardewValley.Game1" && x.HasPublicConstructor);
        if (!hasMain) problems.Add("未找到 StardewValley.Program.Main 入口");
        if (string.IsNullOrEmpty(candidate.Name))
            problems.Add("未找到可供 Android 宿主构造的公开无参数 Game1/GameRunner");

        return new(path, hasMain,
            string.IsNullOrEmpty(candidate.Name) ? null : candidate.Name,
            candidate.BaseType, candidate.HasPublicConstructor,
            found.Select(x => x.Name + " : " + (x.BaseType ?? "unknown")).ToArray(),
            problems.AsReadOnly());
    }

    private static string GetTypeName(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var type = reader.GetTypeDefinition(handle);
        var ns = reader.GetString(type.Namespace);
        var name = reader.GetString(type.Name);
        return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
    }

    private static string GetTypeName(MetadataReader reader, TypeReferenceHandle handle)
    {
        var type = reader.GetTypeReference(handle);
        var ns = reader.GetString(type.Namespace);
        var name = reader.GetString(type.Name);
        return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
    }
}
