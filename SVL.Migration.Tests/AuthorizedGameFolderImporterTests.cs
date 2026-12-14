#nullable enable
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class AuthorizedGameFolderImporterTests
{
    [TestMethod]
    public async Task CopiesAuthorizedFolderIntoNewPrivateInstance()
    {
        var root = Path.Combine(Path.GetTempPath(), "svl-folder-import-" + Guid.NewGuid().ToString("N"));
        var source = GameFolder();
        try
        {
            var imported = await AuthorizedGameFolderImporter.ImportAsync(source, root);
            Assert.AreEqual("fixture", await File.ReadAllTextAsync(Path.Combine(imported, "Stardew Valley.dll")));
            Assert.IsTrue(File.Exists(Path.Combine(imported, "Content", "Data", "test.xnb")));
            Assert.AreEqual(1, Directory.GetDirectories(root).Length);
            Assert.AreEqual(3, source.Items.Count, "导入不能修改授权源目录");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task RejectsUnsafeNamesAndRemovesOnlyItsOwnStagingFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), "svl-folder-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var sentinel = Path.Combine(root, "existing.txt");
        File.WriteAllText(sentinel, "keep");
        var source = GameFolder();
        source.Items.Add(new MemoryFile("../escape", "bad"));
        try
        {
            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => AuthorizedGameFolderImporter.ImportAsync(source, root));
            Assert.AreEqual("keep", File.ReadAllText(sentinel));
            Assert.AreEqual(0, Directory.GetDirectories(root).Length);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task CancelDuringCopyCleansStagingAndKeepsExistingFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "svl-folder-cancel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "existing.txt"), "keep");
        using var cancellation = new CancellationTokenSource();
        var source = GameFolder();
        source.Items[0] = new CancellingFile(cancellation);
        try
        {
            try
            {
                await AuthorizedGameFolderImporter.ImportAsync(source, root, cancellationToken: cancellation.Token);
                Assert.Fail("取消后不应继续完成导入。");
            }
            catch (OperationCanceledException) { }
            Assert.AreEqual("keep", File.ReadAllText(Path.Combine(root, "existing.txt")));
            Assert.AreEqual(0, Directory.GetDirectories(root).Length);
        }
        finally { Directory.Delete(root, true); }
    }

    private static MemoryFolder GameFolder() => new("Game")
    {
        Items =
        [
            new MemoryFile("Stardew Valley.dll", "fixture"),
            new MemoryFile("StardewValley.GameData.dll", "fixture"),
            new MemoryFolder("Content") { Items = [new MemoryFolder("Data") { Items = [new MemoryFile("test.xnb", "fixture")] }] }
        ]
    };

    private sealed class MemoryFolder(string name) : IAuthorizedGameEntry, IAuthorizedGameFolder
    {
        public string Name { get; } = name;
        public IAuthorizedGameFolder Folder => this;
        public List<IAuthorizedGameEntry> Items { get; set; } = [];
        public async IAsyncEnumerable<IAuthorizedGameEntry> GetItemsAsync()
        {
            foreach (var item in Items) yield return item;
            await Task.CompletedTask;
        }
        public Task<Stream> OpenReadAsync() => throw new NotSupportedException();
        public void Dispose() { }
    }

    private sealed class MemoryFile(string name, string content) : IAuthorizedGameEntry
    {
        public string Name { get; } = name;
        public IAuthorizedGameFolder? Folder => null;
        public Task<Stream> OpenReadAsync() => Task.FromResult<Stream>(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content)));
        public void Dispose() { }
    }

    private sealed class CancellingFile(CancellationTokenSource source) : IAuthorizedGameEntry
    {
        public string Name => "Stardew Valley.dll";
        public IAuthorizedGameFolder? Folder => null;
        public Task<Stream> OpenReadAsync()
        {
            source.Cancel();
            return Task.FromResult<Stream>(new MemoryStream([1]));
        }
        public void Dispose() { }
    }
}
