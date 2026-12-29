using System.IO.Compression;
using System.Text.Json;

namespace SVL.Avalonia.Services;

public sealed partial class ModpackInstallService
{
    // Query the volume containing the transaction, not the system or temporary volume.
    public static Func<string,long>? MobilePackFreeSpace { get; set; }

    internal static void CheckPackSpace(string directory, long required, Func<string,long>? available = null)
    {
        const long mib = 1024 * 1024;
        long reserve = (OperatingSystem.IsAndroid() ? 256L : 128L) * mib;
        long free = (available ?? MobilePackFreeSpace)?.Invoke(directory) ??
            new DriveInfo(Path.GetFullPath(directory)).AvailableFreeSpace;
        if (required < 0 || free < reserve || required > free - reserve)
            throw new IOException($"空间不足：可用 {free / mib} MiB，当前步骤需要约 {Math.Ceiling(required / (double)mib)} MiB，另需预留 {reserve / mib} MiB。请释放空间后重试。");
    }

    private sealed record Component(string Prefix, string Id, string Version, bool IsPack);

    private static string[] SafeParts(string path)
    {
        var parts = path.Split('/');
        if (parts.Any(p => p.Length == 0 || p is "." or ".." || p.EndsWith('.') || p != p.Trim() ||
            p.Contains(':') || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new InvalidDataException("更新包包含不安全路径。");
        return parts;
    }

    private static Component? ReadComponent(ZipArchiveEntry entry, string relative)
    {
        if (entry.Length is <= 0 or > 1048576) throw new InvalidDataException("组件清单大小异常。");
        using var input = entry.Open();
        var bytes = new byte[(int)entry.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new InvalidDataException("组件清单长度异常。");
        using var doc = JsonDocument.Parse(System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'),ManifestJsonOptions);
        var json = doc.RootElement;
        if (IsTextureIndexJson(json)) return null;
        var id = GetJsonString(json,"UniqueID")?.Trim() ?? "";
        var version = GetJsonString(json,"Version")?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(id) || id.Any(char.IsControl) || version.Length == 0 ||
            version.Any(char.IsControl) || id.StartsWith("SMAPI.",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新包包含无效组件或加载器。");
        var isPack = TryGetJsonPropertyIgnoreCase(json, "ContentPackFor", out var pack) &&
            pack.ValueKind != JsonValueKind.Null;
        if (isPack && (GetJsonString(json, "EntryDll") != null ||
            (pack.ValueKind == JsonValueKind.Object ? GetJsonString(pack, "UniqueID") == null :
                pack.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(pack.GetString()))))
            throw new InvalidDataException("配套内容包身份不明确或同时声明了程序入口。");
        return new(relative[..(relative.LastIndexOf('/') + 1)], id, version, isPack);
    }

    private static void StageComponents(string archive, PackTarget target, ModInstallTransaction transaction,
        Dictionary<string,string?> identities, List<string> descriptions, PackPreview preview,
        CancellationToken token, Func<string,long>? available)
    {
        using var zip = ZipFile.OpenRead(archive);
        if (zip.Entries.Count > 30000) throw new InvalidDataException("归档文件过多。");
        var files = zip.Entries.Select(e => (Entry:e, Path:e.FullName.Replace('\\','/')))
            .Where(p => !p.Path.EndsWith('/') && !p.Path.StartsWith("__MACOSX/",StringComparison.OrdinalIgnoreCase)).ToArray();
        var ids = StringComparer.OrdinalIgnoreCase;
        var unique = new HashSet<string>(ids);
        var components = new List<Component>();
        long bytes = 0;
        foreach (var (entry,path) in files)
        {
            token.ThrowIfCancellationRequested();
            var parts = SafeParts(path);
            if (!unique.Add(path) || (entry.ExternalAttributes >> 16 & 0xf000) == 0xa000 ||
                entry.Length > 512L * 1024 * 1024 - bytes)
                throw new InvalidDataException("更新包含重复路径、链接或解压体积过大。");
            bytes += entry.Length;
            if (ids.Equals(parts[^1],"manifest.json") && ReadComponent(entry,path) is { } component)
                components.Add(component);
        }
        if (components.Count == 0 || components.Count > 128 || components.Select(c => c.Id).Distinct(ids).Count() != components.Count)
            throw new InvalidDataException("缺少组件、重复 ID 或组件数量过多。");
        var parents = components.Where(c => !c.IsPack).ToArray();
        if (components.Count > 1 && parents.Length != 1)
            throw new InvalidDataException("多组件归档必须能确定唯一主 Mod，其余应为配套内容包。");
        var parent = components.Count == 1 ? components[0] : parents[0];
        if (target.Id.Length > 0 && !ids.Equals(target.Id,parent.Id) ||
            target.Version.Length > 0 && !ids.Equals(target.Version,parent.Version))
            throw new InvalidDataException($"项目 #{target.Project} 的主组件或版本与预览不一致。");
        if (target.Children.Any(c => !components.Any(m => m.IsPack && ids.Equals(c.Id,m.Id))))
            throw new InvalidDataException("新包缺少已安装的配套组件，已停止整批更新。");
        var outputs = new Dictionary<string,string>(StringComparer.Ordinal);
        var names = new List<string>();
        var buffer = new byte[65536];
        var roots = components.OrderByDescending(c => c.Prefix.Length).ToArray();
        foreach (var c in components.OrderBy(c => c != parent))
        {
            var source = c == parent ? target.Directory : target.Children.SingleOrDefault(old => ids.Equals(old.Id,c.Id))?.Directory;
            if (!identities.TryAdd(c.Id,source)) throw new InvalidDataException($"更新包重复包含 {c.Id}。");
            string name = source == null ? $"mod-{target.Platform}-{target.Project}" +
                (c == parent ? "" : "-" + SafeParts(c.Id).Single()) : Path.GetFileName(source);
            names.Add(name);
            var output = transaction.Create(name,overwrite: source != null);
            outputs.Add(c.Prefix,output);
            descriptions.Add($"{(source == null ? "新增" : "替换")}　{c.Id} · {c.Version} · {(Path.GetDirectoryName(archive) == transaction.Workspace ? "在线下载" : "缓存")} · {target.Platform} #{target.Project}/{target.File}");
        }

        CheckPackSpace(transaction.Workspace,bytes + files.Length * 4096L,available);
        foreach (var (entry,path) in files)
        {
            token.ThrowIfCancellationRequested();
            var part = roots.FirstOrDefault(c => path.StartsWith(c.Prefix,StringComparison.Ordinal));
            if (part == null)
            {
                // Publisher documentation is not a component. Never extract it into Mods.
                if (Path.GetFileName(path).ToLowerInvariant() is "readme" or "readme.txt" or "readme.md" or
                    "license" or "license.txt" or "license.md" or "changelog.txt" or "changelog.md") continue;
                throw new InvalidDataException("归档包含组件目录以外的额外文件。");
            }
            string relative = path[part.Prefix.Length..];
            if (ids.Equals(relative,"svl-source.json") || ids.Equals(relative,".source.json")) continue;
            var destination = Path.Combine(outputs[part.Prefix],relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var input = entry.Open();
            using var file = File.Open(destination,FileMode.CreateNew,FileAccess.Write);
            long size = 0;
            int read;
            while ((read = input.Read(buffer)) != 0)
            {
                token.ThrowIfCancellationRequested();
                size += read;
                if (size > entry.Length) throw new InvalidDataException("解压长度异常。");
                file.Write(buffer,0,read);
            }
            if (size != entry.Length) throw new InvalidDataException("文件不完整。");
        }

        foreach (var c in components)
        {
            var output = outputs[c.Prefix];
            if (identities[c.Id] is { } old)
                ProtectLocalFiles(old,output,c.Prefix,preview,token,available);
        }
        WriteSourceCredentialForInstalledMod(transaction.Incoming,names,target.Platform,target.Project,target.File);
        foreach (var c in components)
        {
            using var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(outputs[c.Prefix],"svl-source.json")),ManifestJsonOptions);
            if (c == parent ? ReadPackIdentity(saved.RootElement) != (new PackKey(target.Platform,target.Project),target.File)
                : !IsLinkedComponent(saved.RootElement,parent.Id,target,target.File))
                throw new IOException($"组件来源关系校验失败：{c.Id}");
        }
    }

    private static bool IsLinkedComponent(JsonElement source,string id,PackTarget target,long file) =>
        TryGetSourceRelationProperty(source,"parentMod",out var parent) &&
        string.Equals(GetJsonString(parent,"id","uniqueId"),id,StringComparison.OrdinalIgnoreCase) &&
        TryGetJsonPropertyIgnoreCase(parent,"archiveSource",out var origin) &&
        ReadPackIdentity(origin) == (new PackKey(target.Platform,target.Project),file);

    private static void ProtectLocalFiles(string old,string output,string prefix,PackPreview preview,
        CancellationToken token,Func<string,long>? available)
    {
        // Never extract the pack's override payload. Preserve local copies addressed by
        // the original archive name or the installed directory, including nested configs.
        var originalName = Path.GetFileName(prefix.TrimEnd('/'));
        var files = Directory.EnumerateFiles(old,"*",new EnumerationOptions {
            RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false });
        foreach (string file in files)
        {
            token.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(old,file).Replace('\\','/');
            if (!Path.GetFileName(file).Equals("config.json",StringComparison.OrdinalIgnoreCase) &&
                !preview.Overlays.Contains($"{Path.GetFileName(old)}/{relative}") &&
                !preview.Overlays.Contains($"{originalName}/{relative}")) continue;
            if (Path.GetFileName(file).ToLowerInvariant() is "manifest.json" or ".source.json" or "svl-source.json" ||
                Path.GetExtension(file).ToLowerInvariant() is ".dll" or ".exe" or ".so" or ".dylib")
                throw new InvalidDataException($"覆盖路径涉及程序或清单，请手动核对：{relative}");
            CheckPackSpace(output,new FileInfo(file).Length,available);
            var destination = Path.Combine(output,relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file,destination,true);
        }
    }
}
