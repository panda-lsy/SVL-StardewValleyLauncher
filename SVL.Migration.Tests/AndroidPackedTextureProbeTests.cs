using System.Buffers.Binary;
using System.Text;
using K4os.Compression.LZ4;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class AndroidPackedTextureProbeTests
{
    private static MemoryStream Fixture(uint width = (64u << 16) | 32u, uint height = (112u << 16) | 64u,
        int mipCount = 1, int pixelBytes = 8192, int declaredSize = 0, int format = 0)
    {
        using var body = new MemoryStream();
        using (var writer = new BinaryWriter(body, Encoding.UTF8, true))
        {
            writer.Write((byte)1);
            writer.Write("Microsoft.Xna.Framework.Content.Texture2DReader");
            writer.Write(0);
            writer.Write((byte)0);
            writer.Write((byte)1);
            writer.Write(format);
            writer.Write(width);
            writer.Write(height);
            writer.Write(mipCount);
            writer.Write(pixelBytes);
            writer.Write(Enumerable.Range(0, pixelBytes).Select(i => (byte)(i % 251)).ToArray());
        }
        var raw = body.ToArray();
        var compressed = new byte[LZ4Codec.MaximumOutputSize(raw.Length)];
        var bytes = LZ4Codec.Encode(raw, 0, raw.Length, compressed, 0, compressed.Length);
        var result = new MemoryStream();
        using (var writer = new BinaryWriter(result, Encoding.UTF8, true))
        {
            writer.Write("XNB"u8);
            writer.Write((byte)'a');
            writer.Write((byte)5);
            writer.Write((byte)0x40);
            writer.Write(bytes + 14);
            writer.Write(declaredSize == 0 ? raw.Length : declaredSize);
            writer.Write(compressed, 0, bytes);
        }
        result.Position = 0;
        return result;
    }

    [TestMethod]
    public void PackedDimensions_NormalizesPhysicalSizeAndPreservesLogicalEvidence()
    {
        using var source = Fixture();
        var (stream, info) = AndroidPackedTextureProbe.Normalize(source);
        using (stream)
        using (var reader = new BinaryReader(stream))
        {
            Assert.AreEqual(new AndroidPackedTextureInfo(32, 64, 64, 112), info);
            var header = reader.ReadBytes(10);
            Assert.AreEqual(0, header[5]);
            Assert.AreEqual(stream.Length, (long)BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(6)));
            stream.Position = 69;
            Assert.AreEqual(32, reader.ReadInt32());
            Assert.AreEqual(64, reader.ReadInt32());
            Assert.AreEqual(1, reader.ReadInt32());
            Assert.AreEqual(8192, reader.ReadInt32());
            CollectionAssert.AreEqual(Enumerable.Range(0, 8192).Select(i => (byte)(i % 251)).ToArray(), reader.ReadBytes(8192));
        }
    }

    [TestMethod]
    public void LogicalRegion_RejectsPaddingOutOfBoundsAndOverflow()
    {
        var info = new AndroidPackedTextureInfo(64, 128, 64, 112);
        Assert.IsTrue(info.HasContainedLogicalBounds);
        Assert.IsTrue(info.ContainsLogicalRegion(0, 0, 64, 112));
        Assert.IsTrue(info.ContainsLogicalRegion(48, 96, 16, 16));
        Assert.IsFalse(info.ContainsLogicalRegion(0, 112, 16, 16));
        Assert.IsFalse(info.ContainsLogicalRegion(int.MaxValue, 0, 16, 16));
        Assert.IsFalse(info.ContainsLogicalRegion(-1, 0, 16, 16));
        Assert.IsFalse(new AndroidPackedTextureInfo(32, 64, 64, 112).HasContainedLogicalBounds);
    }

    [TestMethod]
    public void RejectsInvalidDimensionsAndPayloadBeforeGpuUse()
    {
        foreach (var source in new[] { Fixture(width: 0), Fixture(width: 4097),
                     Fixture(mipCount: 2), Fixture(pixelBytes: 4), Fixture(declaredSize: int.MaxValue),
                     Fixture(format: 4) })
        {
            using (source)
                Assert.ThrowsException<InvalidDataException>(() => AndroidPackedTextureProbe.Normalize(source));
        }
    }
}
