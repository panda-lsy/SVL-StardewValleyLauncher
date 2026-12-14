using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace SVL.Core.Platform.IO;

/// <summary>Metadata for a user-selected Android SMAPI bundle stored for later host integration.</summary>
public sealed record AndroidSmapiBundleInfo(Version Version, long? BuildCode, string Directory, int FileCount);

public static class AndroidSmapiBundle
{
    private const string MainAssembly = "StardewModdingAPI.dll";
    private const int MaxZipBytes = 24 * 1024 * 1024;
    private const int MaxExtractedBytes = 96 * 1024 * 1024;
    private const int MaxAssemblyBytes = 16 * 1024 * 1024;
    private const int MaxEntries = 4096;

    /// <summary>Validates the Android entry point without loading code, then stages the package atomically.</summary>
    public static async Task<AndroidSmapiBundleInfo> PrepareAsync(Stream source, string destinationRoot,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationRoot);
        var copyBuffer = new byte[64 * 1024];
        using var zipBytes = new MemoryStream();
        await CopyBoundedAsync(source, zipBytes, copyBuffer, MaxZipBytes, token).ConfigureAwait(false);
        var hash = Convert.ToHexStringLower(SHA256.HashData(zipBytes.GetBuffer().AsSpan(0, (int)zipBytes.Length)));
        zipBytes.Position = 0;
        using var zip = new ZipArchive(zipBytes, ZipArchiveMode.Read, leaveOpen: true);
        var entries = ReadEntries(zip);
        var assemblies = entries.Where(item => Path.GetFileName(item.Path)
            .Equals(MainAssembly, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (assemblies.Length != 1)
            throw new InvalidDataException("请选择含有一个 StardewModdingAPI.dll 的 Android SMAPI ZIP。");

        var main = assemblies[0];
        var prefix = main.Path[..(main.Path.LastIndexOf('/') + 1)];
        if (prefix.Count(ch => ch == '/') > 1 || entries.Any(item => !item.Path.StartsWith(prefix, StringComparison.Ordinal)))
            throw new InvalidDataException("Android SMAPI 文件需位于 ZIP 根目录或同一层包装目录中。");
        using var assemblyBytes = new MemoryStream();
        await using (var input = main.Entry.Open())
            await CopyBoundedAsync(input, assemblyBytes, copyBuffer, MaxAssemblyBytes, token).ConfigureAwait(false);
        if (assemblyBytes.Length != main.Entry.Length)
            throw new InvalidDataException("SMAPI 入口程序集不完整。");
        assemblyBytes.Position = 0;
        var (version, buildCode) = ReadAssemblyInfo(assemblyBytes);

        token.ThrowIfCancellationRequested();
        var root = Path.GetFullPath(destinationRoot);
        var destination = Path.Combine(root, hash);
        var result = new AndroidSmapiBundleInfo(version, buildCode, destination, entries.Length);
        if (Directory.Exists(destination)) return result;

        Directory.CreateDirectory(root);
        // Keep staging and the final directory on the same filesystem for an atomic move.
        var staging = Path.Combine(root, ".prepare-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            foreach (var (entry, path) in entries)
            {
                token.ThrowIfCancellationRequested();
                var relative = path[prefix.Length..];
                if (string.Equals(path, main.Path, StringComparison.Ordinal)) relative = MainAssembly;
                var outputPath = Path.Combine(staging, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
                await using var input = entry.Open();
                await using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, copyBuffer.Length, useAsync: true);
                var copied = await CopyBoundedAsync(input, output, copyBuffer, entry.Length, token).ConfigureAwait(false);
                if (copied != entry.Length) throw new InvalidDataException("Android SMAPI ZIP 中的文件不完整。");
            }
            token.ThrowIfCancellationRequested();
            try { Directory.Move(staging, destination); }
            catch (IOException) when (Directory.Exists(destination)) { /* Concurrent import already committed this ZIP. */ }
            return result;
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    private static (ZipArchiveEntry Entry, string Path)[] ReadEntries(ZipArchive archive)
    {
        if (archive.Entries.Count > MaxEntries) throw new InvalidDataException("Android SMAPI ZIP 文件过多。");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<(ZipArchiveEntry Entry, string Path)>();
        long bytes = 0;
        foreach (var entry in archive.Entries)
        {
            var path = entry.FullName.Replace('\\', '/');
            var isDirectory = path.EndsWith('/');
            if (isDirectory) path = path[..^1];
            var parts = path.Split('/');
            if (path.Length > 300 || parts.Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                    part.Any(c => char.IsControl(c) || ":*?\"<>|".Contains(c))) ||
                ((entry.ExternalAttributes >> 16) & 0xF000) is not (0 or 0x4000 or 0x8000))
                throw new InvalidDataException("Android SMAPI ZIP 含有无效路径或非普通文件。");
            if (!seen.Add(path)) throw new InvalidDataException("Android SMAPI ZIP 含有重复路径。");
            if (entry.Length > MaxExtractedBytes - bytes)
                throw new InvalidDataException("解压后的 Android SMAPI 文件超过大小限制。");
            bytes += entry.Length;
            if (!isDirectory) files.Add((entry, path));
        }

        var filePaths = files.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in seen)
        {
            for (var separator = path.LastIndexOf('/'); separator >= 0; separator = path[..separator].LastIndexOf('/'))
                if (filePaths.Contains(path[..separator])) throw new InvalidDataException("Android SMAPI ZIP 的文件和目录路径冲突。");
        }
        return files.ToArray();
    }

    internal static (Version Version, long? BuildCode) ReadAssemblyInfo(Stream source)
    {
        try
        {
            using var pe = new PEReader(source, PEStreamOptions.LeaveOpen);
            if (!pe.HasMetadata) throw new BadImageFormatException();
            var metadata = pe.GetMetadataReader();
            if (!metadata.IsAssembly || metadata.GetString(metadata.GetAssemblyDefinition().Name) != "StardewModdingAPI")
                throw new BadImageFormatException();
            var rawVersion = ReadConstant(metadata, "StardewModdingAPI", "EarlyConstants", "RawApiVersionForAndroid");
            if (!Version.TryParse(rawVersion, out var version) || version.Major < 4)
                throw new InvalidDataException("此压缩包缺少 Android SMAPI 1.6 适配版的程序集标记。请从上游页面下载 Android ZIP。");
            if (!HasMainMethod(metadata)) throw new InvalidDataException("Android SMAPI 缺少 Program.Main 入口。");
            var buildCode = ReadConstant(metadata, "StardewModdingAPI.Mobile", "SMAPIAndroidBuild", "BuildCode");
            return (version, long.TryParse(buildCode, out var build) && build > 0 ? build : null);
        }
        catch (BadImageFormatException ex)
        {
            throw new InvalidDataException("不能读取 Android SMAPI 的 .NET 程序集元数据。", ex);
        }
    }

    private static bool HasMainMethod(MetadataReader metadata) => metadata.TypeDefinitions.Any(handle =>
    {
        var type = metadata.GetTypeDefinition(handle);
        return metadata.StringComparer.Equals(type.Namespace, "StardewModdingAPI") &&
               metadata.StringComparer.Equals(type.Name, "Program") &&
               type.GetMethods().Any(methodHandle =>
               {
                   var method = metadata.GetMethodDefinition(methodHandle);
                   return metadata.StringComparer.Equals(method.Name, "Main") &&
                          method.Attributes.HasFlag(System.Reflection.MethodAttributes.Static);
               });
    });

    private static string? ReadConstant(MetadataReader metadata, string ns, string typeName, string fieldName)
    {
        foreach (var typeHandle in metadata.TypeDefinitions)
        {
            var type = metadata.GetTypeDefinition(typeHandle);
            if (!metadata.StringComparer.Equals(type.Namespace, ns) || !metadata.StringComparer.Equals(type.Name, typeName)) continue;
            foreach (var fieldHandle in type.GetFields())
            {
                var field = metadata.GetFieldDefinition(fieldHandle);
                if (!metadata.StringComparer.Equals(field.Name, fieldName) || field.GetDefaultValue().IsNil) continue;
                var value = metadata.GetConstant(field.GetDefaultValue());
                if (value.TypeCode != ConstantTypeCode.String) return null;
                var reader = metadata.GetBlobReader(value.Value);
                return reader.Length is > 0 and <= 128 ? reader.ReadUTF16(reader.Length) : null;
            }
        }
        return null;
    }

    private static async Task<long> CopyBoundedAsync(Stream input, Stream output, byte[] buffer, long limit,
        CancellationToken token)
    {
        long bytes = 0;
        int count;
        while ((count = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            if (count > limit - bytes) throw new InvalidDataException("Android SMAPI 文件超过大小限制。");
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            bytes += count;
        }
        return bytes;
    }
}
