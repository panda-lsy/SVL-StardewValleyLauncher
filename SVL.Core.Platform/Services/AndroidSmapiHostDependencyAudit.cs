using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace SVL.Core.Platform.Services;

public sealed record AndroidSmapiAssemblyReference(string Name, Version Version,
    string? Culture = null, string? PublicKeyToken = null)
{
    // null denotes missing evidence; empty denotes a verified neutral culture or unsigned identity.
    public bool HasIdentity => Culture is not null && PublicKeyToken is not null;

    public static AndroidSmapiAssemblyReference FromAssemblyName(AssemblyName name) =>
        new(name.Name!, name.Version!, name.CultureName ?? "", Convert.ToHexStringLower(name.GetPublicKeyToken() ?? []));

    public bool MatchesIdentity(AndroidSmapiAssemblyReference other) =>
        HasIdentity && other.HasIdentity && Version == other.Version &&
        string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Culture, other.Culture, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(PublicKeyToken, other.PublicKeyToken, StringComparison.OrdinalIgnoreCase);
}
public sealed record AndroidSmapiAssemblyInventory(string RelativePath, string Name, Version Version,
    IReadOnlyList<AndroidSmapiAssemblyReference> References, IReadOnlyList<string> NativeLibraries,
    string? Culture = null, string? PublicKeyToken = null)
{
    public AndroidSmapiAssemblyReference Identity => new(Name, Version, Culture, PublicKeyToken);
}

public sealed record AndroidSmapiHostDependencyReport(
    IReadOnlyList<AndroidSmapiAssemblyInventory> Assemblies,
    IReadOnlyList<string> ExternalAssemblyNames,
    IReadOnlyList<string> LocalVersionDifferences,
    IReadOnlyList<string> DuplicateAssemblyNames,
    IReadOnlyList<string> NativeLibraries,
    IReadOnlyList<string> UnreadableAssemblies)
{
    // An external reference may be supplied by the .NET/Android host.
    // This is deliberately not a runtime readiness or compatibility gate.
    public string ToDiagnosticText() =>
        $"宿主依赖静态预检：{Assemblies.Count} 个托管程序集，{ExternalAssemblyNames.Count} 个包外程序集引用，{NativeLibraries.Count} 个 P/Invoke 库。" +
        Format("需由宿主或其他依赖提供（尚未解析）", ExternalAssemblyNames) +
        Format("包内引用版本差异", LocalVersionDifferences) +
        Format("重复程序集名称", DuplicateAssemblyNames) +
        Format("原生库导入（可能为可选分支）", NativeLibraries) +
        Format("无法读取的 DLL", UnreadableAssemblies) +
        "\n仅元数据审计，不证明 API、ABI 或游戏入口可运行。";

    private static string Format(string title, IReadOnlyList<string> entries) =>
        entries.Count == 0 ? "" : "\n" + title + "：" + string.Join("、", entries.Take(16)) +
        (entries.Count > 16 ? $"（另有 {entries.Count - 16} 项）" : "。");
}

/// <summary>
/// Inventory of the prepared private runtime; never loads a game or SMAPI assembly.
/// Call after AndroidSmapiRuntime.Inspect has checked the runtime content hash.
/// </summary>
public static class AndroidSmapiHostDependencyAudit
{
    public static AndroidSmapiHostDependencyReport Inspect(string root, CancellationToken token = default)
    {
        root = Path.GetFullPath(root);
        var assemblies = new List<AndroidSmapiAssemblyInventory>();
        var unreadable = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        var entries = 0;
        long bytes = 0;
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("不审计含有链接的运行目录。");
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(path);
                if (++entries > 16384 || attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("运行目录条目超限或包含链接。");
                if (attributes.HasFlag(FileAttributes.Directory)) { pending.Push(path); continue; }
                if (!path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
                bytes += new FileInfo(path).Length;
                if (bytes > 256L * 1024 * 1024) throw new InvalidDataException("程序集审计大小超限。");
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                try
                {
                    using var file = File.OpenRead(path);
                    assemblies.Add(ReadInventory(file, relative, token));
                }
                catch (BadImageFormatException) { unreadable.Add(relative); }
            }
        }

        return Summarize(assemblies, unreadable);
    }

    internal static AndroidSmapiAssemblyInventory ReadInventory(Stream file, string relative, CancellationToken token)
    {
        using var pe = new PEReader(file, PEStreamOptions.LeaveOpen);
        if (!pe.HasMetadata) throw new BadImageFormatException();
        var metadata = pe.GetMetadataReader();
        if (!metadata.IsAssembly) throw new BadImageFormatException();
        var definition = metadata.GetAssemblyDefinition();
        var references = metadata.AssemblyReferences.Select(handle =>
        {
            token.ThrowIfCancellationRequested();
            var reference = metadata.GetAssemblyReference(handle);
            return new AndroidSmapiAssemblyReference(metadata.GetString(reference.Name), reference.Version,
                metadata.GetString(reference.Culture), Token(metadata.GetBlobBytes(reference.PublicKeyOrToken),
                    (reference.Flags & AssemblyFlags.PublicKey) != 0));
        }).ToArray();
        var native = new List<string>();
        foreach (var handle in metadata.MethodDefinitions)
        {
            token.ThrowIfCancellationRequested();
            var method = metadata.GetMethodDefinition(handle);
            if ((method.Attributes & MethodAttributes.PinvokeImpl) == 0) continue;
            var import = method.GetImport();
            if (!import.Module.IsNil)
                native.Add(metadata.GetString(metadata.GetModuleReference(import.Module).Name));
        }
        return new(relative, metadata.GetString(definition.Name), definition.Version, references, Sorted(native),
            metadata.GetString(definition.Culture), Token(metadata.GetBlobBytes(definition.PublicKey), true));
    }

    internal static AndroidSmapiHostDependencyReport Summarize(IReadOnlyList<AndroidSmapiAssemblyInventory> assemblies,
        IReadOnlyList<string> unreadable)
    {
        var groups = assemblies.GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        var external = new List<string>();
        var differences = new List<string>();
        foreach (var assembly in assemblies)
            foreach (var reference in assembly.References)
            {
                if (!groups.TryGetValue(reference.Name, out var local)) external.Add(reference.Name);
                else if (!local.Any(item => item.Version == reference.Version))
                    differences.Add($"{assembly.Name} → {reference.Name} {reference.Version}");
            }
        return new(assemblies.OrderBy(item => item.RelativePath, StringComparer.Ordinal).ToArray(),
            Sorted(external), Sorted(differences), Sorted(groups.Where(pair => pair.Value.Length > 1).Select(pair => pair.Key)),
            Sorted(assemblies.SelectMany(item => item.NativeLibraries)), Sorted(unreadable));
    }

    private static string Token(byte[] bytes, bool fullKey)
    {
        if (bytes.Length == 0) return "";
        if (!fullKey)
        {
            if (bytes.Length != 8) throw new BadImageFormatException("Invalid assembly public key token.");
            return Convert.ToHexStringLower(bytes);
        }
        var name = new AssemblyName();
        name.SetPublicKey(bytes);
        return Convert.ToHexStringLower(name.GetPublicKeyToken() ?? throw new BadImageFormatException("Invalid assembly public key."));
    }

    private static string[] Sorted(IEnumerable<string> values) =>
        values.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
}
