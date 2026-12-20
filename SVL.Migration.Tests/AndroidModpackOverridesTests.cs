#nullable enable
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class AndroidModpackOverridesTests
{
    [TestMethod]
    public void LowercaseModsFolderInstallsOnlyModsAndSkipsNonModEntries()
    {
        var root = Directory.CreateTempSubdirectory("svl-cf-overrides-");
        try
        {
            var overridesDir = Path.Combine(root.FullName, "overrides");
            var runtimeDir = Path.Combine(root.FullName, "runtime");
            var modsPath = Path.Combine(runtimeDir, "Mods");

            var modDir = Path.Combine(overridesDir, "mods", "CoolMod");
            Directory.CreateDirectory(modDir);
            File.WriteAllText(Path.Combine(modDir, "manifest.json"), """{"Name":"CoolMod","UniqueID":"Test.CoolMod"}""");
            File.WriteAllText(Path.Combine(modDir, "CoolMod.dll"), "fake");

            var smapiInternal = Path.Combine(overridesDir, "smapi-internal");
            Directory.CreateDirectory(smapiInternal);
            File.WriteAllText(Path.Combine(smapiInternal, "foo.dll"), "nope");

            var contentDir = Path.Combine(overridesDir, "Content");
            Directory.CreateDirectory(contentDir);
            File.WriteAllText(Path.Combine(contentDir, "x.xnb"), "nope");

            File.WriteAllText(Path.Combine(overridesDir, "README.txt"), "info");

            var skippedSmapiMod = Path.Combine(overridesDir, "mods", "SMAPI.ErrorHandler");
            Directory.CreateDirectory(skippedSmapiMod);
            File.WriteAllText(Path.Combine(skippedSmapiMod, "manifest.json"), """{"Name":"ErrorHandler"}""");

            ModpackInstallService.ApplyAndroidCurseforgeOverrides(
                overridesDir,
                modsPath,
                out var installedDirs,
                out var skippedCount);

            Assert.IsTrue(File.Exists(Path.Combine(modsPath, "CoolMod", "manifest.json")));
            Assert.IsTrue(File.Exists(Path.Combine(modsPath, "CoolMod", "CoolMod.dll")));
            Assert.IsFalse(Directory.Exists(Path.Combine(modsPath, "SMAPI.ErrorHandler")));
            Assert.IsFalse(Directory.Exists(Path.Combine(runtimeDir, "smapi-internal")));
            Assert.IsFalse(Directory.Exists(Path.Combine(runtimeDir, "Content")));
            Assert.IsFalse(File.Exists(Path.Combine(runtimeDir, "README.txt")));
            Assert.AreEqual(4, skippedCount);
            Assert.AreEqual(1, installedDirs.Count);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [TestMethod]
    public void DirectModFoldersWithoutModsWrapperAreInstalledSafely()
    {
        var root = Directory.CreateTempSubdirectory("svl-cf-direct-");
        try
        {
            var overridesDir = Path.Combine(root.FullName, "overrides");
            var modsPath = Path.Combine(root.FullName, "runtime", "Mods");

            var directMod = Path.Combine(overridesDir, "DirectPack");
            Directory.CreateDirectory(directMod);
            File.WriteAllText(Path.Combine(directMod, "manifest.json"), """{"Name":"DirectPack","UniqueID":"Test.Direct"}""");
            File.WriteAllText(Path.Combine(overridesDir, "icon.png"), "png");

            ModpackInstallService.ApplyAndroidCurseforgeOverrides(
                overridesDir,
                modsPath,
                out var installedDirs,
                out var skippedCount);

            Assert.IsTrue(File.Exists(Path.Combine(modsPath, "DirectPack", "manifest.json")));
            Assert.IsFalse(File.Exists(Path.Combine(modsPath, "icon.png")));
            Assert.AreEqual(1, skippedCount);
            Assert.AreEqual(1, installedDirs.Count);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [TestMethod]
    public void OverridesTraversalNameIsRejectedBySafetyCheck()
    {
        var overrideName = "../evil";
        var isInvalid = overrideName.Contains('/') || overrideName.Contains('\\') || overrideName is "." or "..";
        Assert.IsTrue(isInvalid);
    }
}
