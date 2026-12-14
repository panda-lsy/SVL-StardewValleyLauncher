using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class AndroidPcGameBinaryInspectorTests
{
    private string _root = null!;

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "svl-pc-host-inspection-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [TestMethod]
    public void MissingGameFiles_IsRejectedWithoutExecutingAnything()
    {
        var result = AndroidPcGameBinaryInspector.Inspect(_root);
        Assert.IsFalse(result.GameFilesPresent);
        Assert.IsFalse(result.IsEligibleForHostIntegration);
        StringAssert.Contains(result.Summary, "Content");
    }

    [TestMethod]
    public void InvalidDll_IsHandledAsDataNotLoadedAsCode()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Content"));
        File.WriteAllText(Path.Combine(_root, "StardewValley.GameData.dll"), "fake game data");
        File.WriteAllText(Path.Combine(_root, "Stardew Valley.dll"), "invalid PE - do not execute");
        var result = AndroidPcGameBinaryInspector.Inspect(_root);
        Assert.IsTrue(result.GameFilesPresent);
        Assert.IsFalse(result.IsManagedAssembly);
        Assert.IsFalse(result.IsEligibleForHostIntegration);
        Assert.IsTrue(result.Problems.Count > 0);
    }

    [TestMethod]
    public void ManagedButNonMonoGameAssembly_RequiresFurtherCompatibilityChecks()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Content"));
        File.WriteAllText(Path.Combine(_root, "StardewValley.GameData.dll"), "fake game data");
        File.Copy(typeof(AndroidPcGameBinaryInspector).Assembly.Location,
            Path.Combine(_root, "Stardew Valley.dll"));
        var result = AndroidPcGameBinaryInspector.Inspect(_root);
        Assert.IsTrue(result.GameFilesPresent);
        Assert.IsTrue(result.IsManagedAssembly);
        Assert.IsFalse(result.IsEligibleForHostIntegration);
        Assert.IsTrue(result.AssemblyReferences.Count > 0);
        StringAssert.Contains(result.Summary, "MonoGame");
    }
}
