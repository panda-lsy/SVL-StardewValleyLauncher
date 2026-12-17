using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace SVL.Core.Platform.Services;

/// <summary>Evidence found in the APK set for one requested Android ABI.</summary>
public sealed record AndroidGameAssemblyStorePreflight(
    AndroidGameAssemblyLayout Layout,
    string Abi,
    IReadOnlyList<string> AvailableAbis,
    bool HasMatchingAbi,
    IReadOnlyList<string> AssemblyNames,
    int ContentAssetCount)
{
    public bool HasGameAssembly => HasAssembly("StardewValley.dll") || HasAssembly("Stardew Valley.dll");
    public bool HasGameDataAssembly => HasAssembly("StardewValley.GameData.dll");
    public bool HasMonoGameAssembly => HasAssembly("MonoGame.Framework.dll");
    public bool HasContentAssets => ContentAssetCount > 0;
    public bool HasSupportedStore => Layout is AndroidGameAssemblyLayout.AssemblyStoreV2 or AndroidGameAssemblyLayout.AssemblyStoreV3;
    public bool IsComplete => HasMatchingAbi && HasGameAssembly && HasGameDataAssembly && HasMonoGameAssembly && HasContentAssets;

    private bool HasAssembly(string name) => AssemblyNames.Contains(name, StringComparer.OrdinalIgnoreCase);
}

/// <summary>Read-only metadata preflight for APKs supplied by the caller for one installed package.</summary>
public static class AndroidGameAssemblyStoreInspector
{
    private const int MaxArchives = 32;
    private const long MaxArchiveBytes = 2L * 1024 * 1024 * 1024;
    private const long MaxArchiveSetBytes = 4L * 1024 * 1024 * 1024;
    private const int MaxZipEntries = 100_000;
    private const int MaxZipDirectoryBytes = 16 * 1024 * 1024;
    private const int MaxZipNameBytes = 4096;
    private const long MaxStoreBytes = 256L * 1024 * 1024;
    private const int MaxSections = 512;
    private const int MaxSectionNamesBytes = 256 * 1024;
    private const int MaxAssemblies = 4096;
    private const int MaxAssemblyNameBytes = 1024;
    private const int StoreHeaderSize = 20;
    private const int StoreDescriptorSize = 28;
    private const string ContentPrefix = "assets/Content/";

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <remarks>
    /// Pass the base APK and its splits for the same package. Uses ZIP directory evidence for loose
    /// DLLs and XNBs, and parses ELF/XABA metadata for the requested v2/v3 store. If the ZIP entry is
    /// compressed, seeking to ELF metadata may stream past bytes into a bounded discard buffer.
    /// A complete result describes packaging prerequisites only. APK identity and runtime compatibility
    /// are the responsibility of the caller. Invalid structure or attributes outside the limits throw
    /// <see cref="InvalidDataException"/>. Missing prerequisites are represented in the result.
    /// </remarks>
    public static AndroidGameAssemblyStorePreflight InspectInstalledArchives(
        IReadOnlyList<string> paths, string abi, CancellationToken cancellationToken = default) =>
        InspectInstalledArchives(paths, abi, null, cancellationToken);

    internal static AndroidGameAssemblyStorePreflight InspectInstalledArchives(
        IReadOnlyList<string> paths, string abi, Action<string, byte[]>? extract, CancellationToken cancellationToken,
        Func<string, string?>? selectAssembly = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentException.ThrowIfNullOrWhiteSpace(abi);
        if (paths.Count > MaxArchives)
            throw new InvalidDataException("APK 数量超过预检上限。");
        abi = abi.Trim().ToLowerInvariant();
        if (!TryGetAbi(abi, out var architecture))
            throw new ArgumentException("请提供受支持的 Android ABI。", nameof(abi));

        cancellationToken.ThrowIfCancellationRequested();
        var seenPaths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var availableAbis = new HashSet<string>(StringComparer.Ordinal);
        var content = new HashSet<string>(StringComparer.Ordinal);
        var portableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var specificNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string[]? storeNames = null;
        var storeLayout = AndroidGameAssemblyLayout.AssemblyStoreV2;
        var foundV1 = false;
        var foundV2 = false;
        var entryCount = 0;
        var archiveBytes = 0L;
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            var fullPath = Path.GetFullPath(path);
            if (!seenPaths.Add(fullPath)) continue;

            using var file = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > MaxArchiveBytes || file.Length > MaxArchiveSetBytes - archiveBytes)
                throw new InvalidDataException("APK 大小超过预检上限。");
            archiveBytes += file.Length;
            try
            {
                entryCount += ValidateZipDirectory(file, MaxZipEntries - entryCount, cancellationToken);
                using var archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: StrictUtf8);
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var name = entry.FullName;
                    if (entry.Length == 0 || !IsRelativeName(name)) continue;

