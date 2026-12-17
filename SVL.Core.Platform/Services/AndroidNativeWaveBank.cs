using System.Buffers.Binary;

namespace SVL.Core.Platform.Services;

public sealed record AndroidNativeWaveTrack(long Offset, int Length, int Rate, int Channels, int BlockBytes, int FramesPerBlock);

/// <summary>Strict observed Android v46 mono MS-ADPCM layout. The old data-segment
/// size can exceed the real entry after repacking; track extents must exactly
/// cover the actual data and never use the stale size as a read bound.</summary>
public sealed class AndroidNativeWaveBank
{
    public const int HeaderBytes = 148;
    public int DirectorySize { get; }
    public IReadOnlyList<AndroidNativeWaveTrack> Tracks { get; }
    public long AssetLength { get; }

    public static int GetDirectorySize(ReadOnlySpan<byte> header, long assetLength)
    {
        if (header.Length < HeaderBytes) throw new InvalidDataException("Android XWB header truncated.");
        int count = Read(header, 56), size = Read(header, 44);
        if (!header[..4].SequenceEqual("WBND"u8) || Read(header,4) != 46 || Read(header,8) != 44 ||
            Read(header,12) != 52 || Read(header,16) != 96 || Read(header,20) != 148 ||
            Read(header,52) != 0x80000 || Read(header,124) != 24 || count is < 1 or > 4096 ||
            Read(header,24) != 24 * count || size != HeaderBytes + 24 * count ||
            Read(header,28) != size || Read(header,32) != 0 || Read(header,36) != 0 ||
            Read(header,40) != 0 || assetLength <= size ||
            (long)Read(header,48) < assetLength - size)
            throw new InvalidDataException("Unsupported Android XWB directory.");
        return size;
    }

    public AndroidNativeWaveBank(ReadOnlySpan<byte> directory, long assetLength)
    {
        DirectorySize = GetDirectorySize(directory, assetLength);
        if (directory.Length != DirectorySize) throw new InvalidDataException("Android XWB directory length mismatch.");
        AssetLength = assetLength;
        var tracks = new AndroidNativeWaveTrack[Read(directory, 56)];
        long end = 0;
        for (int i = 0; i < tracks.Length; i++)
        {
            var row = directory.Slice(HeaderBytes + i * 24, 24);
            int format = Read(row, 4), offset = Read(row, 8), length = Read(row,12);
            int rate = (format >> 5) & 0x3ffff;
            if ((format & 3) != 2 || ((format >> 2) & 7) != 1 || ((format >> 23) & 255) != 16 ||
                rate is < 8000 or > 48000 || offset != end || length <= 0 || length % 38 != 0 ||
                Read(row,16) != 0 || Read(row,20) != 0 ||
                (long)offset + length > assetLength - DirectorySize)
                throw new InvalidDataException($"Unsupported Android XWB track {i}.");
            tracks[i] = new(DirectorySize + (long)offset, length, rate, 1, 38, 64);
            end += length;
        }
        if (end != assetLength - DirectorySize) throw new InvalidDataException("Android XWB data extent mismatch.");
        Tracks = Array.AsReadOnly(tracks);
    }

    public static AndroidNativeWaveBank ReadIndex(AndroidGameContentSource source, string name, CancellationToken token = default)
    {
        if (name is not ("XACT/wavebank.xwb" or "XACT/wavebank_14.xwb" or "XACT/music.xwb"))
            throw new ArgumentException("Unknown Android wave bank.", nameof(name));
        var (header, length) = source.ReadAssetRange(name, 0, HeaderBytes, token);
        var size = GetDirectorySize(header, length);
        var (directory, actual) = source.ReadAssetRange(name, 0, size, token);
        if (actual != length) throw new InvalidDataException("Android XWB changed.");
        return new(directory, actual);
    }

    private static int Read(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]);
}
