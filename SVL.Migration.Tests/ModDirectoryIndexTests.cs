#nullable enable
using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Services;
using SVL.Avalonia.ViewModels;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class ModDirectoryIndexTests
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("svl-index-");
    private string Mods => Path.Combine(_root.FullName, "Mods");
    private const string Source = """{"platform":"Curseforge","projectId":"994458","fileId":"8390242"}""";
    private const string Parent = """{"Name":"Parent Mod","UniqueID":"Example.Parent","EntryDll":"Parent.dll"}""";
    private const string Child = """{"Name":"Parent Mod - Child Pack","UniqueID":"Example.Parent.Child","ContentPackFor":{"UniqueID":"Pathoschild.ContentPatcher"}}""";

    [TestCleanup]
    public void Cleanup() => _root.Delete(recursive: true);

    private string Write(string folder, string file, string json, Encoding? encoding = null)
    {
        string path = Directory.CreateDirectory(Path.Combine(Mods, folder)).FullName;
        File.WriteAllText(Path.Combine(path, file), json, encoding ?? Encoding.UTF8);
        return path;
    }

    // Exercise the same scan and hierarchy pass as the page without a running window.
    private (List<ModManageItem> Items, string[] Unreadable) ReadPage()
    {
        const BindingFlags instance = BindingFlags.NonPublic | BindingFlags.Instance;
        var type = typeof(VersionSettingsPageViewModel);
        var scan = type.GetMethod("ScanModDirectories", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [Mods])!;
        object Field(string key) => scan.GetType().GetProperty(key)!.GetValue(scan)!;
        var items = (List<ModManageItem>)Field("Items");
        var page = RuntimeHelpers.GetUninitializedObject(type);
        type.GetField("<Mods>k__BackingField", instance)!.SetValue(page, new ObservableCollection<ModManageItem>(items));
        type.GetMethod("BuildModHierarchyWithScannedCredentials", instance)!
            .Invoke(page, [Mods, Field("SourceCredentialsByPath")]);
        return (items, (string[])Field("Unreadable"));
    }

    [TestMethod]
    public void NestedAndBrokenManifestsKeepListBoundariesAndDiagnostics()
    {
        Write("Outer", "manifest.json", """{"Name":"Wrapper"}""");
        Write("Outer/Actual", "Manifest.JSON", """{/*legacy*/"Name":"Actual","UniqueID":"A",}""", Encoding.Unicode);
        Write("Outer/Actual/Inner", "manifest.json", Child);
        var bad = Write("Broken", "manifest.json", "{");
        Write("Package", "manifest.json", """{"name":"pkg","files":[]}""");
        Write("Package/Leaf", "manifest.json", """{"Name":"Legacy"}""");
        Write("_downloads", "manifest.json", Parent);
        var result = ReadPage();
        CollectionAssert.AreEquivalent(new[] { "Actual", "Legacy" }, result.Items.Select(m => m.DisplayName).ToArray());
        CollectionAssert.AreEquivalent(new[] { bad }, result.Unreadable);
    }

    [TestMethod]
    public void FirstRefreshSeesRepairsAndNextRefreshSeesExternalEdits()
    {
        Write("Root", "manifest.json", Parent);
        Write("Root", "svl-source.json", Source);
        Write("Leaf", "manifest.json", Child);
        var first = ReadPage().Items;
        var parent = first.Single(m => m.UniqueId == "Example.Parent");
        Assert.IsTrue(parent.IsCompositeParent);
        Assert.IsTrue(first.Single(m => m.UniqueId == "Example.Parent.Child").IsChildMod);
        Assert.AreEqual(1, parent.ChildMods.Count);
        Assert.AreEqual(0, ModpackInstallService.ScanAndRepairSources(Mods).RepairedFiles);

        Write("Leaf", "manifest.json", """{"Name":"Replaced","UniqueID":"Other.Mod"}""");
        Write("Leaf", "svl-source.json", """{"platform":"Curseforge","projectId":"994458","fileId":"999","sourceKind":"modpack-entry"}""");
        var next = ReadPage().Items.Single(m => m.UniqueId == "Other.Mod");
        Assert.IsFalse(next.IsChildMod);
        Assert.AreEqual("994458", next.CurseforgeProjectId);
    }

    [TestMethod]
    public void InvalidModernCredentialKeepsLegacyFallbackAndDoesNotTriggerRepair()
    {
        Write("Root", "manifest.json", Parent);
        Write("Root", "svl-source.json", Source);
        Write("Leaf", "manifest.json", Child);
        var leaf = Write("Leaf", "svl-source.json", "{");
        Write("Leaf", ".source.json", """{"source":"Curseforge","collection":"19701","fileId":"21"}""");
        var item = ReadPage().Items.Single(m => m.UniqueId == "Example.Parent.Child");
        Assert.AreEqual("19701", item.CurseforgeProjectId);
        Assert.IsFalse(item.IsChildMod);
        Assert.AreEqual("{", File.ReadAllText(Path.Combine(leaf, "svl-source.json")));
    }

    [TestMethod]
    public void MultipleRootsWithSameArchiveNeverClaimMissingPack()
    {
        Write("Root", "manifest.json", Parent);
        Write("Root", "svl-source.json", Source);
        Write("Other", "manifest.json", """{"Name":"Second","UniqueID":"Example.Other","EntryDll":"Other.dll"}""");
        Write("Other", "svl-source.json", Source);
        var leaf = Write("Leaf", "manifest.json", Child);
        var index = ModpackInstallService.ScanAndRepairSources(Mods);
        Assert.AreEqual(0, index.RepairedFiles);
        Assert.IsFalse(File.Exists(Path.Combine(leaf, "svl-source.json")));
        Assert.IsFalse(ReadPage().Items.Any(item => item.IsChildMod));
    }

    [TestMethod]
    public void OldChildReferencesResolveByIdAndNameOnceForManifestlessParent()
    {
        Write("Group", "svl-source.json",
            """{"isParentMod":true,"childMods":[{"relativePath":"Old","uniqueId":"Example.Parent.Child"},{"relativePath":"Older","name":"Renamed"}]}""");
        Write("Renamed", "manifest.json", Child);
        var result = ReadPage();
        Assert.AreEqual(2, result.Items.Count);
        var parent = result.Items.Single(m => m.DirectoryName == "Group");
        Assert.IsTrue(parent.IsCompositeParent);
        Assert.AreEqual(1, parent.ChildMods.Count);
        Assert.IsTrue(parent.ChildMods[0].IsChildMod);
    }
}
