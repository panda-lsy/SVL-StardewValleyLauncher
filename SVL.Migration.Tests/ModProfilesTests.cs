using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class ModProfilesTests
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("svl-profiles-");
    private string Root => Path.Combine(_dir.FullName, "Mods");
    private ModProfiles Store => new(Root, _dir.FullName);

    [TestCleanup]
    public void Cleanup() => _dir.Delete(true);

    private RescueMod Make(string id, params string[] requires)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Root, id)).FullName;
        File.WriteAllText(Path.Combine(folder, "manifest.json"), System.Text.Json.JsonSerializer.Serialize(new { UniqueID = id }));
        return new RescueMod(folder, id, id, id, "2.0", true, "", "",
            requires.Select(r => new RescueDependency(r, "")).ToArray());
    }

    [TestMethod]
    public void DefaultFollowsInstanceAndIdentityAndIsNotExported()
    {
        var mods = new[] { Make("Music"), Make("Other") };
        var store = Store;
        var first = store.Create("First", mods, ["Music"]);
        var second = store.Create("Second", mods, ["Other"]);
        store.SetDefault(first.Key);
        Assert.AreEqual("Rename", store.Edit(first.Key, "Rename").Name);
        Assert.AreEqual(first.Key, Store.Read().Single(p => p.IsDefault).Key);
        var file = Path.Combine(_dir.FullName, "profile.json");
        store.Export(first.Key, file, mods, false, default);
        Assert.IsFalse(File.ReadAllText(file).Contains("IsDefault"));
        Assert.IsFalse(store.Import(ModProfiles.ReadExchange(file), mods, default).IsDefault);
        store.SetDefault(second.Key);
        Assert.AreEqual(second.Key, Store.Read().Single(p => p.IsDefault).Key);
        store.Edit(second.Key, archive: true);
        Assert.IsFalse(Store.Read().Any(p => p.IsDefault));
        Assert.ThrowsException<IOException>(() => store.SetDefault(second.Key));
        store.Edit(second.Key, archive: false);
        Assert.IsFalse(Store.Read().Any(p => p.IsDefault));
        store.SetDefault(first.Key);
        store.SetDefault(null);
        Assert.IsFalse(Store.Read().Any(p => p.IsDefault));
    }

    [TestMethod]
    public void LaunchScanDoesNotRepairOrRewriteOriginalSources()
    {
        var code = Make("Code");
        var pack = Make("Pack");
        File.WriteAllText(Path.Combine(pack.Path, "manifest.json"),
            """{"Name":"Pack","UniqueID":"Pack","Version":"2.0","ContentPackFor":{"UniqueID":"Code"}}""");
        File.WriteAllText(Path.Combine(code.Path, "manifest.json"),
            """{"Name":"Code","UniqueID":"Code","Version":"2.0","EntryDll":"Code.dll"}""");
        string[] Snapshot() => Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)
            .Select(f => f + File.GetLastWriteTimeUtc(f).Ticks + File.ReadAllText(f)).OrderBy(f => f).ToArray();
        var before = Snapshot();
        var rows = SVL.Avalonia.ViewModels.VersionSettingsPageViewModel.ScanForHomeProfile(Root, default);
        CollectionAssert.AreEquivalent(new[] { "Pack", "Code" }, Store.Select(rows, ["Pack"]).Select(m => m.Id).ToArray());
        Assert.ThrowsException<OperationCanceledException>(() =>
            SVL.Avalonia.ViewModels.VersionSettingsPageViewModel.ScanForHomeProfile(Root, new CancellationToken(true)));
        CollectionAssert.AreEqual(before, Snapshot());
    }

    [TestMethod]
    public void SavedSelectionFollowsRequirementsAndCompanionsOnly()
    {
        var code = Make("Code", "Base");
        var pack = Make("Pack", "CP") with { PackageParentPath = code.Path };
        RescueMod[] mods = [Make("Other", "CP"), Make("CP"), pack, code, Make("Base"), Make("Else")];
        var p = Store.Create("  轻量  ", mods, ["pAck"]);
        CollectionAssert.AreEquivalent(new[] { "Base", "CP", "Code", "Pack" }, p.Ids);
        Assert.AreEqual("轻量", Store.Read().Single().Name);
        Assert.ThrowsException<IOException>(() => Store.Create("轻量", mods, ["code"]));
        Assert.ThrowsException<IOException>(() => Store.Create("missing", mods, ["unknown"]));
        Assert.ThrowsException<IOException>(() => Store.Create("none", mods, []));
        Assert.AreEqual(0, new ModProfiles(Path.Combine(_dir.FullName, "another"), _dir.FullName).Read().Length);
        Assert.AreEqual("重命名", Store.Edit(p.Key, "重命名").Name);
    }

    [TestMethod]
    public void PrivateLaunchKeepsSettingsSeparateAndCannotConsumeTrial()
    {
        var mod = Make("Code");
        var nested = Make(Path.Combine("Code","Nested"));
        var source = Path.Combine(mod.Path, "config.json");
        File.WriteAllText(source, "original");
        RescueMod[] mods = [mod,nested];
        var trial = new ModTrial(Root, mods, _dir.FullName);
        var safe = trial.Start(true);
        trial.Prepare(safe);
        var a = Store.Create("A", mods, ["Code"]);
        var b = Store.Create("B", mods, ["Code"]);
        var first = Store.Prepare(a.Key, mods, default);
        var path = Store.TryResolve(first)!;
        Assert.AreEqual(path, ModTrial.ResolveLaunch(Root, first, out var profile, _dir.FullName));
        Assert.IsTrue(profile);
        var ticketPath = Path.Combine(Directory.GetParent(path)!.Parent!.FullName, "current.json");
        File.WriteAllText(ticketPath, "{");
        Assert.AreEqual(ModTrial.Resolve(Root, safe.Run, _dir.FullName),
            ModTrial.ResolveLaunch(Root, safe.Run, out profile, _dir.FullName));
        Assert.IsFalse(profile);
        Assert.IsFalse(Directory.Exists(Path.Combine(path,"Code","Nested")));
        var config = Path.Combine(path, "Code", "config.json");
        File.WriteAllText(config, "custom");
        var next = Store.Prepare(b.Key, mods, default);
        Assert.IsNull(Store.TryResolve(first));
        Assert.AreEqual("original", File.ReadAllText(Path.Combine(Store.TryResolve(next)!, "Code", "config.json")));
        Assert.AreEqual("original", File.ReadAllText(source));
        Assert.AreEqual(safe, trial.Read());
        trial.Clear();
        var again = Store.Prepare(a.Key, mods, default);
        Assert.AreEqual(path, Store.TryResolve(again));
        Assert.AreEqual("custom", File.ReadAllText(config));
        Store.Edit(a.Key, archive: true);
        Assert.ThrowsException<IOException>(() => Store.Prepare(a.Key, mods, default));
        Assert.ThrowsException<IOException>(() => Store.TryResolve(again));
        Store.Edit(a.Key, archive: false);
        Assert.AreEqual(path, Store.TryResolve(Store.Prepare(a.Key, mods, default)));
    }

    [TestMethod]
    public void ExchangeOnlyIncludesOptedInJsonAndRestoresById()
    {
        var mod = Make("Music", "CP");
        var cp = Make("CP");
        RescueMod[] mods = [cp, mod];
        var original = Path.Combine(mod.Path, "config.json");
        File.WriteAllText(original, "{\"volume\":1}");
        File.WriteAllText(Path.Combine(mod.Path, "secret.json"), "local only");
        var profile = Store.Create("音乐", mods, ["Music"]);
        var root = Store.TryResolve(Store.Prepare(profile.Key, mods, default))!;
        var privateConfig = Path.Combine(root, "Music", "config.json");
        var content = "\uFEFF{ /* user */ \"volume\":0.25, }";
        File.WriteAllText(privateConfig, content);
        var file = Path.Combine(_dir.FullName, "profile.json");
        Store.Export(profile.Key, file, mods, false, default);
        var bare = ModProfiles.ReadExchange(file);
        Assert.IsNull(bare.Configs);
        CollectionAssert.AreEquivalent(new[] { "Music", "CP" }, bare.Mods);
        Store.Export(profile.Key, file, mods, true, default);
        var exported = ModProfiles.ReadExchange(file);
        Assert.AreEqual(1, exported.Configs!.Count);
        CollectionAssert.AreEqual(File.ReadAllBytes(privateConfig), exported.Configs["Music"]);
        var imported = Store.Import(exported, mods, default);
        Assert.AreEqual("音乐 (2)", imported.Name);
        Assert.AreNotEqual(profile.Key, imported.Key);
        var renamed = Make("OtherFolder") with { Id = "Music", Requires = mod.Requires };
        var copy = Store.TryResolve(Store.Prepare(imported.Key, [cp, renamed], default))!;
        CollectionAssert.AreEqual(File.ReadAllBytes(privateConfig), File.ReadAllBytes(Path.Combine(copy,"OtherFolder","config.json")));
        Assert.IsFalse(File.Exists(Path.Combine(renamed.Path, "config.json")));
        Assert.AreEqual("{\"volume\":1}", File.ReadAllText(original));
    }

    [TestMethod]
    public void CleanupPreservesArchivedSettingsAndInvalidatesOnlyTheMatchingTicket()
    {
        var mod = Make("A");
        var original = Path.Combine(mod.Path, "config.json");
        File.WriteAllText(original, "{}");
        var profile = Store.Create("P", [mod], ["A"]);
        var ticket = Store.Prepare(profile.Key, [mod], default);
        var root = Store.TryResolve(ticket)!;
        var config = Path.Combine(root, "A", "config.json");
        File.WriteAllText(config, "{\"custom\":true}");
        var space = Store.Measure(profile.Key, default);
        Assert.AreEqual(1, space.Configs);
        Assert.IsTrue(space.Bytes > space.ConfigBytes);
        Store.Edit(profile.Key, archive: true);
        Store.Clean(profile.Key, [mod], space, default);
        Assert.IsNull(Store.TryResolve(ticket));
        Assert.IsFalse(Directory.Exists(root));
        Assert.AreEqual(0, Store.Measure(profile.Key, default).Files);
        Assert.IsTrue(Store.Read().Single().Archived);
        var file = Path.Combine(_dir.FullName, "archived.json");
        Store.Export(profile.Key, file, [], true, default);
        Assert.AreEqual(1, ModProfiles.ReadExchange(file).Configs!.Count);
        Store.Edit(profile.Key, archive: false);
        Store.Prepare(profile.Key, [mod], default);
        Assert.AreEqual("{\"custom\":true}", File.ReadAllText(config));
        Assert.AreEqual("{}", File.ReadAllText(original));
    }

    [TestMethod]
    public void CanceledOrUncertainCleanupLeavesPrivateAndOriginalFilesIntact()
    {
        var mod = Make("A");
        var profile = Store.Create("A", [mod], ["A"]);
        var run = Store.Prepare(profile.Key, [mod], default);
        var root = Store.TryResolve(run)!;
        var first = Store.Measure(profile.Key, default);
        var config = Path.Combine(root, "A", "config.json");
        File.WriteAllText(config, "broken");
        Assert.ThrowsException<IOException>(() => Store.Clean(profile.Key, [mod], first, default));
        var space = Store.Measure(profile.Key, default);
        Assert.ThrowsException<InvalidDataException>(() => Store.Clean(profile.Key, [mod], space, default));
        Assert.ThrowsException<OperationCanceledException>(() => Store.Clean(profile.Key, [mod], space, new(true)));
        File.WriteAllText(Path.Combine(root, "A", "manifest.json"), "{\"UniqueID\":\"unrelated\"}");
        var changed = Store.Measure(profile.Key, default);
        Assert.ThrowsException<IOException>(() => Store.Clean(profile.Key, [mod], changed, default));
        Assert.AreEqual("broken", File.ReadAllText(config));
        Assert.AreEqual(root, Store.TryResolve(run));
        Assert.IsFalse(File.Exists(Path.Combine(mod.Path, "config.json")));
    }

    [TestMethod]
    public void ConfigOwnershipSurvivesSwappedSourceFoldersAndCleanup()
    {
        var a = Make("A");
        var b = Make("B");
        var p = Store.Create("Music", [a,b], ["A","B"]);
        var root = Store.TryResolve(Store.Prepare(p.Key, [a,b], default))!;
        File.WriteAllText(Path.Combine(root,"A","config.json"), "{\"owner\":\"A\"}");
        File.WriteAllText(Path.Combine(root,"B","config.json"), "{\"owner\":\"B\"}");
        File.WriteAllText(Path.Combine(root,"A","manifest.json"), "{/* old */\"UniqueId\":\"A\",}", System.Text.Encoding.Unicode);
        var tmp = Path.Combine(_dir.FullName, "old");
        Directory.Move(a.Path, tmp);
        Directory.Move(b.Path, a.Path);
        Directory.Move(tmp, b.Path);
        RescueMod[] updated = [a with { Path = b.Path }, b with { Path = a.Path }];
        var file = Path.Combine(_dir.FullName, "exchange.json");
        Store.Export(p.Key, file, updated, true, default);
        var configs = ModProfiles.ReadExchange(file).Configs!;
        Assert.AreEqual("{\"owner\":\"A\"}", System.Text.Encoding.UTF8.GetString(configs["A"]));
        Store.Clean(p.Key, updated, Store.Measure(p.Key, default), default);
        root = Store.TryResolve(Store.Prepare(p.Key, updated, default))!;
        Assert.AreEqual("{\"owner\":\"A\"}", File.ReadAllText(Path.Combine(root,"B","config.json")));
        Assert.AreEqual("{\"owner\":\"B\"}", File.ReadAllText(Path.Combine(root,"A","config.json")));
        Assert.AreEqual(0, Directory.GetFiles(Root, "config.json", SearchOption.AllDirectories).Length);
    }

    [TestMethod]
    public void CanceledSelectionAndBusyCatalogDoNotPublishChanges()
    {
        var mod = Make("A");
        using var cancel = new CancellationTokenSource();
        IEnumerable<string> SelectWhileClosing()
        {
            yield return "A";
            cancel.Cancel();
        }
        Assert.ThrowsException<OperationCanceledException>(() => Store.Create("Late", [mod], SelectWhileClosing(), cancel.Token));
        Assert.AreEqual(0, Store.Read().Length);
        var existing = Store.Create("Keep", [mod], ["A"]);
        var path = Directory.GetFiles(_dir.FullName, "catalog.lock", SearchOption.AllDirectories).Single();
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsException<IOException>(() => Store.Edit(existing.Key, "Lost"));
            Assert.ThrowsException<IOException>(() => Store.Create("Lost", [mod], ["A"]));
            Assert.ThrowsException<IOException>(() => Store.Import(new("SVL.ModProfile",1,"Lost",["A"],null), [mod], default));
        }
        Assert.AreEqual("Keep", Store.Read().Single().Name);
    }

    [TestMethod]
    public void InvalidExchangeNeverPublishesOrOverwrites()
    {
        var mod = Make("A");
        var profile = Store.Create("A", [mod], ["A"]);
        var file = new ModProfileFile("SVL.ModProfile", 1, "Imported", ["A"], null);
        foreach (var invalid in new[] {
            file with { Version = 2 }, file with { Mods = ["A","a"] }, file with { Mods = ["../a"] },
            file with { Configs = new() { ["B"] = "{}"u8.ToArray() } },
            file with { Configs = new() { ["A"] = "[]"u8.ToArray() } },
            file with { Configs = new() { ["A"] = new byte[1024 * 1024 + 1] } }
        })
            Assert.ThrowsException<InvalidDataException>(() => Store.Import(invalid, [mod], default));
        Assert.ThrowsException<IOException>(() => Store.Import(file, [mod with { Enabled = false }], default));
        Assert.ThrowsException<OperationCanceledException>(() => Store.Import(file, [mod], new(true)));
        Assert.AreEqual(1, Store.Read().Length);
        var path = Path.Combine(_dir.FullName, "user.json");
        File.WriteAllText(path, "{}");
        Assert.ThrowsException<IOException>(() => Store.Export(profile.Key, path, [mod], false, default));
        Assert.ThrowsException<IOException>(() => Store.Export(profile.Key, Path.Combine(mod.Path,"config.json"), [mod], false, default));
        Assert.AreEqual("{}", File.ReadAllText(path));
        using (var f = File.OpenWrite(path)) f.SetLength(16 * 1024 * 1024 + 1);
        Assert.ThrowsException<InvalidDataException>(() => ModProfiles.ReadExchange(path));
    }

    [TestMethod]
    public void ChangedDependencyOrCancellationDoesNotPublishPartialCopy()
    {
        var mod = Make("Pack","base");
        var dep = Make("Base");
        var p = Store.Create("A", [mod,dep], ["Pack"]);
        Assert.ThrowsException<IOException>(() => Store.Prepare(p.Key,[mod,dep with { Enabled=false }],default));
        Assert.ThrowsException<IOException>(() => Store.Prepare(p.Key,[mod,dep,dep with {Path=Make("Duplicate").Path}],default));
        using var cts = new CancellationTokenSource();
        Assert.ThrowsException<OperationCanceledException>(() => Store.Prepare(p.Key,[mod,dep],cts.Token,
            (_,_)=>cts.Cancel()));
        var ticket = Store.Prepare(p.Key,[mod,dep],default);
        File.SetLastWriteTimeUtc(Path.Combine(mod.Path,"manifest.json"), DateTime.UtcNow.AddMinutes(8));
        Assert.ThrowsException<IOException>(() => Store.Prepare(p.Key,[mod,dep],default));
        Assert.IsTrue(Directory.Exists(Store.TryResolve(ticket)));
    }
}
