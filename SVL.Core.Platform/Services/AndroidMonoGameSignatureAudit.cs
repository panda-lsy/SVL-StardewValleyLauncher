using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace SVL.Core.Platform.Services;

public sealed record AndroidMonoGameSignatureReport(int DirectReferences, int ShapeMatches,
    IReadOnlyList<string> Missing, IReadOnlyList<string> NonPublicMatches,
    IReadOnlyList<string> Unresolved, int TypeSpecReferencesNotAudited,
    int GenericParentReferences = 0, int OtherGenericParents = 0, int UnsupportedTypeSpecParents = 0)
{
    public string ToDiagnosticText() =>
        $"A6 MonoGame 签名形状预检：{DirectReferences} 个直接引用，{GenericParentReferences} 个泛型父类型引用，合计 {ShapeMatches} 个公开形状匹配，" +
        $"{Missing.Count} 个缺失或签名不匹配，{NonPublicMatches.Count} 个仅非公开匹配，{Unresolved.Count} 个无法判定。" +
        $"\n未审计 TypeSpec 父节点引用（所有程序集）：{TypeSpecReferencesNotAudited}，其中非目标或本地泛型父类型 {OtherGenericParents}，未分类或不支持的父类型 {UnsupportedTypeSpecParents}。" +
        "\n泛型父类型仅比较开放泛型定义的成员签名，不证明具体实参、约束或实例化兼容。" +
        string.Concat(Missing.Take(40).Select(item => "\n缺失：" + item)) +
        string.Concat(NonPublicMatches.Take(12).Select(item => "\n非公开：" + item)) +
        string.Concat(Unresolved.Take(8).Select(item => "\n无法判定：" + item)) +
        "\n形状比对包括静态/实例、泛型元数、参数、返回值和字段类型；不证明程序集身份、访问权限、泛型约束或运行兼容。";
}

/// <summary>Static reference-shape comparison against the trusted host, without loading input DLLs.</summary>
public static class AndroidMonoGameSignatureAudit
{
    private sealed record Reference(string Type, string Name, string Shape, bool Field, bool GenericParent);
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic |
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy;

