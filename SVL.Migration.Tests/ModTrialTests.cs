using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class ModTrialTests
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("svl trial ");
    private string Root => Path.Combine(_temp.FullName, "instance", "Mods");

    [TestCleanup]
    public void Cleanup() => _temp.Delete(true);

    private RescueMod Mod(string name, string id, params string[] required)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Root, name)).FullName;
        File.WriteAllText(Path.Combine(folder, "manifest.json"), "{}");
        File.WriteAllText(Path.Combine(folder, "config.json"), name);
        return new(folder, name, name, id, "1.0", true, "", "",
            required.Select(key => new RescueDependency(key, "")).ToArray());
    }

    [TestMethod]
    public void SafeIsEmptyAndTrialWritesNeverReachOriginal()
    {
        var a = Mod("A", "A");
        var b = Mod("A/child", "B", "A");
        var hidden = Mod(".off/C", "C");
        var other = Mod("A/disabled", "D") with { Enabled = false };
        var plan = new ModTrial(Root, [a,b,hidden,other], _temp.FullName);
        Assert.AreEqual(2, plan.Size);
        var safe = plan.Start(true);
        plan.Prepare(safe);
        var empty = ModTrial.Resolve(Root, safe.Run, _temp.FullName);
        Assert.AreEqual(0, Directory.GetFileSystemEntries(empty).Length);
        var half = plan.Start(false);
        plan.Prepare(half);
        Assert.IsFalse(Directory.Exists(empty));
        Assert.ThrowsException<IOException>(() => ModTrial.Resolve(Root, safe.Run, _temp.FullName));
        var trial = ModTrial.Resolve(Root, half.Run, _temp.FullName);
        Assert.AreEqual(1, Directory.GetFiles(trial, "manifest.json", SearchOption.AllDirectories).Length);
        File.WriteAllText(Path.Combine(trial, "A", "config.json"), "changed");
        Assert.AreEqual("A", File.ReadAllText(Path.Combine(a.Path, "config.json")));
        plan.Clear();
        Assert.IsNull(plan.Read());
        Assert.IsFalse(Directory.Exists(trial));
        Assert.IsTrue(Directory.Exists(b.Path));
    }

    [TestMethod]
    public void RequiredEdgesDuplicatesCyclesAndProgressAreStable()
    {
        RescueMod[] all = [Mod("A", "pack", "base"), Mod("Z", "BASE"), Mod("Y", "base"),
            Mod("M", "m", "n"), Mod("N", "n", "m")];
        var plan = new ModTrial(Root, all, _temp.FullName);
        Assert.AreEqual(3, plan.Size);
        var half = plan.Start(false);
        plan.Prepare(half);
        var dir = ModTrial.Resolve(Root, half.Run, _temp.FullName);
        CollectionAssert.AreEquivalent(new[] { "A","Y","Z" }, Directory.GetDirectories(dir).Select(Path.GetFileName).ToArray());
        var resumed = new ModTrial(Root, all.Reverse().ToArray(), _temp.FullName);
        Assert.AreEqual(half, resumed.Read());
        var one = resumed.Advance(half, true);
        resumed.Prepare(one);
        Assert.AreEqual(2, Directory.GetDirectories(ModTrial.Resolve(Root, one.Run, _temp.FullName)).Length);
        var done = resumed.Advance(one, false);
        Assert.IsTrue(done.Finished);
        StringAssert.Contains(resumed.Describe(done), "候选组 · A");
        var stale = new ModTrial(Root, all.Skip(1).ToArray(), _temp.FullName);
        Assert.ThrowsException<InvalidDataException>(() => stale.Read());
        stale.Clear();
    }

    [TestMethod]
    public void AllBoundariesConvergeAndHealthyFullRunIsNotBlamed()
    {
        var mods = Enumerable.Range(1, 31).Select(i => Mod($"m{i:00}", "id" + i)).ToArray();
        var plan = new ModTrial(Root, mods, _temp.FullName);
        for (int firstFailure = 1; firstFailure <= 32; firstFailure++)
        {
            var round = plan.Start(false);
            int steps = 0;
            while (!round.Finished && steps++ < 6)
                round = plan.Advance(round, round.Count >= firstFailure);
            Assert.IsTrue(round.Finished);
            Assert.AreEqual(firstFailure, round.Bad);
            StringAssert.Contains(plan.Describe(round), firstFailure == 32 ? "未复现" : $"m{firstFailure:00}");
        }
        var empty = new ModTrial(Root, [], _temp.FullName);
        Assert.ThrowsException<InvalidOperationException>(() => empty.Start(false));
        Assert.IsFalse(empty.Start(true).Finished);
    }

    [TestMethod]
    public void ExpandedReducedAndRetryMoveOnlyVerifiedPrivateFiles()
    {
        var all = Enumerable.Range(1, 7).Select(i => Mod("M" + i, "ID" + i)).ToArray();
        var plan = new ModTrial(Root, all, _temp.FullName);
        var half = plan.Start(false); // 4 of 7
        plan.Prepare(half);
        Assert.AreEqual(8, plan.LastPreparation!.Copied);
        var first = ModTrial.Resolve(Root, half.Run, _temp.FullName);
        var changed = Path.Combine(first, "M1", "config.json");
        var timestamp = File.GetLastWriteTimeUtc(changed);
        File.WriteAllText(changed, "XX");
        File.SetLastWriteTimeUtc(changed, timestamp);
        File.Delete(Path.Combine(first, "M2", "config.json"));
        File.WriteAllText(Path.Combine(first, "M1", "new.txt"), "generated");
        var external = Path.Combine(all[2].Path, "config.json");
        File.WriteAllText(external, "user changed original");
        var up = plan.Advance(half, false); // 6
        plan = new ModTrial(Root, all.Reverse().ToArray(), _temp.FullName);
        plan.Prepare(up);
        Assert.AreEqual(7, plan.LastPreparation!.Copied); // 4 new, 2 dirty, 1 source change
        Assert.AreEqual(5, plan.LastPreparation.Reused);
        var second = ModTrial.Resolve(Root, up.Run, _temp.FullName);
        Assert.IsFalse(Directory.Exists(first));
        Assert.IsFalse(File.Exists(Path.Combine(second, "M1", "new.txt")));
        Assert.AreEqual("M1", File.ReadAllText(Path.Combine(second, "M1", "config.json")));
        Assert.AreEqual("M2", File.ReadAllText(Path.Combine(second, "M2", "config.json")));
        Assert.AreEqual("user changed original", File.ReadAllText(Path.Combine(second, "M3", "config.json")));
        var down = plan.Advance(up, true); // 5
        plan.Prepare(down);
        Assert.AreEqual(0, plan.LastPreparation!.Copied);
        Assert.AreEqual(10, plan.LastPreparation.Reused);
        var retry = down with { Run = Guid.NewGuid() };
        plan.Prepare(retry);
        Assert.AreEqual(0, plan.LastPreparation!.Copied);
        var mods = ModTrial.Resolve(Root, retry.Run, _temp.FullName);
        Assert.AreEqual(5, Directory.GetDirectories(mods).Length);
        File.WriteAllText(Path.Combine(mods, "M4", "config.json"), "overwrite");
        plan.Clear();
        Assert.AreEqual("M4", File.ReadAllText(Path.Combine(all[3].Path, "config.json")));
        Assert.AreEqual("user changed original", File.ReadAllText(external));
    }

    [TestMethod]
    public void StandbyIsOutsideModsAndRestoresWithoutCopying()
    {
        var all = Enumerable.Range(1, 15).Select(i => Mod($"M{i:00}", "ID" + i)).ToArray();
        var plan = new ModTrial(Root, all, _temp.FullName);
        var half = plan.Start(false); // 8
        plan.Prepare(half);
        var down = plan.Advance(half, true); // 4, keep 5-7 parked
        plan.Prepare(down);
        Assert.AreEqual(0, plan.LastPreparation!.Copied);
        Assert.AreEqual(6, plan.LastPreparation.Parked);
        var dir = ModTrial.Resolve(Root, down.Run, _temp.FullName);
        Assert.AreEqual(4, Directory.GetDirectories(dir).Length);
        var up = plan.Advance(down, false); // 6
        plan.Prepare(up);
        Assert.AreEqual(0, plan.LastPreparation!.Copied);
        Assert.AreEqual(12, plan.LastPreparation.Reused);
        Assert.AreEqual(2, plan.LastPreparation.Parked);
        var active = ModTrial.Resolve(Root, up.Run, _temp.FullName);
        Assert.AreEqual(6, Directory.GetDirectories(active).Length);
        Assert.IsTrue(File.Exists(Path.Combine(active, "M06", "manifest.json")));
        plan.Clear();
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(active)));
    }

    [TestMethod]
    public void CancellationAfterValidationAndDamagedIndexAreRecoverable()
    {
        var mods = new[] { Mod("A", "A"), Mod("B", "B") };
        var plan = new ModTrial(Root, mods, _temp.FullName);
        var first = plan.Start(false);
        plan.Prepare(first);
        var old = ModTrial.Resolve(Root, first.Run, _temp.FullName);
        var next = plan.Advance(first, false);
        using var stop = new CancellationTokenSource();
        Assert.ThrowsException<OperationCanceledException>(() =>
            plan.Prepare(next, stop.Token, (n, total) => { if (n == total) stop.Cancel(); }));
        Assert.AreEqual(first, plan.Read());
        Assert.AreEqual(2, Directory.GetFiles(old, "*", SearchOption.AllDirectories).Length);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(old)!, "inventory.json"), "{broken");
        plan.Prepare(next);
        Assert.AreEqual(4, plan.LastPreparation!.Copied);
        var second = ModTrial.Resolve(Root, next.Run, _temp.FullName);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(second)!, ".moving"), "");
        Assert.ThrowsException<IOException>(() => ModTrial.Resolve(Root, next.Run, _temp.FullName));
        var retry = next with { Run = Guid.NewGuid() };
        plan.Prepare(retry);
        Assert.AreEqual(4, plan.LastPreparation!.Copied);
        Assert.AreEqual(2, Directory.GetDirectories(ModTrial.Resolve(Root, retry.Run, _temp.FullName)).Length);
    }

    [TestMethod]
    public void PrivateLinksAreNeverFollowedOrMovedIntoNewTrial()
    {
        var a = Mod("A", "A");
        var owned = Path.Combine(a.Path, "assets");
        Directory.CreateDirectory(owned);
        File.WriteAllText(Path.Combine(owned, "sprite"), "origin");
        var plan = new ModTrial(Root, [a], _temp.FullName);
        var first = plan.Start(false);
        plan.Prepare(first);
        var old = ModTrial.Resolve(Root, first.Run, _temp.FullName);
        var path = Path.Combine(old, "A", "assets");
        Directory.Delete(path, true);
        try { Directory.CreateSymbolicLink(path, owned); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Inconclusive("当前环境不支持创建测试链接。");
        }
        var retry = first with { Run = Guid.NewGuid() };
        plan.Prepare(retry);
        Assert.AreEqual(1, plan.LastPreparation!.Copied);
        var file = Path.Combine(ModTrial.Resolve(Root, retry.Run, _temp.FullName), "A", "assets", "sprite");
        File.WriteAllText(file, "edited");
        Assert.AreEqual("origin", File.ReadAllText(Path.Combine(owned, "sprite")));
    }

    [TestMethod]
    public void SourceDiscoveryPreservesOrderAndFiltersOnlyWhenRequested()
    {
        var roots = new List<string>();
        var expected = new List<string>();
        var nested = new List<string>();
        for (int i = 0; i < 36; i++)
        {
            var top = Directory.CreateDirectory(Path.Combine(Root, $"pack{i}")).FullName;
            roots.Add(top);
            if (i % 2 == 0)
            {
                File.WriteAllText(Path.Combine(top, "manifest.json"), """{"Name":"main","UniqueID":"a"}""");
                expected.Add(top);
            }
            var child = Directory.CreateDirectory(Path.Combine(top, "assets", "child")).FullName;
            File.WriteAllText(Path.Combine(child, "Manifest.JSON"), """{"Name":"child","UniqueID":"b"}""");
            File.WriteAllText(Path.Combine(child, "sprite.png"), "asset");
            nested.Add(child);
        }
        expected.AddRange(nested);
        CollectionAssert.AreEqual(expected, ModpackInstallService.ScanInstalledSourceDirectories(roots, false));
        CollectionAssert.AreEqual(expected, ModpackInstallService.ScanInstalledSourceDirectories(roots, true));
        Assert.AreEqual(54, ModpackInstallService.EnumerateFilesSafe(Root, "manifest.json").Count);
        Assert.AreEqual(90, ModpackInstallService.EnumerateFilesSafe(Root).Count);
    }

    [TestMethod]
    public void WideTreeRescansEveryRoundIncludingHiddenFilesAndEmptyDirectories()
    {
        var a = Mod("Bundle/A", "a");
        var disabled = Mod("Bundle/A/nested", "disabled") with { Enabled = false };
        var assets = Path.Combine(a.Path, "assets");
        for (var i = 0; i < 32; i++)
        {
            var leaf = Directory.CreateDirectory(Path.Combine(assets, $"set{i}", "data")).FullName;
            File.WriteAllText(Path.Combine(leaf, "content"), "same");
        }
        var plan = new ModTrial(Root, [a, disabled], _temp.FullName);
        var first = plan.Start(false);
        plan.Prepare(first);
        Assert.AreEqual(34, plan.LastPreparation!.Copied);
        Assert.AreEqual(66, plan.LastPreparation.Directories);
        File.Delete(Path.Combine(assets, "set1", "data", "content"));
        var edit = Path.Combine(assets, "set7", "data", "content");
        File.WriteAllText(edit, "edit");
        File.SetLastWriteTimeUtc(edit, DateTime.UtcNow.AddHours(-1));
        File.WriteAllText(Path.Combine(assets, "set30", ".extra"), "added");
        var next = first with { Run = Guid.NewGuid() };
        plan.Prepare(next);
        Assert.AreEqual(2, plan.LastPreparation!.Copied);
        Assert.AreEqual(32, plan.LastPreparation.Reused);
        var active = Path.Combine(ModTrial.Resolve(Root, next.Run, _temp.FullName), "Bundle", "A");
        Assert.IsFalse(Directory.Exists(Path.Combine(active, "nested")));
        Assert.AreEqual(34, Directory.GetFiles(active, "*", SearchOption.AllDirectories).Length);
        Assert.AreEqual(0, Directory.GetFileSystemEntries(Path.Combine(active, "assets", "set1", "data")).Length);
        Assert.AreEqual("edit", File.ReadAllText(Path.Combine(active, "assets", "set7", "data", "content")));
        Assert.AreEqual("added", File.ReadAllText(Path.Combine(active, "assets", "set30", ".extra")));
        Assert.IsTrue(File.Exists(Path.Combine(disabled.Path, "config.json")));
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void SourceLinkInSiblingBatchAbortsWithoutPublishing(bool directory)
    {
        var a = Mod("A", "a");
        var plan = new ModTrial(Root, [a], _temp.FullName);
        var first = plan.Start(false);
        plan.Prepare(first);
        var outside = Directory.CreateDirectory(Path.Combine(_temp.FullName, "other")).FullName;
        var secret = Path.Combine(outside, "untouched.txt");
        File.WriteAllText(secret, "original");
        for (int i = 0; i < 12; i++)
            Directory.CreateDirectory(Path.Combine(a.Path, $"branch{i}"));
        var link = Path.Combine(a.Path, "branch7", "link");
        try
        {
            if (directory) Directory.CreateSymbolicLink(link, outside);
            else File.CreateSymbolicLink(link, secret);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Inconclusive("当前环境不支持创建测试链接。");
        }
        var next = first with { Run = Guid.NewGuid() };
        Assert.ThrowsException<IOException>(() => plan.Prepare(next));
        Assert.AreEqual(first, plan.Read());
        Assert.AreEqual(2, Directory.GetFiles(ModTrial.Resolve(Root, first.Run, _temp.FullName),
            "*", SearchOption.AllDirectories).Length);
        Assert.AreEqual("original", File.ReadAllText(secret));
        Assert.IsFalse(Directory.Exists(Path.Combine(Path.GetDirectoryName(plan.StateFile)!, next.Run.ToString("N"))));
    }

    [TestMethod]
    public void MixedCaseManifestIsCheckedOnRetryAndMissingManifestCannotStart()
    {
        var mod = Mod("Alpha", "Example.Alpha");
        var path = Path.Combine(mod.Path, "Manifest.JSON");
        var temp = Path.Combine(mod.Path, "renaming");
        File.Move(Path.Combine(mod.Path, "manifest.json"), temp);
        File.Move(temp, path);
        var plan = new ModTrial(Root, [mod], _temp.FullName);
        var round = plan.Start(false);
        plan.Prepare(round);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        Assert.ThrowsException<IOException>(() => plan.Prepare(round with { Run = Guid.NewGuid() }));
        Assert.AreEqual(round, plan.Read());

        File.Delete(path);
        var missing = new ModTrial(Root, [mod], _temp.FullName);
        Assert.ThrowsException<IOException>(() => missing.Prepare(missing.Start(false)));
        Assert.AreEqual(round, plan.Read());
    }

    [TestMethod]
    public void ChangedManifestBetweenVotesStopsLaunchBeforeCopying()
    {
        var a = Mod("A", "A");
        var plan = new ModTrial(Root, [a, Mod("B", "B")], _temp.FullName);
        var first = plan.Start(false);
        plan.Prepare(first);
        var path = Path.Combine(a.Path, "manifest.json");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
        Assert.ThrowsException<IOException>(() => plan.Prepare(plan.Advance(first, false)));
        Assert.AreEqual(first, plan.Read());
        Assert.IsTrue(Directory.Exists(ModTrial.Resolve(Root, first.Run, _temp.FullName)));
    }

    [TestMethod]
    public void CancelledCopyLeavesPreviousRoundIntact()
    {
        var plan = new ModTrial(Root, [Mod("A", "a")], _temp.FullName);
        var safe = plan.Start(true);
        plan.Prepare(safe);
        Assert.ThrowsException<OperationCanceledException>(() =>
            plan.Prepare(plan.Start(false), new CancellationToken(true)));
        Assert.AreEqual(safe, plan.Read());
        Assert.IsTrue(Directory.Exists(ModTrial.Resolve(Root, safe.Run, _temp.FullName)));
    }
}
