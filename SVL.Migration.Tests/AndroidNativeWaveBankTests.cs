using System.Buffers.Binary;
using System.IO.Compression;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class AndroidNativeWaveBankTests
{
    private static byte[] Fixture()
    {
        var data = new byte[196];
        "WBND"u8.CopyTo(data);
        void Put(int offset,int value) => BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset),value);
        Put(4,46); Put(8,44); Put(12,52); Put(16,96); Put(20,148);
        Put(24,48); Put(28,196); Put(44,196); Put(48,100000);
        Put(52,0x80000); Put(56,2); Put(124,24);
        int format = unchecked((int)0x88158886);
        Put(152,format); Put(160,38);
        Put(176,format); Put(180,38); Put(184,76);
        return data;
    }

    [TestMethod]
    public void ReadsRepackedBankUsingActualLengthInsteadOfStaleSegmentSize()
    {
        var bank = new AndroidNativeWaveBank(Fixture(),310);
        Assert.AreEqual(2,bank.Tracks.Count);
        Assert.AreEqual(196L,bank.Tracks[0].Offset);
        Assert.AreEqual(234L,bank.Tracks[1].Offset);
        Assert.AreEqual(44100,bank.Tracks[0].Rate);
        Assert.AreEqual(64,bank.Tracks[0].FramesPerBlock);
        Assert.ThrowsException<InvalidDataException>(() => new AndroidNativeWaveBank(Fixture(),309));
        Assert.ThrowsException<InvalidDataException>(() => new AndroidNativeWaveBank(Fixture(),311));
        var data = Fixture();
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(180),0);
        Assert.ThrowsException<InvalidDataException>(() => new AndroidNativeWaveBank(data,310));
    }

    [TestMethod]
    public void StoredSequence_SeeksPastSkipLimitAndRewindsOnlyRequestedRange()
    {
        var root = Directory.CreateTempSubdirectory("svl-stored-audio-");
        try
        {
            const string name = "assets/Content/XACT/music.xwb";
            var apk = Path.Combine(root.FullName, "base.apk");
            const int offset = 17 * 1024 * 1024;
            var expected = new byte[] { 3, 4, 5, 6 };
            using (var archive = ZipFile.Open(apk, ZipArchiveMode.Create))
            using (var stream = archive.CreateEntry(name, CompressionLevel.NoCompression).Open())
            {
                var chunk = new byte[1024 * 1024];
                for (int i = 0; i < 17; i++) stream.Write(chunk);
                stream.Write(expected);
                stream.WriteByte(99);
            }
            using (var content = new AndroidGameContentSource([apk]))
            using (var sequence = content.OpenAssetSequence("XACT/music.xwb", offset, 4, offset + 5L))
            {
                Assert.IsTrue(sequence.IsDirectStored);
                var buffer = new byte[8];
                Assert.AreEqual(4, sequence.ReadNext(buffer));
                CollectionAssert.AreEqual(expected, buffer.Take(4).ToArray());
                Assert.AreEqual(0, sequence.ReadNext(buffer));
                sequence.Rewind();
                Assert.AreEqual(4, sequence.Remaining);
                Assert.AreEqual(4, sequence.ReadNext(buffer));
                CollectionAssert.AreEqual(expected, buffer.Take(4).ToArray());
            }
            // The central directory is unchanged, but a local name mismatch must fail closed.
            using (var file = File.OpenWrite(apk)) { file.Position = 30; file.WriteByte((byte)'x'); }
            using var changed = new AndroidGameContentSource([apk]);
            Assert.ThrowsException<InvalidDataException>(() =>
                changed.OpenAssetSequence("XACT/music.xwb", offset, 4, offset + 5L));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void BoundedRangeReadsOnlyRequestedBytesAndRejectsOverflow()
    {
        var root = Directory.CreateTempSubdirectory("svl-native-audio-");
        try
        {
            var apk = Path.Combine(root.FullName,"base.apk");
            using (var archive = ZipFile.Open(apk,ZipArchiveMode.Create))
            using (var stream = archive.CreateEntry("assets/Content/XACT/wavebank.xwb").Open())
            {
                stream.Write(Fixture());
                stream.Write(Enumerable.Range(0,114).Select(x=>(byte)x).ToArray());
            }
            using var content = new AndroidGameContentSource([apk]);
            var bank = AndroidNativeWaveBank.ReadIndex(content,"XACT/wavebank.xwb");
            var (bytes,length) = content.ReadAssetRange("XACT/wavebank.xwb",bank.Tracks[1].Offset,76);
            Assert.AreEqual(310L,length);
            CollectionAssert.AreEqual(Enumerable.Range(38,76).Select(x=>(byte)x).ToArray(),bytes);
            Assert.ThrowsException<InvalidDataException>(() => content.ReadAssetRange("XACT/wavebank.xwb",309,2));
            Assert.ThrowsException<ArgumentException>(() => content.ReadAssetRange("XACT/wavebank.xwb",long.MaxValue,1));
            Assert.ThrowsException<OperationCanceledException>(() => content.ReadAssetRange("XACT/wavebank.xwb",0,1,new CancellationToken(true)));
            using var sequence = content.OpenAssetSequence("XACT/wavebank.xwb", bank.Tracks[1].Offset, 76, length);
            var first = new byte[38];
            Assert.AreEqual(38, sequence.ReadNext(first));
            CollectionAssert.AreEqual(Enumerable.Range(38,38).Select(x=>(byte)x).ToArray(),first);
            Assert.AreEqual(38, sequence.Remaining);
            Assert.ThrowsException<OperationCanceledException>(() => sequence.ReadNext(first, new CancellationToken(true)));
            Assert.AreEqual(38, sequence.Remaining);
            var last = new byte[80];
            Assert.AreEqual(38,sequence.ReadNext(last));
            CollectionAssert.AreEqual(Enumerable.Range(76,38).Select(x=>(byte)x).ToArray(),last.Take(38).ToArray());
            Assert.AreEqual(0,sequence.ReadNext(last));
            Assert.ThrowsException<InvalidDataException>(() => content.OpenAssetSequence("XACT/wavebank.xwb",234,77,length));
            Assert.ThrowsException<InvalidDataException>(() => content.OpenAssetSequence("XACT/wavebank.xwb",234,76,length+1));
        }
        finally { root.Delete(true); }
    }
}
