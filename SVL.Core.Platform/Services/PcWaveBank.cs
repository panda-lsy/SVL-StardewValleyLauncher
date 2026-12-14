using System.Buffers.Binary;

namespace SVL.Core.Platform.Services;

/// <summary>XACT 3.1+ non-compact PC wave bank. Keep only the directory in memory.</summary>
public sealed class PcWaveBank
{
    public sealed record Track(long Offset, int Length, int Channels, int SampleRate, int BlockBytes,
        int FramesPerBlock, int LoopStart, int LoopLength)
    {
        public bool IsAdpcm => FramesPerBlock > 1;
        public int BytesPerChunk => Math.Max(1, SampleRate / 6 / FramesPerBlock) * BlockBytes;
    }

    public byte[] DirectoryBytes { get; }
    public IReadOnlyList<Track> Tracks { get; }

    public PcWaveBank(Stream stream)
    {
        var header = new byte[148];
        stream.Position = 0;
        stream.ReadExactly(header);
        int Int(int index) => BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(index));
        int count = Int(56), data = Int(44), bytes = Int(48);
        // These are the two v46 XWB files shipped with the Windows 1.6 game.
        // Fail closed on different layouts before handing sizes to MonoGame.
        if (!header.AsSpan(0, 4).SequenceEqual("WBND"u8) || Int(4) != 46 || Int(8) != 44 ||
            Int(12) != 52 || Int(16) != 96 || Int(20) != 148 || (Int(52) & 0x20000) != 0 ||
            count is < 1 or > 4096 || Int(124) != 24 || Int(24) != 24 * count ||
            data < 148 + 24 * count || data > 1024 * 1024 || bytes <= 0 || data + (long)bytes > stream.Length)
            throw new InvalidDataException("不支持或已损坏的 XACT 波形库索引。");

        DirectoryBytes = new byte[data];
        header.CopyTo(DirectoryBytes, 0);
        stream.ReadExactly(DirectoryBytes.AsSpan(header.Length));
        var tracks = new Track[count];
        for (var i = 0; i < count; ++i)
        {
            int Entry(int n) => BinaryPrimitives.ReadInt32LittleEndian(DirectoryBytes.AsSpan(148 + 24 * i + n));
            int format = Entry(4), offset = Entry(8), length = Entry(12);
            int channels = (format >> 2) & 7, rate = (format >> 5) & 0x3ffff;
            int tag = format & 3, align = (format >> 23) & 255;
            int block = tag == 2 ? (align + 22) * channels : channels * 2;
            int frames = tag == 2 ? (align + 16) * 2 : 1;
            int loop = Entry(16), loopLength = Entry(20);
            if (channels is not (1 or 2) || rate is < 8000 or > 48000 ||
                tag is not (0 or 2) || (tag == 0 && (format >= 0 || align != block)) ||
                offset < 0 || length < block || length > bytes - offset || length % block != 0 ||
                loop < 0 || loopLength < 0 || loop % frames != 0 || loopLength % frames != 0 ||
                (loop + (long)loopLength) / frames > length / block)
                throw new InvalidDataException($"XACT 音轨 {i} 的格式或范围无效。");
            tracks[i] = new(data + (long)offset, length, channels, rate, block, frames, loop, loopLength);
        }
        Tracks = tracks;
    }

    /// <summary>Read complete PCM frames or MS ADPCM blocks, never into the adjacent track.</summary>
    public static int ReadChunk(Stream stream, Track track, Span<byte> buffer, bool loop)
    {
        var end = track.Offset + (loop && track.LoopLength > 0
            ? (track.LoopStart + (long)track.LoopLength) / track.FramesPerBlock * track.BlockBytes
            : track.Length);
        if (stream.Position < track.Offset || stream.Position > end ||
            (stream.Position - track.Offset) % track.BlockBytes != 0 || buffer.Length < track.BlockBytes)
            throw new InvalidDataException("无效的 XACT 音轨位置或缓冲区。");
        if (stream.Position == end && loop)
            stream.Position = track.Offset + (track.LoopLength == 0 ? 0 :
                track.LoopStart / track.FramesPerBlock * (long)track.BlockBytes);
        var size = (int)Math.Min(end - stream.Position, buffer.Length - buffer.Length % track.BlockBytes);
        stream.ReadExactly(buffer[..size]);
        return size;
    }
}
