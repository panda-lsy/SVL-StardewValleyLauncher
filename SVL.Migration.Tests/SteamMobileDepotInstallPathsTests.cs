using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Android;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class SteamMobileDepotInstallPathsTests
{
    [TestMethod]
    public void PreviewIsDeterministicAndDoesNotCreateDirectories()
    {
        WithPrivateFiles(root =>
        {
            var expected = Path.Combine(root, "games", "game-steam-123");
            Assert.AreEqual(expected, SteamMobileDepotInstallPaths.Resolve(root, 123));
            Assert.AreEqual(expected, SteamMobileDepotInstallPaths.Resolve(root, 123));
            Assert.IsFalse(Directory.Exists(Path.Combine(root, "games")));
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => SteamMobileDepotInstallPaths.Resolve(root, 0));
        });
    }

    [TestMethod]
    public void RecognizesOldRandomDirectoryWithLegacyGameLayout()
    {
        WithPrivateFiles(root =>
        {
            var legacy = Path.Combine(root, "games", "game-steam-123-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(legacy, "Content", "Maps"));
            File.WriteAllText(Path.Combine(legacy, "Stardew Valley.exe"), "fixture");
            File.WriteAllText(Path.Combine(legacy, "Content", "Maps", "Town.xnb"), "fixture");
            Assert.IsTrue(SteamMobileDepotInstallPaths.HasGameLayout(legacy));
            Assert.AreEqual(legacy, SteamMobileDepotInstallPaths.Resolve(root, 123));
            Assert.AreEqual(Path.Combine(root, "games", "game-steam-124"), SteamMobileDepotInstallPaths.Resolve(root, 124));
        });
    }

    [TestMethod]
    public void PreservesOccupiedDestinationAndRejectsAFileAtTheSamePath()
    {
        WithPrivateFiles(root =>
        {
            var destination = SteamMobileDepotInstallPaths.Resolve(root, 123);
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            File.WriteAllText(destination, "fixture");
            Assert.ThrowsException<IOException>(() => SteamMobileDepotInstallPaths.Resolve(root, 123));
            Assert.AreEqual("fixture", File.ReadAllText(destination));
        });
    }

    private static void WithPrivateFiles(Action<string> test)
    {
        var root = Path.Combine(Path.GetTempPath(), "svl-steam-catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try { test(root); }
        finally { Directory.Delete(root, recursive: true); }
    }
}
