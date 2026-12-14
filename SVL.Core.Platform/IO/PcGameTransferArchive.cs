using System.IO.Compression;
using System.Text.Json;

namespace SVL.Core.Platform.IO;

/// <summary>
/// 将用户自己安装/通过 SteamCMD 下载的 PC 游戏文件导出为 Android SAF 可导入的 ZIP。
/// 只导出游戏根目录运行文件和 Content，不导出 Steam 配置、账户数据、Mod、存档。
/// 此服务不下载/授权游戏，登录与购买权限由用户自己的 SteamCMD 负责。
/// </summary>
public static class PcGameTransferArchive
{
    private const long MaxExpandedBytes = 8L * 1024 * 1024 * 1024;
    private const long MaxArchiveBytes = 4L * 1024 * 1024 * 1024;
    private const int MaxFiles = 100_000;

    private static readonly HashSet<string> RuntimeFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content", "runtimes", "lib", "Frameworks"
    };

    private static readonly HashSet<string> RootRuntimeFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Stardew Valley.dll", "StardewValley.GameData.dll", "Stardew Valley.exe",
        "Stardew Valley.deps.json", "Stardew Valley.runtimeconfig.json",
        "Steamworks.NET.dll", "MonoGame.Framework.dll", "xTile.dll", "BmFont.dll",
        "CPExtBmFont.dll", "Lidgren.Network.dll", "SkiaSharp.dll", "TextCopy.dll",
        "SDL2.dll", "libSkiaSharp.dll", "liblwjgl_lz4.dll", "soft_oal.dll",
        "coreclr.dll", "clrjit.dll", "clretwrc.dll", "hostfxr.dll", "hostpolicy.dll",
        "mscorlib.dll", "mscorrc.dll", "netstandard.dll", "ucrtbase.dll"
    };

    private static readonly HashSet<string> ContentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".xnb", ".xgs", ".xsb", ".xwb", ".fnt", ".mgfxo"
    };

    private static readonly HashSet<string> RuntimeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll", ".so", ".dylib"
    };

    /// <summary>只检查游戏结构，不从 Steam 元数据推断用户拥有游戏。</summary>
    public static bool IsPcGameDirectory(string? directory)
    {
        return !string.IsNullOrWhiteSpace(directory) &&
            File.Exists(Path.Combine(directory, "Stardew Valley.dll")) &&
            File.Exists(Path.Combine(directory, "StardewValley.GameData.dll")) &&
            Directory.Exists(Path.Combine(directory, "Content")) &&
            Directory.EnumerateFiles(Path.Combine(directory, "Content"), "*.xnb",
                SearchOption.AllDirectories).Any();
    }

    private static HashSet<string> ReadDependencyRuntimeNames(string root)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var file = Path.Combine(root, "Stardew Valley.deps.json");
        if (!File.Exists(file)) return result;
        if (new FileInfo(file).Length > 16 * 1024 * 1024)
            throw new InvalidDataException("游戏依赖清单过大。");
        using var stream = File.OpenRead(file);
        using var json = JsonDocument.Parse(stream);
        if (!json.RootElement.TryGetProperty("targets", out var targets) ||
            targets.ValueKind != JsonValueKind.Object) return result;
        foreach (var target in targets.EnumerateObject())
        {
            if (target.Value.ValueKind != JsonValueKind.Object) continue;
            foreach (var library in target.Value.EnumerateObject())
            {
                if (library.Value.ValueKind != JsonValueKind.Object) continue;
                foreach (var group in library.Value.EnumerateObject())
                {
                    if (group.Name is not ("runtime" or "native" or "runtimeTargets") ||
                        group.Value.ValueKind != JsonValueKind.Object) continue;
                    foreach (var asset in group.Value.EnumerateObject())
                    {
                        var name = Path.GetFileName(asset.Name.Replace('\\', '/'));
                        if (RuntimeExtensions.Contains(Path.GetExtension(name)))
                            result.Add(name);
                    }
                }
            }
        }
        return result;
    }

    public static async Task<string> ExportAsync(
        string gameDirectory, string destinationZip,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationZip);
        var root = Path.GetFullPath(gameDirectory);
        var output = Path.GetFullPath(destinationZip);
        if (!IsPcGameDirectory(root))
            throw new InvalidDataException("未找到完整的 PC 游戏主 DLL、GameData 和 Content XNB，拒绝导出不完整 Depot。");
        if (!output.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Android 转移文件必须为 ZIP。", nameof(destinationZip));
        if (File.Exists(output))
            throw new IOException("目标 ZIP 已存在，请另选名称，避免覆盖原有文件。");
        if (output.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) +
            Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ?
            StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new IOException("ZIP 不能写入正在打包的游戏目录。");

        // 导出前只在允许的游戏文件/内容目录内索引；不遍历 SteamCMD 的 config、
        // userdata、Mods、Saves，也不复制 .vdf/sentry/ssfn/令牌等凭据。
        var files = new List<(string Path, string EntryName, long Length)>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var noLinks = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        long total = 0;
        var dependencyNames = ReadDependencyRuntimeNames(root);
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(file);
            var isFrameworkLibrary = name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                (name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                 name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
                 name.StartsWith("api-ms-win-", StringComparison.OrdinalIgnoreCase));
            if (RootRuntimeFiles.Contains(name) || dependencyNames.Contains(name) || isFrameworkLibrary)
                AddFile(file, name);
        }

        foreach (var folder in Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!RuntimeFolders.Contains(Path.GetFileName(folder))) continue;
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("游戏资源目录不能是符号链接。");
            // ReparsePoint 目录不会被递归访问，避免 ZIP 误收录 Content 下
            // 指向游戏目录外的目录联接或符号链接。
            foreach (var file in Directory.EnumerateFiles(folder, "*", noLinks))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                var isContent = Path.GetFileName(folder).Equals("Content", StringComparison.OrdinalIgnoreCase);
                if (isContent)
                {
                    if (!ContentExtensions.Contains(Path.GetExtension(file)) &&
                        !relative.Equals("Content/ContentHashes.json", StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                else if (!RuntimeExtensions.Contains(Path.GetExtension(file)))
                    continue;
                AddFile(file, relative);
            }
        }

        if (!files.Any(f => f.EntryName.Equals("Stardew Valley.dll", StringComparison.Ordinal)) ||
            !files.Any(f => f.EntryName.Equals("StardewValley.GameData.dll", StringComparison.Ordinal)) ||
            !files.Any(f => f.EntryName.StartsWith("Content/", StringComparison.OrdinalIgnoreCase) &&
                f.EntryName.EndsWith(".xnb", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("缺少 PC 游戏必要文件，不能创建可导入的 ZIP。");

        var parent = Path.GetDirectoryName(output)!;
        Directory.CreateDirectory(parent);
        var temporary = Path.Combine(parent, "." + Path.GetFileName(output) +
            "." + Guid.NewGuid().ToString("N") + ".partial");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None, 131072, useAsync: true))
            {
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    for (var index = 0; index < files.Count; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var file = files[index];
                        var entry = archive.CreateEntry(file.EntryName, CompressionLevel.Fastest);
                        await using var input = File.OpenRead(file.Path);
                        await using var zipOut = entry.Open();
                        await input.CopyToAsync(zipOut, cancellationToken);
                        if (index % 128 == 0 || index == files.Count - 1)
                            progress?.Report($"正在准备 Android 游戏 ZIP：{index + 1}/{files.Count}");
                    }
                }
                await stream.FlushAsync(cancellationToken);
            }

            if (new FileInfo(temporary).Length > MaxArchiveBytes)
                throw new InvalidDataException("导出 ZIP 超过 Android 导入器 4 GiB 限制。");
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, output);
            progress?.Report("已完成 Android 可导入的游戏 ZIP。请自行通过 USB 或本地传输复制到 Android。");
            return output;
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }

        void AddFile(string path, string entryName)
        {
            var info = new FileInfo(path);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("游戏资源包含不允许打包的符号链接：" + entryName);
            if (entryName.StartsWith('/') || entryName.Contains(':') ||
                entryName.Split('/').Any(x => x is "." or ".." || x.Any(char.IsControl)))
                throw new InvalidDataException("游戏文件名不安全：" + entryName);
            if (!names.Add(entryName))
                throw new InvalidDataException("游戏文件名出现大小写冲突：" + entryName);
            if (files.Count >= MaxFiles || info.Length > MaxExpandedBytes - total)
                throw new InvalidDataException("游戏文件数量或总大小超出 Android 导入器限制。");
            files.Add((path, entryName, info.Length));
            total += info.Length;
        }
    }
}
