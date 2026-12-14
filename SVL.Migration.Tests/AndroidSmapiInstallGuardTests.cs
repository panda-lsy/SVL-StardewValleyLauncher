using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class AndroidSmapiInstallGuardTests
{
    [TestMethod]
    public async Task AndroidInstaller_ShouldRejectBeforeChangingAnExistingVersion()
    {
        var root = Path.Combine(Path.GetTempPath(), "svl-android-smapi-guard-" + Guid.NewGuid().ToString("N"));
        var game = Path.Combine(root, "game");
        var version = Path.Combine(game, "versions", "existing");
        Directory.CreateDirectory(version);
        var sentinel = Path.Combine(version, "keep-me.txt");
        var archive = Path.Combine(root, "smapi.zip");
        await File.WriteAllTextAsync(sentinel, "existing data");
        await File.WriteAllTextAsync(archive, "test archive");
        try
        {
            var installer = new SmapiInstallService(() => true);
            var result = await installer.InstallFromZipAsync(archive, game, "existing", updateExisting: true);
            Assert.IsFalse(result.IsSuccess);
            StringAssert.Contains(result.Message, "Android");
            Assert.AreEqual("existing data", await File.ReadAllTextAsync(sentinel));
            Assert.IsTrue(File.Exists(archive));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