                    if (name.StartsWith(ContentPrefix, StringComparison.Ordinal) &&
                        name.EndsWith(".xnb", StringComparison.OrdinalIgnoreCase))
                        content.Add(name);

                    if (TryGetLibEntry(name, out var entryAbi, out var library))
                    {
                        availableAbis.Add(entryAbi);
                        if (library == $"libassemblies.{entryAbi}.blob.so")
                        {
                            foundV2 = true;
                            if (entryAbi != abi) continue;
                            if (storeNames is not null)
                                throw new InvalidDataException("同一 ABI 有多个 AssemblyStore，无法确定游戏程序集来源。");
                            (storeNames, storeLayout) = ReadStoreNames(entry, architecture, extract, cancellationToken, selectAssembly);
                        }
                        else if (entryAbi == abi && library.StartsWith("lib_", StringComparison.Ordinal) &&
                                 library.EndsWith(".dll.so", StringComparison.OrdinalIgnoreCase))
                        {
                            specificNames.Add(library[4..^3]);
                        }
                    }
                    else if (name.StartsWith("assemblies/", StringComparison.Ordinal))
                    {
                        var assembly = name["assemblies/".Length..];
                        if (assembly.StartsWith("assemblies", StringComparison.Ordinal) &&
                            assembly.EndsWith(".blob", StringComparison.Ordinal) && !assembly.Contains('/'))
                            foundV1 = true;
                        else if (assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                            portableNames.Add(assembly);
                    }
                }
            }
            catch (EndOfStreamException ex)
            {
                throw new InvalidDataException("APK 或 AssemblyStore 数据截断。", ex);
            }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidDataException("APK 或 AssemblyStore 名称不是有效的 UTF-8。", ex);
            }
        }

        var hasMatchingAbi = storeNames is not null || specificNames.Count != 0 ||
            (portableNames.Count != 0 && availableAbis.Contains(abi));
        portableNames.UnionWith(specificNames);
        var layout = storeNames is not null ? storeLayout
            : portableNames.Count != 0 ? AndroidGameAssemblyLayout.LooseAssemblies
            : foundV2 ? AndroidGameAssemblyLayout.AssemblyStoreV2
            : foundV1 ? AndroidGameAssemblyLayout.AssemblyStoreV1
            : AndroidGameAssemblyLayout.Unknown;
        return new AndroidGameAssemblyStorePreflight(layout, abi,
            Array.AsReadOnly(availableAbis.Order(StringComparer.Ordinal).ToArray()), hasMatchingAbi,
            Array.AsReadOnly((storeNames as IEnumerable<string> ?? portableNames).Order(StringComparer.OrdinalIgnoreCase).ToArray()),
            content.Count);
    }

    // Bound the classic ZIP central directory before ZipArchive materializes its entry list.
    // An APK signing block is before the directory and is compatible with this check.
    internal static int ValidateZipDirectory(FileStream file, int entriesRemaining, CancellationToken token)
    {
        const int endSize = 22;
        const int headerSize = 46;
        var tail = new byte[(int)Math.Min(file.Length, endSize + ushort.MaxValue)];
        if (tail.Length < endSize) throw new InvalidDataException("APK 的 ZIP 尾部不完整。");
        file.Position = file.Length - tail.Length;
        file.ReadExactly(tail);
        var marker = tail.AsSpan(0, tail.Length - endSize + 4).LastIndexOf("PK\x05\x06"u8);
        if (marker < 0) throw new InvalidDataException("APK 缺少 ZIP 目录尾部。");
        var end = tail.AsSpan(marker);
        var count = U16(end[10..]);
        var directorySize = U32(end[12..]);
        var directoryOffset = U32(end[16..]);
        var directoryEnd = file.Length - tail.Length + marker;
        if (U16(end[4..]) != 0 || U16(end[6..]) != 0 || U16(end[8..]) != count ||
            count == ushort.MaxValue || count > entriesRemaining || directorySize > MaxZipDirectoryBytes ||
            U16(end[20..]) != end.Length - endSize || directorySize < count * headerSize ||
            (ulong)directoryOffset + directorySize != (ulong)directoryEnd)
            throw new InvalidDataException("APK 的 ZIP 目录无效、使用 ZIP64 或超过预检上限。");

        file.Position = directoryOffset;
        Span<byte> header = stackalloc byte[headerSize];
        for (var index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            if (directoryEnd - file.Position < headerSize)
                throw new InvalidDataException("APK 的 ZIP 目录项超出范围。");
            file.ReadExactly(header);
            var nameLength = U16(header[28..]);
            var next = file.Position + nameLength + U16(header[30..]) + U16(header[32..]);
            if (U32(header) != 0x02014B50 || nameLength is 0 or > MaxZipNameBytes || next > directoryEnd ||
                U16(header[34..]) != 0 || (U16(header[8..]) & 1) != 0 ||
                (ulong)U32(header[42..]) + 30 + U32(header[20..]) > directoryOffset)
                throw new InvalidDataException("APK 的 ZIP 目录项无效或超出范围。");
            file.Position = next;
        }
        if (file.Position != directoryEnd)
            throw new InvalidDataException("APK 的 ZIP 目录项数量与尾部记录不一致。");
        return count;
    }

    private static (string[], AndroidGameAssemblyLayout) ReadStoreNames(ZipArchiveEntry entry, AndroidAbi abi,
        Action<string, byte[]>? extract, CancellationToken token, Func<string, string?>? selectAssembly)
    {
        if (entry.Length > MaxStoreBytes)
            throw new InvalidDataException("AssemblyStore 超过预检大小上限。");
        using var cursor = new EntryCursor(entry, token);
        var payload = FindPayload(cursor, abi);
        cursor.MoveTo(payload.Offset);
        Span<byte> record = stackalloc byte[StoreDescriptorSize];
        cursor.Read(record[..StoreHeaderSize], payload.End);

        // .NET 10 adds an ignore byte to each v3 hash row; v2 has no such field.
        var version = U32(record[4..]);
        var v3 = version == abi.StoreVersion + 1;
        if (U32(record) != 0x41424158 || (!v3 && version != abi.StoreVersion))
            throw new InvalidDataException("AssemblyStore 的 XABA v2/v3 头或 ABI 不匹配。");
        var count = U32(record[8..]);
        var indexCount = U32(record[12..]);
        var indexSize = U32(record[16..]);
        var hashSize = abi.Is64Bit ? 8 : 4;
        var indexRowSize = hashSize + sizeof(uint) + (v3 ? 1 : 0);
        if (count is 0 or > MaxAssemblies || indexCount != count * 2 || indexSize != indexCount * indexRowSize ||
            StoreHeaderSize + (ulong)indexSize + count * (StoreDescriptorSize + sizeof(uint) + 1) > payload.Length)
            throw new InvalidDataException("AssemblyStore 的索引或程序集数量无效。");

        var references = new byte[(int)count];
        var ignored = new bool[(int)count];
        var lastHash = 0UL;
        for (var slot = 0; slot < indexCount; slot++)
        {
            cursor.Read(record[..indexRowSize], payload.End);
            var hash = abi.Is64Bit ? U64(record) : U32(record);
            var descriptor = U32(record[hashSize..]);
            if (hash < lastHash || descriptor >= count || ++references[(int)descriptor] > 2)
                throw new InvalidDataException("AssemblyStore 的索引项无效。");
            var skip = v3 && record[indexRowSize - 1] != 0;
            if (references[descriptor] == 2 && ignored[descriptor] != skip)
                throw new InvalidDataException("AssemblyStore 同一程序集的忽略标志冲突。");
            ignored[descriptor] = skip;
            lastHash = hash;
        }

        var mappings = new bool[(int)count];
        var images = new ByteRange[(int)count];
        var blocks = new List<ByteRange>((int)count * 3);
        for (var row = 0; row < count; row++)
        {
            cursor.Read(record, payload.End);
            var mapping = U32(record);
            if (mapping >= count || mappings[(int)mapping])
                throw new InvalidDataException("AssemblyStore 的程序集映射索引无效。");
            mappings[(int)mapping] = true;
            if (ignored[row])
            {
                if (record[4..].ContainsAnyExcept((byte)0))
                    throw new InvalidDataException("AssemblyStore 已忽略的程序集包含非空数据。");
                continue;
            }
            AddStoreBlock(blocks, payload.Length, U32(record[4..]), U32(record[8..]), required: true);
            images[row] = blocks[^1];
            AddStoreBlock(blocks, payload.Length, U32(record[12..]), U32(record[16..]), required: false);
            AddStoreBlock(blocks, payload.Length, U32(record[20..]), U32(record[24..]), required: false);
        }

        // The first data block bounds the variable-length name table.
        blocks.Sort(static (first, second) => first.Offset.CompareTo(second.Offset));
        var nameEnd = blocks.Count == 0 ? payload.End : payload.Offset + blocks[0].Offset;
        var names = new string[(int)count];
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Span<byte> nameBuffer = stackalloc byte[MaxAssemblyNameBytes];
        for (var row = 0; row < count; row++)
        {
            cursor.Read(record[..sizeof(uint)], nameEnd);
            var nameLength = U32(record);
            if (nameLength is 0 or > MaxAssemblyNameBytes)
                throw new InvalidDataException("AssemblyStore 的程序集名称长度无效。");
            var bytes = nameBuffer[..(int)nameLength];
            cursor.Read(bytes, nameEnd);
            var name = StrictUtf8.GetString(bytes);
            if (!IsRelativeName(name) || !name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || !seenNames.Add(name))
                throw new InvalidDataException("AssemblyStore 包含无效或重复的程序集名称。");
            names[row] = name;
        }
        var previousEnd = cursor.Position - payload.Offset;
        foreach (var block in blocks)
        {
            if (block.Offset < previousEnd)
                throw new InvalidDataException("AssemblyStore 的程序集数据范围重叠。");
            previousEnd = block.End;
        }
        if (extract is not null)
        {
            // Only materialize the three game assemblies, in stream order, after validating
            // every descriptor. Never use arbitrary names from the store as output paths.
            foreach (var row in Enumerable.Range(0, names.Length).OrderBy(i => images[i].Offset))
            {
                if (ignored[row]) continue;
                var name = selectAssembly is null ? AndroidSmapiRuntime.CanonicalName(names[row]) : selectAssembly(names[row]);
                if (name is null) continue;
                var image = images[row];
                if (image.Length > AndroidSmapiRuntime.MaxImageBytes)
                    throw new InvalidDataException($"游戏程序集过大：{name}");
                cursor.MoveTo(payload.Offset + image.Offset);
                var bytes = new byte[(int)image.Length];
                cursor.Read(bytes, payload.End);
                extract(name, bytes);
            }
        }
        return (names.Where((_, i) => !ignored[i]).ToArray(),
            v3 ? AndroidGameAssemblyLayout.AssemblyStoreV3 : AndroidGameAssemblyLayout.AssemblyStoreV2);
    }

    private static void AddStoreBlock(List<ByteRange> blocks, ulong payloadLength, uint offset, uint length, bool required)
    {
        if (!required && offset == 0 && length == 0) return;
        if (offset < StoreHeaderSize || length == 0 || !Fits(offset, length, payloadLength))
            throw new InvalidDataException("AssemblyStore 的程序集数据范围无效。");
        blocks.Add(new ByteRange(offset, length));
    }

    private static ByteRange FindPayload(EntryCursor cursor, AndroidAbi abi)
    {
        var headerSize = abi.Is64Bit ? 64 : 52;
        Span<byte> header = stackalloc byte[64];
        cursor.Read(header[..headerSize], cursor.Length);
        if (U32(header) != 0x464C457F || header[4] != (abi.Is64Bit ? 2 : 1) || header[5] != 1 || header[6] != 1 ||
            U16(header[16..]) != 3 || U16(header[18..]) != abi.ElfMachine || U32(header[20..]) != 1 ||
            U16(header[(abi.Is64Bit ? 52 : 40)..]) != headerSize)
            throw new InvalidDataException("AssemblyStore 的 ELF 格式或 ABI 不匹配。");
        var sectionOffset = abi.Is64Bit ? U64(header[40..]) : U32(header[32..]);
        var sectionSize = U16(header[(abi.Is64Bit ? 58 : 46)..]);
        var sectionCount = U16(header[(abi.Is64Bit ? 60 : 48)..]);
        var nameIndex = U16(header[(abi.Is64Bit ? 62 : 50)..]);
        var tableLength = sectionSize * sectionCount;
        if (sectionSize != (abi.Is64Bit ? 64 : 40) || sectionCount is 0 or > MaxSections || nameIndex == 0 ||
            nameIndex >= sectionCount || sectionOffset < (ulong)headerSize || !Fits(sectionOffset, (ulong)tableLength, cursor.Length))
            throw new InvalidDataException("AssemblyStore 的 ELF 节表无效。");

        var table = new byte[tableLength];
        cursor.MoveTo(sectionOffset);
        cursor.Read(table, cursor.Length);
        var tableRange = new ByteRange(sectionOffset, (ulong)tableLength);
        var nameSection = ReadSection(table.AsSpan(nameIndex * sectionSize, sectionSize), abi.Is64Bit);
        if (nameSection.Type != 3 || nameSection.Range.Length is 0 or > MaxSectionNamesBytes ||
            !IsSectionRange(nameSection.Range, headerSize, tableRange, cursor.Length))
            throw new InvalidDataException("AssemblyStore 的 ELF 节名称表无效。");

        var sectionNames = new byte[(int)nameSection.Range.Length];
        cursor.MoveTo(nameSection.Range.Offset);
        cursor.Read(sectionNames, cursor.Length);
        if (sectionNames[0] != 0 || sectionNames[^1] != 0)
            throw new InvalidDataException("AssemblyStore 的 ELF 节名称表缺少结束符。");
        ByteRange? payload = null;
        for (var index = 1; index < sectionCount; index++)
        {
            var section = ReadSection(table.AsSpan(index * sectionSize, sectionSize), abi.Is64Bit);
            if (section.Name >= sectionNames.Length)
                throw new InvalidDataException("AssemblyStore 的 ELF 节名称偏移越界。");
            if (!sectionNames.AsSpan((int)section.Name).StartsWith("payload\0"u8)) continue;
            if (payload.HasValue || section.Type != 1 || section.Range.Length < StoreHeaderSize ||
                !IsSectionRange(section.Range, headerSize, tableRange, cursor.Length) || section.Range.Overlaps(nameSection.Range))
                throw new InvalidDataException("AssemblyStore 的 ELF payload 范围无效或重复。");
            payload = section.Range;
        }
        return payload ?? throw new InvalidDataException("AssemblyStore 的 ELF 缺少 payload 节。");
    }

    private static bool IsSectionRange(ByteRange section, int headerSize, ByteRange table, ulong fileLength) =>
        section.Offset >= (ulong)headerSize && Fits(section.Offset, section.Length, fileLength) && !section.Overlaps(table);

    private static (uint Name, uint Type, ByteRange Range) ReadSection(ReadOnlySpan<byte> section, bool is64Bit) =>
        (U32(section), U32(section[4..]), is64Bit
            ? new ByteRange(U64(section[24..]), U64(section[32..]))
            : new ByteRange(U32(section[16..]), U32(section[20..])));

    private static bool TryGetLibEntry(string name, out string abi, out string library)
    {
        abi = library = string.Empty;
        if (!name.StartsWith("lib/", StringComparison.Ordinal)) return false;
        var separator = name.IndexOf('/', 4);
        if (separator < 0 || name.IndexOf('/', separator + 1) >= 0) return false;
        abi = name[4..separator];
        library = name[(separator + 1)..];
        return library.EndsWith(".so", StringComparison.Ordinal) && TryGetAbi(abi, out _);
    }

    private static bool IsRelativeName(string name)
    {
        if (name.Length == 0 || name.Any(char.IsControl) || name.Contains('\\') || name.Contains(':')) return false;
        foreach (var component in name.AsSpan().Split('/'))
        {
            var part = name.AsSpan()[component];
            if (part.IsEmpty || part.SequenceEqual(".") || part.SequenceEqual("..")) return false;
        }
        return true;
    }

    private static bool TryGetAbi(string abi, out AndroidAbi architecture)
    {
        architecture = abi switch
        {
            "arm64-v8a" => new(true, 183, 0x80010002),
            "armeabi-v7a" => new(false, 40, 0x00020002),
            "x86_64" => new(true, 62, 0x80030002),
            "x86" => new(false, 3, 0x00040002),
            _ => default
        };
        return architecture.ElfMachine != 0;
    }

    private static bool Fits(ulong start, ulong length, ulong end) => start <= end && length <= end - start;
    private static ushort U16(ReadOnlySpan<byte> source) => BinaryPrimitives.ReadUInt16LittleEndian(source);
    private static uint U32(ReadOnlySpan<byte> source) => BinaryPrimitives.ReadUInt32LittleEndian(source);
    private static ulong U64(ReadOnlySpan<byte> source) => BinaryPrimitives.ReadUInt64LittleEndian(source);

    private readonly record struct AndroidAbi(bool Is64Bit, ushort ElfMachine, uint StoreVersion);
    private readonly record struct ByteRange(ulong Offset, ulong Length)
    {
        public ulong End => Offset + Length;
        public bool Overlaps(ByteRange other) => Offset < other.End && other.Offset < End;
    }

    private sealed class EntryCursor(ZipArchiveEntry entry, CancellationToken token) : IDisposable
    {
        private Stream _stream = entry.Open();
        private byte[]? _discard;
        public ulong Position { get; private set; }
        public ulong Length => (ulong)entry.Length;

        public void Read(Span<byte> destination, ulong end)
        {
            token.ThrowIfCancellationRequested();
            if (!Fits(Position, (ulong)destination.Length, end))
                throw new InvalidDataException("AssemblyStore 元数据超出声明范围。");
            _stream.ReadExactly(destination);
            Position += (ulong)destination.Length;
        }

        public void MoveTo(ulong offset)
        {
            token.ThrowIfCancellationRequested();
            if (offset > Length) throw new InvalidDataException("AssemblyStore 偏移超出 ZIP 条目。");
            if (_stream.CanSeek)
            {
                _stream.Seek((long)offset, SeekOrigin.Begin);
                Position = offset;
                return;
            }
            if (offset < Position)
            {
                _stream.Dispose();
                _stream = entry.Open();
                Position = 0;
            }
            if (offset == Position) return;
            _discard ??= ArrayPool<byte>.Shared.Rent(64 * 1024);
            while (Position < offset)
                Read(_discard.AsSpan(0, (int)Math.Min((ulong)_discard.Length, offset - Position)), offset);
        }

        public void Dispose()
        {
            _stream.Dispose();
            if (_discard is not null) ArrayPool<byte>.Shared.Return(_discard, clearArray: true);
        }
    }
}
