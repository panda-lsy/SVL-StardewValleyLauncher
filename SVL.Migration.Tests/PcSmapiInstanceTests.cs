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

    private static string CreateBase(DirectoryInfo root)
    {
        var game = root.CreateSubdirectory("game-steam-test");
        var content = game.CreateSubdirectory("Content");
        File.WriteAllText(Path.Combine(content.FullName, "sentinel.txt"), "base");
        File.WriteAllText(Path.Combine(game.FullName, "Stardew Valley.dll"), "fixture");
        return game.FullName;
    }
}
