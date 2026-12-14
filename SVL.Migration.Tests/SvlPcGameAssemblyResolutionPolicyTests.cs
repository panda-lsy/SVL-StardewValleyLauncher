using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class SvlPcGameAssemblyResolutionPolicyTests
{
    [DataTestMethod]
    [DataRow("System.Data.HashFunction.Interfaces")]
    [DataRow("System.Data.HashFunction.Core")]
    [DataRow("System.Data.HashFunction.xxHash")]
    [DataRow("xTile")]
    [DataRow("Lidgren.Network")]
    [DataRow("StardewValley.GameData")]
    public void ExplicitPrivateGameDependenciesAreAllowed(string name)
    {
        Assert.IsTrue(SvlPcGameAssemblyResolutionPolicy.CanResolveFromPrivateGameDirectory(name), name);
    }

    [DataTestMethod]
    [DataRow("MonoGame.Framework")]
    [DataRow("System.Runtime")]
    [DataRow("System.Private.CoreLib")]
    [DataRow("System.Net.Http")]
    [DataRow("Microsoft.CSharp")]
    [DataRow("Android.Runtime")]
    [DataRow("Java.Interop")]
    [DataRow("SkiaSharp")]
    [DataRow("../evil")]
    [DataRow("System.Data.HashFunction.Evil")]
    [DataRow("C:\\outside")]
    [DataRow("")]
    public void AndroidRuntimeOrUnsafeAssembliesAreNeverLoadedFromPcFiles(string name)
    {
        Assert.IsFalse(SvlPcGameAssemblyResolutionPolicy.CanResolveFromPrivateGameDirectory(name), name);
    }
}
