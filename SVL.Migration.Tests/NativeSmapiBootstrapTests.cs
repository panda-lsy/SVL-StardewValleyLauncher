#nullable enable
using System.Runtime.Loader;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Android;
using SVL.Core.Platform.IO;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class NativeSmapiBootstrapTests
{
    [TestMethod]
    public async Task MarkerOrVersionAloneCannotAuthorizeExecution()
    {
        var root = Directory.CreateTempSubdirectory("svl-native-fake-");
        try
        {
            using var zip = AndroidSmapiBundleTests.CreateZip("", true);
            var runtime = await AndroidSmapiBundle.PrepareAsync(zip, root.FullName);
            Assert.ThrowsException<InvalidDataException>(() => NativeSmapiBootstrap.Verify(runtime.Directory, default));
            Assert.ThrowsException<OperationCanceledException>(() =>
                NativeSmapiBootstrap.Verify(runtime.Directory, new CancellationToken(true)));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task OptionalPinnedAndroid4321_InitializesPrivatePathsWithoutGameOrMods()
    {
        var path = Environment.GetEnvironmentVariable("SVL_TEST_ANDROID_SMAPI_ZIP");
        if (!File.Exists(path)) Assert.Inconclusive("Set SVL_TEST_ANDROID_SMAPI_ZIP to Android SMAPI 4.3.2.1.");
        var root = Directory.CreateTempSubdirectory("svl-native-real-");
        try
        {
            await using var zip = File.OpenRead(path!);
            var runtime = await AndroidSmapiBundle.PrepareAsync(zip, root.FullName);
            if (runtime.Version != new Version(4, 3, 2, 1)) Assert.Inconclusive("Requires 4.3.2.1.");
            var original = Path.Combine(runtime.Directory, "StardewModdingAPI.dll");
            var hash = SHA256.HashData(File.ReadAllBytes(original));
            var paths = new List<string>();
            for (var i = 0; i < 2; i++)
            {
                NativeSmapiBootstrap.Verify(runtime.Directory, default, (asm, instance) =>
                {
                    Assert.IsTrue(AssemblyLoadContext.GetLoadContext(asm)!.IsCollectible);
                    Assert.AreEqual(string.Empty, asm.Location);
                    Assert.IsFalse(File.Exists(Path.Combine(instance, "StardewModdingAPI.dll")));
                    paths.Add(instance);
                    Assert.AreNotEqual(runtime.Directory, instance);
                    Assert.IsFalse(Directory.Exists(Path.Combine(instance, "Mods")));
                    Assert.IsFalse(Directory.Exists(Path.Combine(instance, "Saves")));
                    Assert.IsTrue(File.Exists(Path.Combine(instance, "smapi-internal", "config.json")));
                });
                Assert.IsFalse(Directory.Exists(paths[i]));
            }
            Assert.AreNotEqual(paths[0], paths[1]);
            string? failed = null;
            Assert.ThrowsException<OperationCanceledException>(() =>
                NativeSmapiBootstrap.Verify(runtime.Directory, default, (_, instance) =>
                {
                    failed = instance;
                    throw new OperationCanceledException();
                }));
            Assert.IsNotNull(failed);
            Assert.IsFalse(Directory.Exists(failed));
            CollectionAssert.AreEqual(hash, SHA256.HashData(File.ReadAllBytes(original)));
            using (var stream = File.OpenWrite(original)) stream.WriteByte(0);
            Assert.ThrowsException<InvalidDataException>(() => NativeSmapiBootstrap.Verify(runtime.Directory, default));
        }
        finally { root.Delete(true); }
    }
}
