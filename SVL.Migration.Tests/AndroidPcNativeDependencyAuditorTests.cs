using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class AndroidPcNativeDependencyAuditorTests
{
    [TestMethod]
    public void MissingGameAssembly_NeverExecutesFiles()
    {
        var path = Path.Combine(Path.GetTempPath(), "svl-native-audit-" + Guid.NewGuid().ToString("N"));
        var result = AndroidPcNativeDependencyAuditor.Inspect(path);
        Assert.AreEqual(3, result.MissingAssemblies.Count);
        Assert.AreEqual(0, result.Imports.Count);
        Assert.IsFalse(result.HasUnresolvedDesktopLibraries);
    }

    [DataTestMethod]
    [DataRow("user32.dll", true)]
    [DataRow("Imm32.dll", true)]
    [DataRow("liblwjgl_lz4", true)]
    [DataRow("libSystem.dylib", true)]
    [DataRow("/usr/lib/libSystem.dylib", true)]
    [DataRow("libdl.so.2", true)]
    [DataRow("libSDL2.so", true)]
    [DataRow("XInput1_4.dll", true)]
    [DataRow("libopenal.so", false)]
    [DataRow("libandroid.so", false)]
    [DataRow("libEGL.so", false)]
    [DataRow("libGalaxy64.dll", true)]
    public void DesktopLibraries_AreIdentifiedWithoutFalseFlags(string name, bool desktop)
    {
        Assert.AreEqual(desktop, AndroidPcNativeDependencyAuditor.IsDesktopLibrary(name), name);
    }

    [TestMethod]
    public void LocallyOwnedGame_CanBeInspectedReadOnly()
    {
        var game = Environment.GetEnvironmentVariable("SVL_REAL_GAME_DIRECTORY");
        if (string.IsNullOrWhiteSpace(game)) return;
        var result = AndroidPcNativeDependencyAuditor.Inspect(game);
        Console.WriteLine(result.ToDiagnosticText());
        Assert.AreEqual(0, result.MissingAssemblies.Count);
        Assert.IsTrue(result.Imports.Count > 0, "真实桌面 MonoGame 应存在 P/Invoke");
    }
}
