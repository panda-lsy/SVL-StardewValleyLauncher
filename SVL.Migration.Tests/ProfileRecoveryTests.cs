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

    [TestMethod]
    public async Task OnlineRepairUsesOnlyReceiptIdsAndPreservesOriginal()
    {
        var original = Directory.CreateDirectory(Path.Combine(Mods, "Example")).FullName;
        var receipt = Path.Combine(original, "svl-source.json");
        File.WriteAllText(receipt, """{"platform":"Curseforge","projectId":"42","fileId":"57","token":"secret","url":"http://example.invalid/"}""");
        var mod = new RescueMod(original, "Example", "Example", "Example", "1.0", true, "", "", []);
        var row = Store.Create("Local", [mod], [mod.Id]);
        var exchange = Path.Combine(_dir.FullName, "exchange.json");
        Store.Export(row.Key, exchange, [mod], false, default);
        var json = File.ReadAllText(exchange);
        Assert.IsFalse(json.Contains("secret") || json.Contains("http:") || json.Contains(original));
        var imported = Store.Import(ModProfiles.ReadExchange(exchange), [], default, allowPending: true);
        string? scratch = null;
        var zip = Zip("Example");
        await Store.RepairOnlineAsync(imported.Key, [], (target, dest, budget, ct) =>
        {
            Assert.AreEqual("Curseforge", target.Platform);
            Assert.AreEqual(42L, target.Project);
            Assert.AreEqual(57L, target.File);
            Assert.AreEqual("Example", target.Id);
            Store.Edit(imported.Key, "While downloading"); // no network wait holding the catalog lock
            scratch = dest;
            File.Copy(zip, dest);
            return Task.FromResult(dest);
        }, default, caches: []);
        Assert.IsNotNull(scratch);
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(scratch)));
        Assert.IsTrue(File.Exists(receipt));
        Assert.AreEqual(1, Directory.GetFiles(Mods, "*", SearchOption.AllDirectories).Length);
        Assert.IsNotNull(Store.TryResolve(Store.Prepare(imported.Key, [], default)));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ProfileDownloadStopsAtBudgetEvenWithoutLength(bool declareSize)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        async Task Serve()
        {
            // First the Range probe, then a stream with no declared length.
            for (int i = 0; i < (declareSize ? 1 : 2); i++)
            {
                using var client = await listener.AcceptTcpClientAsync(token);
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream);
                while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
                string length = declareSize ? "Content-Length: 9\r\n" : "";
                await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\n{length}Connection: close\r\n\r\n123456789"), token);
            }
        }

        var serving = Serve();
        var service = new HttpDownloadService(new AppUserSettingsStore(Path.Combine(_dir.FullName, "settings")))
            { ProtectPackSpace = true };
        string path = Path.Combine(_dir.FullName, "bounded.zip");
        var error = await Assert.ThrowsExceptionAsync<InvalidDataException>(() =>
            service.DownloadProfileAsync($"http://{listener.LocalEndpoint}/test", path, 8, token));
        await serving;
        StringAssert.Contains(error.Message, "补齐下载总量");
        Assert.IsFalse(File.Exists(path));
        Assert.IsTrue(!File.Exists(path + ".part") || new FileInfo(path + ".part").Length <= 8);
    }

    [TestMethod]
    public void ExactCacheMustContainRequestedMod()
    {
        var broken = Zip("A");
        File.WriteAllText(broken, "unavailable");
        Assert.IsFalse(ModProfiles.ContainsProfileMod(broken, "A", default));
        Assert.IsFalse(ModProfiles.ContainsProfileMod(Zip("Other"), "A", default));
        Assert.IsTrue(ModProfiles.ContainsProfileMod(Zip("a"), "A", default));
    }

    [TestMethod]
    public async Task RejectExcessPackageCountBeforeNetwork()
    {
        var ids = Enumerable.Range(1, 513).Select(i => $"Item{i}").ToArray();
        var pending = Store.Import(new("SVL.ModProfile", 1, "Oversize", ids, null)
        {
            Sources = ids.ToDictionary(id => id, id => new ProfileSource("Curseforge", 1, int.Parse(id[4..])))
        }, [], default, true);
        await Assert.ThrowsExceptionAsync<IOException>(() => Store.RepairOnlineAsync(pending.Key, [],
            (_, _, _, _) => throw new AssertFailedException("Unexpected download."), default, caches: []));
    }

    [TestMethod]
    public void CacheMissAndAmbiguityHaveDifferentActions()
    {
        var row = Pending("A", "Mod.A");
        var miss = Assert.ThrowsException<IOException>(() => Store.Repair(row.Key, [], default, caches: []));
        StringAssert.Contains(miss.Message, "缓存缺失");
        var duplicates = Assert.ThrowsException<IOException>(() =>
            Store.Repair(row.Key, [], default, caches: [Zip("Mod.A"), Zip("Mod.A")]));
        StringAssert.Contains(duplicates.Message, "多个版本");
        Assert.IsFalse(duplicates.Message.Contains("缺失"));
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task ExactReceiptOverridesUnverifiedCacheMatches(int copies)
    {
        var row = Store.Import(new("SVL.ModProfile", 1, "Pin", ["A"], null)
            { Sources = new() { ["A"] = new("Curseforge", 5, 17) } }, [], default, true);
        var cache = Enumerable.Range(0, copies).Select(_ => Zip("A")).ToArray();
        int calls = 0;
        await Store.RepairOnlineAsync(row.Key, [], (target, dest, budget, ct) =>
        {
            calls++;
            Assert.AreEqual(5L, target.Project);
            Assert.AreEqual(17L, target.File);
            return Task.FromResult(Zip("A"));
        }, default, caches: cache);
        Assert.AreEqual(1, calls);
        Assert.AreEqual(0, Directory.GetFileSystemEntries(Mods).Length);
    }

    [TestMethod]
    public async Task WrongDownloadAndCancellationLeaveNoPartialInstall()
    {
        var row = Store.Import(new("SVL.ModProfile", 1, "Target", ["A", "B"], null)
        {
            Sources = new() { ["A"] = new("NexusMods", 1, 2), ["B"] = new("Curseforge", 3, 4) }
        }, [], default, true);
        using var cts = new CancellationTokenSource();
        int count = 0;
        await Assert.ThrowsExceptionAsync<InvalidDataException>(async () => await Store.RepairOnlineAsync(row.Key, [],
            (target, dest, budget, ct) => { count++; return Task.FromResult(Zip("Other")); }, default, caches: [Zip("A")]));
        Assert.AreEqual(2, count); // Neither release can be selected by UniqueID alone.
        Assert.AreEqual(0, Directory.GetFiles(_dir.FullName, "manifest.json", SearchOption.AllDirectories).Length);
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(async () => await Store.RepairOnlineAsync(row.Key, [],
            (target, dest, budget, ct) => { cts.Cancel(); return Task.FromResult(Zip(target.Id)); }, cts.Token, caches: []));
        Assert.AreEqual(0, Directory.GetFileSystemEntries(Mods).Length);
        Assert.AreEqual(0, Directory.GetFiles(_dir.FullName, "manifest.json", SearchOption.AllDirectories).Length);
    }

    [TestMethod]
    public async Task SharedOnlineArchiveIsFetchedOnlyOnce()
    {
        var source = new ProfileSource("Curseforge", 1, 2);
        var row = Store.Import(new("SVL.ModProfile", 1, "Target", ["A", "B"], null)
            { Sources = new() { ["A"] = source, ["B"] = source } }, [], default, true);
        string bundle = Zip("A");
        using (var zip = ZipFile.Open(bundle, ZipArchiveMode.Update))
        {
            using var text = new StreamWriter(zip.CreateEntry("Sub/manifest.json").Open());
            text.Write("""{"Name":"B","Author":"Test","Description":"Test","UniqueID":"B","Version":"1.0","ContentPackFor":{"UniqueID":"A"}}""");
        }
        int downloads = 0;
        await Store.RepairOnlineAsync(row.Key, [], (target, dest, budget, ct) =>
            { downloads++; return Task.FromResult(bundle); }, default, caches: []);
        Assert.AreEqual(1, downloads);
        Assert.AreEqual(2, Directory.GetFiles(_dir.FullName, "manifest.json", SearchOption.AllDirectories).Length);
    }

    [TestMethod]
    public void RejectInvalidOrUnrelatedSourceBeforeImport()
    {
        foreach (var source in new ProfileSource[] { new("file", 1, 2), new("Curseforge", 898372, 1),
            new("NexusMods", 2400, 1), new("Curseforge", 1, 0) })
        {
            Assert.ThrowsException<InvalidDataException>(() => Store.Import(
                new("SVL.ModProfile", 1, "A", ["A"], null) { Sources = new() { ["A"] = source } }, [], default, true));
        }
        Assert.ThrowsException<InvalidDataException>(() => Store.Import(
            new("SVL.ModProfile", 1, "A", ["A"], null) { Sources = new() { ["B"] = new("NexusMods", 1, 2) } }, [], default, true));
        Assert.AreEqual(0, Store.Read().Length);
    }
    [TestMethod]
    public void MobileImportSkipsOnlyAbsentBundledUtilities()
    {
        var file = new ModProfileFile("SVL.ModProfile", 1, "Desktop",
            ["SMAPI.ConsoleCommands", "SMAPI.SaveBackup", "Sample.SaveBackup"], new() { ["smapi.savebackup"] = "{}"u8.ToArray() });
        var disabled = new RescueMod(Mods, "", "", "SMAPI.ConsoleCommands", "1.0", false, "", "", []);
        var adapted = ModProfiles.ForMobileHost(file, [disabled]);
        CollectionAssert.AreEqual(new[] { "SMAPI.ConsoleCommands", "Sample.SaveBackup" }, adapted.Mods);
        Assert.AreEqual(0, adapted.Configs!.Count);
        Assert.AreEqual(3, file.Mods.Length);
        Assert.AreEqual(1, file.Configs!.Count);
    }
}
