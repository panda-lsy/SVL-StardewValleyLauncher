using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.IO;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class ModArchiveImporterTests
{
    private string _root = null!;

    [TestInitialize]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "svl-android-mod-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_root, "Content"));
        File.WriteAllText(Path.Combine(_root, "Stardew Valley.dll"), "fixture");
        File.WriteAllText(Path.Combine(_root, "StardewValley.GameData.dll"), "fixture");
    }

    [TestCleanup]
    public void TearDown()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [TestMethod]
    public async Task ImportsSingleNestedModAndKeepsOtherFilesOut()
    {
        var archive = Zip(("Outer/Example/manifest.json", """{"Name":"Test","UniqueID":"Example.Test"}"""),
            ("Outer/Example/content.json", "{}"), ("Readme.txt", "outside"));
        await using var input = new MemoryStream(archive);
        var result = await ModArchiveImporter.ImportZipAsync(input, _root);
        Assert.AreEqual("mod-Example.Test", Path.GetFileName(result));
        Assert.IsTrue(File.Exists(Path.Combine(result, "manifest.json")));
        Assert.IsTrue(File.Exists(Path.Combine(result, "content.json")));
        Assert.IsFalse(File.Exists(Path.Combine(result, "Readme.txt")));
        Assert.IsFalse(File.Exists(Path.Combine(_root, "Readme.txt")));
        Assert.AreEqual(0, Directory.GetDirectories(Path.Combine(_root, "Mods"), ".import-*").Length);
    }

    [TestMethod]
    public async Task RefusesToOverwriteExistingMod()
    {
        var archive = Zip(("manifest.json", """{"UniqueID":"Example.Test"}"""));
        await using var first = new MemoryStream(archive);
        var path = await ModArchiveImporter.ImportZipAsync(first, _root);
        var guard = Path.Combine(path, "safe.txt");
        File.WriteAllText(guard, "keep");
        await using var second = new MemoryStream(archive);
        await Assert.ThrowsExceptionAsync<IOException>(() => ModArchiveImporter.ImportZipAsync(second, _root));
        Assert.AreEqual("keep", File.ReadAllText(guard));
        Assert.AreEqual(0, Directory.GetDirectories(Path.Combine(_root, "Mods"), ".import-*").Length);
    }

    [TestMethod]
    public async Task RejectsTraversalAndRepeatedUniqueIds()
    {
        var traversal = Zip(("Mod/manifest.json", """{"UniqueID":"Test.Mod"}"""),
            ("Mod/../../escape.txt", "bad"));
        await using (var input = new MemoryStream(traversal))
            await Assert.ThrowsExceptionAsync<InvalidDataException>(
                () => ModArchiveImporter.ImportZipAsync(input, _root));

        var ambiguous = Zip(("A/manifest.json", """{"UniqueID":"A.Mod"}"""),
            ("B/manifest.json", """{"UniqueID":"a.mod"}"""));
        await using (var input = new MemoryStream(ambiguous))
            await Assert.ThrowsExceptionAsync<InvalidDataException>(
                () => ModArchiveImporter.ImportZipAsync(input, _root));

        Assert.AreEqual(0, Directory.GetDirectories(Path.Combine(_root, "Mods")).Length);
    }

    [TestMethod]
    public async Task ImportsMultipleChildModsAndPreservesTheirSharedWrapper()
    {
        var archive = Zip(("Outer/A/manifest.json", """{"UniqueID":"A.Mod"}"""),
            ("Outer/A/content.json", "{}"),
            ("Outer/B/manifest.json", """{"UniqueID":"B.Mod"}"""),
            ("Outer/svl-source.json", "{\"source\":\"fixture\"}"));
        await using var input = new MemoryStream(archive);
        var result = await ModArchiveImporter.ImportZipAsync(input, _root);
        Assert.IsTrue(File.Exists(Path.Combine(result, "A", "manifest.json")));
        Assert.IsTrue(File.Exists(Path.Combine(result, "B", "manifest.json")));
        Assert.IsTrue(File.Exists(Path.Combine(result, "svl-source.json")));
        using var parent = JsonDocument.Parse(File.ReadAllText(Path.Combine(result, "svl-source.json")));
        Assert.AreEqual("fixture", parent.RootElement.GetProperty("source").GetString());
        Assert.IsTrue(parent.RootElement.GetProperty("isParentMod").GetBoolean());
        Assert.AreEqual(2, parent.RootElement.GetProperty("childMods").GetArrayLength());
        using var child = JsonDocument.Parse(File.ReadAllText(Path.Combine(result, "A", "svl-source.json")));
        Assert.AreEqual(Path.GetFileName(result),
            child.RootElement.GetProperty("parentMod").GetProperty("relativePath").GetString());
    }

    [TestMethod]
    public async Task NestedChildReferencesNearestParent()
    {
        var archive = Zip(("Package/manifest.json", """{"UniqueID":"Parent.Mod"}"""),
            ("Package/Sub/manifest.json", """{"UniqueID":"Child.Mod"}"""),
            ("Package/Sub/Nested/manifest.json", """{"UniqueID":"Grandchild.Mod"}"""));
        await using var input = new MemoryStream(archive);
        var result = await ModArchiveImporter.ImportZipAsync(input, _root);
        using var nested = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(result, "Sub", "Nested", "svl-source.json")));
        Assert.AreEqual("Child.Mod",
            nested.RootElement.GetProperty("parentMod").GetProperty("id").GetString());
        Assert.AreEqual(Path.GetFileName(result) + "/Sub",
            nested.RootElement.GetProperty("parentMod").GetProperty("relativePath").GetString());
    }

    [TestMethod]
    public async Task RejectsExistingUniqueIdRegardlessOfDirectoryName()
    {
        var existing = Path.Combine(_root, "Mods", "Original Name");
        Directory.CreateDirectory(existing);
        File.WriteAllText(Path.Combine(existing, "manifest.json"), """{"UniqueID":"Example.Test"}""");
        await using var input = new MemoryStream(Zip(
            ("manifest.json", """{"UniqueID":"example.test"}""")));
        await Assert.ThrowsExceptionAsync<IOException>(() => ModArchiveImporter.ImportZipAsync(input, _root));
        Assert.IsTrue(File.Exists(Path.Combine(existing, "manifest.json")));
        Assert.AreEqual(1, Directory.GetDirectories(Path.Combine(_root, "Mods")).Length);
    }

    [TestMethod]
    public async Task RejectsCaseInsensitiveDuplicatesAndUnsafeUniqueIds()
    {
        var duplicates = Zip(("manifest.json", """{"UniqueID":"Test.Mod"}"""),
            ("Data.json", "{}"), ("data.json", "{}"));
        await using (var input = new MemoryStream(duplicates))
            await Assert.ThrowsExceptionAsync<InvalidDataException>(
                () => ModArchiveImporter.ImportZipAsync(input, _root));

        var badId = Zip(("manifest.json", """{"UniqueID":"../../outside"}"""));
        await using (var input = new MemoryStream(badId))
            await Assert.ThrowsExceptionAsync<InvalidDataException>(
                () => ModArchiveImporter.ImportZipAsync(input, _root));
    }

    [TestMethod]
    public async Task CancelledImportDoesNotCreateMod()
    {
        using var token = new CancellationTokenSource();
        token.Cancel();
        await using var input = new MemoryStream(Zip(("manifest.json", """{"UniqueID":"Test.Mod"}""")));
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(
            () => ModArchiveImporter.ImportZipAsync(input, _root, cancellationToken: token.Token));
        Assert.AreEqual(0, Directory.GetDirectories(Path.Combine(_root, "Mods")).Length);
    }

    private static byte[] Zip(params (string Path, string Text)[] files)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, true))
            foreach (var (name, text) in files)
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open(), Encoding.UTF8);
                writer.Write(text);
            }
        return memory.ToArray();
    }
}
