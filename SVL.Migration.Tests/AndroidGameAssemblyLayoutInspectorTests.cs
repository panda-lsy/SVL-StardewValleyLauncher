using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class AndroidGameAssemblyLayoutInspectorTests
{
    [TestMethod]
    public void DetectsAssemblyStoreV2WithoutReadingGameBinary()
    {
        var result = AndroidGameAssemblyLayoutInspector.Inspect([
            "AndroidManifest.xml", "assets/Content/foo.xnb",
            "lib/arm64-v8a/libassemblies.arm64-v8a.blob.so",
            "lib/arm64-v8a/libmonodroid.so",
            "lib/x86_64/libassemblies.x86_64.blob.so"
        ]);
        Assert.AreEqual(AndroidGameAssemblyLayout.AssemblyStoreV2, result.Layout);
        CollectionAssert.AreEquivalent(new[] { "arm64-v8a", "x86_64" }, result.Architectures.ToArray());
        Assert.AreEqual(5, result.EntriesInspected);
    }

    [TestMethod]
    public void DetectsOlderAssemblyStoreV1AndLooseDlls()
    {
        Assert.AreEqual(AndroidGameAssemblyLayout.AssemblyStoreV1,
            AndroidGameAssemblyLayoutInspector.Inspect([
                "assemblies/assemblies.arm64_v8a.blob"
            ]).Layout);
        Assert.AreEqual(AndroidGameAssemblyLayout.LooseAssemblies,
            AndroidGameAssemblyLayoutInspector.Inspect([
                "assemblies/MonoGame.Framework.dll", "assemblies/StardewValley.dll"
            ]).Layout);
    }

    [TestMethod]
    public void UnknownLayoutDoesNotMistakeNativeLibrariesForManagedGame()
    {
        var result = AndroidGameAssemblyLayoutInspector.Inspect([
            "lib/arm64-v8a/libmonosgen-2.0.so",
            "lib/arm64-v8a/libxamarin-app.so",
            "assets/Content/file.xnb"
        ]);
        Assert.AreEqual(AndroidGameAssemblyLayout.Unknown, result.Layout);
        Assert.IsFalse(result.HasMonoGameAssemblyFile);
    }
}
