using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Services;
using SVL.Avalonia.ViewModels;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class ModTrialGroupingTests
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("svl-group-");
    private string Root => Path.Combine(_temp.FullName, "Mods");

    [TestCleanup]
    public void Cleanup() => _temp.Delete(true);

    private RescueMod Mod(string id, string parent = "", params string[] dependencies)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Root, id)).FullName;
        File.WriteAllText(Path.Combine(folder, "manifest.json"), "{}");
        return new RescueMod(folder, id, id, id, "1.0", true, "", "",
            dependencies.Select(d => new RescueDependency(d, "")).ToArray())
        {
            PackageParentPath = parent.Length == 0 ? "" : Path.Combine(Root, parent)
        };
    }

    [TestMethod]
    public void PackageIsIndivisibleButOtherPacksWithSameFrameworkStayIndependent()
    {
        var mods = new[] { Mod("ASFC", "", "ASF"), Mod("ASF", "ASFC", "cp"),
            Mod("CP"), Mod("Hat", "", "CP"), Mod("Other", "", "CP") };
        var plan = new ModTrial(Root, mods, _temp.FullName);
        Assert.AreEqual(4, plan.Size);
        var first = plan.Start(false);
        plan.Prepare(first);
        var stage = ModTrial.Resolve(Root, first.Run, _temp.FullName);
        CollectionAssert.AreEquivalent(new[] { "CP", "ASFC", "ASF" },
            Directory.GetDirectories(stage).Select(Path.GetFileName).ToArray());
        var reduced = plan.Advance(first, true);
        plan.Prepare(reduced);
        stage = ModTrial.Resolve(Root, reduced.Run, _temp.FullName);
        Assert.AreEqual("CP", Path.GetFileName(Directory.GetDirectories(stage).Single()));
        var result = plan.Advance(reduced, false);
        Assert.IsTrue(result.Finished);
        StringAssert.Contains(plan.Describe(result), "ASF、ASFC");
        Assert.AreEqual(reduced, new ModTrial(Root, mods.Reverse().ToArray(), _temp.FullName).Read());
        mods[1] = mods[1] with { PackageParentPath = "" };
        Assert.ThrowsException<InvalidDataException>(() => new ModTrial(Root, mods, _temp.FullName).Read());
    }

    [TestMethod]
    public void SameNameCompanionsShowTheirIdsOrFolders()
    {
        var code = Mod("Code") with { Name = "Fish" };
        var pack = Mod("Pack", "Code") with { Name = "Fish" };
        foreach (var duplicateId in new[] { false, true })
        {
            var plan = new ModTrial(Root, [code with { Id = "Fish.Code" },
                pack with { Id = duplicateId ? "Fish.Code" : "Fish.CP" }], _temp.FullName);
            var result = plan.Advance(plan.Start(false), true);
            Assert.IsTrue(result.Finished);
            StringAssert.Contains(plan.Describe(result), duplicateId ? "Fish（Code、Pack）" : "Fish（Fish.Code、Fish.CP）");
        }
    }

    [TestMethod]
    public void VirtualParentAndTransitiveLinksDoNotActivateDisabledComponents()
    {
        var mods = new[] { Mod("A", "Bundle"), Mod("B", "Bundle"), Mod("C", "A"),
            Mod("Off", "Bundle") with { Enabled = false }, Mod("Z") };
        var plan = new ModTrial(Root, mods, _temp.FullName);
        Assert.AreEqual(2, plan.Size);
        var first = plan.Start(false);
        plan.Prepare(first);
        var stage = ModTrial.Resolve(Root, first.Run, _temp.FullName);
        CollectionAssert.AreEquivalent(new[] { "A", "B", "C" },
            Directory.GetDirectories(stage).Select(Path.GetFileName).ToArray());
    }

    [TestMethod]
    public void CyclesAreSeparateFromOneAnotherAndDownstreamConsumers()
    {
        var mods = new[] { Mod("A", "", "b"), Mod("B", "", "a"), Mod("C", "", "D"),
            Mod("D", "", "C"), Mod("E", "", "b", "c"), Mod("F", "", "E") };
        var groups = ModTrialGroups.Order(mods, StringComparer.Ordinal);
        Assert.AreEqual(4, groups.Length);
        CollectionAssert.AreEquivalent(new[] { "AB", "CD" }, groups.Take(2)
            .Select(g => string.Concat(g.Select(m => m.Id))).ToArray());
        Assert.AreEqual("E", groups[2].Single().Id);
        Assert.AreEqual("F", groups[3].Single().Id);
        for (var i = 1; i <= groups.Length; i++) ModTrialGroups.CheckSelection(groups, i);
    }

    [TestMethod]
    public void AbsentDisabledOrOutdatedRequiredProvidersBlockOnlyAffectedTrials()
    {
        var pack = Mod("Pack") with { Requires = [new("CP", "2.0")] };
        var framework = Mod("CP");
        foreach (var mods in new[] { new[] { pack }, [pack, framework with { Enabled = false }], [pack, framework] })
        {
            var plan = new ModTrial(Root, mods, _temp.FullName);
            var last = plan.Start(true);
            plan.Prepare(last);
            var round = plan.Start(false);
            if (plan.Size == 2)
            {
                plan.Prepare(round);
                last = round;
                round = plan.Advance(round, false);
            }
            var error = Assert.ThrowsException<IOException>(() => plan.Prepare(round));
            StringAssert.Contains(error.Message, "CP");
            Assert.AreEqual(last, plan.Read());
            plan.Clear();
        }
    }

    [TestMethod]
    public void ScanPreservesPackageIdentityAndStrongestRequiredDeclaration()
    {
        var item = new ModManageItem { FullPath = "child", UniqueId = "Pack", IsChildMod = true, ParentModId = "parent" };
        var type = typeof(VersionSettingsPageViewModel);
        var vm = (VersionSettingsPageViewModel)RuntimeHelpers.GetUninitializedObject(type);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        type.GetField("<Mods>k__BackingField", flags)!.SetValue(vm, new ObservableCollection<ModManageItem> { item });
        var entries = new Dictionary<string, List<(string, string, bool, string)>>
        {
            ["child"] = [("cp", "5.0", false, ""), ("CP", "", true, ""), ("CP", "2.0", true, ""),
                ("cp", "1.0", true, ""), ("optional", "", false, "")]
        };
        type.GetMethod("BuildDisplayDependenciesForMods", flags)!.Invoke(vm, [entries]);
        var mod = VersionSettingsPageViewModel.DescribeRescueMod(item);
        Assert.AreEqual("parent", mod.PackageParentPath);
        Assert.AreEqual(new RescueDependency("CP", "2.0"), mod.Requires.Single());
    }
}
