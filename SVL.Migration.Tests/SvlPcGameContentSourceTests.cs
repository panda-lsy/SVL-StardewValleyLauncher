using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class SvlPcGameContentSourceTests
{
    private string _root = null!;
    private string _content = null!;

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "svl-xnb-" + Guid.NewGuid().ToString("N"));
        _content = Path.Combine(_root, "Content");
        Directory.CreateDirectory(Path.Combine(_content, "Animals"));
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private void WriteXnb(string relativePath, bool valid = true, uint declaredLength = 10)
    {
        var path = Path.Combine(_content, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[10];
        bytes[0] = valid ? (byte)'X' : (byte)'Z';
        bytes[1] = (byte)'N';
        bytes[2] = (byte)'B';
        bytes[3] = (byte)'w';
        bytes[4] = 5;
        bytes[5] = 0x80;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(6), declaredLength);
        File.WriteAllBytes(path, bytes);
    }

    [TestMethod]
    public void OpensCaseInsensitiveNestedXnbWithinOwnContent()
    {
        WriteXnb("Animals/BabyChicken.xnb");
        using var sourceStream = new SvlPcGameContentSource(_root).OpenXnb("animals\\babychicken");
        Assert.AreEqual((int)'X', sourceStream.ReadByte());
        var source = new SvlPcGameContentSource(_root);
        var header = source.ReadHeader("ANIMALS/BABYCHICKEN.XNB");
        Assert.AreEqual('w', header.Platform);
        Assert.AreEqual((byte)5, header.FormatVersion);
        Assert.IsTrue(header.IsCompressed);
        Assert.AreEqual(1, source.AssetCount);
    }

    [TestMethod]
    public void TinyStreamsReleaseFileBeforeDecodeAndNeverCacheReplacements()
    {
        WriteXnb("small.xnb");
        WriteXnb("big.xnb", declaredLength: 4097);
        using (var file = File.OpenWrite(Path.Combine(_content, "big.xnb"))) file.SetLength(4097);
        var source = new SvlPcGameContentSource(_root);
        using var small = source.OpenXnb("small");
        Assert.IsFalse(small.CanWrite);
        WriteXnb("small.xnb", valid: false);
        Assert.ThrowsException<InvalidDataException>(() => source.OpenXnb("small"));
        Assert.AreEqual((int)'X', small.ReadByte());
        using var big = source.OpenXnb("big");
        Assert.IsInstanceOfType<FileStream>(big);
        Assert.AreEqual(1, source.DetachedStreams);
    }

    [TestMethod]
    public void RejectsTraversalAndAbsolutePaths()
    {
        WriteXnb("Animals/BabyChicken.xnb");
        var source = new SvlPcGameContentSource(_root);
        Assert.ThrowsException<ArgumentException>(() => source.OpenXnb("../secret"));
        Assert.ThrowsException<ArgumentException>(() => source.OpenXnb("Animals/../../secret"));
        Assert.ThrowsException<ArgumentException>(() => source.OpenXnb("/etc/passwd"));
        Assert.ThrowsException<ArgumentException>(() => source.OpenXnb("C:\\secret"));
        Assert.ThrowsException<FileNotFoundException>(() => source.OpenXnb("Animals/unknown"));
    }

    [TestMethod]
    public void RejectsInvalidXnbHeaderAndDeclaredSize()
    {
        WriteXnb("Animals/Invalid.xnb", valid: false);
        WriteXnb("Animals/Length.xnb", declaredLength: 500);
        var source = new SvlPcGameContentSource(_root);
        Assert.ThrowsException<InvalidDataException>(() => source.ReadHeader("Animals/Invalid"));
        Assert.ThrowsException<InvalidDataException>(() => source.ReadHeader("Animals/Length"));
    }

    [TestMethod]
    public void CaseOnlyFilenameCollisionsAreRejected()
    {
        WriteXnb("Animals/Chicken.xnb");
        // Windows 下不允许两个仅大小写不同的文件并存；其他平台才运行冲突场景。
        if (OperatingSystem.IsWindows()) return;
        WriteXnb("Animals/chicken.xnb");
        Assert.ThrowsException<InvalidDataException>(() => new SvlPcGameContentSource(_root));
    }

    [TestMethod]
    public void OptionalOwnedGameHasReadableXnbResources()
    {
        var game = Environment.GetEnvironmentVariable("SVL_REAL_GAME_DIRECTORY");
        if (string.IsNullOrWhiteSpace(game)) return;
        var source = new SvlPcGameContentSource(game);
        Assert.IsTrue(source.AssetCount > 100, "真实 PC 游戏应包含大量 XNB 资源");
        var header = source.ReadHeader("Animals/BabyBlue Chicken");
        Console.WriteLine($"SVL 外部 XNB Content 挂载成功：{source.AssetCount} 个；示例头 XNB{header.Platform}, 版本 {header.FormatVersion}, 压缩={header.IsCompressed}");
        Assert.IsTrue(header.Platform is 'w' or 'x' or 'a');
    }

    [TestMethod]
    public void OptionalOwnedGame_ReopensXnbStreamsInParallelWithoutSharingPositions()
    {
        var game = Environment.GetEnvironmentVariable("SVL_REAL_GAME_DIRECTORY");
        if (string.IsNullOrWhiteSpace(game)) return;
        var source = new SvlPcGameContentSource(game);
        var keys = source.AssetNames.ToArray();
        Assert.IsTrue(keys.Length > 100);
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4 };
        for (var pass = 0; pass < 3; pass++)
        {
            Parallel.ForEach(keys, options, key =>
            {
                using var first = source.OpenXnb(key);
                using var second = source.OpenXnb(key + ".xnb");
                Assert.AreEqual(0L, first.Position);
                Assert.AreEqual((int)'X', first.ReadByte());
                Assert.AreEqual(0L, second.Position);
                Assert.AreEqual(first.Length, second.Length);
                Assert.AreEqual((int)'X', second.ReadByte());
                Assert.AreEqual((int)'N', first.ReadByte());
            });
        }
        Console.WriteLine($"XNB assets={keys.Length}; independent opens={keys.Length * 6}; detached={source.DetachedStreams}");
    }
}
