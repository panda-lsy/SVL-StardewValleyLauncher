using System.IO.Compression;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class PackPreviewTests
{
    private readonly DirectoryInfo _lab = Directory.CreateTempSubdirectory("svl-pack-preview-");
    private string Root => _lab.CreateSubdirectory("Mods").FullName;
    [TestCleanup] public void End() => _lab.Delete(true);

    private RescueMod Local(string id, long project, long file, bool enabled = true)
    {
        var path = _lab.CreateSubdirectory("Mods/" + id).FullName;
        File.WriteAllText(Path.Combine(path,"svl-source.json"), $$"""{"platform":"CurseForge","projectId":"{{project}}","fileId":{{file}}}""");
        File.WriteAllText(Path.Combine(path,"config.json"), "keep");
        return new(path, id, "", id, "1.0", enabled, "", "", []);
    }

    private string Package(params (string name, string text)[] files)
    {
        var path = Path.Combine(_lab.FullName, Guid.NewGuid() + ".zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name,text) in files)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(text);
        }
        return path;
    }

    [TestMethod]
    public void CurseForgeSeparatesFileIdsOptionalDisabledAndUnlistedMods()
    {
        var pack = Package(("Wrap/manifest.json","""
            {"files":[{"projectID":1,"fileID":"22"},{"projectID":2,"fileID":33},{"projectID":3,"fileID":40},
                      {"projectID":4,"fileID":41},{"projectID":5,"fileID":51,"required":false},{"projectID":898372,"fileID":5}]}
            """), ("Wrap/overrides/Mods/X/manifest.json", "{}"));
        var local = new[] { Local("A",1,22), Local("B",2,30), Local("C",3,40,false), Local("E",5,51) };
        var result = ModpackInstallService.PreviewIncrement(pack, Root, local, default);
        CollectionAssert.AreEqual(new[] { PackDelta.SameFile, PackDelta.Replace, PackDelta.Review, PackDelta.Add },
            result.Rows.Select(r => r.Kind).ToArray());
        Assert.AreEqual(2,result.Skipped);
        Assert.AreEqual(1,result.Unlisted);
        Assert.IsTrue(local.All(m => File.ReadAllText(Path.Combine(m.Path,"config.json")) == "keep"));
        Assert.IsNull(ModInstallTransaction.Peek(Root));
    }

    [TestMethod]
    public void SvlIdDisagreementAndMissingCredentialsNeverDeclareSame()
    {
        var pack = Package(("modpack.json","""
            {"mods":[{"uniqueID":"Other","platform":"CurseForge","projectId":1,"fileId":22},
                     {"uniqueID":"B","version":"1.0"},{"name":"Unidentified"},{"uniqueID":"D","enabled":false}]}
            """));
        var result = ModpackInstallService.PreviewIncrement(pack, Root,[Local("A",1,22),Local("B",2,33)],default);
        Assert.AreEqual(3,result.Rows.Length);
        Assert.IsTrue(result.Rows.All(r => r.Kind == PackDelta.Review));
        Assert.AreEqual(1,result.Skipped);
    }

    [TestMethod]
    public void SvlSupportsNestedSourcesAndDoesNotAssumeVersionOrder()
    {
        var pack = Package(("pack/sources.json","""
            [{"uniqueId":"A","source":{"platform":"CurseForge","projectId":1,"fileId":22}},
             {"uniqueId":"B","platform":"CurseForge","projectId":2,"fileId":10}]
            """));
        var result = ModpackInstallService.PreviewIncrement(pack,Root,[Local("A",1,22),Local("B",2,40)],default);
        Assert.AreEqual(PackDelta.SameFile,result.Rows[0].Kind);
        Assert.AreEqual(PackDelta.Replace,result.Rows[1].Kind);
        StringAssert.Contains(result.Details,"40 → 10");
    }

    [TestMethod]
    public void CancelsAndRejectsAmbiguousRootsOrPlainModZip()
    {
        var pack = Package(("A/manifest.json","{}"),("B/manifest.json","{}"));
        Assert.ThrowsException<OperationCanceledException>(() => ModpackInstallService.PreviewIncrement(pack,Root,[],new CancellationToken(true)));
        Assert.ThrowsException<InvalidDataException>(() => ModpackInstallService.PreviewIncrement(pack,Root,[],default));
        var plain = Package(("A/manifest.json","""{"UniqueID":"Test.Example"}"""));
        Assert.ThrowsException<InvalidDataException>(() => ModpackInstallService.PreviewIncrement(plain,Root,[],default));
    }

    [TestMethod]
    public void IncompleteSourceAndDuplicateRecordsDoNotCreateAddOrUpdateCandidates()
    {
        var pack = Package(("sources.json","""
            [{"uniqueId":"A","platform":"CurseForge","projectId":1},
             {"uniqueId":"NoSource"},
             {"uniqueId":"B","platform":"CurseForge","projectId":2,"fileId":20},
             {"uniqueId":"b","platform":"CurseForge","projectId":2,"fileId":21},
             {"platform":"CurseForge","projectId":3,"fileId":32}]
            """));
        var local = new[] { Local("B",2,20), Local("C",3,30), Local("D",3,30), Local("E",4,40) };
        var result = ModpackInstallService.PreviewIncrement(pack,Root,local,default);
        Assert.AreEqual(5, result.Rows.Length);
        Assert.IsTrue(result.Rows.All(r => r.Kind == PackDelta.Review));
        Assert.AreEqual(1, result.Unlisted);
    }

    private RescueMod Existing(string id,long project,long file)
    {
        var local = Local(id,project,file);
        File.WriteAllText(Path.Combine(local.Path,"manifest.json"),$$"""{"Name":"Test","UniqueID":"{{id}}","Version":"1.0"}""");
        File.WriteAllText(Path.Combine(local.Path,"old.txt"),"old");
        return local;
    }

    private string Payload(string id) => Package(
        ("Example/manifest.json",$$"""{"Name":"Example","UniqueID":"{{id}}","Version":"2.0","EntryDll":"test.dll"}"""),
        ("Example/test.dll","synthetic"),("Example/config.json","defaults"),("Example/new.txt","new"));

    private PackPreview Plan(params RescueMod[] locals) => ModpackInstallService.PreviewIncrement(
        Package(("manifest.json","""
        {"files":[{"projectID":1,"fileID":11},{"projectID":2,"fileID":21},{"projectID":3,"fileID":30}]}
        """)),Root,locals,default);

    [TestMethod]
    public async Task OnlyFetchChangesThenInstallTogetherPreserveConfigAndRollback()
    {
        var old = Existing("Existing",1,10);
        var same = Existing("Same",3,30);
        var extra = Existing("Extra",4,40);
        var plan = Plan(old,same,extra);
        var downloads = new List<long>();
        using (var ready = await ModpackInstallService.PrepareIncrementAsync(Root,plan,(target,path,_) =>
        {
            downloads.Add(target.File);
            File.Copy(Payload(target.Project == 1 ? "Existing" : "NewOne"),path);
            return Task.FromResult(path);
        },null,default))
        {
            CollectionAssert.AreEqual(new long[]{11,21},downloads);
            Assert.IsTrue(File.Exists(Path.Combine(old.Path,"old.txt")));
            Assert.IsNull(ModInstallTransaction.Peek(Root));
            Assert.AreEqual(2,ready.Changes.Count);
            ready.Apply();
        }
        var added = Path.Combine(Root,"mod-Curseforge-2");
        Assert.IsTrue(File.Exists(Path.Combine(added,"new.txt")));
        Assert.AreEqual("defaults",File.ReadAllText(Path.Combine(added,"config.json")));
        Assert.IsFalse(File.Exists(Path.Combine(old.Path,"old.txt")));
        Assert.AreEqual("keep",File.ReadAllText(Path.Combine(old.Path,"config.json")));
        Assert.IsTrue(File.Exists(Path.Combine(extra.Path,"old.txt")));
        Assert.IsTrue(File.Exists(Path.Combine(same.Path,"old.txt")));
        Assert.AreEqual(0,Plan(old, same, extra, old with {Path=added, Id="NewOne"}).Targets.Length);
        var last = ModInstallTransaction.Peek(Root)!;
        Assert.AreEqual(2,last.Changes.Length);
        ModInstallTransaction.Rollback(Root,last);
        Assert.IsFalse(Directory.Exists(added));
        Assert.IsTrue(File.Exists(Path.Combine(old.Path,"old.txt")));
        Assert.AreEqual(2,Plan(old,same,extra).Targets.Length);
    }

    [TestMethod]
    public async Task LateFailureOrCancellationLeavesNoPartialInstallation()
    {
        var old = Existing("A",1,10);
        var plan = Plan(old);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsExceptionAsync<IOException>(() => ModpackInstallService.PrepareIncrementAsync(Root,plan,
            (target,_,_) => target.Project == 1 ? Task.FromResult(Payload("A")) : throw new IOException("offline"),null,default));
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => ModpackInstallService.PrepareIncrementAsync(Root,plan,
            (target,_,_) => { if (target.Project == 2) stop.Cancel(); return Task.FromResult(Payload("A")); },null,stop.Token));
        Assert.IsNull(ModInstallTransaction.Peek(Root));
        Assert.AreEqual(1,Directory.GetDirectories(Root).Length);
        Assert.IsTrue(File.Exists(Path.Combine(old.Path,"old.txt")));
    }

    [TestMethod]
    public async Task WrongIdMultiModAndTraversalArchivesFailBeforeSwitch()
    {
        var old = Existing("A",1,10);
        var plan = Plan(old);
        foreach (string bad in new[] { Payload("Wrong"),
            Package(("X/manifest.json","{}"),("Y/manifest.json","{}")),
            Package(("X/manifest.json","{}"),("X/../file.txt","oops")),
            Package(("Other.exe","unsafe"), ("X/manifest.json","""{"Name":"A","UniqueID":"A","Version":"2"}""")) })
        {
            await Assert.ThrowsExceptionAsync<InvalidDataException>(() =>
                ModpackInstallService.PrepareIncrementAsync(Root,plan,(_,_,_) => Task.FromResult(bad),null,default));
        }
        Assert.IsNull(ModInstallTransaction.Peek(Root));
        Assert.IsTrue(File.Exists(Path.Combine(old.Path,"old.txt")));
    }

    [TestMethod]
    public async Task DeclineOrLocalEditAfterPreparingCannotReplaceOriginal()
    {
        var old = Existing("A",1,10);
        var plan = Plan(old,Existing("Same",3,30));
        Task<ModpackInstallService.PreparedPack> Prepare() => ModpackInstallService.PrepareIncrementAsync(
            Root,plan,(item,_,_) => Task.FromResult(Payload(item.Project == 1 ? "A":"NewMod")),null,default);
        (await Prepare()).Dispose();
        Assert.IsNull(ModInstallTransaction.Peek(Root));
        using (var prepared = await Prepare())
        {
            File.WriteAllText(Path.Combine(old.Path,"config.json"),"edited");
            Assert.ThrowsException<IOException>(() => prepared.Apply());
        }
        using (var prepared = await Prepare())
        {
            Existing("NewMod",4,40);
            Assert.ThrowsException<IOException>(() => prepared.Apply());
        }
        Assert.AreEqual("edited",File.ReadAllText(Path.Combine(old.Path,"config.json")));
        Assert.IsNull(ModInstallTransaction.Peek(Root));
    }

    [TestMethod]
    public async Task TextureIndexesAreNotModsButNestedSmapiManifestsStillBlockReplacement()
    {
        var old = Existing("Test.A",1,10);
        var sub = Directory.CreateDirectory(Path.Combine(old.Path,"assets","ui"));
        var index = Path.Combine(sub.FullName,"manifest.json");
        const string texture = """{"Format":"Sprites/2","Texture":"atlas.png","IconSize":32}""";
        const string child = """{"Texture":"atlas.png","UniqueID":"Test.Child","Name":"Child"}""";
        File.WriteAllText(index,texture);
        var plan = Plan(old,Existing("B",2,21),Existing("C",3,30));
        Task<ModpackInstallService.PreparedPack> Stage(string nested) => ModpackInstallService.PrepareIncrementAsync(
            Root,plan,(_,_,_) => Task.FromResult(Package(
                ("X/manifest.json","""{"UniqueID":"Test.A","Name":"A","Version":"2","EntryDll":"test.dll"}"""),
                ("X/test.dll","synthetic"),("X/assets/ui/manifest.json",nested))),null,default);
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => Stage(child));
        using (var prepared = await Stage(texture))
        {
            File.WriteAllText(index,child);
            Assert.ThrowsException<IOException>(() => prepared.Apply());
        }
        Assert.IsNull(ModInstallTransaction.Peek(Root));
        Assert.AreEqual(child,File.ReadAllText(index));
    }

    private string Composite(string rootId = "Base.Mod", string childId = "Base.CP") =>
        Package(("Wrapped/README.txt","documentation"),("Wrapped/Core/manifest.json",$$"""{"UniqueID":"{{rootId}}","Name":"Base","Version":"2","EntryDll":"base.dll"}"""),
            ("Wrapped/Core/base.dll","synthetic"),("Wrapped/Core/config.json","defaults"),("Wrapped/Core/assets/text.json","new"),
            ("Wrapped/Pack/manifest.json",$$"""{"UniqueID":"{{childId}}","Name":"Child","Version":"2","ContentPackFor":{"UniqueID":"CP"} }"""),
            ("Wrapped/Pack/content.json","{}"),("Wrapped/Pack/deep/config.json","pack defaults"));

    [TestMethod]
    public async Task CompositeUpdateKeepsBothConfigsAndLocalOverridesWithOneRollback()
    {
        var old = Existing("Base.Mod",1,10);
        var child = Existing("Base.CP",1,10);
        File.WriteAllText(Path.Combine(child.Path,"manifest.json"),
            """{"Name":"Child","UniqueID":"Base.CP","Version":"1","ContentPackFor":{"UniqueID":"CP"} }""");
        var local=Directory.CreateDirectory(Path.Combine(old.Path,"assets"));
        File.WriteAllText(Path.Combine(local.FullName,"text.json"),"custom");
        var sub=Directory.CreateDirectory(Path.Combine(child.Path,"deep"));
        File.WriteAllText(Path.Combine(sub.FullName,"config.json"),"original");
        ModpackInstallService.WriteSourceCredentialForInstalledMod(Root,["Base.Mod","Base.CP"],"Curseforge",1,10);
        var pack=Package(("Wrap/manifest.json","""{"overrides":"custom","files":[{"projectID":1,"fileID":11}]}"""),
            ("Wrap/custom/Mods/Core/assets/text.json","override"),("Wrap/custom/Saves/never","skip"));
        PackPreview PlanGroup() => ModpackInstallService.PreviewIncrement(pack,Root,[old,child],default);
        var plan=PlanGroup();
        Assert.AreEqual(2,plan.ProtectedCount);
        Assert.AreEqual(1,plan.Targets.Single().Children.Length);
        int downloads=0;
        using(var ready=await ModpackInstallService.PrepareIncrementAsync(Root,plan,(_,_,_) =>
            {downloads++; return Task.FromResult(Composite());},null,default))
        {
            Assert.AreEqual(2,ready.Changes.Count);
            ready.Apply();
        }
        Assert.AreEqual(1,downloads);
        Assert.AreEqual("original",File.ReadAllText(Path.Combine(sub.FullName,"config.json")));
        Assert.AreEqual("keep",File.ReadAllText(Path.Combine(old.Path,"config.json")));
        Assert.AreEqual("custom",File.ReadAllText(Path.Combine(local.FullName,"text.json")));
        Assert.IsFalse(Directory.Exists(Path.Combine(_lab.FullName,"Saves")));
        Assert.AreEqual(PackDelta.SameFile,PlanGroup().Rows.Single().Kind);
        var receipt=ModInstallTransaction.Peek(Root)!;
        Assert.AreEqual(2,receipt.Changes.Length);
        ModInstallTransaction.Rollback(Root,receipt);
        Assert.IsTrue(File.Exists(Path.Combine(child.Path,"old.txt")));
        Assert.AreEqual(PackDelta.Replace,PlanGroup().Rows.Single().Kind);
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => ModpackInstallService.PrepareIncrementAsync(Root,
            PlanGroup(),(_,_,_) => Task.FromResult(Payload("Base.Mod")),null,default));
        Assert.IsNull(ModInstallTransaction.Peek(Root));
        Assert.AreEqual(PackDelta.Review,ModpackInstallService.PreviewIncrement(pack,Root,
            [old,child with { Enabled=false }],default).Rows.Single().Kind);
    }

    [TestMethod]
    public async Task LowSpaceStopsBeforeDownloadAndBeforeFinalSwitch()
    {
        var old=Existing("Base.Mod",1,10);
        var plan=Plan(old,Existing("B",2,21),Existing("C",3,30));
        int calls=0;
        long free=4096;
        Task<ModpackInstallService.PreparedPack> Stage() =>
            ModpackInstallService.PrepareIncrementAsync(Root,plan,(_,_,_) =>
            {calls++;return Task.FromResult(Payload(old.Id));},null,default,_ => free);
        await Assert.ThrowsExceptionAsync<IOException>(()=>Stage());
        Assert.AreEqual(0,calls);
        free=1L<<30;
        using (var ready=await Stage())
        {
            free=1;
            Assert.ThrowsException<IOException>(()=>ready.Apply());
        }
        Assert.IsNull(ModInstallTransaction.Peek(Root));
        Assert.IsTrue(File.Exists(Path.Combine(old.Path,"old.txt")));
    }

    [TestMethod]
    public async Task DuplicateIdsAndUnrelatedComponentsCannotReplaceLocalMods()
    {
        var old=Existing("Base.Mod",1,10);
        var plan=Plan(old,Existing("Unrelated",2,21),Existing("C",3,30));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => ModpackInstallService.PrepareIncrementAsync(Root,
            plan,(_,_,_) => Task.FromResult(Composite(childId:"Base.Mod")),null,default));
        await Assert.ThrowsExceptionAsync<IOException>(() => ModpackInstallService.PrepareIncrementAsync(Root,
            plan,(_,_,_) => Task.FromResult(Composite(childId:"Unrelated")),null,default));
        Assert.IsNull(ModInstallTransaction.Peek(Root));
        Assert.IsTrue(File.Exists(Path.Combine(old.Path,"old.txt")));
    }

    [TestMethod]
    public async Task ChangedFamilyMustStopBeforeDownload()
    {
        var old = Existing("Base.Mod", 1, 10);
        var plan = Plan(old, Existing("B", 2, 21), Existing("C", 3, 30));
        File.WriteAllText(Path.Combine(old.Path, "svl-source.json"),
            """{"platform":"CurseForge","projectId":1,"fileId":10,"source":null,"childMods":[{"id":"Other"}]}""");
        await Assert.ThrowsExceptionAsync<IOException>(() => ModpackInstallService.PrepareIncrementAsync(
            Root, plan, (_, _, _) => throw new AssertFailedException("downloaded"), null, default));
        Assert.IsNull(ModInstallTransaction.Peek(Root));
        Assert.AreEqual("keep", File.ReadAllText(Path.Combine(old.Path, "config.json")));
    }

    [TestMethod]
    public async Task CompositeCannotDisguiseASecondProgramAsContent()
    {
        var old = Existing("Base.Mod", 1, 10);
        var plan = Plan(old, Existing("B", 2, 21), Existing("C", 3, 30));
        var package = Package(("Base/manifest.json","""{"UniqueID":"Base.Mod","Version":"2","EntryDll":"test.dll"}"""),
            ("Extra/manifest.json","""{"UniqueID":"Other","Version":"2","EntryDll":"other.dll","ContentPackFor":{"UniqueID":"CP"}}"""));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => ModpackInstallService.PrepareIncrementAsync(
            Root, plan, (_, _, _) => Task.FromResult(package), null, default));
        Assert.IsNull(ModInstallTransaction.Peek(Root));
    }

    [TestMethod]
    public void OverridesRootedAtModsAreProtectedAndNestedRelationsAreChecked()
    {
        var old = Existing("Base.Mod", 1, 10);
        var pack = Package(("manifest.json","""{"overrides":"Mods","files":[{"projectID":1,"fileID":11}]}"""),
            ("Mods/Base.Mod/assets/example.json","danger"));
        File.WriteAllText(Path.Combine(old.Path, "svl-source.json"),
            """{"source":{"platform":"CurseForge","projectId":1,"fileId":10,"childMods":[{"id":"Missing"}]}}""");
        var plan = ModpackInstallService.PreviewIncrement(pack, Root, [old], default);
        Assert.AreEqual(PackDelta.Review, plan.Rows.Single().Kind);
        Assert.IsTrue(plan.Overlays.Contains("Base.Mod/assets/example.json"));
    }
}
