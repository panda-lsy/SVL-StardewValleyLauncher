using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Services;
using System.Reflection;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class ModStagingCleanupTests
{
    [TestMethod]
    public void HistoricalStagingCleanup_OnlyValidInstanceAndEmptyRoot()
    {
        var root = Directory.CreateTempSubdirectory("svl-history-");
        try
        {
            var instance = root.CreateSubdirectory("versions").CreateSubdirectory("test");
            var mods = instance.CreateSubdirectory("Mods");
            var stage = mods.CreateSubdirectory("_staging");
            Assert.IsFalse(SVL.Core.Platform.Services.PcSmapiInstance.TryRemoveEmptyStaging(instance.FullName));
            File.WriteAllText(Path.Combine(instance.FullName, ".svl-steam-base"), "4.5.2");
            File.WriteAllText(Path.Combine(instance.FullName, "StardewModdingAPI.dll"), "");
            instance.CreateSubdirectory("smapi-internal");
            File.WriteAllText(Path.Combine(stage.FullName, "recovery.txt"), "keep");
            Assert.IsFalse(SVL.Core.Platform.Services.PcSmapiInstance.TryRemoveEmptyStaging(instance.FullName));
            Assert.IsTrue(File.Exists(Path.Combine(stage.FullName, "recovery.txt")));
            File.Delete(Path.Combine(stage.FullName, "recovery.txt"));
            Assert.IsTrue(SVL.Core.Platform.Services.PcSmapiInstance.TryRemoveEmptyStaging(instance.FullName));
            Assert.IsFalse(Directory.Exists(stage.FullName));
            Assert.IsTrue(Directory.Exists(mods.FullName));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void EmptyStagingRootRemoved_ButRecoveryFilesRemain()
    {
        var root = Directory.CreateTempSubdirectory("svl-stage-");
        try
        {
            var staging = root.CreateSubdirectory("_staging");
            var cleanup = typeof(ModpackInstallService).GetMethod("RemoveEmptyModStagingRoot",
                BindingFlags.NonPublic | BindingFlags.Static)!;
            var backup = staging.CreateSubdirectory("replace-recovery");
            File.WriteAllText(Path.Combine(backup.FullName, "old.txt"), "keep");
            cleanup.Invoke(null, [root.FullName]);
            Assert.IsTrue(File.Exists(Path.Combine(backup.FullName, "old.txt")));
            backup.Delete(true);
            cleanup.Invoke(null, [root.FullName]);
            Assert.IsFalse(Directory.Exists(staging.FullName));
        }
        finally { root.Delete(true); }
    }
}
