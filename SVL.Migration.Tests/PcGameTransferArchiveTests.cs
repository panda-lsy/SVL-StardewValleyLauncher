using System.IO.Compression;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.IO;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class PcGameTransferArchiveTests
{
    private static string CreateFixture(string root)
    {
        var game = Path.Combine(root, "game");
        Directory.CreateDirectory(Path.Combine(game, "Content", "Data"));
        Directory.CreateDirectory(Path.Combine(game, "Content", "XACT"));
        Directory.CreateDirectory(Path.Combine(game, "Mods", "PrivateMod"));
        Directory.CreateDirectory(Path.Combine(game, "config"));
        Directory.CreateDirectory(Path.Combine(game, "userdata"));
        File.WriteAllText(Path.Combine(game, "Stardew Valley.dll"), "game binary test fixture");
        File.WriteAllText(Path.Combine(game, "StardewValley.GameData.dll"), "game data fixture");
        File.WriteAllText(Path.Combine(game, "Steamworks.NET.dll"), "runtime dependency");
        File.WriteAllText(Path.Combine(game, "Content", "Data", "Objects.xnb"), "xnb fixture");
        File.WriteAllText(Path.Combine(game, "Content", "XACT", "FarmerSounds.xgs"), "xact fixture");
        File.WriteAllText(Path.Combine(game, "Mods", "PrivateMod", "secret.txt"), "do not export");
        File.WriteAllText(Path.Combine(game, "config", "loginusers.vdf"), "credential data");
        File.WriteAllText(Path.Combine(game, "userdata", "config.vdf"), "user data");
        File.WriteAllText(Path.Combine(game, "steamcmd.exe"), "client not the game");
        File.WriteAllText(Path.Combine(game, "nexus-token.json"), "synthetic private value");
        File.WriteAllText(Path.Combine(game, "Content", "private.json"), "synthetic private value");
        return game;
    }

    [TestMethod]
    public async Task DesktopExport_CanBeImportedByAndroidWithoutAccountData()
    {
        var root = Path.Combine(Path.GetTempPath(), "svl-steam-transfer-" + Guid.NewGuid().ToString("N"));
        try
        {
            var game = CreateFixture(root);
            var zip = Path.Combine(root, "transfer.zip");
            var result = await PcGameTransferArchive.ExportAsync(game, zip);
            Assert.AreEqual(zip, result);
            using (var archive = ZipFile.OpenRead(zip))
            {
                var names = archive.Entries.Select(e => e.FullName).ToList();
                CollectionAssert.Contains(names, "Stardew Valley.dll");
                CollectionAssert.Contains(names, "StardewValley.GameData.dll");
                CollectionAssert.Contains(names, "Steamworks.NET.dll");
                CollectionAssert.Contains(names, "Content/Data/Objects.xnb");
                CollectionAssert.Contains(names, "Content/XACT/FarmerSounds.xgs");
                Assert.IsFalse(names.Any(n =>
                    n.Contains("loginusers", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("userdata", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("Mods/", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("steamcmd", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("nexus-token", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("private.json", StringComparison.OrdinalIgnoreCase)));
            }
            await using var input = File.OpenRead(zip);
            var imported = await GameArchiveImporter.ImportZipAsync(input, Path.Combine(root, "android"));
            Assert.IsTrue(File.Exists(Path.Combine(imported, "Stardew Valley.dll")));
            Assert.IsTrue(File.Exists(Path.Combine(imported, "Content", "Data", "Objects.xnb")));
            Assert.IsFalse(Directory.Exists(Path.Combine(imported, "config")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task Export_RejectsIncompleteContentAndAvoidsOverwritingExistingZip()
    {
        var root = Path.Combine(Path.GetTempPath(), "svl-steam-transfer-" + Guid.NewGuid().ToString("N"));
        try
        {
            var game = CreateFixture(root);
            var zip = Path.Combine(root, "transfer.zip");
            File.WriteAllText(zip, "do not overwrite");
            await Assert.ThrowsExceptionAsync<IOException>(async () =>
                await PcGameTransferArchive.ExportAsync(game, zip));
            Assert.AreEqual("do not overwrite", File.ReadAllText(zip));
            File.Delete(zip);
            File.Delete(Path.Combine(game, "StardewValley.GameData.dll"));
            await Assert.ThrowsExceptionAsync<InvalidDataException>(async () =>
                await PcGameTransferArchive.ExportAsync(game, zip));
            Assert.IsFalse(File.Exists(zip));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    /// <summary>
    /// 只有用户显式提供本地正版游戏与 F:/Desktop 等具备空间的临时根时才运行。
    /// 直接用真实 3500+ XNB 和游戏 DLL 验证 Steam 导出 ZIP -> Android 导入器。
    /// 完成后仅清除本次随机创建的 QA 暂存目录，不保留或分发游戏压缩包。
    /// </summary>
    [TestMethod]
    public async Task OptionalOwnedPcGame_FullZipAndroidImportRoundTrip()
    {
        var source = Environment.GetEnvironmentVariable("SVL_REAL_GAME_DIRECTORY");
        var scratchRoot = Environment.GetEnvironmentVariable("SVL_STEAM_TRANSFER_QA_ROOT");
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(scratchRoot))
        {
            Assert.Inconclusive("需显式提供真实正版游戏和具有足够空间的 QA 临时目录。");
            return;
        }
        Assert.IsTrue(PcGameTransferArchive.IsPcGameDirectory(source));
        Directory.CreateDirectory(scratchRoot);
        var scratch = Path.Combine(scratchRoot, ".svl-steam-transfer-qa-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            var zip = Path.Combine(scratch, "owned-pc-game.zip");
            await PcGameTransferArchive.ExportAsync(source, zip);
            using (var archive = ZipFile.OpenRead(zip))
            {
                Assert.IsTrue(archive.Entries.Count(x => x.FullName.EndsWith(".xnb",
                    StringComparison.OrdinalIgnoreCase)) > 3000);
                Assert.IsFalse(archive.Entries.Any(x =>
                    x.FullName.Contains("/Mods/", StringComparison.OrdinalIgnoreCase) ||
                    x.FullName.Contains("loginusers.vdf", StringComparison.OrdinalIgnoreCase)));
            }
            await using var input = File.OpenRead(zip);
            var imported = await GameArchiveImporter.ImportZipAsync(input, Path.Combine(scratch, "android"));
            foreach (var file in new[]
            {
                "Stardew Valley.dll",
                "StardewValley.GameData.dll",
                Path.Combine("Content", "Data", "Objects.xnb")
            })
            {
                var ownedFile = Path.Combine(source, file);
                var transferredFile = Path.Combine(imported, file);
                Assert.IsTrue(File.Exists(transferredFile), file);
                Assert.AreEqual(new FileInfo(ownedFile).Length, new FileInfo(transferredFile).Length);
            }
        }
        finally
        {
            // 只删除当前测试自己生成的随机暂存目录；绝不碰用户原游戏。
            if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
        }
    }

    [TestMethod]
    public async Task Export_RejectsWritingZipIntoSourceDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "svl-steam-transfer-" + Guid.NewGuid().ToString("N"));
        try
        {
            var game = CreateFixture(root);
            await Assert.ThrowsExceptionAsync<IOException>(async () =>
                await PcGameTransferArchive.ExportAsync(game, Path.Combine(game, "copy.zip")));
            Assert.IsFalse(File.Exists(Path.Combine(game, "copy.zip")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }
}
