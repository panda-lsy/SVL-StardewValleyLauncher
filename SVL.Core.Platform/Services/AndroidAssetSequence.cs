using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace SVL.Core.Platform.Services;

/// <summary>Single-consumer bounded sequential ZIP entry reader. Stored entries
/// use a validated direct file range; compressed entries retain bounded skipping.</summary>
public sealed class AndroidAssetSequence : IDisposable
{
    private readonly IDisposable? _owner;
    private readonly Stream _stream;
    private readonly long _start;
    private readonly int _count;
    private bool _disposed;
    public int Remaining { get; private set; }
    public bool IsDirectStored { get; }

    private AndroidAssetSequence(IDisposable? owner, Stream stream, int count, bool direct = false)
    {
        _owner = owner;
        _stream = stream;
        _count = count;
        Remaining = count;
        IsDirectStored = direct;
        _start = direct ? stream.Position : 0;
    }

    internal static AndroidAssetSequence Open(string path, string name, long length, long offset,
        int count, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var file = File.OpenRead(path);
        ZipArchive? archive = null;
        Stream? stream = null;
        try
        {
            int entries = AndroidGameAssemblyStoreInspector.ValidateZipDirectory(file, 100000, token);
            if (offset < 0 || count <= 0 || offset > length || count > length - offset)
                throw new InvalidDataException("APK resource range changed.");
            // ValidateZipDirectory leaves the cursor at the classic EOCD.
            var direct = LocateStored(file, entries, name, length, token);
            if (direct is long start)
            {
                file.Position = start + offset;
                return new(null, file, count, direct: true);
            }
            if (offset > 16L * 1024 * 1024)
                throw new InvalidDataException("Compressed resource skip exceeds limit.");
            archive = new ZipArchive(file, ZipArchiveMode.Read);
            var entry = archive.GetEntry(name) ?? throw new InvalidDataException("APK resource changed.");
            if (entry.Length != length)
                throw new InvalidDataException("APK resource range changed.");
            stream = entry.Open();
            var discard = new byte[32768];
            while (offset > 0)
            {
                token.ThrowIfCancellationRequested();
                var size = (int)Math.Min(offset, discard.Length);
                stream.ReadExactly(discard.AsSpan(0, size));
                offset -= size;
            }
            return new(archive, stream, count);
        }
        catch
        {
            stream?.Dispose();
            if (archive is not null) archive.Dispose(); else file.Dispose();
            throw;
        }
    }

    // The caller already validated the complete classic central directory.
    // Match exact UTF-8 name bytes and verify the selected local header too.
    // Partial reads do not establish whole-entry CRC or APK signature validity.
    private static long? LocateStored(FileStream file, int entries, string name, long length, CancellationToken token)
    {
        Span<byte> end = stackalloc byte[22];
        file.ReadExactly(end);
        if (U32(end) != 0x06054b50) throw new InvalidDataException("Invalid ZIP EOCD.");
        long directory = U32(end[16..]);
        long directoryEnd = directory + U32(end[12..]);
        var expected = Encoding.UTF8.GetBytes(name);
        file.Position = directory;
        Span<byte> header = stackalloc byte[46];
        Span<byte> localHeader = stackalloc byte[30];
        long? result = null;
        bool found = false;
        for (int i = 0; i < entries; i++)
        {
            token.ThrowIfCancellationRequested();
            file.ReadExactly(header);
            int nameLength = U16(header[28..]);
            long next = file.Position + nameLength + U16(header[30..]) + U16(header[32..]);
            if (U32(header) != 0x02014b50 || next > directoryEnd)
                throw new InvalidDataException("ZIP directory changed.");
            bool match = false;
            if (nameLength == expected.Length)
            {
                var bytes = new byte[nameLength];
                file.ReadExactly(bytes);
                match = bytes.AsSpan().SequenceEqual(expected);
            }
            if (match)
            {
                if (found || U32(header[24..]) != length)
                    throw new InvalidDataException("Duplicate or changed ZIP asset.");
                found = true;
                if (U16(header[10..]) == 0)
                {
                    int flags = U16(header[8..]);
                    long local = U32(header[42..]);
                    if ((flags & ~(0x800 | 8)) != 0 || U32(header[20..]) != length || local + 30 > directory)
                        throw new InvalidDataException("Unsupported stored ZIP asset.");
                    file.Position = local;
                    file.ReadExactly(localHeader);
                    int localNameLength = U16(localHeader[26..]);
                    long start = local + 30 + localNameLength + U16(localHeader[28..]);
                    if (U32(localHeader) != 0x04034b50 || U16(localHeader[6..]) != flags ||
                        U16(localHeader[8..]) != 0 || localNameLength != expected.Length ||
                        start > directory || length > directory - start)
                        throw new InvalidDataException("Stored ZIP local header mismatch.");
                    if ((flags & 8) == 0 && (U32(localHeader[14..]) != U32(header[16..]) ||
                        U32(localHeader[18..]) != length || U32(localHeader[22..]) != length))
                        throw new InvalidDataException("Stored ZIP local lengths mismatch.");
                    var localName = new byte[localNameLength];
                    file.ReadExactly(localName);
                    if (!localName.AsSpan().SequenceEqual(expected))
                        throw new InvalidDataException("Stored ZIP local name mismatch.");
                    result = start;
                }
            }
            file.Position = next;
        }
        if (!found || file.Position != directoryEnd)
            throw new InvalidDataException("ZIP asset missing or directory changed.");
        return result;
    }

    private static uint U32(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt32LittleEndian(data);
    private static ushort U16(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt16LittleEndian(data);

    public int ReadNext(Span<byte> buffer, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        token.ThrowIfCancellationRequested();
        if (buffer.Length is < 1 or > 1024 * 1024) throw new ArgumentException("Invalid chunk size.");
        int count = Math.Min(buffer.Length, Remaining);
        _stream.ReadExactly(buffer[..count]);
        Remaining -= count;
        return count;
    }

    public void Rewind()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsDirectStored) throw new NotSupportedException("Only stored ZIP entries support direct rewind.");
        _stream.Position = _start;
        Remaining = _count;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _stream.Dispose(); } finally { _owner?.Dispose(); }
    }
}
