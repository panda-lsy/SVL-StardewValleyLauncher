using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using K4os.Compression.LZ4;
using SVL.Core.Platform.IO;

namespace SVL.Core.Platform.Services;

public sealed record AndroidSmapiRuntimeInfo(string Directory, Version Version, long? BuildCode, int ContentCount);

/// <summary>Materialize an isolated host input, without loading code or modifying the installed game.</summary>
public static class AndroidSmapiRuntime
{
    internal const int MaxImageBytes = 48 * 1024 * 1024;
    private const string Active = "active-runtime.txt";
    private static readonly string[] Required = ["StardewValley.dll", "StardewValley.GameData.dll", "MonoGame.Framework.dll"];

    internal static string? CanonicalName(string name) =>
        name.Equals("Stardew Valley.dll", StringComparison.OrdinalIgnoreCase) ? Required[0] :
        Required.FirstOrDefault(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));

    // root is already scoped to the installed package and Android build code by the caller.
    public static async Task<AndroidSmapiRuntimeInfo> PrepareAsync(Stream zip, IReadOnlyList<string> apks,
        string root, Action verifyGameUnchanged, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        root = Path.GetFullPath(root);
        Directory.CreateDirectory(root);
        var temp = Directory.CreateDirectory(Path.Combine(root, ".prepare-" + Guid.NewGuid().ToString("N")));
        try
        {
            var bundle = await AndroidSmapiBundle.PrepareAsync(zip, temp.FullName, token).ConfigureAwait(false);
            var host = Path.Combine(temp.FullName, "host");
            var game = Path.Combine(host, "game");
            Directory.CreateDirectory(game);
            Directory.Move(bundle.Directory, Path.Combine(host, "smapi"));
            var report = AndroidGameAssemblyStoreInspector.InspectInstalledArchives(apks, "arm64-v8a", (name, bytes) =>
            {
                var image = DecodeAndVerify(name, bytes);
                token.ThrowIfCancellationRequested();
                using var file = new FileStream(Path.Combine(game, name), FileMode.CreateNew, FileAccess.Write);
                file.Write(image);
            }, token);
            if (!report.IsComplete || !report.HasSupportedStore ||
                Required.Any(name => !File.Exists(Path.Combine(game, name))))
                throw new InvalidDataException("游戏分包缺少 ARM64 AssemblyStore v2/v3、游戏程序集或 Content。");
            using var content = new AndroidGameContentSource(apks, token);
            content.CheckSample();

            // The directory name covers all SMAPI files and the extracted game DLLs.
            // Only switch the active pointer after the complete set has been verified.
            var id = ComputeId(host, token);
            var destination = Path.Combine(root, "runtime-" + id);
            var damaged = Directory.Exists(destination) && ComputeId(destination, token) != id;
            verifyGameUnchanged();
            token.ThrowIfCancellationRequested();
            if (damaged) Directory.Move(destination, Path.Combine(root, "damaged-" + Guid.NewGuid().ToString("N")));
            if (!Directory.Exists(destination)) Directory.Move(host, destination);
            var pointer = Path.Combine(temp.FullName, Active);
            File.WriteAllText(pointer, id);
            token.ThrowIfCancellationRequested();
            File.Move(pointer, Path.Combine(root, Active), overwrite: true);
            return new(destination, bundle.Version, bundle.BuildCode, content.Count);
        }
        finally { temp.Delete(recursive: true); }
    }

    public static AndroidSmapiRuntimeInfo? Inspect(string root, int contentCount, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var pointer = new FileInfo(Path.Combine(root, Active));
        if (!pointer.Exists) return null;
        if (pointer.Length != 64 || pointer.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Android SMAPI 运行记录损坏。");
        var id = File.ReadAllText(pointer.FullName);
        if (id.Length != 64 || !id.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Android SMAPI 运行记录无效。");
        var path = Path.Combine(root, "runtime-" + id);
        if (!Directory.Exists(path) || ComputeId(path, token) != id ||
            Required.Any(name => !File.Exists(Path.Combine(path, "game", name))))
            throw new InvalidDataException("Android SMAPI 运行文件不完整或已改变，请重新准备。");
        using var stream = File.OpenRead(Path.Combine(path, "smapi", "StardewModdingAPI.dll"));
        var (version, build) = AndroidSmapiBundle.ReadAssemblyInfo(stream);
        return new(path, version, build, contentCount);
    }

    /// <summary>Check the three prepared images against the current ARM64 splits, even
    /// after a same-version reinstall. This is a consistency check, not a license check.</summary>
    public static AndroidSmapiRuntimeInfo? InspectInstalled(string root, IReadOnlyList<string> apks,
        CancellationToken token = default)
    {
        var prepared = Inspect(root, 0, token);
        if (prepared is null) return null;
        var remaining = new HashSet<string>(Required, StringComparer.Ordinal);
        var report = AndroidGameAssemblyStoreInspector.InspectInstalledArchives(apks, "arm64-v8a", (name, bytes) =>
        {
            token.ThrowIfCancellationRequested();
            var current = DecodeAndVerify(name, bytes);
            using var saved = File.OpenRead(Path.Combine(prepared.Directory, "game", name));
            if (!remaining.Remove(name) || saved.Length != current.Length ||
                !SHA256.HashData(saved).AsSpan().SequenceEqual(SHA256.HashData(current)))
                throw new InvalidDataException($"已安装的 {name} 与暂存版本不同，请重新准备 Android SMAPI。");
        }, token);
        token.ThrowIfCancellationRequested();
        if (!report.IsComplete || !report.HasSupportedStore || remaining.Count != 0)
            throw new InvalidDataException("当前游戏分包不完整，无法核对 Android SMAPI。");
        return prepared with { ContentCount = report.ContentAssetCount };
    }

    internal static byte[] DecodeAndVerify(string name, byte[] image, bool gameAssembly = true)
    {
        if (image.AsSpan().StartsWith("XALZ"u8))
        {
            if (image.Length <= 12) throw new InvalidDataException($"{name} 的 XALZ 头不完整。");
            var length = BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(8));
            if (length is 0 or > MaxImageBytes) throw new InvalidDataException($"{name} 的 XALZ 解压长度无效。");
            var decoded = new byte[length];
            if (LZ4Codec.Decode(image.AsSpan(12), decoded) != decoded.Length)
                throw new InvalidDataException($"{name} 的 LZ4 数据损坏。");
            image = decoded;
        }
        try
        {
            using var pe = new PEReader(new MemoryStream(image, writable: false));
            if (!pe.HasMetadata) throw new BadImageFormatException();
            var metadata = pe.GetMetadataReader();
            if (!metadata.IsAssembly || !string.Equals(gameAssembly
                ? CanonicalName(metadata.GetString(metadata.GetAssemblyDefinition().Name) + ".dll")
                : metadata.GetString(metadata.GetAssemblyDefinition().Name) + ".dll", name, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"游戏程序集身份不匹配：{name}");
            return image;
        }
        catch (BadImageFormatException ex) { throw new InvalidDataException($"游戏程序集无效：{name}", ex); }
    }

    private static string ComputeId(string root, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var files = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        var entries = 0;
        while (pending.TryPop(out var directory))
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("运行目录中不能有链接。");
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(path);
                if (++entries > 16384 || (attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("运行目录条目超限或包含链接。");
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(path);
                else files.Add(path);
            }
        }
        long remaining = 256L * 1024 * 1024;
        foreach (var file in files.Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            using var stream = File.OpenRead(file);
            if ((remaining -= stream.Length) < 0) throw new InvalidDataException("运行文件总大小超限。");
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(root, file).Replace('\\', '/') + "\0"));
            hash.AppendData(SHA256.HashData(stream));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
