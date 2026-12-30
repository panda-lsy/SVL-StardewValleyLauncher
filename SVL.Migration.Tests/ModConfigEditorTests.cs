using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class ModConfigEditorTests
{
    private readonly DirectoryInfo _lab = Directory.CreateTempSubdirectory("svl-editor-");
    private string Root => _lab.CreateSubdirectory("Mods").FullName;
    private string Mod => _lab.CreateSubdirectory("Mods/Group/Example").FullName;
    private string Config => Path.Combine(Mod, "config.json");
    private string Manifest => Path.Combine(Mod, "manifest.json");

    [TestInitialize]
    public void Init()
    {
        File.WriteAllText(Manifest, """{"UniqueID":"Test.Example"}""");
        File.WriteAllText(Config, """{"Active":true, "Count":1}""");
    }

    [TestCleanup] public void End() => _lab.Delete(true);
    private ModConfigSession Open() => new(Root, Mod, "Test.Example");

    [TestMethod]
    public void OnlyEditedLeavesChangeAndBackupCanUndo()
    {
        const string text = "{\r\n // keep\r\n \"Foo\": [true, {\"value\": -2, \"x\": 1.00e2}], \"Note\":\"原文\", \"Api_Key\":\"hidden\", \"Empty\":null,}";
        File.WriteAllText(Config, text, new UTF8Encoding(true));
        var bytes = File.ReadAllBytes(Config);
        var session = Open();
        Assert.IsFalse(session.CanRestore);
        Assert.AreEqual(2, session.Document.Hidden);
        Assert.AreEqual("Foo[1] › value", session.Document.Fields[1].Label);
        var saved = session.Save(["false", "53", "1.00e2", "原文"]);
        Assert.AreEqual(text.Replace("true", "false").Replace("-2", "53"), File.ReadAllText(Config));
        Assert.IsTrue(saved.CanRestore);
        var again = saved.Save(null);
        CollectionAssert.AreEqual(bytes, File.ReadAllBytes(Config));
        Assert.IsTrue(again.CanRestore);
        Assert.IsNull(ModInstallTransaction.Peek(Root));
        Assert.AreEqual(2, Directory.GetFiles(Mod).Length);
    }

    [TestMethod]
    public void InvalidNumbersColorsAndTypesDoNotChangeFile()
    {
        File.WriteAllText(Config, """{"c":"#00AA33","n":1,"b":true,"s":"a"}""");
        var session = Open();
        var bytes = File.ReadAllBytes(Config);
        foreach (string number in new[] { "1.5", "2 5", "1e400", "NaN", "null", "01", "" })
            Assert.ThrowsException<InvalidDataException>(() => session.Save(["#00AA33", number, "false", "a"]));
        Assert.ThrowsException<InvalidDataException>(() => session.Save(["#XXAA33", "2", "true", "a"]));
        Assert.ThrowsException<InvalidDataException>(() => session.Save(["#00AA33", "2", "yes", "a"]));
        CollectionAssert.AreEqual(bytes, File.ReadAllBytes(Config));
        var result = session.Save(["#FF33FF", "0", "false", "\"特殊\\文字\""]);
        Assert.AreEqual("\"特殊\\文字\"", result.Document.Fields[3].Value);
    }

    [TestMethod]
    public void ConcurrentChangeOrWrongModStopsEvenRestore()
    {
        var session = Open();
        var updated = session.Save(["false", "3"]);
        Assert.ThrowsException<IOException>(() => session.Save(["true","4"]));
        using (var install = new ModInstallTransaction(Root))
            Assert.ThrowsException<IOException>(() => updated.Save(["true","1"]));
        File.WriteAllText(Config, """{"other":true}""");
        Assert.ThrowsException<IOException>(() => updated.Save(null));
        Assert.IsFalse(Open().CanRestore);
        File.WriteAllText(Manifest, """{"UniqueID":"Other"}""");
        Assert.ThrowsException<IOException>(() => Open());
        Assert.AreEqual("""{"other":true}""", File.ReadAllText(Config));
    }

    [TestMethod]
    public void SingleChoiceIsValidatedAndExternalSchemaChangesBlockSave()
    {
        File.WriteAllText(Config, """{"Theme":"Sky","Other":"Moon","Multiple":"One"}""");
        string content = Path.Combine(Mod, "content.json");
        File.WriteAllText(content, """
            {"ConfigSchema":{"Theme":{"AllowValues":"Sky, Sea"},"Other":{"AllowValues":"One,Two"},
             "Multiple":{"AllowMultiple":true,"AllowValues":"One, Two"}}}
            """);
        var session = Open();
        Assert.AreEqual(1, session.Document.Fields.Count(f => f.Choices.Length > 0));
        Assert.ThrowsException<InvalidDataException>(() => session.Save(["Lake","Moon","One"]));
        var saved = session.Save(["Sea","Moon","One"]);
        Assert.AreEqual("Sea", saved.Document.Fields[0].Value);
        File.WriteAllText(content, "{}");
        Assert.ThrowsException<IOException>(() => saved.Save(null));
        Assert.AreEqual("Sea", Open().Document.Fields[0].Value);
    }

    [TestMethod]
    public void RejectsUnsafeOrAmbiguousDocuments()
    {
        Assert.ThrowsException<IOException>(() => new ModConfigSession(Root, _lab.FullName, "Other"));
        foreach (string text in new[] { "[]", "{", """{"A":1,"a":2}""", """{"A": 5} {}""" })
            Assert.ThrowsException<InvalidDataException>(() => new ModConfigDocument(Encoding.UTF8.GetBytes(text)));
        Assert.ThrowsException<InvalidDataException>(() => new ModConfigDocument(new byte[ModConfigDocument.MaxBytes + 1]));
        Assert.ThrowsException<OperationCanceledException>(() => Open().Save(["false","1"], new CancellationToken(true)));
        File.Delete(Config);
        Assert.ThrowsException<IOException>(() => Open());
        Assert.IsFalse(File.Exists(Config));
    }

    [TestMethod]
    public void AmbiguousManifestCannotAuthorizeConfigWrites()
    {
        var original = File.ReadAllBytes(Config);
        var session = Open();
        File.WriteAllText(Manifest, """{"UniqueID":"Test.Example","unique_id":"Another"}""");
        Assert.ThrowsException<IOException>(() => Open());
        Assert.ThrowsException<IOException>(() => session.Save(["false", "1"]));
        CollectionAssert.AreEqual(original, File.ReadAllBytes(Config));
    }

    [TestMethod]
    public void InterruptedPromotionKeepsLastUsableBackupOnEitherSideOfCommit()
    {
        var original = File.ReadAllBytes(Config);
        var updated = Open().Save(["false", "1"]);
        var first = File.ReadAllBytes(Config);
        var path = Directory.GetFiles(_lab.FullName, "*.bak", SearchOption.AllDirectories).Single();
        var pending = path + ".pending";
        var older = File.ReadAllBytes(path);
        updated.Save(["false", "2"]);
        File.Move(path, pending);
        File.WriteAllBytes(path, older);
        var second = File.ReadAllBytes(Config);
        File.WriteAllBytes(Config, first);
        Assert.IsTrue(Open().CanRestore); // pending targets the next edit
        File.WriteAllBytes(Config, second);
        Assert.IsTrue(Open().CanRestore);
        Open().Save(null);
        CollectionAssert.AreEqual(first, File.ReadAllBytes(Config));
        Assert.IsFalse(File.Exists(pending));
        File.WriteAllBytes(path, older);
        Open().Save(null);
        CollectionAssert.AreEqual(original, File.ReadAllBytes(Config));
    }
}
