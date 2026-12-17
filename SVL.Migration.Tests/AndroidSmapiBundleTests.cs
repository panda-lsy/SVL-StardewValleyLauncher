using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.IO;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class AndroidSmapiBundleTests
{
    [TestMethod]
    public async Task OptionalRealAndroidRelease_ValidatesWithoutExecutingCode()
    {
        var path = Environment.GetEnvironmentVariable("SVL_TEST_ANDROID_SMAPI_ZIP");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            Assert.Inconclusive("Set SVL_TEST_ANDROID_SMAPI_ZIP to a downloaded upstream ZIP.");
        var root = Directory.CreateTempSubdirectory("svl-android-upstream-");
        try
        {
            await using var zip = File.OpenRead(path!);
            var result = await AndroidSmapiBundle.PrepareAsync(zip, root.FullName);
            Assert.IsTrue(result.Version.Major >= 4);
            Assert.IsTrue(File.Exists(Path.Combine(result.Directory, "StardewModdingAPI.dll")));
            Assert.IsTrue(File.Exists(Path.Combine(result.Directory, "smapi-internal", "config.json")));
            Console.WriteLine($"Android SMAPI version={result.Version}, build={result.BuildCode}, files={result.FileCount}");
            var audit = SVL.Core.Platform.Services.AndroidSmapiHostDependencyAudit.Inspect(result.Directory);
            Assert.IsTrue(audit.Assemblies.Any(item => item.Name == "StardewModdingAPI"));
            Assert.IsTrue(audit.ExternalAssemblyNames.Count > 0);
            Assert.AreEqual(0, audit.UnreadableAssemblies.Count);
            Console.WriteLine(audit.ToDiagnosticText());
        }
        finally { root.Delete(true); }
    }

    [DataTestMethod]
    [DataRow("")]
    [DataRow("SMAPI-Android-4.3.2.5/")]
    public async Task PreparesAndroidPackageFromRootOrWrapperWithoutExecutingDll(string prefix)
    {
        var root = Directory.CreateTempSubdirectory("svl-android-smapi-test-");
        try
        {
            using var zip = CreateZip(prefix, includeAndroidMarker: true);
            var result = await AndroidSmapiBundle.PrepareAsync(zip, root.FullName);
            Assert.AreEqual(new Version("4.3.2.5"), result.Version);
            Assert.AreEqual(1775226918L, result.BuildCode);
            Assert.AreEqual(2, result.FileCount);
            Assert.IsTrue(File.Exists(Path.Combine(result.Directory, "StardewModdingAPI.dll")));
            Assert.AreEqual("{}", await File.ReadAllTextAsync(Path.Combine(result.Directory, "smapi-internal", "config.json")));
            zip.Position = 0;
            var repeated = await AndroidSmapiBundle.PrepareAsync(zip, root.FullName);
            Assert.AreEqual(result, repeated);
            CollectionAssert.AreEqual(new[] { result.Directory }, Directory.GetDirectories(root.FullName));
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task RejectsDesktopAssemblyRenamedAsAndroidZip()
    {
        var root = Directory.CreateTempSubdirectory("svl-android-smapi-test-");
        try
        {
            using var zip = CreateZip("SMAPI-Android-4.3.2.5/", includeAndroidMarker: false);
            var error = await Assert.ThrowsExceptionAsync<InvalidDataException>(() => AndroidSmapiBundle.PrepareAsync(zip, root.FullName));
            StringAssert.Contains(error.Message, "程序集标记");
            Assert.AreEqual(0, Directory.GetFileSystemEntries(root.FullName).Length);
        }
        finally { root.Delete(recursive: true); }
    }

    [DataTestMethod]
    [DataRow("../outside.txt", false)]
    [DataRow("smapi-internal/CONFIG.json", false)]
    [DataRow("smapi-internal/link", true)]
    public async Task RejectsUnexpectedArchivePathsBeforePreparingBundle(string path, bool link)
    {
        var root = Directory.CreateTempSubdirectory("svl-android-smapi-test-");
        try
        {
            using var zip = CreateZip("", includeAndroidMarker: true, path, link);
            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => AndroidSmapiBundle.PrepareAsync(zip, root.FullName));
            Assert.AreEqual(0, Directory.GetFileSystemEntries(root.FullName).Length);
        }
        finally { root.Delete(recursive: true); }
    }

    internal static MemoryStream CreateZip(string prefix, bool includeAndroidMarker, string extraPath = "", bool link = false)
    {
        var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var entry = zip.CreateEntry(prefix + "StardewModdingAPI.dll").Open())
                entry.Write(CreateAssembly(includeAndroidMarker));
            using (var config = new StreamWriter(zip.CreateEntry(prefix + "smapi-internal/config.json").Open()))
                config.Write("{}");
            if (extraPath.Length > 0)
            {
                var extra = zip.CreateEntry(extraPath);
                if (link) extra.ExternalAttributes = unchecked((int)0xA1FF0000);
            }
        }
        bytes.Position = 0;
        return bytes;
    }

    internal static byte[] CreateAssembly(bool includeAndroidMarker, string name = "StardewModdingAPI", params string[] references)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString(name + ".dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString(name), new Version("4.3.2.0"),
            default, default, default, default);
        foreach (var reference in references)
            metadata.AddAssemblyReference(metadata.GetOrAddString(reference), new Version("4.3.2.0"),
                default, default, default, default);
        metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"),
            default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        metadata.AddTypeDefinition(TypeAttributes.NotPublic, metadata.GetOrAddString("StardewModdingAPI"), metadata.GetOrAddString("EarlyConstants"),
            default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        AddStringConstant(includeAndroidMarker ? "RawApiVersionForAndroid" : "RawApiVersion", "4.3.2.5");
        metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString("StardewModdingAPI.Mobile"), metadata.GetOrAddString("SMAPIAndroidBuild"),
            default, MetadataTokens.FieldDefinitionHandle(2), MetadataTokens.MethodDefinitionHandle(1));
        AddStringConstant("BuildCode", "1775226918");
        metadata.AddTypeDefinition(TypeAttributes.NotPublic, metadata.GetOrAddString("StardewModdingAPI"), metadata.GetOrAddString("Program"),
            default, MetadataTokens.FieldDefinitionHandle(3), MetadataTokens.MethodDefinitionHandle(1));
        metadata.AddMethodDefinition(MethodAttributes.Static | MethodAttributes.Public, MethodImplAttributes.Runtime,
            metadata.GetOrAddString("Main"), metadata.GetOrAddBlob(new byte[] { 0x00, 0x00, 0x01 }),
            -1, MetadataTokens.ParameterHandle(1));
        var pe = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
            new MetadataRootBuilder(metadata), new BlobBuilder());
        var image = new BlobBuilder();
        pe.Serialize(image);
        return image.ToArray();

        void AddStringConstant(string name, string value)
        {
            var field = metadata.AddFieldDefinition(FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault,
                metadata.GetOrAddString(name), metadata.GetOrAddBlob(new byte[] { 0x06, 0x0e }));
            metadata.AddConstant(field, value);
        }
    }
}
