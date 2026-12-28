using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Services;
using SVL.Avalonia.ViewModels;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class ModRescueTests
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("svl-rescue-");
    [TestCleanup] public void Cleanup() => root.Delete(true);

    private RescueMod Mod(string folder, string id, params RescueDependency[] requires) =>
        new(root.CreateSubdirectory(folder).FullName, folder, folder, id, "1.2", true, "", "", requires);

    [TestMethod]
    public void SharesMissingDependencyAndSkipsDisabledTreesAndUnknownVersionFormats()
    {
        var a = Mod("A", "a", new RescueDependency("Example.Missing", "1.2"), new RescueDependency("helper", "1.2.0"));
        var b = Mod("B", "b", new RescueDependency("example.missing", ""), new RescueDependency("helper", "1.3"));
        var c = Mod("C", "helper");
        var ignored = Mod(".hidden/sub", "a", new RescueDependency("other", ""));
        var report = ModRescue.Inspect(root.FullName, "4.5", [a, b, c, ignored], null, false);
        Assert.AreEqual(3, report.Enabled);
        Assert.AreEqual(2, report.Issues.Length);
        var missing = report.Issues.Single(i => i.Action == RescueAction.Search);
        StringAssert.Contains(missing.Detail, "A");
        StringAssert.Contains(missing.Detail, "B");
        var old = report.Issues.Single(i => i.Action == RescueAction.Details);
        StringAssert.Contains(old.Detail, "B");
        Assert.IsFalse(old.Detail.Contains("A"));
        Assert.AreEqual(1, ModRescue.Inspect(root.FullName, "", [a, b, c with { Version = "dev" }], null, false).Issues.Length);
    }

    [TestMethod]
    public void DuplicateCopiesBrokenManifestMissingDllAndOldApiAreNotAutoFixed()
    {
        var a = Mod("one", "author.id") with { EntryDll = "missing.dll", MinimumApi = "4.6.0" };
        var b = Mod("two", "Author.ID");
        var c = Mod("broken", "");
        var issues = ModRescue.Inspect(root.FullName, "4.5.2", [a, b, c], null, false).Issues;
        Assert.AreEqual(5, issues.Length);
        Assert.AreEqual(2, issues.Count(i => i.Title.Contains("重复安装")));
        Assert.IsTrue(issues.All(i => i.Action == RescueAction.Details));
    }

    [DataTestMethod]
    [DataRow("Parent", false, true)]
    [DataRow(".Parent", true, false)]
    [DataRow("Parent.disabled", true, false)]
    public void RealParentUsesFolderStateEvenWhenChildSwitchesDisagree(string folder, bool groupState, bool enabled)
    {
        var item = new ModManageItem
        {
            FullPath = root.CreateSubdirectory(folder).FullName, UniqueId = "author.parent",
            IsCompositeParent = true, IsEnabled = groupState
        };
        var mod = VersionSettingsPageViewModel.DescribeRescueMod(item);
        Assert.AreEqual(enabled, mod.Enabled);
        Assert.AreEqual(enabled ? 1 : 0, ModRescue.Inspect(root.FullName, "", [mod], null, false).Enabled);
    }

    [TestMethod]
    public void OnlyUnambiguousDisabledDependencyOffersEnableAndRechecksIdentity()
    {
        var a = Mod("pack", "author.pack", new RescueDependency("author.required", ""));
        var disabled = Mod(".framework", "Author.Required") with { Enabled = false };
        var other = Mod("other.disabled", disabled.Id) with { Enabled = false };
        RescueIssue Problem(params RescueMod[] items) =>
            ModRescue.Inspect(root.FullName, "", items, null, false).Issues.Single();
        Assert.AreEqual(RescueAction.Enable, Problem(a, disabled).Action);
        var requiresNewer = Mod("pack2", "author.pack2", new RescueDependency("author.required", "2.0"));
        Assert.AreEqual(RescueAction.Details, Problem(requiresNewer, disabled).Action);
        Assert.AreEqual(RescueAction.Details, Problem(a, disabled, other).Action);
        var manifest = Path.Combine(disabled.Path, "manifest.json");
        var item = new ModManageItem { FullPath = disabled.Path, UniqueId = disabled.Id, IsEnabled = false };
        File.WriteAllText(manifest, "{\"Name\":\"Framework\",\"UniqueID\":\"author.required\"}");
        VersionSettingsPageViewModel.ValidateRescueTarget(root.FullName, item);
        Assert.ThrowsException<IOException>(() => VersionSettingsPageViewModel.ValidateRescueTarget(a.Path, item));
        File.WriteAllText(manifest, "{\"Name\":\"Framework\",\"UniqueID\":\"author.changed\"}");
        Assert.ThrowsException<IOException>(() => VersionSettingsPageViewModel.ValidateRescueTarget(root.FullName, item));
        Assert.IsTrue(Directory.Exists(disabled.Path));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ReadsMatchingSessionOnlyAndNeverCopiesRawErrors(bool mobile)
    {
        var a = Mod("ExampleMod", "author.id") with { Name = "本地名称", OriginalName = "Example Mod" };
        var path = Path.Combine(root.FullName, mobile ? "20261228-172356-123-game-12.log" : "SMAPI-latest.txt");
        var error = mobile ? "[12:34:56.123 +08:00] [ERROR Example Mod] " : "[12:34:56 ERROR Example Mod] ";
        string Header(string dir) => mobile
            ? "[12:34:56.001 +08:00] [SVL] " + ModRescueLog.InstanceMarker(dir)
            : "[12:34:56 INFO  SMAPI] Mods go here: " + dir;
        var lines = "\n" + error + "private message\n" + error + "private path\n" +
            "[12:34:56 WARN  SMAPI] warning\n[12:34:57 ERROR SMAPI] Skipped mods";
        RescueReport Inspect() => ModRescue.Inspect(root.FullName, "", [a], root.FullName, mobile);
        File.WriteAllText(path, Header(a.Path) + lines);
        Assert.AreEqual(0, Inspect().Issues.Length);
        File.WriteAllText(path, Header(root.FullName) + lines);
        var report = Inspect();
        Assert.AreEqual(2, report.Issues.Length);
        var known = report.Issues.Single(i => i.Target == a.Path);
        StringAssert.Contains(known.Title, "本地名称 · 2");
        Assert.IsFalse(report.Issues.Any(i => i.ToString().Contains("private")));
        StringAssert.Contains(report.LogStatus, "3 条错误");
    }
}
