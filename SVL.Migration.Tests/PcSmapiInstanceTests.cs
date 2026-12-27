using System.IO.Compression;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class PcSmapiInstanceTests
{
    [TestMethod]
    public void MissingBase_IsRejectedBeforeOpeningZip()
    {
        var root = Directory.CreateTempSubdirectory("svl-smapi-missing-");
        try
        {
            var missing = Path.Combine(root.FullName, "missing");
            var error = Assert.ThrowsException<IOException>(() =>
                PcSmapiInstance.Install(missing, Path.Combine(root.FullName, "missing.zip")));
            StringAssert.Contains(error.Message, "Steam Base");
            Assert.IsFalse(Directory.Exists(missing));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void InvalidAndAmbiguousPayloads_LeaveBaseAndExistingInstanceUntouched()
    {
        var root = Directory.CreateTempSubdirectory("svl-smapi-invalid-");
        try
        {
            var game = CreateBase(root);
            var existing = Directory.CreateDirectory(Path.Combine(game, "versions", "SMAPI 4.5.2", "Mods"));
            var sentinel = Path.Combine(existing.FullName, "existing.txt");
            File.WriteAllText(sentinel, "keep");
            var zip = Path.Combine(root.FullName, "bad.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            using (var writer = new StreamWriter(archive.CreateEntry("internal/linux/install.dat").Open()))
                writer.Write("not the official payload");
            Assert.IsFalse(PcSmapiInstance.IsOfficialArchive(zip));
            var error = Assert.ThrowsException<InvalidDataException>(() => PcSmapiInstance.Install(game, zip));
            StringAssert.Contains(error.Message, "官方载荷");

            var ambiguous = Path.Combine(root.FullName, "ambiguous.zip");
            using (var archive = ZipFile.Open(ambiguous, ZipArchiveMode.Create))
            {
                foreach (var name in new[] { "a.zip", "b.zip" })
                using (var writer = new StreamWriter(archive.CreateEntry(name).Open()))
                    writer.Write("not a zip");
            }
            Assert.ThrowsException<InvalidDataException>(() => PcSmapiInstance.Install(game, ambiguous));
            Assert.AreEqual("keep", File.ReadAllText(sentinel));
            Assert.AreEqual("base", File.ReadAllText(Path.Combine(game, "Content", "sentinel.txt")));
            Assert.AreEqual(1, Directory.GetDirectories(Path.Combine(game, "versions")).Length);
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void OptionalOfficialZip_SingleAndDoubleWrapperCreateIndependentInstances()
    {
        var source = Environment.GetEnvironmentVariable("SVL_TEST_PC_SMAPI_ZIP");
        if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
            Assert.Inconclusive("Set SVL_TEST_PC_SMAPI_ZIP to an official SMAPI 4.5.2 installer ZIP.");

        var root = Directory.CreateTempSubdirectory("svl-smapi-official-");
        try
        {
            var game = CreateBase(root);
            var single = Path.Combine(root.FullName, "single.zip");
            using (var original = ZipFile.OpenRead(source))
            {
                if (original.Entries.Any(e => ("/" + e.FullName).EndsWith("/internal/linux/install.dat", StringComparison.OrdinalIgnoreCase)))
                    File.Copy(source, single);
                else
                    original.Entries.Single(e => e.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)).ExtractToFile(single);
            }
            var doubleZip = Path.Combine(root.FullName, "double.zip");
            using (var wrapper = ZipFile.Open(doubleZip, ZipArchiveMode.Create))
                wrapper.CreateEntryFromFile(single, "installer.zip");

            Assert.IsTrue(PcSmapiInstance.IsOfficialArchive(single));
            Assert.IsTrue(PcSmapiInstance.IsOfficialArchive(doubleZip));
            var first = PcSmapiInstance.Install(game, single);
            var second = PcSmapiInstance.Install(game, doubleZip);
            Assert.AreNotEqual(first, second);
            Assert.IsTrue(PcSmapiInstance.IsInstance(first));
            Assert.IsTrue(PcSmapiInstance.IsInstance(second));
            Assert.AreEqual(game, PcSmapiInstance.BaseOf(first));
            Assert.AreEqual(second, PcSmapiInstance.Resolve(game, Path.GetFileName(second)));
            var mod = Path.Combine(first, "Mods", "sentinel.txt");
            File.WriteAllText(mod, "first");
            Assert.IsFalse(File.Exists(Path.Combine(second, "Mods", "sentinel.txt")));
            Assert.IsFalse(Directory.Exists(Path.Combine(first, "Content")));
            Assert.IsFalse(Directory.Exists(Path.Combine(second, "Content")));
            Assert.AreEqual("base", File.ReadAllText(Path.Combine(game, "Content", "sentinel.txt")));
            Assert.AreEqual(2, Directory.GetDirectories(Path.Combine(game, "versions")).Length);
            var named = PcSmapiInstance.Install(game, single, "Collection Test");
            Assert.AreEqual(Path.Combine(game, "versions", "Collection Test"), named);
            Assert.IsTrue(PcSmapiInstance.IsInstance(named));
            File.WriteAllText(Path.Combine(named, "Mods", "keep.txt"), "keep");
            Assert.ThrowsException<IOException>(() => PcSmapiInstance.Install(game, single, "Collection Test"));
            Assert.ThrowsException<InvalidDataException>(() => PcSmapiInstance.Install(game, single, "../outside"));
            Assert.AreEqual("keep", File.ReadAllText(Path.Combine(named, "Mods", "keep.txt")));
            Assert.IsFalse(Directory.Exists(Path.Combine(named, "Content")));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void CorruptAndMissingZip_AreRejectedWithoutTouchingBaseOrExistingInstances()
    {
        var root = Directory.CreateTempSubdirectory("svl-smapi-corrupt-");
        try
        {
            var game = CreateBase(root);
            var existing = Directory.CreateDirectory(Path.Combine(game, "versions", "SMAPI 4.5.2", "Mods"));
            var sentinel = Path.Combine(existing.FullName, "keep.txt");
            File.WriteAllText(sentinel, "intact");

            var corruptZip = Path.Combine(root.FullName, "corrupt.zip");
            File.WriteAllBytes(corruptZip, [0x50, 0x4B, 0x03, 0x04, 0x00, 0xFF, 0x10, 0x20]);
            Assert.IsFalse(PcSmapiInstance.IsOfficialArchive(corruptZip));
            Assert.ThrowsException<InvalidDataException>(() => PcSmapiInstance.Install(game, corruptZip));

            var missingZip = Path.Combine(root.FullName, "does-not-exist.zip");
            Assert.IsFalse(PcSmapiInstance.IsOfficialArchive(missingZip));
            Assert.ThrowsException<FileNotFoundException>(() => PcSmapiInstance.Install(game, missingZip));

            Assert.AreEqual("intact", File.ReadAllText(sentinel));
            Assert.AreEqual("base", File.ReadAllText(Path.Combine(game, "Content", "sentinel.txt")));
            Assert.AreEqual(1, Directory.GetDirectories(Path.Combine(game, "versions")).Length);
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void InvalidInstanceName_IsRejectedBeforeOpeningZip()
    {
        var root = Directory.CreateTempSubdirectory("svl-smapi-badname-");
        try
        {
            var game = CreateBase(root);
            var nonexistentZip = Path.Combine(root.FullName, "missing.zip");
            foreach (var invalid in new[] { "", " ", " leading", "trailing ", ".hidden", "../outside", "a:b", "a*b" })
            {
                var error = Assert.ThrowsException<InvalidDataException>(
                    () => PcSmapiInstance.Install(game, nonexistentZip, invalid),
                    $"名称 '{invalid}' 应在打开 ZIP 前被拒绝。");
                StringAssert.Contains(error.Message, "实例名称无效");
            }
            Assert.IsFalse(Directory.Exists(Path.Combine(game, "versions")));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void ArchiveCache_IsolatesOnlyKnownFilesAndNeverMerges()
    {
        var root = Directory.CreateTempSubdirectory("svl-smapi-cache-");
        try
        {
            var version = Path.Combine(CreateBase(root), "versions", "test");
            var source = Path.Combine(version, "Mods", "_downloads");
            var target = Path.Combine(version, ".svl-downloads");
            Directory.CreateDirectory(source);
            Assert.IsFalse(PcSmapiInstance.TryIsolateDownloadCache(version));
            Directory.CreateDirectory(Path.Combine(version, "smapi-internal"));
            File.WriteAllText(Path.Combine(version, ".svl-steam-base"), "4.5.2");
            File.WriteAllText(Path.Combine(version, PcSmapiInstance.Entry), "fixture");
            var mods = Path.Combine(version, "Mods");
            Assert.AreEqual(source, PcSmapiInstance.MobileDownloadDirectory(mods));
            Assert.IsTrue(PcSmapiInstance.TryIsolateDownloadCache(version));
            Assert.IsFalse(Directory.Exists(source));
            Assert.AreEqual(target, PcSmapiInstance.MobileDownloadDirectory(mods));
            File.WriteAllText(source, "not a directory");
            Assert.ThrowsException<IOException>(() => PcSmapiInstance.MobileDownloadDirectory(mods));
            File.Move(source, target);
            Assert.ThrowsException<IOException>(() => PcSmapiInstance.MobileDownloadDirectory(mods));
            File.Delete(target);
            Directory.CreateDirectory(source);
            const string archive = "cf-123-456.zip";
            File.WriteAllText(Path.Combine(source, archive), "preserved");
            var other = Path.Combine(source, "personal.zip");
            File.WriteAllText(other, "not a cache");
            Assert.IsFalse(PcSmapiInstance.TryIsolateDownloadCache(version));
            File.Move(other, Path.Combine(version, "personal.zip"));
            Assert.IsTrue(PcSmapiInstance.TryIsolateDownloadCache(version));
            Assert.AreEqual("preserved", File.ReadAllText(Path.Combine(target, archive)));
            Directory.CreateDirectory(source);
            Assert.AreEqual(target, PcSmapiInstance.MobileDownloadDirectory(mods));
            File.WriteAllText(Path.Combine(source, archive), "different");
            Assert.IsFalse(PcSmapiInstance.TryIsolateDownloadCache(version));
            Assert.AreEqual("different", File.ReadAllText(Path.Combine(source, archive)));
            Assert.AreEqual("preserved", File.ReadAllText(Path.Combine(target, archive)));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void TryRemoveEmptyStaging_DeletesOnlyEmptyStagingInsideValidInstance()
    {
        var root = Directory.CreateTempSubdirectory("svl-smapi-staging-");
        try
        {
            var game = CreateBase(root);
            var version = Path.Combine(game, "versions", "SMAPI 4.5.2");
            Directory.CreateDirectory(Path.Combine(version, "smapi-internal"));
            File.WriteAllText(Path.Combine(version, ".svl-steam-base"), "4.5.2");
            File.WriteAllText(Path.Combine(version, PcSmapiInstance.Entry), "fixture");

            var emptyStaging = Directory.CreateDirectory(Path.Combine(version, "Mods", "_staging"));
            Assert.IsTrue(PcSmapiInstance.TryRemoveEmptyStaging(version));
            Assert.IsFalse(Directory.Exists(emptyStaging.FullName));

            var nonEmptyStaging = Directory.CreateDirectory(Path.Combine(version, "Mods", "_staging"));
            var transactionFile = Path.Combine(nonEmptyStaging.FullName, "mod.dll");
            File.WriteAllText(transactionFile, "pending");
            Assert.IsFalse(PcSmapiInstance.TryRemoveEmptyStaging(version));
            Assert.IsTrue(File.Exists(transactionFile));

            var nonInstance = Path.Combine(game, "versions", "NotAnInstance");
            var nonInstanceStaging = Directory.CreateDirectory(Path.Combine(nonInstance, "Mods", "_staging"));
            Assert.IsFalse(PcSmapiInstance.TryRemoveEmptyStaging(nonInstance));
            Assert.IsTrue(Directory.Exists(nonInstanceStaging.FullName));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void IsInstance_BaseOf_Resolve_EnforceExactLayout()
    {
        var root = Directory.CreateTempSubdirectory("svl-smapi-layout-");
        try
        {
            var game = CreateBase(root);
            var valid = Path.Combine(game, "versions", "ModdedA");
            Directory.CreateDirectory(Path.Combine(valid, "Mods"));
            Directory.CreateDirectory(Path.Combine(valid, "smapi-internal"));
            File.WriteAllText(Path.Combine(valid, ".svl-steam-base"), "4.5.2");
            File.WriteAllText(Path.Combine(valid, PcSmapiInstance.Entry), "fixture");

            Assert.IsTrue(PcSmapiInstance.IsInstance(valid));
            Assert.AreEqual(game, PcSmapiInstance.BaseOf(valid));
            Assert.AreEqual(valid, PcSmapiInstance.Resolve(game, "ModdedA"));

            Assert.ThrowsException<InvalidDataException>(() => PcSmapiInstance.Resolve(game, ""));
            Assert.ThrowsException<InvalidDataException>(() => PcSmapiInstance.Resolve(game, ".hidden"));
            Assert.ThrowsException<InvalidDataException>(() => PcSmapiInstance.Resolve(game, "a/b"));
            Assert.ThrowsException<IOException>(() => PcSmapiInstance.Resolve(game, "Missing"));

            File.Delete(Path.Combine(valid, PcSmapiInstance.Entry));
            Assert.IsFalse(PcSmapiInstance.IsInstance(valid));
            Assert.ThrowsException<IOException>(() => PcSmapiInstance.Resolve(game, "ModdedA"));

            var outsideVersions = Path.Combine(game, "other", "ModdedB");
            Directory.CreateDirectory(Path.Combine(outsideVersions, "Mods"));
            Directory.CreateDirectory(Path.Combine(outsideVersions, "smapi-internal"));
            File.WriteAllText(Path.Combine(outsideVersions, ".svl-steam-base"), "4.5.2");
            File.WriteAllText(Path.Combine(outsideVersions, PcSmapiInstance.Entry), "fixture");
            Assert.IsFalse(PcSmapiInstance.IsInstance(outsideVersions));
            Assert.AreEqual(outsideVersions, PcSmapiInstance.BaseOf(outsideVersions));
        }
        finally { root.Delete(true); }
    }

    private static string CreateBase(DirectoryInfo root)
    {
        var game = root.CreateSubdirectory("game-steam-test");
        var content = game.CreateSubdirectory("Content");
        File.WriteAllText(Path.Combine(content.FullName, "sentinel.txt"), "base");
        File.WriteAllText(Path.Combine(game.FullName, "Stardew Valley.dll"), "fixture");
        return game.FullName;
    }
}
