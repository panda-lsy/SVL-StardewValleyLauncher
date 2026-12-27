using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;
using System.IO.Compression;
using System.Xml;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class PcSaveLibraryTests
{
    private const string Slot = "青禾_12345";
    private readonly string root = Directory.CreateTempSubdirectory("svl-farm-test-").FullName;
    private string Live => Path.Combine(root, "Saves", Slot);
    private string Main => Path.Combine(Live, Slot);
    private string Vault => Path.Combine(root, "SVL-Backups");
    private string FileInSave(string relative) => Path.Combine(Live, relative);
    private static string Game(int day) => $"<SaveGame><player><name>青禾</name><farmName>杏花</farmName></player><dayOfMonth>{day}</dayOfMonth><year>2</year><currentSeason>spring</currentSeason></SaveGame>";
    private const string Info = "<Farmer><name>青禾</name><farmName>杏花</farmName></Farmer>";

    [TestInitialize]
    public void Create()
    {
        Directory.CreateDirectory(FileInSave("mod-data"));
        File.WriteAllText(Main, Game(3));
        File.WriteAllText(FileInSave("SaveGameInfo"), Info);
        File.WriteAllText(FileInSave("mod-data/data.json"), "{}");
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(root, true);

    [TestMethod]
    public void AutoDetectsSameLengthChangesAndRetainsManual()
    {
        using var lib = new PcSaveLibrary(root);
        Assert.IsTrue(lib.AutoEnabled);
        StringAssert.Contains(lib.Farms().Single().Description, "杏花 · 青禾  第 2 年 春 3 日");
        Assert.AreEqual(1, lib.BeforeGame());
        Assert.AreEqual(0, lib.BeforeGame());
        var manual = lib.Backup(Slot);
        File.WriteAllText(FileInSave("mod-data/data.json"), "[]");
        Assert.AreEqual(1, lib.BeforeGame());
        for (var day = 4; day <= 10; day++)
        {
            File.WriteAllText(Main, Game(day));
            Assert.AreEqual(1, lib.BeforeGame());
        }
        Assert.AreEqual(PcSaveLibrary.AutoLimit + 1, lib.Backups(Slot).Count);
        Assert.IsTrue(lib.Backups(Slot).Contains(manual));
        lib.AutoEnabled = false;
        File.WriteAllText(Main, Game(11));
        Assert.AreEqual(0, lib.BeforeGame());
        lib.AutoEnabled = true;
        Assert.AreEqual(1, lib.BeforeGame());
    }

    [TestMethod]
    public void GameAndManagementAreExclusiveEvenForPausedGame()
    {
        using (var game = new PcSaveLibrary(root))
        {
            Assert.ThrowsException<IOException>(() => new PcSaveLibrary(root));
            game.AutoEnabled = false;
        }
        using var next = new PcSaveLibrary(root);
        Assert.IsFalse(next.AutoEnabled);
    }

    [TestMethod]
    public void ExportRestoreAndUndoPreserveModData()
    {
        using var lib = new PcSaveLibrary(root);
        var backup = lib.Backup(Slot);
        string zip = Path.Combine(root, "export.zip");
        lib.Export(backup, zip);
        File.WriteAllText(Main, Game(4));
        File.WriteAllText(FileInSave("mod-data/data.json"), "[]");
        var preview = lib.PreviewImport(zip);
        Assert.AreEqual(Game(4), File.ReadAllText(Main));
        Assert.IsTrue(preview.Overwrites);
        lib.Apply(preview);
        Assert.AreEqual(Game(3), File.ReadAllText(Main));
        Assert.AreEqual("{}", File.ReadAllText(FileInSave("mod-data/data.json")));
        Assert.ThrowsException<InvalidOperationException>(() => lib.Apply(preview));
        lib.Apply(lib.PreviewBackup(lib.Backups(Slot).Single(b => b.Kind == "safety")));
        Assert.AreEqual(Game(4), File.ReadAllText(Main));
        Assert.AreEqual("[]", File.ReadAllText(FileInSave("mod-data/data.json")));
    }

    [TestMethod]
    public void MissingAndDamagedSavesRemainRecoverable()
    {
        using var lib = new PcSaveLibrary(root);
        var valid = lib.Backup(Slot);
        File.WriteAllText(Main, "<SaveGame>");
        Assert.AreEqual(0, lib.BeforeGame());
        Assert.IsFalse(lib.Farms().Single().Valid);
        lib.Apply(lib.PreviewBackup(valid));
        var safety = lib.Backups(Slot).Single(b => b.Kind == "safety");
        var path = Path.Combine(root, "raw.zip");
        lib.Export(safety, path);
        using (var zip = ZipFile.OpenRead(path))
        using (var xml = new StreamReader(zip.GetEntry(Slot + "/" + Slot).Open()))
            Assert.AreEqual("<SaveGame>", xml.ReadToEnd());
        Directory.Delete(Live, true);
        Assert.IsFalse(lib.Farms().Single().Exists);
        var missing = lib.PreviewBackup(valid);
        Assert.IsFalse(missing.Overwrites);
        lib.Apply(missing);
        Assert.AreEqual(Game(3), File.ReadAllText(Main));
    }

    [TestMethod]
    public void NativeRollbackUsesBothFilesAndKeepsSafetyCopy()
    {
        using var lib = new PcSaveLibrary(root);
        File.WriteAllText(Main + "_old", Game(2));
        Assert.IsFalse(lib.Farms().Single().HasYesterday);
        File.WriteAllText(FileInSave("SaveGameInfo_old"), Info + " ");
        Assert.IsTrue(lib.Farms().Single().HasYesterday);
        lib.Apply(lib.PreviewYesterday(Slot));
        Assert.AreEqual(Game(2), File.ReadAllText(Main));
        Assert.AreEqual(Info + " ", File.ReadAllText(FileInSave("SaveGameInfo")));
        Assert.AreEqual("safety", lib.Backups(Slot).Single().Kind);
    }

    [TestMethod]
    public void RecoveryAfterInterruptionBetweenRenamesDoesNotDependOnAutoBackup()
    {
        using (var lib = new PcSaveLibrary(root)) lib.AutoEnabled = false;
        Directory.CreateDirectory(Path.Combine(Vault, ".pending"));
        Directory.Move(Live, Path.Combine(Vault, ".pending", Slot));
        using var recovered = new PcSaveLibrary(root);
        Assert.AreEqual(Game(3), File.ReadAllText(Main));
        Assert.AreEqual(0, recovered.BeforeGame());
    }

    [TestMethod]
    public void TamperedBackupOrPreviewCannotReplaceLiveData()
    {
        using var lib = new PcSaveLibrary(root);
        var item = lib.Backup(Slot);
        var preview = lib.PreviewBackup(item);
        File.WriteAllText(Path.Combine(Vault, ".stage", Slot, Slot), Game(6));
        Assert.ThrowsException<IOException>(() => lib.Apply(preview));
        var archive = Path.Combine(Vault, Slot, item.FileName);
        byte[] bytes = File.ReadAllBytes(archive);
        bytes[bytes.Length / 2] ^= 1;
        File.WriteAllBytes(archive, bytes);
        Assert.ThrowsException<InvalidDataException>(() => lib.PreviewBackup(item));
        Assert.AreEqual(Game(3), File.ReadAllText(Main));
    }

    [TestMethod]
    public void BackupFailureLeavesOriginalInPlace()
    {
        using var lib = new PcSaveLibrary(root);
        var backup = lib.Backup(Slot);
        File.WriteAllText(Main, Game(7));
        var preview = lib.PreviewBackup(backup);
        Directory.CreateDirectory(Path.Combine(Vault, Slot, ".writing"));
        try { lib.Apply(preview); Assert.Fail("Expected backup failure."); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Assert.AreEqual(Game(7), File.ReadAllText(Main));
    }

    [DataTestMethod]
    [DataRow("../escape")]
    [DataRow("青禾_12345\\..\\escape")]
    [DataRow("青禾_12345/SaveGameInfo")]
    [DataRow("青禾_12345/savegameinfo")]
    [DataRow("/absolute")]
    [DataRow("青禾_12345/stream:file")]
    [DataRow("青禾_12345/CoN.txt")]
    [DataRow("青禾_12345/LPT1")]
    [DataRow("另一个_12345/extra")]
    public void RejectsUnsafeOrAmbiguousZip(string name)
    {
        using var lib = new PcSaveLibrary(root);
        string path = Path.Combine(root, "unsafe.zip");
        ZipFile.CreateFromDirectory(Live, path, CompressionLevel.Fastest, true);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update)) zip.CreateEntry(name);
        Assert.ThrowsException<InvalidDataException>(() => lib.PreviewImport(path));
        Assert.AreEqual(Game(3), File.ReadAllText(Main));
        Assert.IsFalse(File.Exists(Path.Combine(Vault, "escape")));
    }

    [TestMethod]
    public void SameLengthExternalChangesDuringConfirmationAreNotOverwritten()
    {
        using var lib = new PcSaveLibrary(root);
        var backup = lib.Backup(Slot);
        File.WriteAllText(Main, Game(4));
        var preview = lib.PreviewBackup(backup);
        File.WriteAllText(Main, Game(5));
        Assert.ThrowsException<IOException>(() => lib.Apply(preview));
        Assert.AreEqual(Game(5), File.ReadAllText(Main));
        Assert.AreEqual(1, lib.Backups(Slot).Count);
    }

    [TestMethod]
    public void ExternalGameBlocksManagerAndRechecksAtConfirmation()
    {
        bool running = true;
        Assert.ThrowsException<IOException>(() => new PcSaveLibrary(root, () => running));
        running = false;
        using var lib = new PcSaveLibrary(root, () => running);
        var backup = lib.Backup(Slot);
        File.WriteAllText(Main, Game(8));
        var preview = lib.PreviewBackup(backup);
        running = true;
        Assert.ThrowsException<IOException>(() => lib.Apply(preview));
        Assert.ThrowsException<IOException>(() => lib.BeforeGame());
        Assert.AreEqual(Game(8), File.ReadAllText(Main));
    }

    [TestMethod]
    public void ExportOnlyReplacesConfirmedExternalZip()
    {
        using var lib = new PcSaveLibrary(root);
        var backup = lib.Backup(Slot);
        string output = Path.Combine(root, "existing.zip");
        File.WriteAllText(output, "retain");
        Assert.ThrowsException<IOException>(() => lib.Export(backup, output));
        Assert.AreEqual("retain", File.ReadAllText(output));
        Assert.ThrowsException<IOException>(() => lib.Export(backup, FileInSave("mod.zip"), true));
        Assert.ThrowsException<IOException>(() => lib.Export(backup, Path.Combine(Vault, "test.zip"), true));
        Assert.ThrowsException<IOException>(() => lib.Export(backup, Path.Combine(root, "config.json"), true));
        lib.Export(backup, output, true);
        Assert.AreEqual(Slot, lib.PreviewImport(output).Slot);
    }

    [TestMethod]
    public void CancelledImportNeverSwapsAndRemovesStaging()
    {
        using (var lib = new PcSaveLibrary(root))
        {
            var item = lib.Backup(Slot);
            File.WriteAllText(Main, Game(7));
            lib.PreviewBackup(item);
            Assert.IsTrue(Directory.Exists(Path.Combine(Vault, ".stage")));
        }
        Assert.IsFalse(Directory.Exists(Path.Combine(Vault, ".stage")));
        Assert.AreEqual(Game(7), File.ReadAllText(Main));
    }

    [TestMethod]
    public void RestoreFromBrokenMainKeepsBothFarmsSeparate()
    {
        using var lib = new PcSaveLibrary(root);
        var other = Path.Combine(root, "Saves", "青禾_54321");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "青禾_54321"), Game(6));
        File.WriteAllText(Path.Combine(other, "SaveGameInfo"), Info);
        Assert.AreEqual(2, lib.BeforeGame());
        var backup = lib.Backups(Slot).Single();
        File.Delete(Main);
        lib.Apply(lib.PreviewBackup(backup));
        Assert.AreEqual(Game(3), File.ReadAllText(Main));
        Assert.AreEqual(Game(6), File.ReadAllText(Path.Combine(other, "青禾_54321")));
        Assert.AreEqual(1, lib.Backups("青禾_54321").Count);
    }

    [TestMethod]
    public void RejectsMismatchedPlayerAndDtd()
    {
        using var lib = new PcSaveLibrary(root);
        File.WriteAllText(FileInSave("SaveGameInfo"), Info.Replace("青禾", "小麦"));
        Assert.ThrowsException<InvalidDataException>(() => lib.Backup(Slot));
        File.WriteAllText(FileInSave("SaveGameInfo"), "<!DOCTYPE Farmer>" + Info);
        Assert.ThrowsException<XmlException>(() => lib.Backup(Slot));
    }
}
