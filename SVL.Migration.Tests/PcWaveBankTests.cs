using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Android;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class PcWaveBankTests
{
    private static byte[] Sample()
    {
        var bytes = new byte[196 + 16 + 280];
        void Set(int pos, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(pos), value);
        "WBND"u8.CopyTo(bytes);
        Set(4, 46); Set(8, 44); Set(12, 52); Set(16, 96); Set(20, 148); Set(24, 48);
        Set(44, 196); Set(48, 296); Set(56, 2); Set(124, 24);
        Set(152, int.MinValue | (4 << 23) | (44100 << 5) | 8);
        Set(160, 16); Set(164, 1); Set(168, 2);
        Set(176, (48 << 23) | (44100 << 5) | 8 | 2);
        Set(180, 16); Set(184, 280);
        for (int i = 196; i < bytes.Length; ++i) bytes[i] = (byte)(i - 196);
        return bytes;
    }

    [TestMethod]
    public void ReadsOnlyDirectoryAndStopsAtTrackBoundaries()
    {
        using var input = new MemoryStream(Sample());
        var bank = new PcWaveBank(input);
        Assert.AreEqual(196L, input.Position);
        var pcm = bank.Tracks[0];
        Assert.IsFalse(pcm.IsAdpcm);
        byte[] buffer = new byte[200];
        Assert.AreEqual(16, PcWaveBank.ReadChunk(input, pcm, buffer, false));
        Assert.AreEqual(0, PcWaveBank.ReadChunk(input, pcm, buffer, false));
        var adpcm = bank.Tracks[1];
        Assert.AreEqual(128, adpcm.FramesPerBlock);
        Assert.AreEqual(140, PcWaveBank.ReadChunk(input, adpcm, buffer, false));
        Assert.AreEqual(16, (int)buffer[0]);
        Assert.AreEqual(140, PcWaveBank.ReadChunk(input, adpcm, buffer, false));
        Assert.AreEqual(0, PcWaveBank.ReadChunk(input, adpcm, buffer, false));
    }

    [TestMethod]
    public void LoopUsesItsFrameRangeAndRejectsMisalignedReads()
    {
        using var input = new MemoryStream(Sample());
        var pcm = new PcWaveBank(input).Tracks[0];
        byte[] buffer = new byte[16];
        Assert.AreEqual(12, PcWaveBank.ReadChunk(input, pcm, buffer, true));
        Assert.AreEqual(8, PcWaveBank.ReadChunk(input, pcm, buffer, true));
        Assert.AreEqual(4, (int)buffer[0]);
        input.Position = pcm.Offset + 1;
        Assert.ThrowsException<InvalidDataException>(() => PcWaveBank.ReadChunk(input, pcm, buffer, false));
    }

    [DataTestMethod]
    [DataRow(4, 45)]
    [DataRow(44, int.MaxValue)]
    [DataRow(48, 295)]
    [DataRow(52, 0x20000)]
    [DataRow(56, int.MaxValue)]
    [DataRow(152, 3)]
    [DataRow(156, -1)]
    [DataRow(168, 4)]
    [DataRow(180, int.MaxValue)]
    [DataRow(184, 279)]
    public void RejectsCorruptOrUnsupportedBanks(int index, int value)
    {
        var bytes = Sample();
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(index), value);
        Assert.ThrowsException<InvalidDataException>(() => new PcWaveBank(new MemoryStream(bytes)));
    }

    [TestMethod]
    public void WarmupIsOneShotAndFallsBackAfterChangesOrCancellation()
    {
        var content = Directory.CreateTempSubdirectory("svl-xact-");
        try
        {
            var xact = content.CreateSubdirectory("XACT").FullName;
            var path = Path.Combine(xact, "Wave Bank.xwb");
            File.WriteAllBytes(path, Sample());
            File.WriteAllBytes(Path.Combine(xact, "Wave Bank(1.4).xwb"), [1, 2, 3]);
            Assert.AreEqual(0, PcWaveBankWarmup.Prepare(content.FullName, () => true).Count);
            var prepared = PcWaveBankWarmup.Prepare(content.FullName, null);
            Assert.AreEqual(1, prepared.Count);
            using (var stream = File.OpenRead(path))
            {
                Assert.AreEqual(2, prepared.Take(stream)!.Tracks.Count);
                Assert.IsNull(prepared.Take(stream));
                Assert.AreEqual(0L, stream.Position);
            }
            var changed = PcWaveBankWarmup.Prepare(content.FullName, null);
            File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(-2));
            using (var reopened = File.OpenRead(path))
                Assert.IsNull(changed.Take(reopened));
            var truncated = PcWaveBankWarmup.Prepare(content.FullName, null);
            File.WriteAllBytes(path, [1]);
            using var invalid = File.OpenRead(path);
            Assert.IsNull(truncated.Take(invalid));
        }
        finally { content.Delete(true); }
    }

    [TestMethod]
    public void OptionalOwnedGame_ReadFirstAndLastBlocksOfAllTracks()
    {
        var dir = Environment.GetEnvironmentVariable("SVL_REAL_GAME_DIRECTORY");
        if (string.IsNullOrEmpty(dir)) return;
        var manifest = SvlPcXactAudioInspector.Inspect(dir);
        Assert.IsTrue(manifest.CanInitialize);
        var warmup = PcWaveBankWarmup.Prepare(Path.Combine(dir, "Content"), null);
        Assert.AreEqual(2, warmup.Count);
        foreach (var path in manifest.WaveBankFiles)
        {
            using var stream = File.OpenRead(path);
            var bank = new PcWaveBank(stream);
            var prepared = warmup.Take(stream);
            Assert.IsNotNull(prepared);
            CollectionAssert.AreEqual(bank.DirectoryBytes, prepared.DirectoryBytes);
            Assert.AreEqual((long)bank.DirectoryBytes.Length, stream.Position);
            foreach (var track in bank.Tracks)
            {
                var buffer = new byte[track.BytesPerChunk];
                stream.Position = track.Offset;
                Assert.IsTrue(PcWaveBank.ReadChunk(stream, track, buffer, false) > 0);
                stream.Position = track.Offset + track.Length - track.BlockBytes;
                Assert.AreEqual(track.BlockBytes, PcWaveBank.ReadChunk(stream, track, buffer, false));
                Assert.AreEqual(0, PcWaveBank.ReadChunk(stream, track, buffer, false));
            }
        }
    }
}
