using System.Buffers.Binary;
using System.Text;
using K4os.Compression.LZ4;

namespace SVL.Core.Platform.Services;

public sealed record AndroidPackedTextureInfo(int Width, int Height, int LogicalWidth, int LogicalHeight)
{
    // The observed native game preserves a padded allocation separately from
    // its public image bounds. This helper deliberately covers only a bounded
    // top-left logical rectangle within the physical allocation.
    public bool HasContainedLogicalBounds => Width > 0 && Height > 0 &&
        LogicalWidth > 0 && LogicalHeight > 0 && LogicalWidth <= Width && LogicalHeight <= Height;

    public bool ContainsLogicalRegion(int x, int y, int width, int height) =>
        HasContainedLogicalBounds && x >= 0 && y >= 0 && width > 0 && height > 0 &&
        (long)x + width <= LogicalWidth && (long)y + height <= LogicalHeight;
}

/// <summary>Diagnostic-only normalization of the observed Android v5 Color, single-mip texture layout.
/// Does not implement the game's logical image-size semantics or arbitrary XNB readers.</summary>
public static class AndroidPackedTextureProbe
{
    private const int MaxBytes = 64 * 1024 * 1024;
    private static readonly byte[] Reader = Encoding.UTF8.GetBytes("Microsoft.Xna.Framework.Content.Texture2DReader");

    public static (Stream Stream, AndroidPackedTextureInfo Info) Normalize(Stream input)
    {
        var header = SvlPcGameContentSource.ParseHeader(input);
        if (header.Platform != 'a' || header.FormatVersion != 5 || header.Flags != 0x40 ||
            header.DeclaredLength != input.Length || input.Length > MaxBytes || input.Length < 15)
            throw new InvalidDataException("Unsupported Android texture container.");
        Span<byte> length = stackalloc byte[4];
        input.ReadExactly(length);
        var size = BinaryPrimitives.ReadInt32LittleEndian(length);
        if (size < 75 || size > MaxBytes) throw new InvalidDataException("Texture payload exceeds limit.");
        var compressed = new byte[(int)input.Length - 14];
        input.ReadExactly(compressed);
        var payload = new byte[size];
        if (LZ4Codec.Decode(compressed, 0, compressed.Length, payload, 0, size) != size)
            throw new InvalidDataException("Invalid texture LZ4 block.");

        // Strictly accept one known reader, version 0, zero shared resources, root index 1.
        const int formatOffset = 55;
        if (payload[0] != 1 || payload[1] != Reader.Length ||
            !payload.AsSpan(2, Reader.Length).SequenceEqual(Reader) ||
            BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(49)) != 0 ||
            payload[53] != 0 || payload[54] != 1 ||
            BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(formatOffset)) != 0)
            throw new InvalidDataException("Unsupported texture reader or format.");
        var packedWidth = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(59));
        var packedHeight = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(63));
        var width = (int)(packedWidth & 0xffff);
        var height = (int)(packedHeight & 0xffff);
        var logicalWidth = (int)(packedWidth >> 16);
        var logicalHeight = (int)(packedHeight >> 16);
        if (logicalWidth == 0) logicalWidth = width;
        if (logicalHeight == 0) logicalHeight = height;
        if (width is < 1 or > 4096 || height is < 1 or > 4096 ||
            logicalWidth is < 1 or > 16384 || logicalHeight is < 1 or > 16384 ||
            BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(67)) != 1 ||
            BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(71)) != (long)width * height * 4 ||
            payload.Length != 75L + (long)width * height * 4)
            throw new InvalidDataException("Unsupported texture dimensions, mip levels or pixel count.");

        // Standard uncompressed v5 container, physical dimensions only, diagnostic copy in RAM.
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(59), width);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(63), height);
        var result = new MemoryStream(payload.Length + 10);
        using (var writer = new BinaryWriter(result, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("XNB"u8);
            writer.Write((byte)'a');
            writer.Write((byte)5);
            writer.Write((byte)0);
            writer.Write(payload.Length + 10);
            writer.Write(payload);
        }
        result.Position = 0;
        return (result, new(width, height, logicalWidth, logicalHeight));
    }
}