    public static AndroidMonoGameSignatureReport Inspect(IEnumerable<string> paths, Assembly host,
        CancellationToken token = default, string referenceAssembly = "MonoGame.Framework")
    {
        var refs = new HashSet<Reference>();
        var unresolved = new HashSet<string>(StringComparer.Ordinal);
        int otherGenericParents = 0, unsupportedTypeSpecParents = 0;
        var provider = new ShapeProvider();
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            using var file = File.OpenRead(path);
            using var pe = new PEReader(file);
            var md = pe.GetMetadataReader();
            foreach (var handle in md.MemberReferences)
            {
                token.ThrowIfCancellationRequested();
                var member = md.GetMemberReference(handle);
                var genericParent = member.Parent.Kind == HandleKind.TypeSpecification;
                TypeReferenceHandle parent;
                if (genericParent)
                {
                    // GenericInst begins with the open type definition, not its arguments.
                    if (!TryGetGenericParent(md, (TypeSpecificationHandle)member.Parent, out parent))
                    { unsupportedTypeSpecParents++; continue; }
                }
                else if (member.Parent.Kind == HandleKind.TypeReference)
                    parent = (TypeReferenceHandle)member.Parent;
                else continue;
                var root = md.GetTypeReference(parent).ResolutionScope;
                int depth = 0;
                while (root.Kind == HandleKind.TypeReference && ++depth <= 32)
                    root = md.GetTypeReference((TypeReferenceHandle)root).ResolutionScope;
                if (depth > 32 || root.Kind != HandleKind.AssemblyReference ||
                    md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)root).Name) != referenceAssembly)
                {
                    if (genericParent) otherGenericParents++;
                    continue;
                }
                var type = provider.GetTypeFromReference(md, parent, 0);
                var name = md.GetString(member.Name);
                try
                {
                    bool field = member.GetKind() == MemberReferenceKind.Field;
                    var shape = field ? member.DecodeFieldSignature(provider, null) :
                        MethodShape(member.DecodeMethodSignature(provider, null));
                    refs.Add(new(type, name, shape, field, genericParent));
                }
                catch (Exception ex) when (ex is BadImageFormatException or NotSupportedException)
                {
                    unresolved.Add(type + "::" + name + " [metadata]");
                }
            }
        }

        var missing = new List<string>();
        var nonPublic = new List<string>();
        int matches = 0;
        foreach (var reference in refs.OrderBy(r => r.Type, StringComparer.Ordinal)
                     .ThenBy(r => r.Name, StringComparer.Ordinal).ThenBy(r => r.Shape, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var label = reference.Type + "::" + reference.Name + " " + reference.Shape + (reference.GenericParent ? " [generic parent]" : "");
            try
            {
                var type = host.GetType(reference.Type, throwOnError: false);
                if (type is null || (reference.GenericParent && !type.IsGenericTypeDefinition)) { missing.Add(label); continue; }
                var candidates = reference.Field
                    ? type.GetFields(All).Where(f => f.Name == reference.Name && TypeShape(f.FieldType) == reference.Shape)
                        .Select(f => f.IsPublic).ToArray()
                    : (reference.Name == ".ctor" ? type.GetConstructors(All).Cast<MethodBase>() :
                        type.GetMethods(All).Where(m => m.Name == reference.Name).Cast<MethodBase>())
                        .Where(m => MethodShape(m) == reference.Shape).Select(m => m.IsPublic).ToArray();
                if (candidates.Any(value => value) && type.IsVisible) matches++;
                else if (candidates.Length != 0) nonPublic.Add(label);
                else missing.Add(label);
            }
            catch (Exception ex) when (ex is TypeLoadException or FileNotFoundException or FileLoadException or
                BadImageFormatException or NotSupportedException or ReflectionTypeLoadException)
            { unresolved.Add(label + " [host " + ex.GetType().Name + "]"); }
        }

        // Metadata decode failures are separate from decoded references.
        return new(refs.Count(r => !r.GenericParent), matches, missing, nonPublic,
            unresolved.Order(StringComparer.Ordinal).ToArray(), otherGenericParents + unsupportedTypeSpecParents,
            refs.Count(r => r.GenericParent), otherGenericParents, unsupportedTypeSpecParents);
    }

    private static bool TryGetGenericParent(MetadataReader reader, TypeSpecificationHandle handle,
        out TypeReferenceHandle parent)
    {
        parent = default;
        try
        {
            var blob = reader.GetBlobReader(reader.GetTypeSpecification(handle).Signature);
            if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance ||
                blob.ReadSignatureTypeCode() != SignatureTypeCode.TypeHandle) return false;
            var owner = blob.ReadTypeHandle();
            if (owner.Kind != HandleKind.TypeReference || owner.IsNil) return false;
            var count = blob.ReadCompressedInteger();
            if (count <= 0 || count > 64 || blob.RemainingBytes < count) return false;
            parent = (TypeReferenceHandle)owner;
            return true;
        }
        catch (BadImageFormatException) { return false; }
    }

    private static string MethodShape(MethodSignature<string> sig) =>
        $"{(sig.Header.IsInstance ? "instance" : "static")}<{sig.GenericParameterCount}>({string.Join(",", sig.ParameterTypes)}):{sig.ReturnType}" +
        (sig.Header.CallingConvention == SignatureCallingConvention.VarArgs ? " varargs" : "");

    private static string MethodShape(MethodBase method) =>
        $"{(method.IsStatic ? "static" : "instance")}<{(method.IsGenericMethod ? method.GetGenericArguments().Length : 0)}>" +
        $"({string.Join(",", method.GetParameters().Select(p => TypeShape(p.ParameterType)))}):" +
        (method is MethodInfo info ? TypeShape(info.ReturnType) : "System.Void") +
        (method.CallingConvention.HasFlag(CallingConventions.VarArgs) ? " varargs" : "");

    private static string TypeShape(Type t)
    {
        if (t.IsGenericParameter) return (t.DeclaringMethod is null ? "!" : "!!") + t.GenericParameterPosition;
        if (t.IsByRef) return TypeShape(t.GetElementType()!) + "&";
        if (t.IsPointer) return TypeShape(t.GetElementType()!) + "*";
        if (t.IsArray) return TypeShape(t.GetElementType()!) + (t.IsSZArray ? "[]" :
            t.GetArrayRank() == 1 ? "[*]" : "[" + new string(',', t.GetArrayRank() - 1) + "]");
        if (t.IsGenericType && !t.IsGenericTypeDefinition)
            return TypeShape(t.GetGenericTypeDefinition()) + "<" + string.Join(",", t.GetGenericArguments().Select(TypeShape)) + ">";
        if (t.IsFunctionPointer) throw new NotSupportedException("Function pointer signature.");
        return t.FullName ?? throw new NotSupportedException("Unknown reflection type.");
    }

    private sealed class ShapeProvider : ISignatureTypeProvider<string, object?>
    {
        public string GetArrayType(string elementType, ArrayShape shape) =>
            elementType + (shape.Rank == 1 ? "[*]" : "[" + new string(',', shape.Rank - 1) + "]");
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetFunctionPointerType(MethodSignature<string> signature) => throw new NotSupportedException();
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) =>
            genericType + "<" + string.Join(",", typeArguments) + ">";
        public string GetGenericMethodParameter(object? context, int index) => "!!" + index;
        public string GetGenericTypeParameter(object? context, int index) => "!" + index;
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) =>
            throw new NotSupportedException("Custom modifier signature.");
        public string GetPinnedType(string elementType) => throw new NotSupportedException();
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => "System." + (typeCode switch
        {
            PrimitiveTypeCode.TypedReference => "TypedReference",
            _ => typeCode.ToString()
        });
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            var type = reader.GetTypeDefinition(handle);
            var name = reader.GetString(type.Name);
            var declaring = type.GetDeclaringType();
            return declaring.IsNil ? Qualify(reader.GetString(type.Namespace), name) :
                GetTypeFromDefinition(reader, declaring, rawTypeKind) + "+" + name;
        }
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var type = reader.GetTypeReference(handle);
            var names = new List<string> { reader.GetString(type.Name) };
            while (type.ResolutionScope.Kind == HandleKind.TypeReference)
            {
                if (names.Count >= 32) throw new BadImageFormatException("Nested type depth.");
                type = reader.GetTypeReference((TypeReferenceHandle)type.ResolutionScope);
                names.Add(reader.GetString(type.Name));
            }
            names.Reverse();
            return Qualify(reader.GetString(type.Namespace), string.Join("+", names));
        }
        public string GetTypeFromSpecification(MetadataReader reader, object? context,
            TypeSpecificationHandle handle, byte rawTypeKind) => reader.GetTypeSpecification(handle).DecodeSignature(this, context);
        private static string Qualify(string ns, string name) => ns.Length == 0 ? name : ns + "." + name;
    }
}
