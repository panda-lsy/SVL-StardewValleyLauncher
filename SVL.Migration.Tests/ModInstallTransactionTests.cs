using System.IO.Compression;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Services;
using SVL.Core.Platform.Abstractions;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class ModInstallTransactionTests
{
    private sealed class Locator : IGameInstallPathLocator
    {
        public string TryLocateSteamStardewPath() => null;
        public string TryLocateGogStardewPath() => null;
    }

    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("svl-mod-tx-");
    private string Root => _temp.CreateSubdirectory("Mods").FullName;
    private string Live(string mod) => Path.Combine(Root, mod);
    private static void Add(string directory, string content)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "config.json"), content);
    }
    private string Read(string mod) => File.ReadAllText(Path.Combine(Live(mod), "config.json"));
    private DownloadInstallService Installer => new(new Locator()) { CurrentModsPathResolver = () => Root };
    [TestCleanup] public void Cleanup() => _temp.Delete(true);

    private string Zip(params (string name, string text)[] files)
    {
        var path = Path.Combine(_temp.FullName, Guid.NewGuid() + ".zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, text) in files)
        {
            using var stream = new StreamWriter(archive.CreateEntry(name).Open());
            stream.Write(text);
        }
        return path;
    }

    private const string Manifest = """{"Name":"Example","UniqueID":"demo.example","Version":"2.0"}""";

    [TestMethod]
    public async Task UpdateWithRenamedBundlePreservesSourceUntilCommitAndCanBeUndone()
    {
        Add(Live("Old"), "original");
        var service = Installer;
        Assert.IsTrue(service.TryBackupExistingModDirectory(Root, Live("Old"), ["A","B"], "Example.zip",
            out var backup, snapshotOnly: true));
        Assert.IsTrue(File.Exists(Path.Combine(backup, ".svl-update-chain.json")));
        Assert.AreEqual("original", Read("Old"));
        Assert.AreEqual(1, Directory.GetFiles(Live("Old")).Length);
        var zip = Zip(("A/manifest.json",Manifest), ("A/config.json","new"),
            ("B/manifest.json",Manifest.Replace("Example","Second").Replace("example","second")));
        var result = await service.InstallAsync(zip, "Example", sourcePlatform: "NexusMods", sourceProjectId: 101,
            sourceFileId: 202, confirmedReplacements: [Live("Old")], confirmedModsPath: Root);
        Assert.IsTrue(result.IsSuccess, result.Message);
        Assert.AreEqual("new", Read("A"));
        Assert.IsTrue(File.Exists(Path.Combine(Live("A"), "svl-source.json")));
        Assert.IsFalse(Directory.Exists(Live("Old")));
        var receipt = ModInstallTransaction.Peek(Root)!;
        Assert.AreEqual(3, receipt.Changes.Length);
        ModInstallTransaction.Rollback(Root, receipt);
        Assert.AreEqual("original", Read("Old"));
        Assert.AreEqual(1, Directory.GetFileSystemEntries(Root).Length);
        Assert.IsNull(ModInstallTransaction.Peek(Root));
    }

    [TestMethod]
    public async Task InvalidUpdateOrSwitchedInstanceDoesNotRetirePreviousMod()
    {
        Add(Live("Old"), "before");
        var invalid = Zip(("README.txt", "broken"));
        var result = await Installer.InstallAsync(invalid, "Broken", confirmedReplacements: [Live("Old")]);
        Assert.IsFalse(result.IsSuccess);
        var zip = Zip(("A/manifest.json", Manifest));
        result = await Installer.InstallAsync(zip, "A", confirmedReplacements: [Live("Old")],
            confirmedModsPath: _temp.FullName);
        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual("before", Read("Old"));
        Assert.IsNull(ModInstallTransaction.Peek(Root));
    }

    [TestMethod]
    public void CancelAfterFirstRenameRestoresBothExistingAndNewDirectories()
    {
        Add(Live("A"), "before");
        Add(Live("B"), "also before");
        using var cts = new CancellationTokenSource();
        using (var tx = new ModInstallTransaction(Root, cts.Token))
        {
            Add(tx.Create("A"), "after");
            Add(tx.Create("C"), "added");
            tx.Retire(Live("B"));
            Assert.ThrowsException<OperationCanceledException>(() => tx.Commit(i =>
            {
                if (i == 2) cts.Cancel();
            }));
        }
        Assert.AreEqual("before", Read("A"));
        Assert.AreEqual("also before", Read("B"));
        Assert.IsFalse(Directory.Exists(Live("C")));
        Assert.IsNull(ModInstallTransaction.Peek(Root));
    }

    [TestMethod]
    public void NewerInstallOrEditedConfigStopsEntireRollback()
    {
        Add(Live("A"), "before");
        using (var tx = new ModInstallTransaction(Root))
        {
            Add(tx.Create("A"), "after");
            Add(tx.Create("B"), "new");
            tx.Commit();
        }
        var first = ModInstallTransaction.Peek(Root)!;
        using (var tx = new ModInstallTransaction(Root))
        {
            Add(tx.Create("C"), "newer");
            tx.Commit();
        }
        Assert.ThrowsException<IOException>(() => ModInstallTransaction.Rollback(Root, first));
        ModInstallTransaction.Rollback(Root, ModInstallTransaction.Peek(Root)!);
        Add(Live("A"), "manual");
        Assert.ThrowsException<IOException>(() => ModInstallTransaction.Rollback(Root, first));
        Assert.AreEqual("manual", Read("A"));
        Assert.AreEqual("new", Read("B"));
        Add(Live("A"), "after");
        ModInstallTransaction.Rollback(Root, first);
        Assert.AreEqual("before", Read("A"));
        Assert.IsFalse(Directory.Exists(Live("B")));
    }

    [TestMethod]
    public void InterruptedRenameBetweenOldAndNewIsRecoverableAfterRestart()
    {
        Add(Live("A"), "before");
        using (var tx = new ModInstallTransaction(Root))
        {
            Add(tx.Create("A"), "after");
            Add(tx.Create("B"), "second");
            tx.Commit();
        }
        var pending = ModInstallTransaction.Peek(Root)! with { Pending = true };
        var dir = Path.Combine(_temp.FullName, ".Mods.svl-installs", pending.Key);
        File.WriteAllText(Path.Combine(dir, "journal.json"),JsonSerializer.Serialize(pending));
        Directory.Move(Live("B"), Path.Combine(dir, "new", "B"));
        Directory.Move(Live("A"), Path.Combine(dir, "new", "A"));
        Assert.ThrowsException<IOException>(() => new ModInstallTransaction(Root));
        ModInstallTransaction.Rollback(Root, ModInstallTransaction.Peek(Root)!);
        Assert.AreEqual("before", Read("A"));
        Assert.IsFalse(Directory.Exists(Live("B")));
        Assert.IsNull(ModInstallTransaction.Peek(Root));
    }

    [TestMethod]
    public void RejectsAmbiguousTargetsAndUntrustedJournalPaths()
    {
        using (var tx = new ModInstallTransaction(Root))
        {
            Assert.ThrowsException<InvalidDataException>(() => tx.Create("../outside"));
            Assert.ThrowsException<InvalidDataException>(() => tx.Create(@"..\outside"));
            Assert.ThrowsException<InvalidDataException>(() => tx.Create("_staging"));
            Assert.ThrowsException<IOException>(() => tx.Retire(_temp.FullName));
            Add(tx.Create("A"), "installed");
            Assert.ThrowsException<IOException>(() => tx.Create("a"));
            Assert.ThrowsException<IOException>(() => new ModInstallTransaction(Root));
            tx.Commit();
        }
        var first = ModInstallTransaction.Peek(Root)!;
        var dir = Path.Combine(_temp.FullName, ".Mods.svl-installs", first.Key);
        first.Changes[0] = first.Changes[0] with { Name = "../outside" };
        File.WriteAllText(Path.Combine(dir, "journal.json"),JsonSerializer.Serialize(first));
        Assert.ThrowsException<InvalidDataException>(() => ModInstallTransaction.Peek(Root));
        Assert.AreEqual("installed", Read("A"));
    }

    [TestMethod]
    public void StagingAndAbortingFolderBatchCannotChangeLiveConfig()
    {
        Add(Live("A"), "before");
        var package = _temp.CreateSubdirectory("package/A").FullName;
        File.WriteAllText(Path.Combine(package,"manifest.json"), Manifest);
        Add(package,"after");
        using (var tx = new ModInstallTransaction(Root))
        {
            Assert.IsTrue(ModpackInstallService.InstallBundledModDirectory(package, Root, "A", out _, out _, tx));
            Assert.AreEqual("before", Read("A"));
            Assert.IsFalse(ModpackInstallService.StageArchive(Zip(("bad.txt","x")),Root,"bad",tx,out _,out _));
        }
        Assert.AreEqual("before", Read("A"));
        Assert.IsNull(ModInstallTransaction.Peek(Root));
    }

    [TestMethod]
    public async Task LateOverwriteRequiresNewConfirmation()
    {
        Add(Live("A"), "created by another installer");
        File.WriteAllText(Path.Combine(Live("A"), "manifest.json"), Manifest);
        var update = Zip(("A/manifest.json", Manifest), ("A/config.json", "new"));
        var result = await Installer.InstallAsync(update, "A", confirmedReplacements: []);
        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual("created by another installer", Read("A"));
        Assert.IsNull(ModInstallTransaction.Peek(Root));
        var cancelled = await Installer.InstallAsync(update, "A", new CancellationToken(true));
        Assert.IsTrue(cancelled.IsCancelled);
        Assert.AreEqual("created by another installer", Read("A"));
    }

    [TestMethod]
    public async Task TranslationPreviewDoesNotWriteAndRollbackRestoresBase()
    {
        Add(Live("Example"), "preserve");
        File.WriteAllText(Path.Combine(Live("Example"), "manifest.json"), Manifest);
        var patch = Zip(("Example/i18n/zh.json", "{}"));
        var zh = Path.Combine(Live("Example"), "i18n", "zh.json");
        var preview = ModpackInstallService.GetInstallTargetNames(patch, "translation", Root);
        Assert.AreEqual("Example", preview.Single());
        Assert.IsFalse(File.Exists(zh));
        var result = await Installer.InstallAsync(patch, "translation", confirmedReplacements: [Live("Example")]);
        Assert.IsTrue(result.IsSuccess, result.Message);
        Assert.IsTrue(File.Exists(zh));
        ModInstallTransaction.Rollback(Root, ModInstallTransaction.Peek(Root)!);
        Assert.IsFalse(File.Exists(zh));
        Assert.AreEqual("preserve", Read("Example"));
    }

    [TestMethod]
    public void ModifiedBackupStopsRollbackBeforeTouchingLiveMods()
    {
        Add(Live("A"), "before");
        using (var tx = new ModInstallTransaction(Root))
        {
            Add(tx.Create("A"), "after");
            Add(tx.Create("B"), "new");
            tx.Commit();
        }
        var receipt = ModInstallTransaction.Peek(Root)!;
        Add(Path.Combine(_temp.FullName, ".Mods.svl-installs", receipt.Key, "old", "A"), "changed");
        Assert.ThrowsException<IOException>(() => ModInstallTransaction.Rollback(Root, receipt));
        Assert.AreEqual("after", Read("A"));
        Assert.AreEqual("new", Read("B"));
        Assert.IsFalse(ModInstallTransaction.Peek(Root)!.Pending);
    }

    [TestMethod]
    public async Task AndroidImportStagesBeforePublishAndRollsBackOnlyImportedDirectory()
    {
        Add(Live("Guard"), "preserve");
        var zip = Zip(("Outer/Example/manifest.json", Manifest), ("Outer/Example/config.json", "{}"));
        string target;
        using (var tx = new ModInstallTransaction(Root))
        {
            await using var input = File.OpenRead(zip);
            target = await SVL.Core.Platform.IO.ModArchiveImporter.ImportZipToModsAsync(input, Root,
                stage: (unpacked, destination) => tx.Stage(Path.GetFileName(destination), unpacked, overwrite: false));
            Assert.IsFalse(Directory.Exists(target));
            tx.Commit();
        }
        Assert.IsTrue(File.Exists(Path.Combine(target, "config.json")));
        ModInstallTransaction.Rollback(Root, ModInstallTransaction.Peek(Root)!);
        Assert.IsFalse(Directory.Exists(target));
        Assert.AreEqual("preserve", Read("Guard"));
        Assert.AreEqual(1, Directory.GetFileSystemEntries(Root).Length);
    }

    [TestMethod]
    public async Task ApprovalExpiresOnSamePathModification()
    {
        Add(Live("A"), "approved");
        File.WriteAllText(Path.Combine(Live("A"), "manifest.json"), Manifest);
        var approved = ModInstallTransaction.CaptureApproval([Live("A")]);
        Add(Live("A"), "modified");
        var result = await Installer.InstallAsync(Zip(("A/manifest.json", Manifest)), "A",
            confirmedReplacements: [Live("A")], approvedSnapshots: approved);
        Assert.IsFalse(result.IsSuccess, result.Message);
        StringAssert.Contains(result.Message, "已变化");
        Assert.AreEqual("modified", Read("A"));
        Assert.IsNull(ModInstallTransaction.Peek(Root));
    }

    [TestMethod]
    public void UnexpectedBackupFilesAreNeverDeleted()
    {
        using (var tx = new ModInstallTransaction(Root))
        {
            Add(tx.Create("A"), "new");
            tx.Commit();
        }
        var receipt = ModInstallTransaction.Peek(Root)!;
        var manual = Path.Combine(_temp.FullName, ".Mods.svl-installs", receipt.Key, "old", "user.txt");
        File.WriteAllText(manual, "keep");
        Assert.ThrowsException<IOException>(() => ModInstallTransaction.Rollback(Root, receipt));
        Assert.AreEqual("new", Read("A"));
        Assert.AreEqual("keep", File.ReadAllText(manual));
    }

    [TestMethod]
    public void GameLockLeavesPendingSaveAndStageIntact()
    {
        var data = _temp.CreateSubdirectory("Data");
        var pending = data.CreateSubdirectory("SVL-Backups/.pending");
        var stage = data.CreateSubdirectory("SVL-Backups/.stage");
        Add(pending.FullName, "pending");
        Add(stage.FullName, "stage");
        using (SVL.Core.Platform.Services.PcSaveLibrary.AcquireGameLock(data.FullName))
        {
            Assert.ThrowsException<IOException>(() => SVL.Core.Platform.Services.PcSaveLibrary.AcquireGameLock(data.FullName));
        }
        Assert.AreEqual("pending", File.ReadAllText(Path.Combine(pending.FullName, "config.json")));
        Assert.AreEqual("stage", File.ReadAllText(Path.Combine(stage.FullName, "config.json")));
        Assert.IsFalse(Directory.Exists(Path.Combine(data.FullName, "Saves")));
    }
}
