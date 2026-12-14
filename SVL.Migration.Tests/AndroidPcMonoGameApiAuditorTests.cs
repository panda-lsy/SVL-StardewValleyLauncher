using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class AndroidPcMonoGameApiAuditorTests
{
    private string _root = null!;

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "svl-mg-audit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [TestMethod]
    public void MissingAssemblies_ReportMissingInputsWithoutExecuting()
    {
        var audit = AndroidPcMonoGameApiAuditor.Inspect(_root, Path.Combine(_root, "missing-android.dll"));
        Assert.IsFalse(audit.Audited);
        Assert.AreEqual(0, audit.ReferencedTypeCount);
        Assert.IsTrue(audit.Warnings.Count > 0);
        StringAssert.Contains(audit.ToDiagnosticText(), "只读");
    }

    [TestMethod]
    public void ManagedNonGameAssemblies_ReturnNonLaunchableAudit()
    {
        var fake = typeof(AndroidPcMonoGameApiAuditor).Assembly.Location;
        File.Copy(fake, Path.Combine(_root, "Stardew Valley.dll"));
        File.Copy(fake, Path.Combine(_root, "MonoGame.Framework.dll"));
        var audit = AndroidPcMonoGameApiAuditor.Inspect(_root, fake);
        Assert.IsFalse(audit.Audited);
        Assert.AreEqual(0, audit.ReferencedTypeCount);
        Assert.IsNotNull(audit.PcMonoGameAssemblyVersion);
        Assert.IsNotNull(audit.AndroidMonoGameAssemblyVersion);
    }

    [TestMethod]
    public void OptionalLocallyOwnedGame_CanCompareAgainstOfficialMonoGameAndroid()
    {
        var game = Environment.GetEnvironmentVariable("SVL_REAL_GAME_DIRECTORY");
        var android = Environment.GetEnvironmentVariable("SVL_ANDROID_MONOGAME_DLL");
        if (string.IsNullOrWhiteSpace(game) || string.IsNullOrWhiteSpace(android))
            return;

        var audit = AndroidPcMonoGameApiAuditor.Inspect(game, android);
        Console.WriteLine(audit.ToDiagnosticText(55));
        Assert.IsTrue(audit.Audited, "输入应为有效的真实游戏程序集和官方 MonoGame Android DLL");
        Assert.IsTrue(audit.ReferencedTypeCount > 0);
        Assert.IsTrue(audit.ReferencedMemberCount > 0);
        Assert.IsNotNull(audit.GameVersion);
        Assert.IsNotNull(audit.DesktopMonoGamePackage);
    }
}
