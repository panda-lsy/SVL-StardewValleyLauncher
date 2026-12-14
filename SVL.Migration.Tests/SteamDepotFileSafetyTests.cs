using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class SteamDepotFileSafetyTests
{
    [DataTestMethod]
    [DataRow("Content/Animals/BabyBlue Chicken.xnb", "Content/Animals/BabyBlue Chicken.xnb")]
    [DataRow("Content\\Data\\Crops.xnb", "Content/Data/Crops.xnb")]
    [DataRow("Stardew Valley.dll", "Stardew Valley.dll")]
    public void NormalizesWindowsDepotRelativeNames(string input, string expected)
    {
        Assert.AreEqual(expected, SteamDepotFileSafety.NormalizeRelativeFile(input));
    }

    [DataTestMethod]
    [DataRow("../outside.dll")]
    [DataRow("Content/../outside.dll")]
    [DataRow("Content/./Objects.xnb")]
    [DataRow("/sdcard/steal")]
    [DataRow("C:\\Windows\\system32\\test")]
    [DataRow("Content//fake.xnb")]
    [DataRow("Content\\..\\test.xnb")]
    [DataRow("Content:ads")]
    [DataRow("Content/file\0bad")]
    [DataRow("")]
    public void RejectsTraversalOrUnsafePaths(string name)
    {
        try
        {
            SteamDepotFileSafety.NormalizeRelativeFile(name);
            Assert.Fail("危险文件路径应被拒绝：" + name);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
        {
            // 已拒绝危险输入。
        }
    }

    [TestMethod]
    public void AlwaysKeepsDepotFilesWithinProvidedRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "steam-guard-test-" + Guid.NewGuid().ToString("N"));
        var full = SteamDepotFileSafety.GetFullDestination(root, "Content/Data/Objects.xnb");
        Assert.IsTrue(full.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
    }

    [TestMethod]
    public void DetectsPreExistingSymbolicFileWhenSupported()
    {
        var root = Path.Combine(Path.GetTempPath(), "steam-svl-links-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var actual = Path.Combine(root, "target");
            File.WriteAllText(actual, "test");
            try
            {
                File.CreateSymbolicLink(Path.Combine(root, "link"), actual);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                Assert.Inconclusive("此环境不支持创建符号链接。");
                return;
            }
            Assert.ThrowsException<InvalidDataException>(() =>
                SteamDepotFileSafety.EnsureNoLinksAlongPath(root, "link"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
