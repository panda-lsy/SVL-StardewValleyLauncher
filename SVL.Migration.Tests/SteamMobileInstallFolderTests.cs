#nullable enable
using System.Text;
using static SVL.Avalonia.Services.SteamMobileInstallFolder;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class SteamMobileInstallFolderTests
{
    private const ulong ManifestId = 4131510000000000000UL;
    private const string VersionFolder = "Stardew Valley - 4131510000000000000";

    [TestMethod]
    public async Task CopiesOnlyVerifiedFilesAndKeepsTheirNamesAndFolders()
    {
        var source = MakeSource();
        try
        {
            var destination = new MemoryFolder("Downloads");
            using var selection = new SteamMobileInstallFolder(destination);
            var display = await selection.CopyFromAsync(source, ManifestId,
                ["Stardew Valley.dll", "LICENSE", "Content\\Maps\\Farm.xnb"]);

            Assert.AreEqual($"Downloads / {VersionFolder}", display);
            var game = (MemoryFolder)destination.Items[VersionFolder];
            CollectionAssert.AreEquivalent(new[] { "Stardew Valley.dll", "LICENSE", "Content" }, game.Items.Keys.ToArray());
            Assert.AreEqual("game", ((MemoryFile)game.Items["Stardew Valley.dll"]).Contents);
            Assert.AreEqual("license", ((MemoryFile)game.Items["LICENSE"]).Contents);
            var content = (MemoryFolder)game.Items["Content"];
            var maps = (MemoryFolder)content.Items["Maps"];
            Assert.AreEqual("map", ((MemoryFile)maps.Items["Farm.xnb"]).Contents);
            Assert.IsTrue(File.Exists(Path.Combine(source, "Mods", "personal.txt")));
        }
        finally { Directory.Delete(source, recursive: true); }
    }

    [TestMethod]
    public async Task RejectsExistingDestinationWithoutTouchingIt()
    {
        var source = MakeSource();
        try
        {
            var destination = new MemoryFolder("Downloads");
            var previous = (MemoryFolder)(await destination.CreateFolderAsync(VersionFolder))!;
            await previous.CreateFileAsync("keep.txt");
            using var selection = new SteamMobileInstallFolder(destination);
            await Assert.ThrowsExceptionAsync<IOException>(() =>
                selection.CopyFromAsync(source, ManifestId, ["Stardew Valley.dll"]));
            Assert.AreSame(previous, destination.Items[VersionFolder]);
            CollectionAssert.AreEqual(new[] { "keep.txt" }, previous.Items.Keys.ToArray());
        }
        finally { Directory.Delete(source, recursive: true); }
    }

    [TestMethod]
    public async Task CancellationRollsBackCreatedItemsAndAllowsRetry()
    {
        var source = MakeSource();
        try
        {
            using var cancellation = new CancellationTokenSource();
            var destination = new MemoryFolder("Downloads");
            await destination.CreateFileAsync("keep.txt");
            destination.BeforeOpenWrite = name =>
            {
                if (name == "Farm.xnb") cancellation.Cancel();
            };
            using var selection = new SteamMobileInstallFolder(destination);
            try
            {
                await selection.CopyFromAsync(source, ManifestId,
                    ["Stardew Valley.dll", "Content/Maps/Farm.xnb"], cancellation.Token);
                Assert.Fail("取消后应退出另存。");
            }
            catch (OperationCanceledException) { }
            CollectionAssert.AreEqual(new[] { "keep.txt" }, destination.Items.Keys.ToArray());
            Assert.IsTrue(File.Exists(Path.Combine(source, "Content", "Maps", "Farm.xnb")));
            await selection.CopyFromAsync(source, ManifestId, ["Stardew Valley.dll", "Content/Maps/Farm.xnb"]);
            Assert.IsTrue(destination.Items.ContainsKey(VersionFolder));
        }
        finally { Directory.Delete(source, recursive: true); }
    }

    [TestMethod]
    public async Task ProviderRenamingStopsTheCopyAndRemovesTheNewFolder()
    {
        var source = MakeSource();
        try
        {
            var destination = new MemoryFolder("Downloads") { TranslateName = name => name == "LICENSE" ? "LICENSE.bin" : name };
            using var selection = new SteamMobileInstallFolder(destination);
            await Assert.ThrowsExceptionAsync<IOException>(() => selection.CopyFromAsync(source, ManifestId, ["LICENSE"]));
            Assert.AreEqual(0, destination.Items.Count);
        }
        finally { Directory.Delete(source, recursive: true); }
    }

    [TestMethod]
    public async Task ManifestTraversalFailsBeforeCreatingTheDestination()
    {
        var source = MakeSource();
        try
        {
            var destination = new MemoryFolder("Downloads");
            using var selection = new SteamMobileInstallFolder(destination);
            await Assert.ThrowsExceptionAsync<InvalidDataException>(() =>
                selection.CopyFromAsync(source, ManifestId, ["Stardew Valley.dll", "../external.dll"]));
            Assert.AreEqual(0, destination.Items.Count);
        }
        finally { Directory.Delete(source, recursive: true); }
    }

    [DataTestMethod]
    [DataRow("content://com.android.externalstorage.documents/tree/primary%3ADownload%2FGames", true)]
    [DataRow("content://com.android.externalstorage.documents/tree/ABCD-1234%3AGames", true)]
    [DataRow("content://com.example.cloud.documents/tree/drive", false)]
    [DataRow("file:///storage/emulated/0/Download/Games", false)]
    public void PickerAcceptsOnlyLocalStorageTreeUris(string uri, bool expected) =>
        Assert.AreEqual(expected, SteamMobileInstallFolder.IsLocalAndroidTree(new Uri(uri)));

    private static string MakeSource()
    {
        var source = Path.Combine(Path.GetTempPath(), "svl-game-export-" + Guid.NewGuid().ToString("N"));
        var maps = Directory.CreateDirectory(Path.Combine(source, "Content", "Maps"));
        var mods = Directory.CreateDirectory(Path.Combine(source, "Mods"));
        File.WriteAllText(Path.Combine(source, "Stardew Valley.dll"), "game");
        File.WriteAllText(Path.Combine(source, "LICENSE"), "license");
        File.WriteAllText(Path.Combine(maps.FullName, "Farm.xnb"), "map");
        File.WriteAllText(Path.Combine(mods.FullName, "personal.txt"), "keep private");
        return source;
    }

    private abstract class MemoryItem(string name, MemoryFolder? parent) : IInstallItem
    {
        public string Name { get; } = name;
        protected MemoryFolder? Parent { get; } = parent;
        public Task DeleteAsync()
        {
            Parent?.Items.Remove(Name);
            return Task.CompletedTask;
        }
        public void Dispose() { }
    }

    private sealed class MemoryFolder(string name, MemoryFolder? parent = null) : MemoryItem(name, parent), IInstallFolder
    {
        public Dictionary<string, MemoryItem> Items { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Func<string, string>? TranslateName { get; init; } = parent?.TranslateName;
        public Action<string>? BeforeOpenWrite { get; set; } = parent?.BeforeOpenWrite;

        public Task<IInstallFile?> CreateFileAsync(string name)
        {
            var actual = TranslateName?.Invoke(name) ?? name;
            var file = new MemoryFile(actual, this);
            Items.Add(actual, file);
            return Task.FromResult<IInstallFile?>(file);
        }

        public Task<IInstallFolder?> CreateFolderAsync(string name)
        {
            var folder = new MemoryFolder(name, this);
            Items.Add(name, folder);
            return Task.FromResult<IInstallFolder?>(folder);
        }

        public async IAsyncEnumerable<string> GetItemNamesAsync()
        {
            foreach (var item in Items.Values) yield return item.Name;
            await Task.CompletedTask;
        }
    }

    private sealed class MemoryFile(string name, MemoryFolder parent) : MemoryItem(name, parent), IInstallFile
    {
        private readonly MemoryStream _data = new();
        public string Contents => Encoding.UTF8.GetString(_data.ToArray());
        public Task<Stream> OpenWriteAsync()
        {
            Parent?.BeforeOpenWrite?.Invoke(Name);
            return Task.FromResult<Stream>(_data);
        }
    }
}
