using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class AndroidMonoGameSignatureAuditTests
{
    public static int Match(int number) => number;
    public static int Match(string number) => number.Length;
    private static int Hidden(int number) => number;
    public static int Field;
    public int Instance(int number) => number;

    public sealed class GenericFixture<T>
    {
        public T Echo(T value) => value;
    }

    [TestMethod]
    public void Audit_GenericParentUsesOwnerNotTypeArgument()
    {
        var root = Directory.CreateTempSubdirectory("svl-generic-signature-");
        try
        {
            var md = new MetadataBuilder();
            md.AddModule(0, md.GetOrAddString("Fixture.dll"), md.GetOrAddGuid(Guid.NewGuid()), default, default);
            md.AddAssembly(md.GetOrAddString("Fixture"), new Version(1,0), default, default, default, default);
            md.AddTypeDefinition(TypeAttributes.NotPublic, default, md.GetOrAddString("<Module>"),
                default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var assembly = typeof(AndroidMonoGameSignatureAuditTests).Assembly;
            var ar = md.AddAssemblyReference(md.GetOrAddString(assembly.GetName().Name!), new Version(1,0),
                default, default, default, default);
            var enclosing = md.AddTypeReference(ar, md.GetOrAddString(typeof(AndroidMonoGameSignatureAuditTests).Namespace!),
                md.GetOrAddString(nameof(AndroidMonoGameSignatureAuditTests)));
            var generic = md.AddTypeReference(enclosing, default, md.GetOrAddString(typeof(GenericFixture<>).Name));
            var foreign = md.AddAssemblyReference(md.GetOrAddString("System.Collections"), new Version(1,0),
                default, default, default, default);
            var list = md.AddTypeReference(foreign, md.GetOrAddString("System.Collections.Generic"),
                md.GetOrAddString("List`1"));
            byte Coded(TypeReferenceHandle tr) => checked((byte)((MetadataTokens.GetRowNumber(tr) << 2) | 1));
            TypeSpecificationHandle Spec(params byte[] bytes) => md.AddTypeSpecification(md.GetOrAddBlob(bytes));
            var target = Spec(0x15, 0x12, Coded(generic), 1, 8);
            var other = Spec(0x15, 0x12, Coded(list), 1, 0x12, Coded(enclosing));
            var array = Spec(0x1d, 0x12, Coded(enclosing));
            md.AddMemberReference(target, md.GetOrAddString("Echo"), md.GetOrAddBlob(new byte[] { 0x20, 1, 0x13, 0, 0x13, 0 }));
            md.AddMemberReference(target, md.GetOrAddString("Missing"), md.GetOrAddBlob(new byte[] { 0x20, 0, 1 }));
            md.AddMemberReference(other, md.GetOrAddString("Add"), md.GetOrAddBlob(new byte[] { 0x20, 1, 1, 0x13, 0 }));
            md.AddMemberReference(array, md.GetOrAddString("Get"), md.GetOrAddBlob(new byte[] { 0x20, 1, 8, 8 }));
            var pe = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
                new MetadataRootBuilder(md), new BlobBuilder());
            var image = new BlobBuilder();
            pe.Serialize(image);
            var path = Path.Combine(root.FullName, "Fixture.dll");
            File.WriteAllBytes(path, image.ToArray());
            var result = AndroidMonoGameSignatureAudit.Inspect([path], assembly,
                referenceAssembly: assembly.GetName().Name!);
            Assert.AreEqual(0, result.DirectReferences);
            Assert.AreEqual(2, result.GenericParentReferences);
            Assert.AreEqual(1, result.ShapeMatches);
            Assert.AreEqual(1, result.Missing.Count);
            Assert.AreEqual(1, result.OtherGenericParents);
            Assert.AreEqual(1, result.UnsupportedTypeSpecParents);
            Assert.AreEqual(2, result.TypeSpecReferencesNotAudited);
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void Audit_DistinguishesOverloadsReturnTypeInstanceAndVisibility()
    {
        var root = Directory.CreateTempSubdirectory("svl-signature-audit-");
        try
        {
            var md = new MetadataBuilder();
            md.AddModule(0, md.GetOrAddString("Fixture.dll"), md.GetOrAddGuid(Guid.NewGuid()), default, default);
            md.AddAssembly(md.GetOrAddString("Fixture"), new Version(1,0), default, default, default, default);
            md.AddTypeDefinition(TypeAttributes.NotPublic, default, md.GetOrAddString("<Module>"),
                default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var assembly = typeof(AndroidMonoGameSignatureAuditTests).Assembly;
            var ar = md.AddAssemblyReference(md.GetOrAddString(assembly.GetName().Name!), new Version(1,0),
                default, default, default, default);
            var tr = md.AddTypeReference(ar, md.GetOrAddString(typeof(AndroidMonoGameSignatureAuditTests).Namespace!),
                md.GetOrAddString(nameof(AndroidMonoGameSignatureAuditTests)));
            void Ref(string name, params byte[] signature) =>
                md.AddMemberReference(tr, md.GetOrAddString(name), md.GetOrAddBlob(signature));
            Ref("Match", 0, 1, 8, 8);      // int Match(int)
            Ref("Match", 0, 1, 8, 14);     // int Match(string)
            Ref("Match", 0, 1, 14, 8);     // wrong return
            Ref("Instance", 0x20, 1, 8, 8);
            Ref("Instance", 0, 1, 8, 8);   // wrong static
            Ref("Hidden", 0, 1, 8, 8);
            Ref("Field", 6, 8);
            Ref("Field", 6, 14);           // wrong field type
            var pe = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
                new MetadataRootBuilder(md), new BlobBuilder());
            var image = new BlobBuilder();
            pe.Serialize(image);
            var path = Path.Combine(root.FullName, "Fixture.dll");
            File.WriteAllBytes(path, image.ToArray());
            var result = AndroidMonoGameSignatureAudit.Inspect([path], assembly,
                referenceAssembly: assembly.GetName().Name!);
            Assert.AreEqual(8, result.DirectReferences);
            Assert.AreEqual(4, result.ShapeMatches);
            Assert.AreEqual(3, result.Missing.Count);
            Assert.AreEqual(1, result.NonPublicMatches.Count);
            Assert.AreEqual(0, result.Unresolved.Count);
            Assert.IsTrue(result.Missing.Any(value => value.Contains("Match") && value.EndsWith(":System.String")));
        }
        finally { root.Delete(true); }
    }
}
