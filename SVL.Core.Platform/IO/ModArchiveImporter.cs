using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SVL.Core.Platform.IO;

/// <summary>
/// 安全地将一个 SMAPI Mod ZIP 导入某个实例的 Mods 目录。
/// 接受单 Mod 或包含多个子 Mod 的 ZIP，按 UniqueID 拒绝重复安装。
/// </summary>
public static class ModArchiveImporter
{
    private const long MaxArchiveBytes = 1024L * 1024 * 1024;
    private const long MaxExpandedBytes = 512L * 1024 * 1024;
    private const int MaxEntries = 10_000;

    public static async Task<string> ImportZipAsync(
        Stream source, string gameDirectory, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);
        if (!File.Exists(Path.Combine(gameDirectory, "Stardew Valley.dll")) ||
            !Directory.Exists(Path.Combine(gameDirectory, "Content")))
            throw new InvalidDataException("所选实例不是已导入的 PC 游戏目录。");

        return await ImportZipToModsAsync(source, Path.Combine(gameDirectory, "Mods"), progress, cancellationToken);
    }

    /// <summary>
    /// 复用同一套 Mod 清单、ZIP 路径与大小安全校验，将 Mod 暂存至指定 Mods 根目录。
    /// Android SAF 安装可先导入私有缓存，再复制到用户明确授权的宿主目录。
    /// </summary>
    public static async Task<string> ImportZipToModsAsync(
        Stream source, string modsRoot, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default, Action<string, string>? stage = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(modsRoot);
        Directory.CreateDirectory(modsRoot);
        var staging = Path.Combine(modsRoot, ".import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var archiveFile = Path.Combine(staging, "mod.zip");
            await using (var output = new FileStream(archiveFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true))
                await CopyLimitedAsync(source, output, MaxArchiveBytes, cancellationToken);

            progress?.Report("正在检查 Mod 包…");
            using var archive = ZipFile.OpenRead(archiveFile);
            if (archive.Entries.Count > MaxEntries)
                throw new InvalidDataException("Mod 包包含过多文件。");

            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entries = new List<(ZipArchiveEntry Entry, string Path)>();
            long expanded = 0;
            foreach (var entry in archive.Entries)
            {
                var raw = entry.FullName.Replace('\\', '/');
                var parts = raw.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (raw.StartsWith('/') || raw.Contains(':') ||
                    parts.Any(p => p is "." or ".." || p.Any(char.IsControl)) ||
                    ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                    throw new InvalidDataException("Mod 包包含无效路径或符号链接。");

                if (parts.Length == 0) continue;
                var path = string.Join('/', parts) + (raw.EndsWith('/') ? "/" : "");
                if (!paths.Add(path.TrimEnd('/')))
                    throw new InvalidDataException("Mod 包包含重复路径。");
                if (entry.Length > MaxExpandedBytes - expanded)
                    throw new InvalidDataException("Mod 包解压后超出大小限制。");
                expanded += entry.Length;
                entries.Add((entry, path));
            }

            var manifests = entries
                .Where(item => !item.Path.EndsWith('/') &&
                    item.Path.EndsWith("manifest.json", StringComparison.OrdinalIgnoreCase) &&
                    Path.GetFileName(item.Path).Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (manifests.Count == 0)
                throw new InvalidDataException("Mod ZIP 中没有 SMAPI manifest.json。");

            var incomingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var manifestPrefixes = new List<string>();
            var components = new List<(string Prefix, string UniqueId)>();
            foreach (var manifest in manifests)
            {
                if (manifest.Entry.Length > 256 * 1024)
                    throw new InvalidDataException("Mod 清单过大。");
                using var manifestStream = manifest.Entry.Open();
                using var json = await JsonDocument.ParseAsync(manifestStream,
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true },
                    cancellationToken);
                var uniqueId = GetUniqueId(json.RootElement);
                if (uniqueId.Length > 120 || uniqueId.Any(c =>
                        !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
                    throw new InvalidDataException("Mod UniqueID 包含不支持的字符。");
                if (!incomingIds.Add(uniqueId))
                    throw new InvalidDataException("Mod 包中存在重复的 UniqueID：" + uniqueId);
                var prefix = manifest.Path[..^"manifest.json".Length];
                manifestPrefixes.Add(prefix);
                components.Add((prefix, uniqueId));
            }

            // A previously installed Mod need not use our generated directory name.
            // Scan every existing manifest before writing anything into the game.
            var pendingDirectories = new Stack<string>();
            pendingDirectories.Push(modsRoot);
            while (pendingDirectories.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = pendingDirectories.Pop();
                foreach (var child in Directory.EnumerateDirectories(current))
                {
                    if (Path.GetFileName(child).StartsWith(".import-", StringComparison.OrdinalIgnoreCase) ||
                        (File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                        continue;
                    pendingDirectories.Push(child);
                }
                foreach (var installedManifest in Directory.EnumerateFiles(current, "*", SearchOption.TopDirectoryOnly)
                    .Where(path => Path.GetFileName(path).Equals("manifest.json", StringComparison.OrdinalIgnoreCase)))
                {
                    if ((File.GetAttributes(installedManifest) & FileAttributes.ReparsePoint) != 0)
                        continue;
                    try
                    {
                        using var installed = File.OpenRead(installedManifest);
                        if (installed.Length > 256 * 1024) continue;
                        using var json = await JsonDocument.ParseAsync(installed,
                            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true },
                            cancellationToken);
                        var existingId = GetUniqueId(json.RootElement);
                        if (incomingIds.Contains(existingId))
                            throw new IOException("已安装相同 UniqueID 的 Mod，请先备份并处理旧版本：" + existingId);
                    }
                    catch (JsonException) { /* an invalid unrelated manifest cannot identify a Mod */ }
                    catch (InvalidDataException) { /* no usable UniqueID */ }
                }
            }

            var firstId = incomingIds.OrderBy(id => id, StringComparer.OrdinalIgnoreCase).First();
            var destination = Path.Combine(modsRoot, "mod-" + firstId);
            if (Directory.Exists(destination) || File.Exists(destination))
                throw new IOException("目标目录已存在。为防止覆盖，请先备份并移走旧版本。");

            // Strip only the wrapper shared by every child; retain the package's
            // internal parent/child layout and any existing source metadata.
            var manifestPrefix = manifestPrefixes[0];
            while (manifestPrefixes.Any(prefix => !prefix.StartsWith(manifestPrefix, StringComparison.OrdinalIgnoreCase)))
            {
                var previousSlash = manifestPrefix.TrimEnd('/').LastIndexOf('/');
                manifestPrefix = previousSlash < 0 ? string.Empty : manifestPrefix[..(previousSlash + 1)];
            }
            var unpacked = Path.Combine(staging, "contents");
            Directory.CreateDirectory(unpacked);
            var selected = entries.Where(e => e.Path.StartsWith(manifestPrefix, StringComparison.OrdinalIgnoreCase)).ToList();
            for (var index = 0; index < selected.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (entry, path) = selected[index];
                var relative = path[manifestPrefix.Length..].TrimEnd('/');
                if (relative.Length == 0) continue;
                var target = Path.Combine(unpacked, relative.Replace('/', Path.DirectorySeparatorChar));
                if (path.EndsWith('/'))
                {
                    Directory.CreateDirectory(target);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await using var input = entry.Open();
                await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true);
                if (await CopyLimitedAsync(input, output, entry.Length, cancellationToken) != entry.Length)
                    throw new InvalidDataException("Mod 文件未完整解压。");
                if ((index + 1) % 20 == 0 || index + 1 == selected.Count)
                    progress?.Report($"正在导入 Mod：{index + 1}/{selected.Count}");
            }

            if (components.Count > 1)
                await WritePackageRelationsAsync(unpacked, Path.GetFileName(destination),
                    manifestPrefix, components, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (stage == null) Directory.Move(unpacked, destination);
            else stage(unpacked, destination);
            return destination;
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    private static async Task WritePackageRelationsAsync(
        string unpacked, string packageName, string commonPrefix,
        IReadOnlyList<(string Prefix, string UniqueId)> components, CancellationToken ct)
    {
        var nodes = components.Select(component =>
            (Relative: component.Prefix[commonPrefix.Length..].TrimEnd('/'), component.UniqueId)).ToList();
        if (!nodes.Any(node => node.Relative.Length == 0))
            nodes.Add((string.Empty, packageName));

        string? ParentOf(string relative)
        {
            if (relative.Length == 0) return null;
            return nodes.Where(node => node.Relative.Length == 0 ||
                    relative.StartsWith(node.Relative + "/", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(node => node.Relative.Length)
                .Select(node => node.Relative)
                .FirstOrDefault();
        }

        string PortablePath(string relative) => relative.Length == 0
            ? packageName : packageName + "/" + relative;

        foreach (var node in nodes)
        {
            ct.ThrowIfCancellationRequested();
            var directory = node.Relative.Length == 0 ? unpacked :
                Path.Combine(unpacked, node.Relative.Replace('/', Path.DirectorySeparatorChar));
            var metadataPath = Path.Combine(directory, "svl-source.json");
            JsonObject source;
            if (File.Exists(metadataPath))
            {
                if (new FileInfo(metadataPath).Length > 1024 * 1024)
                    throw new InvalidDataException("Mod 来源信息过大。");
                var text = await File.ReadAllTextAsync(metadataPath, ct);
                source = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
                    { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                    ?? throw new InvalidDataException("Mod 来源信息不是有效的 JSON 对象。");
            }
            else source = new JsonObject();

            var parent = ParentOf(node.Relative);
            if (parent is not null)
            {
                var parentNode = nodes.First(item => item.Relative.Equals(parent, StringComparison.OrdinalIgnoreCase));
                source["parentMod"] = new JsonObject
                {
                    ["id"] = parentNode.UniqueId,
                    ["name"] = parentNode.UniqueId,
                    ["relativePath"] = PortablePath(parent)
                };
                source["sourceKind"] ??= "parent-inherited";
            }
            else source["sourceKind"] ??= "local-archive";

            var children = nodes.Where(item => ParentOf(item.Relative)?.Equals(
                node.Relative, StringComparison.OrdinalIgnoreCase) == true).ToArray();
            if (children.Length > 0)
            {
                source["isParentMod"] = true;
                var references = new JsonArray();
                foreach (var child in children)
                    references.Add(new JsonObject
                    {
                        ["id"] = child.UniqueId,
                        ["name"] = child.UniqueId,
                        ["uniqueId"] = child.UniqueId,
                        ["relativePath"] = PortablePath(child.Relative)
                    });
                source["childMods"] = references;
            }
            await File.WriteAllTextAsync(metadataPath,
                source.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);
        }
    }

    private static string GetUniqueId(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object)
            foreach (var property in root.EnumerateObject())
                if (property.Name.Equals("UniqueID", StringComparison.OrdinalIgnoreCase) &&
                    property.Value.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(property.Value.GetString()))
                    return property.Value.GetString()!.Trim();
        throw new InvalidDataException("Mod 清单缺少 UniqueID。");
    }

    private static async Task<long> CopyLimitedAsync(Stream input, Stream output, long limit, CancellationToken ct)
    {
        var buffer = new byte[131072];
        long total = 0;
        int size;
        while ((size = await input.ReadAsync(buffer, ct)) > 0)
        {
            total += size;
            if (total > limit)
                throw new InvalidDataException("Mod 文件超过允许的大小限制。");
            await output.WriteAsync(buffer.AsMemory(0, size), ct);
        }
        return total;
    }
}
