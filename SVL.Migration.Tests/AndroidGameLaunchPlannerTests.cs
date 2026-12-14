#nullable enable
using System.IO.Compression;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;
using SVL.Core.Platform.IO;
using SVL.Avalonia.Models;
using SVL.Avalonia.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class AndroidGameLaunchPlannerTests
{
    private static AndroidGameRuntimeEnvironment EnvironmentFor(
        string? pcPath = null, bool pcHost = false, bool pcSmapi = false,
        bool nativeSmapi = false, params string[] packages) =>
        new(packages, pcPath, pcHost, pcSmapi, nativeSmapi, true, 35);

    [TestMethod]
    public void NativeVanilla_UsesInstalledOfficialGoogleOrSamsungGame()
    {
        foreach (var package in AndroidGameLaunchPlanner.OfficialGamePackages)
        {
            var choice = AndroidGameLaunchPlanner.Plan(
                AndroidGameRuntimeMode.OfficialVanilla, EnvironmentFor(packages: [package]));
            Assert.IsTrue(choice.CanLaunch);
            Assert.AreEqual(AndroidGameLaunchMechanism.OfficialAndroidPackage, choice.Mechanism);
            Assert.AreEqual(package, choice.PackageName);
        }
    }

    [TestMethod]
    public void NativeSmapi_CannotSilentlyFallbackToThirdPartyLauncher()
    {
        var choice = AndroidGameLaunchPlanner.Plan(
            AndroidGameRuntimeMode.OfficialSmapi, EnvironmentFor(packages:
                ["com.chucklefish.stardewvalley", "abc.smapi.gameloader", "com.game.cinderbox"]));
        Assert.IsFalse(choice.CanLaunch);
        Assert.AreEqual(AndroidGameLaunchMechanism.None, choice.Mechanism);
        StringAssert.Contains(choice.Message, "SVL 自有");
    }

    [TestMethod]
    public void NativeSmapi_RequiresOfficialGameEvenWithOwnHost()
    {
        var choice = AndroidGameLaunchPlanner.Plan(
            AndroidGameRuntimeMode.OfficialSmapi,
            EnvironmentFor(nativeSmapi: true, packages: ["com.game.cinderbox"]));
        Assert.IsFalse(choice.CanLaunch);
    }

    [TestMethod]
    public void OwnNativeSmapiHost_CanBeEnabledOnlyExplicitly()
    {
        var choice = AndroidGameLaunchPlanner.Plan(
            AndroidGameRuntimeMode.OfficialSmapi,
            EnvironmentFor(nativeSmapi: true, packages: ["com.chucklefish.stardewvalley"]));
        Assert.IsTrue(choice.CanLaunch);
        Assert.AreEqual(AndroidGameLaunchMechanism.SvlAndroidSmapiHost, choice.Mechanism);
        Assert.IsTrue(choice.SmapiRequested);
    }

    [TestMethod]
    public void PcRuntime_RequiresSelectedVersionAndSvlOwnedHost()
    {
        var root = NewPcFixture();
        try
        {
            var blocked = AndroidGameLaunchPlanner.Plan(
                AndroidGameRuntimeMode.PcVanilla, EnvironmentFor(pcPath: root,
                    packages: ["com.game.cinderbox"]));
            Assert.IsFalse(blocked.CanLaunch);
            Assert.IsNull(blocked.PackageName);

            var ready = AndroidGameLaunchPlanner.Plan(
                AndroidGameRuntimeMode.PcVanilla,
                EnvironmentFor(pcPath: root, pcHost: true));
            Assert.IsTrue(ready.CanLaunch);
            Assert.AreEqual(AndroidGameLaunchMechanism.SvlPcMonoGameHost, ready.Mechanism);
            Assert.AreEqual(root, ready.PcGamePath);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void PcSmapi_RequiresSvlPcHostAndSmapiCompatibility()
    {
        var root = NewPcFixture();
        try
        {
            var blocked = AndroidGameLaunchPlanner.Plan(
                AndroidGameRuntimeMode.PcSmapi,
                EnvironmentFor(pcPath: root, pcHost: true));
            Assert.IsFalse(blocked.CanLaunch);
            var ready = AndroidGameLaunchPlanner.Plan(
                AndroidGameRuntimeMode.PcSmapi,
                EnvironmentFor(pcPath: root, pcHost: true, pcSmapi: true));
            Assert.IsTrue(ready.CanLaunch);
            Assert.IsTrue(ready.SmapiRequested);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void RejectMissingPcFilesAndUnsupportedArchitectures()
    {
        var fake = AndroidGameLaunchPlanner.Plan(
            AndroidGameRuntimeMode.PcVanilla,
            EnvironmentFor(pcPath: Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")),
                pcHost: true));
        Assert.IsFalse(fake.CanLaunch);

        var rejected32 = AndroidGameLaunchPlanner.Plan(
            AndroidGameRuntimeMode.OfficialVanilla,
            new AndroidGameRuntimeEnvironment(["com.chucklefish.stardewvalley"],
                null, false, false, false, false, 35));
        Assert.IsFalse(rejected32.CanLaunch);
    }

    [TestMethod]
    public void OldCinderboxModeValues_MigrateOnlyAsDataNotDependency()
    {
        Assert.AreEqual(AndroidGameRuntimeMode.PcVanilla,
            AndroidGameLaunchPlanner.NormalizeMode("CinderboxVanilla"));
        Assert.AreEqual(AndroidGameRuntimeMode.PcSmapi,
            AndroidGameLaunchPlanner.NormalizeMode("CinderboxSmapi"));
        Assert.IsFalse(AndroidGameLaunchPlanner.OfficialGamePackages.Contains("com.game.cinderbox"));
        Assert.AreEqual(AndroidGameRuntimeMode.OfficialVanilla,
            AndroidGameLaunchPlanner.NormalizeMode("nope"));
    }

    [TestMethod]
    public async Task NativeAndPcModStaging_ReuseSharedSafeImporter()
    {
        var pc = NewPcFixture();
        var native = Path.Combine(Path.GetTempPath(), "svl-native-mod-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(native);
        try
        {
            var bytes = Zip(("Example/manifest.json", "{\"UniqueID\":\"Example.Mod\"}"),
                ("Example/content.json", "{}"));
            await using var pcInput = new MemoryStream(bytes);
            var pcDest = await ModArchiveImporter.ImportZipAsync(pcInput, pc);
            await using var nativeInput = new MemoryStream(bytes);
            var nativeDest = await ModArchiveImporter.ImportZipToModsAsync(nativeInput, native);
            Assert.IsTrue(File.Exists(Path.Combine(pcDest, "manifest.json")));
            Assert.IsTrue(File.Exists(Path.Combine(nativeDest, "manifest.json")));
            Assert.AreNotEqual(Path.GetDirectoryName(pcDest), Path.GetDirectoryName(nativeDest));
        }
        finally
        {
            Directory.Delete(pc, true);
            Directory.Delete(native, true);
        }
    }

    [TestMethod]
    public void ExistingVersionRegistryAndPerInstanceSettings_PersistIndependentModes()
    {
        var root = Path.Combine(Path.GetTempPath(), "svl-android-version-" + Guid.NewGuid().ToString("N"));
        var first = Path.Combine(root, "game-a");
        var second = Path.Combine(root, "game-b");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        try
        {
            var registry = new InstanceRegistryStore(root);
            var store = new AppUserSettingsStore(root);
            var modes = new InstanceLaunchSettingsStore(store);
            registry.UpsertManualInstance("PC 1.6.15", first);
            registry.UpsertManualInstance("PC 1.6.16", second);
            Assert.IsTrue(registry.RenameManualInstancesByPath(first, "PC 1.6.15 - Mods"));
            Assert.AreEqual(2, registry.LoadManualInstances().Count);
            Assert.AreEqual("PC 1.6.15 - Mods", registry.LoadManualInstances()[0].Name);

            var settings = store.Load();
            settings.AndroidRuntimeMode = AndroidGameRuntimeMode.PcVanilla.ToString();
            store.Save(settings);
            modes.Save(first, new InstanceLaunchSettings
            {
                AndroidRuntimeMode = AndroidGameRuntimeMode.PcSmapi.ToString()
            });
            modes.Save(second, new InstanceLaunchSettings
            {
                AndroidRuntimeMode = AndroidGameRuntimeMode.PcVanilla.ToString()
            });
            Assert.AreEqual("PcSmapi", modes.GetEffective(first, settings).AndroidRuntimeMode);
            Assert.AreEqual("PcVanilla", modes.GetEffective(second, settings).AndroidRuntimeMode);
            Assert.AreEqual("PcVanilla", store.Load().AndroidRuntimeMode);
        }
        finally { Directory.Delete(root, true); }
    }

    private static string NewPcFixture()
    {
        var root = Path.Combine(Path.GetTempPath(), "svl-pc-version-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Content"));
        File.WriteAllText(Path.Combine(root, "Stardew Valley.dll"), "fixture");
        File.WriteAllText(Path.Combine(root, "StardewValley.GameData.dll"), "fixture");
        return root;
    }

    private static byte[] Zip(params (string Path, string Text)[] files)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, true))
            foreach (var (name, text) in files)
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open(), Encoding.UTF8);
                writer.Write(text);
            }
        return memory.ToArray();
    }
}
