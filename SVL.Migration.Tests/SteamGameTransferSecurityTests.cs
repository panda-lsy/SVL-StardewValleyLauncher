using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Models;
using SVL.Avalonia.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class SteamGameTransferSecurityTests
{
    [TestMethod]
    public void LoginCommand_ContainsOnlyAccountNameNotSensitiveFields()
    {
        var args = SteamCmdService.BuildLoginArgs("test account");
        Assert.AreEqual("+login \"test account\"", args);
        Assert.IsFalse(args.Contains("password", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(args.Contains("guard", StringComparison.OrdinalIgnoreCase));
    }

    [DataTestMethod]
    [DataRow("login my-account my-password")]
    [DataRow("+login user pass")]
    [DataRow("app_info_print 413150 +login user password")]
    [DataRow("set_steam_guard_code TEST123")]
    public void CustomConsole_RejectsCredentialCommands(string command)
    {
        Assert.IsTrue(SteamCmdService.IsCredentialBearingCustomCommand(command));
    }

    [DataTestMethod]
    [DataRow("app_info_print 413150")]
    [DataRow("download_depot 413150 413151")]
    [DataRow("quit")]
    public void CustomConsole_AllowsNonSecretCommands(string command)
    {
        Assert.IsFalse(SteamCmdService.IsCredentialBearingCustomCommand(command));
    }

    [TestMethod]
    public void LoginInput_IsOnlySubmittedForExplicitPrompts()
    {
        Assert.IsTrue(SteamCmdService.IsSteamPasswordPrompt("Please enter your password: "));
        Assert.IsTrue(SteamCmdService.IsSteamPasswordPrompt("Password:"));
        Assert.IsFalse(SteamCmdService.IsSteamPasswordPrompt("Login successful"));
        Assert.IsFalse(SteamCmdService.IsSteamPasswordPrompt("Password credentials saved"));
        Assert.IsTrue(SteamCmdService.IsSteamGuardPrompt("Steam Guard code: "));
        Assert.IsTrue(SteamCmdService.IsSteamGuardPrompt("Please enter your Steam Guard code"));
        Assert.IsFalse(SteamCmdService.IsSteamGuardPrompt("Steam Guard code provided"));
        Assert.IsFalse(SteamCmdService.IsSteamGuardPrompt("Waiting for user info...OK"));
    }

    [TestMethod]
    public async Task DepotManifest_RejectsCommandInjectionWithoutRunningSteam()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "svl-steam-security-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            // SteamCmdService 对 Windows 只检测此可执行文件的存在。
            // 本测试不会执行任何外部程序，也不使用 Steam 帐号。
            File.WriteAllText(Path.Combine(root, "steamcmd.exe"), "fixture");
            var store = new AppUserSettingsStore(Path.Combine(root, "settings"));
            var service = new SteamCmdService(new HttpDownloadService(store), root);
            var destination = Path.Combine(root, "game");
            var result = await service.DownloadGameDepotAsync("test", "1 +quit", destination);
            Assert.IsFalse(result.Success);
            StringAssert.Contains(result.Message, "Manifest ID");
            Assert.IsFalse(Directory.Exists(destination));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }
}
