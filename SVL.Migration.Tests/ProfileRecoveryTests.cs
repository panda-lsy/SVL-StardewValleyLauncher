#nullable enable
using System.IO.Compression;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class ProfileRecoveryTests
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("svl-repair-");
    private string Mods => Directory.CreateDirectory(Path.Combine(_dir.FullName, "Mods")).FullName;
    private ModProfiles Store => new(Mods, _dir.FullName);
    [TestCleanup] public void Cleanup() => _dir.Delete(true);

    private string Zip(string id, string? requires = null, string? unsafePath = null, bool includeEntry = true)
    {
        string path = Path.Combine(_dir.FullName, Guid.NewGuid() + ".zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Write(string name, string data)
        {
            using var text = new StreamWriter(zip.CreateEntry(name).Open());
            text.Write(data);
        }
        Write("Wrapper/manifest.json", JsonSerializer.Serialize(new
        {
            Name = id, Author = "Test", Version = "1.0.0", UniqueID = id, Description = "Test", EntryDll = "Test.dll",
            Dependencies = requires == null ? Array.Empty<object>() : new object[] { new { UniqueID = requires, IsRequired = true } }
        }));
        if (includeEntry) Write("Wrapper/Test.dll", "test fixture");
        Write("Wrapper/asset.txt", "isolated");
        if (unsafePath != null) Write(unsafePath, "bad");
        return path;
    }

    private ModProfile Pending(string name, string id, int value = 1) =>
        Store.Import(new ModProfileFile("SVL.ModProfile", 1, name, [id],
            new() { [id] = JsonSerializer.SerializeToUtf8Bytes(new { value }) }), [], default, allowPending: true);

    [TestMethod]
    public void CompareShowsOnlyIdsAndIndependentConfigChanges()
    {
        var a = Pending("A", "Mod.One");
        var b = Pending("B", "mod.one", 2);
        var diff = Store.Compare(a.Key, b.Key, [], default);
        CollectionAssert.AreEqual(new[] { "Mod.One" }, diff.ChangedConfigs);
        Assert.AreEqual(1, diff.Shared);
        Assert.AreEqual(0, diff.LeftOnly.Length);
        var c = Pending("C", "Mod.Two");
        diff = Store.Compare(a.Key, c.Key, [], default);
        CollectionAssert.AreEqual(a.Ids, diff.LeftOnly);
        CollectionAssert.AreEqual(c.Ids, diff.MissingRight);
        CollectionAssert.AreEqual(c.Ids, diff.RightOnly);
    }

    [TestMethod]
    public void BindingFollowsRenameReassignmentUnbindAndArchiveWithoutTouchingDefaults()
    {
        var a = Pending("A", "Mod.One");
        var b = Pending("B", "Mod.Two");
        Store.SetDefault(a.Key);
        Store.BindFarm("Valley_1", a.Key);
        Store.BindFarm("Valley_2", a.Key);
        Store.BindFarm("Valley_1", b.Key);
        var renamed = Store.Edit(b.Key, "new name");
        CollectionAssert.AreEqual(new[] { "Valley_1" }, renamed.BoundSlots);
        var original = Store.Read().Single(p => p.IsDefault);
        CollectionAssert.AreEqual(new[] { "Valley_2" }, original.BoundSlots);
        Store.BindFarm("Valley_2", null);
        Store.Edit(b.Key, archive: true);
        Assert.ThrowsException<IOException>(() => Store.BindFarm("Valley_1", b.Key));
        Assert.IsFalse(Store.Read().Any(p => p.BoundSlots.Any()));
    }

    [TestMethod]
    public void RepairFollowsRequiredDependencyAndSurvivesCleanRebuild()
    {
        var a = Pending("A", "Mod.One");
        var one = Zip("Mod.One", "Mod.Core");
        var core = Zip("Mod.Core");
        var fixedRow = Store.Repair(a.Key, [], default, caches: [one, core]);
        CollectionAssert.AreEquivalent(new[] { "Mod.One", "Mod.Core" }, fixedRow.Ids);
        void Launch()
        {
            var run = Store.Prepare(a.Key, [], default);
            var copy = Store.TryResolve(run)!;
            Assert.AreEqual(2, Directory.GetFiles(copy, "manifest.json", SearchOption.AllDirectories).Length);
            var config = Directory.GetFiles(copy, "config.json", SearchOption.AllDirectories).Single();
            Assert.AreEqual("{\"value\":1}", File.ReadAllText(config));
        }
        Launch();
        Store.Clean(a.Key, [], Store.Measure(a.Key, default), default);
        Launch();
        Assert.AreEqual(0, Directory.GetFileSystemEntries(Mods).Length);
    }

    [TestMethod]
    public void FailedRepairDoesNotPublishPartialSelectionOrModifyOriginals()
    {
        var a = Pending("A", "Mod.One");
        var one = Zip("Mod.One", "Mod.Core");
        var file = Path.Combine(Mods, "original.txt");
        File.WriteAllText(file, "untouched");
        Assert.ThrowsException<IOException>(() => Store.Repair(a.Key, [], default, caches: [one]));
        Assert.ThrowsException<IOException>(() => Store.Prepare(a.Key, [], default));
        Assert.ThrowsException<IOException>(() => Store.Repair(a.Key, [], default, caches: [one, Zip("Mod.One")]));
        Assert.ThrowsException<InvalidDataException>(() =>
            Store.Repair(a.Key, [], default, Zip("Mod.One", unsafePath: "Wrapper/../oops"), []));
        Assert.ThrowsException<OperationCanceledException>(() =>
            Store.Repair(a.Key, [], new CancellationToken(true), caches: [one]));
        Assert.IsFalse(Directory.GetFiles(_dir.FullName, "manifest.json", SearchOption.AllDirectories).Any());
        Assert.AreEqual("untouched", File.ReadAllText(file));
        CollectionAssert.AreEqual(a.Ids, Store.Read().Single().Ids);
    }

    [TestMethod]
    public void NeverOverridesDisabledModOrPicksAmbiguousArchive()
    {
        var a = Pending("A", "Mod.One");
        var disabled = new RescueMod(Path.Combine(Mods, ".One"), "One", "One", "Mod.One", "1.0", false, "", "", []);
        Assert.ThrowsException<IOException>(() => Store.Repair(a.Key, [disabled], default, caches: [Zip("Mod.One")]));
        var fallback = Zip("Mod.One");
        var picked = Zip("Mod.One");
        Store.Repair(a.Key, [], default, picked, [fallback, picked]);
        Assert.ThrowsException<IOException>(() => Store.Prepare(a.Key, [disabled], default));
        Assert.IsNotNull(Store.TryResolve(Store.Prepare(a.Key, [], default)));
    }

    [TestMethod]
    public void MixedInstanceAndCacheSourcesKeepOriginalConfigsAndFarmBindingsLocal()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Mods, "Core")).FullName;
        File.WriteAllText(Path.Combine(dir, "manifest.json"), """{"UniqueID":"Mod.Core","Version":"1.0.0"}""");
        var original = Path.Combine(dir, "config.json");
        File.WriteAllText(original, """{"untouched":true}""");
        RescueMod[] mods = [new(dir, "Core", "Core", "Mod.Core", "1.0.0", true, "", "", [])];
        var a = Pending("A", "Mod.One");
        Store.BindFarm("Demo_1", a.Key);
        var repaired = Store.Repair(a.Key, mods, default, caches: [Zip("Mod.One", "Mod.Core")]);
        CollectionAssert.AreEquivalent(new[] { "Mod.One", "Mod.Core" }, repaired.Ids);
        var copy = Store.TryResolve(Store.Prepare(a.Key, mods, default))!;
        var privateConfig = Path.Combine(copy, "Core", "config.json");
        File.WriteAllText(privateConfig, "{}");
        Assert.AreEqual("""{"untouched":true}""", File.ReadAllText(original));
        var export = Path.Combine(_dir.FullName, "portable.json");
        Store.Export(a.Key, export, mods, true, default);
        Assert.IsFalse(File.ReadAllText(export).Contains("Demo_1"));
        Assert.AreEqual(2, ModProfiles.ReadExchange(export).Configs!.Count);
        Assert.AreEqual(1, Directory.GetDirectories(Mods).Length);
    }

    [TestMethod]
    public void WrongDependencyVersionDoesNotPublishBatch()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Mods, "Core")).FullName;
        File.WriteAllText(Path.Combine(dir, "manifest.json"), """{"UniqueID":"Mod.Core"}""");
        RescueMod[] mods = [new(dir, "Core", "Core", "Mod.Core", "1.0", true, "", "",
            [new RescueDependency("Mod.Engine", "2.0")])];
        var a = Pending("Bundle", "Mod.Core");
        Assert.ThrowsException<IOException>(() => Store.Repair(a.Key, mods, default, caches: [Zip("Mod.Engine")]));
        Assert.AreEqual(0, Directory.GetDirectories(_dir.FullName, "*.repair", SearchOption.AllDirectories).Length);
        Assert.AreEqual(0, Directory.GetDirectories(_dir.FullName, "*.addons", SearchOption.AllDirectories).Length);
        CollectionAssert.AreEqual(a.Ids, Store.Read().Single().Ids);
    }

    [TestMethod]
    public void ArchiveMissingEntryDoesNotPublish()
    {
        var row = Pending("Broken", "Mod.Code");
        Assert.ThrowsException<InvalidDataException>(() =>
            Store.Repair(row.Key, [], default, caches: [Zip("Mod.Code", includeEntry: false)]));
        Assert.IsFalse(Directory.EnumerateDirectories(_dir.FullName, "*.addons", SearchOption.AllDirectories).Any());
        Assert.ThrowsException<IOException>(() => Store.Prepare(row.Key, [], default));
    }

    [TestMethod]
    public void CompareStillReportsIdsWhenInstalledDependencyIsTooOld()
    {
        var code = Directory.CreateDirectory(Path.Combine(Mods, "Code")).FullName;
        var lib = Directory.CreateDirectory(Path.Combine(Mods, "Lib")).FullName;
        RescueMod[] mods = [new(code, "Code", "Code", "Code", "1.0", true, "", "", [new RescueDependency("Lib", "2.0")]),
            new(lib, "Lib", "Lib", "Lib", "1.0", true, "", "", [])];
        var a = Pending("Old", "Code");
        var b = Pending("New", "Lib");
        var diff = Store.Compare(a.Key, b.Key, mods, default);
        CollectionAssert.AreEqual(a.Ids, diff.LeftOnly);
        CollectionAssert.AreEqual(b.Ids, diff.RightOnly);
        StringAssert.Contains(diff.Issues.Single(), "Lib");
        Assert.ThrowsException<IOException>(() => Store.Repair(a.Key, mods, default, caches: []));
    }
}
