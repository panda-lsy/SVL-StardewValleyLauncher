using Mono.Cecil;

namespace SVL.Android;

/// <summary>Metadata only. No Assembly.Load, platform probing or general
/// version fallback. The SDK reference image is used solely to resolve two
/// observed Int32 enum constant types from the native game's System.Runtime 9.</summary>
internal sealed class SvlNativeMetadataResolver : MetadataResolver, IDisposable
{
    private readonly ModuleDefinition _reference;
    internal int EnumResolutions { get; private set; }
    internal const string ResourceName = "SVL.Native.Metadata.System.Runtime.ref";

    internal SvlNativeMetadataResolver(IAssemblyResolver resolver, Stream reference) : base(resolver)
    {
        _reference = ModuleDefinition.ReadModule(reference, new ReaderParameters { InMemory = true });
        try
        {
            var identity = _reference.Assembly.Name;
            if (identity.Name != "System.Runtime" || identity.Version != new Version(10,0,0,0) ||
                Convert.ToHexString(identity.PublicKeyToken).ToLowerInvariant() != "b03f5f7f11d50a3a")
                throw new InvalidDataException("Unexpected SDK reference identity.");
            VerifyEnum("System.Reflection.BindingFlags", typeof(System.Reflection.BindingFlags));
            VerifyEnum("System.StringSplitOptions", typeof(StringSplitOptions));
        }
        catch { _reference.Dispose(); throw; }
    }

    private void VerifyEnum(string name, Type runtimeType)
    {
        var type = _reference.GetType(name);
        if (type is null || type.BaseType?.FullName != "System.Enum" ||
            type.Fields.Single(f => f.Name == "value__").FieldType.MetadataType != MetadataType.Int32 ||
            Enum.GetUnderlyingType(runtimeType) != typeof(int))
            throw new InvalidDataException("SDK enum metadata mismatch: " + name);
        var expected = Enum.GetNames(runtimeType).Order(StringComparer.Ordinal).ToArray();
        var actual = type.Fields.Where(f => f.IsLiteral && f.HasConstant).OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
        if (!actual.Select(f => f.Name).SequenceEqual(expected) ||
            actual.Any(f => Convert.ToInt32(f.Constant) != Convert.ToInt32(Enum.Parse(runtimeType, f.Name))))
            throw new InvalidDataException("SDK enum constants mismatch: " + name);
    }

    public override TypeDefinition Resolve(TypeReference type)
    {
        if (type.FullName is "System.Reflection.BindingFlags" or "System.StringSplitOptions" &&
            type.Scope is AssemblyNameReference scope && scope.Name == "System.Runtime" &&
            scope.Version == new Version(9,0,0,0) &&
            Convert.ToHexString(scope.PublicKeyToken).ToLowerInvariant() == "b03f5f7f11d50a3a")
        {
            EnumResolutions++;
            return _reference.GetType(type.FullName);
        }
        return base.Resolve(type);
    }

    public void Dispose() => _reference.Dispose();
}

/// <summary>Explicit original-game metadata dependencies; no desktop GAC or
/// search-path fallback, and exact assembly identities only.</summary>
internal sealed class SvlNativeExactMetadataAssemblies(string gameDirectory) : IAssemblyResolver
{
    private readonly Dictionary<string, AssemblyDefinition> _resolved = new(StringComparer.Ordinal);
    public AssemblyDefinition Resolve(AssemblyNameReference name) => Resolve(name, new ReaderParameters());

    public AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
    {
        if (_resolved.TryGetValue(name.FullName, out var cached)) return cached;
        if (name.Name is not ("StardewValley.GameData" or "MonoGame.Framework"))
            throw new AssemblyResolutionException(name);
        var file = new FileInfo(Path.Combine(gameDirectory, name.Name + ".dll"));
        if (!file.Exists || file.Length is <= 0 or > 48 * 1024 * 1024 ||
            file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new AssemblyResolutionException(name);
        var assembly = AssemblyDefinition.ReadAssembly(file.FullName, new ReaderParameters
        { InMemory = true, AssemblyResolver = this });
        if (assembly.Name.FullName != name.FullName)
        {
            assembly.Dispose();
            throw new AssemblyResolutionException(name);
        }
        _resolved.Add(name.FullName, assembly);
        return assembly;
    }

    public void Dispose()
    {
        foreach (var assembly in _resolved.Values) assembly.Dispose();
        _resolved.Clear();
    }
}
