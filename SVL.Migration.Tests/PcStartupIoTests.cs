using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Android;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class PcStartupIoTests
{
    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task LargeDataReadsAreBoundedCheckedAndSingleUse(bool enabled)
    {
        var root = Directory.CreateTempSubdirectory("svl-data-json-");
        try
        {
            var dir = root.CreateSubdirectory("sample/assets/data");
            string Data(string name, int length)
            {
                var path = Path.Combine(dir.FullName, name);
                File.WriteAllText(path, new string(' ', length) + "{}");
                return path;
            }
            var large = Data("large.json", 200000);
            var changed = Data("changed.json", 140000);
            var huge = Data("skip.json", 4 * 1024 * 1024);
            var pack = Path.Combine(root.FullName, "sample", "content.json");
            File.Copy(large, pack);
            var small = Path.Combine(root.CreateSubdirectory("cp").FullName, "content.json");
            File.WriteAllText(small, "{\"标题\":\"春天\"}", System.Text.Encoding.Unicode);
            using var cache = new PcStartupJson(root.FullName, dataReads: enabled);
            cache.QueuePacks([large, changed, huge, pack, small]);
            await cache.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            File.WriteAllText(changed, "[]");
            Assert.AreEqual("[]", cache.Read(changed));
            Assert.AreEqual(File.ReadAllText(large), cache.Read(large));
            File.WriteAllText(large, "true");
            Assert.AreEqual("true", cache.Read(large));
            Assert.AreEqual(File.ReadAllText(pack), cache.Read(pack));
            Assert.AreEqual(File.ReadAllText(small), cache.Read(small));
            StringAssert.Contains(cache.Summary, enabled ? "dataHits=2;" : "dataHits=0;");
            StringAssert.Contains(cache.Summary, enabled ? "jsonHits=3/4;" : "jsonHits=1/1;");
            StringAssert.Contains(cache.Summary, enabled ? "textHits=3" : "textHits=0");
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void DefaultSerializerScopeDoesNotStartSpeculativeXmlWorkers()
    {
        using var scope = new PcStartupSerializers();
        PcStartupSerializers.Queue(typeof(object), [typeof(int)]);
        Assert.AreEqual(0, scope.PendingCount);
        Assert.IsNotNull(PcStartupSerializers.Create(typeof(object), [typeof(int)]));
        StringAssert.Contains(scope.Summary, "serializerHits=0/1");
    }

    [TestMethod]
    public void StartupSerializerAcceptsOnlyCompletedMatchingArgumentLists()
    {
        using var scope = new PcStartupSerializers(parallel: true);
        PcStartupSerializers.Queue(typeof(object), [typeof(int)]);
        var actual = PcStartupSerializers.Create(typeof(object), [typeof(string)]);
        Assert.IsNotNull(actual);
        StringAssert.Contains(scope.Summary, "serializerHits=0/1");
        scope.Dispose();
        Assert.IsNotNull(PcStartupSerializers.Create(typeof(string), []));
        StringAssert.Contains(scope.Summary, "serializerHits=0/1");
    }

    [TestMethod]
    public void LocalGameInitializerKeepsFieldOrderAndRejectsUnexpectedInstructions()
    {
        var game = Path.Combine(Environment.GetEnvironmentVariable("SVL_TEST_PC_GAME_DIR") ?? "", "Stardew Valley.dll");
        if (!File.Exists(game)) Assert.Inconclusive("Optional PC game assembly.");
        using var module = Mono.Cecil.ModuleDefinition.ReadModule(game);
        var code = module.GetType("StardewValley.SaveGame").Methods.Single(m => m.Name == ".cctor").Body.Instructions;
        var order = code.Where(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Stsfld).ToArray();
        var original = code[0].OpCode;
        code[0].OpCode = Mono.Cecil.Cil.OpCodes.Nop;
        Assert.IsFalse(PcStartupSerializers.Apply(module));
        code[0].OpCode = original;
        Assert.IsTrue(PcStartupSerializers.Apply(module, isolateReads: true));
        var helpers = module.GetType("StardewValley.SaveSerialization.SaveSerializer")
            .Methods.Where(m => m.Name.StartsWith("__SvlRead", StringComparison.Ordinal)).ToArray();
        Assert.AreEqual(5, helpers.Length);
        Assert.IsTrue(helpers.All(m => m.NoInlining && m.Body.Instructions.Count == 2));
        CollectionAssert.AreEqual(order.Select(i => i.Operand).ToArray(),
            helpers.Select(m => m.Body.Instructions[0].Operand).ToArray());
        CollectionAssert.AreEqual(order, code.Where(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Stsfld).ToArray());
        Assert.AreEqual(4, code.Count(i => i.Operand is Mono.Cecil.MethodReference { Name: "Queue" }));
        Assert.IsTrue(order.All(i => i.Previous.Operand is Mono.Cecil.MethodReference { Name: "Create" }));
        Assert.IsFalse(PcStartupSerializers.Apply(module));
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task JsonPrefetchHonorsEncodingChangesAndMissingFiles(bool compactReads)
    {
        var root = Directory.CreateTempSubdirectory("svl-json-");
        try
        {
            var dir = root.CreateSubdirectory("pack").FullName;
            var file = Path.Combine(dir, "content.json");
            var stale = Path.Combine(dir, "texture.json");
            var gone = Path.Combine(dir, "config.json");
            File.WriteAllText(file, "星露谷", System.Text.Encoding.Unicode);
            File.WriteAllText(stale, "first");
            File.WriteAllText(gone, "{}");
            var utf8 = Path.Combine(root.CreateSubdirectory("plain").FullName, "content.json");
            File.WriteAllText(utf8, "{\"text\":\"星露谷\"}");
            using var warm = new PcStartupJson(root.FullName, compactReads);
            warm.QueuePacks([file, stale, gone, utf8]);
            await warm.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(File.ReadAllText(file), warm.Read(file));
            Assert.AreEqual(File.ReadAllText(utf8), warm.Read(utf8));
            File.WriteAllText(stale, "updated");
            File.Delete(gone);
            Assert.AreEqual("updated", warm.Read(stale));
            Assert.ThrowsException<FileNotFoundException>(() => warm.Read(gone));
            StringAssert.Contains(warm.Summary, "jsonHits=2/4");
            StringAssert.Contains(warm.Summary, "jsonStale=2");
        }
        finally { root.Delete(true); }
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PngReuseUsesOnlyCurrentWalkAndFreshFiles(bool compactReads)
    {
        var root = Directory.CreateTempSubdirectory("svl-png-");
        try
        {
            var mods = root.CreateSubdirectory("Mods").FullName;
            var texture = Path.Combine(mods, "texture_1.png");
            var other = Path.Combine(mods, "portrait.png");
            var stale = Path.Combine(mods, "texture_2.png");
            var gone = Path.Combine(mods, "texture_3.png");
            var large = Path.Combine(mods, "texture_4.png");
            foreach (var name in new[] { texture, other, stale, gone }) File.WriteAllBytes(name, [1, 2]);
            File.WriteAllBytes(large, new byte[65537]);
            using (var warm = new PcStartupPng(mods, root.FullName, [texture, stale, other, gone, large], compactReads, cachePixels: true))
            {
                await warm.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                using (var first = warm.Open(texture))
                {
                    Assert.IsInstanceOfType<MemoryStream>(first);
                    Assert.AreEqual(1, first.ReadByte());
                }
                using (var a = warm.Open(texture))
                using (var b = warm.Open(texture))
                {
                    Assert.IsInstanceOfType<MemoryStream>(a);
                    Assert.IsFalse(a.CanWrite);
                    uint[] pixels = [42, 17];
                    warm.Remember(a, pixels, 2, 2); // Incorrect dimensions.
                    Assert.IsNull(warm.Reuse<uint>(b, out _, out _));
                    warm.Remember(a, pixels, 2, 1);
                    pixels[0] = 0;
                    var copy = warm.Reuse<uint>(b, out var width, out var height);
                    Assert.IsNotNull(copy);
                    Assert.AreEqual((2, 1), (width, height));
                    Assert.AreEqual(42u, copy[0]);
                    copy[0] = 99;
                    Assert.AreEqual(42u, warm.Reuse<uint>(a, out _, out _)![0]);
                    Assert.IsNull(warm.Reuse<byte>(a, out _, out _));
                    StringAssert.Contains(warm.Summary, "pixelHits=2; pixelBytes=8");
                    Assert.AreEqual(1, a.ReadByte());
                    Assert.AreEqual(1, b.ReadByte());
                    Assert.AreEqual(2, a.ReadByte());
                    StringAssert.Contains(warm.Summary, "pngReuses=2; pngPaths=1");
                }
                File.WriteAllBytes(texture, [9, 8, 7]);
                using (var modified = warm.Open(texture))
                {
                    Assert.IsInstanceOfType<FileStream>(modified);
                    Assert.IsNull(warm.Reuse<uint>(modified, out _, out _));
                    Assert.AreEqual(9, modified.ReadByte());
                }
                StringAssert.Contains(warm.Summary, "pngStale=1");
                using (var miss = warm.Open(other)) Assert.IsInstanceOfType<FileStream>(miss);
                using (var big = warm.Open(large)) Assert.IsInstanceOfType<FileStream>(big);
                File.WriteAllBytes(stale, [3, 4]);
                File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddMinutes(-5));
                using (var replaced = warm.Open(stale)) Assert.AreEqual(3, replaced.ReadByte());
                File.Delete(gone);
                Assert.ThrowsException<FileNotFoundException>(() => warm.Open(gone));
                await warm.SaveHistoryAsync();
            }
            // Hints cannot introduce paths absent from the current scan.
            using var repeat = new PcStartupPng(mods, root.FullName, [other, stale], !compactReads);
            await repeat.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            using (var learned = repeat.Open(other))
            {
                Assert.IsInstanceOfType<MemoryStream>(learned);
                repeat.Remember<uint>(learned, [1], 1, 1);
                Assert.IsNull(repeat.Reuse<uint>(learned, out _, out _));
            }
            using (var excluded = repeat.Open(texture)) Assert.IsInstanceOfType<FileStream>(excluded);
            repeat.Dispose();
            using (var released = repeat.Open(stale)) Assert.IsInstanceOfType<FileStream>(released);
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void SnapshotOnlyUsesUnchangedUnambiguousTopLevelPacks()
    {
        var root = Directory.CreateTempSubdirectory("svl-snapshot-");
        try
        {
            var pack = root.CreateSubdirectory("Pack");
            var empty = pack.CreateSubdirectory("Empty");
            var other = root.CreateSubdirectory("PackTwo");
            File.WriteAllText(Path.Combine(pack.FullName, "manifest.json"), "{}");
            File.WriteAllText(Path.Combine(other.FullName, "other.json"), "{}");
            var directories = new List<string>();
            var files = PcModFileWalk.TryList(root.FullName, threshold: 2, parallel: false, directories: directories);
            Assert.IsNotNull(files);
            CollectionAssert.AreEqual(files, PcModFileWalk.TryList(root.FullName, threshold: 2));
            var started = DateTime.UtcNow.AddMinutes(1);
            PcModFileWalk.Snapshot Snapshot(List<string> paths) => new(root.FullName, started, paths, directories);
            var snapshot = Snapshot(files);
            Assert.AreEqual(1, snapshot.TryPack(pack.FullName)!.Count);
            Assert.IsNull(snapshot.TryPack(other.FullName));
            Assert.IsNull(snapshot.TryPack(empty.FullName));
            foreach (var extra in new[] { "Manifest.JSON", "mod.dll", Path.Combine("Empty", "manifest.json") })
                Assert.IsNull(Snapshot([.. files, Path.Combine(pack.FullName, extra)]).TryPack(pack.FullName));
            Directory.SetLastWriteTimeUtc(empty.FullName, started.AddSeconds(10));
            Assert.IsNull(snapshot.TryPack(pack.FullName));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void WalkMatchesFullEnumerationIncludingHiddenExtensionlessAndNestedFiles()
    {
        var root = Directory.CreateTempSubdirectory("svl-walk-");
        try
        {
            foreach (var name in new[] { ".", ".hidden", "a", "b", "a/nested", "b/deeper/子目录" })
            {
                var dir = root.CreateSubdirectory(name);
                foreach (var file in new[] { "noext", ".dot", "manifest.json", "test.DLL", "a b.png" })
                    File.WriteAllText(Path.Combine(dir.FullName, file), "sample");
            }
            CollectionAssert.AreEqual(Directory.GetFiles(root.FullName, "*.*", SearchOption.AllDirectories),
                PcModFileWalk.TryList(root.FullName, threshold: 2));
            Assert.IsNull(PcModFileWalk.TryList(root.FullName));
            Assert.IsNull(PcModFileWalk.TryList(root.FullName, threshold: 2, limit: 12));
            Assert.IsNull(PcModFileWalk.TryList(Path.Combine(root.FullName, "missing")));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void ValidationIndexesRespectBoundariesAndAmbiguousNames()
    {
        var root = Path.GetFullPath("Mods");
        var dir = Path.Combine(root, "One");
        var file = Path.Combine("Assets", "Face.PNG");
        List<string> files = [Path.Combine(dir, "manifest.json"), Path.Combine(dir, file),
            Path.Combine(root, "OneMore", "other.dll")];
        var index = PcModFileWalk.TryIndex(root, dir, files);
        Assert.IsNotNull(index);
        Assert.AreEqual(2, index.Count);
        Assert.AreEqual(file, index[file.ToLowerInvariant()]);
        Assert.IsNull(PcModFileWalk.TryIndex(root, Path.Combine(root, "OneMore"), files));
        Assert.IsNull(PcModFileWalk.TryIndex(root, Path.Combine(dir, "Assets"), files));
        files.Add(Path.Combine(dir, file.ToLowerInvariant()));
        Assert.IsNull(PcModFileWalk.TryIndex(root, dir, files));
    }

    [TestMethod]
    public void LocalModTreeMatchesEveryOriginalPathInOrder()
    {
        var root = Environment.GetEnvironmentVariable("SVL_TEST_AT_MODS");
        if (!Directory.Exists(root)) Assert.Inconclusive("Optional large modpack.");
        var actual = PcModFileWalk.TryList(root);
        Assert.IsNotNull(actual);
        var expected = Directory.GetFiles(root, "*.*", SearchOption.AllDirectories);
        Assert.AreEqual(expected.Length, actual.Count);
        for (var i = 0; i < expected.Length; i++)
            Assert.AreEqual(expected[i], actual[i], $"Scan position {i}");
        foreach (var dir in Directory.EnumerateDirectories(root).Where(d =>
                     File.Exists(Path.Combine(d, "manifest.json")) && Directory.EnumerateFiles(d, "*.dll").Any()))
        {
            var index = PcModFileWalk.TryIndex(root, dir, actual);
            if (index == null) continue; // ambiguous case: fallback to SMAPI
            var paths = Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
            Assert.AreEqual(paths.Length, index.Count);
            foreach (var path in paths)
            {
                var relative = path[(dir.Length + 1)..];
                Assert.AreEqual(relative, index[relative]);
            }
        }
    }
}
