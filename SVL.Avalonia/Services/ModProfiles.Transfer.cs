using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace SVL.Avalonia.Services;

internal sealed record ModProfileFile(string Format, int Version, string Name, string[] Mods,
    Dictionary<string, byte[]>? Configs)
{
    // Optional in v1. No download URL, local path, account, or authorization data.
    public Dictionary<string, ProfileSource>? Sources { get; init; }
}
internal sealed record ProfileSpace(long Bytes, int Files, int Configs, long ConfigBytes);

// Exchange only IDs and explicitly opted-in JSON. File paths, launch tickets,
// manifests, source credentials and binaries never come from the exchange file.
internal sealed partial class ModProfiles
{
    private const string Format = "SVL.ModProfile";
    private const int MaxFile = 16 * 1024 * 1024, MaxConfig = 1024 * 1024, MaxTotal = 10 * 1024 * 1024;
    private string CopyRoot(Guid key) => Path.Combine(_home, key.ToString("N"));
    private string ConfigFile(Guid key) => CopyRoot(key) + ".settings";
    private string Retired(Guid key) => CopyRoot(key) + ".cleanup";
    private ModProfile Find(Guid key) => Read().SingleOrDefault(p => p.Key == key)
        ?? throw new IOException("方案不存在，请重新打开。");

    private static void CheckConfig(byte[]? bytes)
    {
        if (bytes is not { Length: > 0 and <= MaxConfig })
            throw new InvalidDataException("单个 config.json 必须非空且不超过 1 MiB。");
        try
        {
            var data = bytes.AsMemory();
            if (data.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) data = data[3..];
            using var json = JsonDocument.Parse(data, new JsonDocumentOptions
                { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
        }
        catch (JsonException) { throw new InvalidDataException("配置应为 UTF-8 JSON 对象，已保留原文件。"); }
    }

    private static Dictionary<string, byte[]> ValidateConfigs(Dictionary<string, byte[]>? input, string[] ids)
    {
        var result = new Dictionary<string, byte[]>(Ids);
        if (input == null) return result;
        var allowed = ids.ToHashSet(Ids);
        long size = 0;
        foreach (var (id, data) in input)
        {
            if (!allowed.Contains(id) || !result.TryAdd(id, data))
                throw new InvalidDataException("存在重复或不属于此方案的配置。");
            CheckConfig(data);
            if ((size += data.Length) > MaxTotal) throw new InvalidDataException("方案配置总量超过 10 MiB，操作已停止。");
        }
        return result;
    }

    private static void Validate(ModProfileFile file)
    {
        if (file.Format != Format || file.Version != 1 || string.IsNullOrWhiteSpace(file.Name)
            || file.Name.Length > 48 || file.Name.Any(char.IsControl) || file.Mods is not { Length: > 0 and <= 8192 }
            || file.Mods.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 256 || id.Any(char.IsControl)
                || id.IndexOfAny(['/', '\\', ':']) >= 0 || id is "." or "..")
            || file.Mods.Distinct(Ids).Count() != file.Mods.Length)
            throw new InvalidDataException("不是有效的 SVL 配置方案，或格式版本不受支持。");
        ValidateConfigs(file.Configs, file.Mods);
        ValidateSources(file.Sources, file.Mods);
    }

    internal static ModProfileFile ReadExchange(string path)
    {
        try
        {
            var file = Load<ModProfileFile>(path, MaxFile);
            Validate(file);
            return file;
        }
        catch (JsonException) { throw new InvalidDataException("无法解析方案文件，请选择 SVL 导出的 JSON。"); }
    }

    internal ModProfile Import(ModProfileFile file, RescueMod[] mods, CancellationToken token, bool allowPending = false)
    {
        token.ThrowIfCancellationRequested();
        Validate(file);
        var missing = new HashSet<string>(Ids);
        var selection = Resolve(mods, file.Mods, null, missing);
        if (missing.Count != 0 && !allowPending)
            throw new IOException($"有 {missing.Count} 个 Mod 未安装或未启用：{string.Join("、", missing.Take(5))}。请补齐并刷新后再导入。");
        token.ThrowIfCancellationRequested();
        using var writer = LockCatalog();
        var rows = Read();
        var name = file.Name.Trim();
        var taken = rows.Select(p => p.Name).ToHashSet(Ids);
        for (int i = 2; taken.Contains(name); i++)
        {
            var suffix = $" ({i})";
            var prefix = file.Name.Trim();
            int end = Math.Min(prefix.Length, 48 - suffix.Length);
            if (char.IsHighSurrogate(prefix[end - 1])) end--;
            name = prefix[..end] + suffix;
        }
        var profile = new ModProfile(Guid.NewGuid(), NameOf(name, rows), missing.Count > 0 ? file.Mods.Concat(missing).Distinct(Ids).ToArray() : selection.Select(m => m.Id).ToArray());
        var configs = ValidateConfigs(file.Configs, profile.Ids);
        token.ThrowIfCancellationRequested();
        try
        {
            if (configs.Count != 0) Save(ConfigFile(profile.Key), configs, MaxFile);
            SaveSources(profile.Key, file.Sources);
            token.ThrowIfCancellationRequested();
            Save(Catalog, rows.Append(profile).ToArray());
        }
        catch
        {
            if (configs.Count != 0) File.Delete(ConfigFile(profile.Key));
            File.Delete(SourceFile(profile.Key));
            throw;
        }
        return profile;
    }

    private static string? ConfigPath(string folder)
    {
        var found = Directory.EnumerateFiles(folder)
            .Where(f => Ids.Equals(Path.GetFileName(f), "config.json")).Take(2).ToArray();
        if (found.Length > 1) throw new IOException("存在大小写重名的 config.json，请先检查。");
        return found.FirstOrDefault();
    }

    private void RestoreConfigs(string stage, RescueMod[] selection, Guid key, CancellationToken token)
    {
        var path = ConfigFile(key);
        if (!File.Exists(path)) return;
        var configs = ValidateConfigs(Load<Dictionary<string, byte[]>>(path, MaxFile), selection.Select(m => m.Id).ToArray());
        foreach (var mod in selection)
        {
            token.ThrowIfCancellationRequested();
            if (!configs.TryGetValue(mod.Id, out var bytes)) continue;
            var folder = ModFolder(Path.Combine(stage, "Mods"), mod.Path, Addons(key));
            var target = ConfigPath(folder) ?? Path.Combine(folder, "config.json");
            // Always replace with a new inode. Never open an existing file for writing.
            var temp = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(bytes);
            File.Move(temp, target, true);
        }
    }

    private string ModFolder(string root, string origin, string? extra = null)
    {
        var relative = Path.GetRelativePath(ModTrial.SourceRoot(_root, extra, origin), origin);
        if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar).Any(s => s is "." or ".." or ""))
            throw new IOException("无效的 Mod 目录。");
        Plain(root);
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar))
        {
            root = Path.Combine(root, segment);
            Plain(root);
        }
        return root;
    }

    // Traverse one level at a time. A linked directory must be rejected before descent.
    private static IEnumerable<FileInfo> Files(string root, CancellationToken token)
    {
        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(root));
        while (stack.TryPop(out var dir))
        {
            token.ThrowIfCancellationRequested();
            Plain(dir.FullName);
            foreach (var item in dir.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("方案含有链接，已停止操作。");
                if (item is DirectoryInfo child) stack.Push(child);
                else yield return (FileInfo)item;
            }
        }
    }

    // Directory names in the original instance can change or be exchanged by
    // a Mod update. A private copy's own manifest identifies its config.
    private static IEnumerable<(string Id, string Path)> PrivateConfigs(string home, CancellationToken token)
    {
        Plain(home);
        foreach (var file in Files(Path.Combine(home, "Mods"), token))
        {
            if (!Ids.Equals(file.Name, "config.json")) continue;
            var manifests = file.Directory!.EnumerateFiles()
                .Where(f => Ids.Equals(f.Name, "manifest.json")).Take(2).ToArray();
            if (manifests.Length != 1 || manifests[0].Length > 4 * 1024 * 1024)
                throw new IOException("无法确定副本中 config.json 的归属，已保留副本。");
            Plain(manifests[0].FullName);
            var json = ManifestTextReader.ReadAllText(manifests[0].FullName);
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
                { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var ids = doc.RootElement.EnumerateObject().Where(p => Ids.Equals(p.Name, "UniqueID")).Take(2).ToArray();
            if (ids.Length != 1 || ids[0].Value.ValueKind != JsonValueKind.String)
                throw new IOException("无法确定副本清单的 UniqueID，已保留副本。");
            yield return (ids[0].Value.GetString()!.Trim(), file.FullName);
        }
    }

    private IEnumerable<(string Id, string Path)> OriginalConfigs(ModProfile profile, RescueMod[] mods, CancellationToken token)
    {
        var extra = Addons(profile.Key);
        foreach (var mod in Resolve(WithAddons(extra, mods, token), profile.Ids, extra, null))
        {
            token.ThrowIfCancellationRequested();
            if (ConfigPath(ModFolder(ModTrial.SourceRoot(_root, extra, mod.Path), mod.Path, extra)) is { } path) yield return (mod.Id, path);
        }
    }

    private Dictionary<string, byte[]> Snapshot(ModProfile profile, RescueMod[] mods, CancellationToken token)
    {
        var key = profile.Key;
        var home = CopyRoot(key);
        bool copied = Directory.Exists(home);
        if (!copied && File.Exists(ConfigFile(key)))
            return ValidateConfigs(Load<Dictionary<string, byte[]>>(ConfigFile(key), MaxFile), profile.Ids);
        var result = new Dictionary<string, byte[]>(Ids);
        var wanted = profile.Ids.ToHashSet(Ids);
        long size = 0;
        var sources = copied ? PrivateConfigs(home, token) : OriginalConfigs(profile, mods, token);
        foreach (var (id, path) in sources)
        {
            token.ThrowIfCancellationRequested();
            if (!wanted.Contains(id)) throw new IOException("配置不属于当前方案，已停止操作并保留副本。");
            Plain(path);
            using var stream = File.OpenRead(path);
            if (stream.Length > MaxConfig || (size += stream.Length) > MaxTotal)
                throw new IOException("配置过大，未清理副本。可仅导出 Mod 清单。");
            byte[] bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            CheckConfig(bytes);
            if (!result.TryAdd(id, bytes)) throw new IOException("方案包含重复的配置。");
        }
        return result;
    }

    internal void Export(Guid key, string path, RescueMod[] mods, bool include, CancellationToken token)
    {
        var profile = Find(key);
        path = Path.GetFullPath(path);
        foreach (var root in new[] { _root, Path.GetDirectoryName(_home)! })
        {
            var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new IOException("请在 Mod 与方案目录之外保存。");
        }
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) throw new IOException("请使用 .json 文件名。");
        // Android SAF stages in the app cache, whose /data/user/0 ancestor can
        // itself be a system alias. Still reject links in the selected folder.
        for (var directory = Directory.GetParent(path); directory != null; directory = directory.Parent)
        {
            if (OperatingSystem.IsAndroid() && directory.FullName == "/data/user/0") break;
            Plain(directory.FullName);
        }
        // Don't replace arbitrary JSON (game settings, manifests, etc.) on a mistaken save.
        if (File.Exists(path))
        {
            try { ReadExchange(path); }
            catch (InvalidDataException) { throw new IOException("目标不是 SVL 配置方案，请使用新的文件名。"); }
        }
        var configs = include ? Snapshot(profile, mods, token) : null;
        var sources = ReadSources(profile);
        // Old local profiles may not yet have a source snapshot.
        foreach (var pair in CaptureSources(profile.Ids, mods, token)) sources.TryAdd(pair.Key, pair.Value);
        var file = new ModProfileFile(Format, 1, profile.Name, profile.Ids, configs)
        {
            Sources = sources.Count > 0 ? sources : null
        };
        Validate(file);
        token.ThrowIfCancellationRequested();
        Save(path, file, MaxFile);
    }

    internal ProfileSpace Measure(Guid key, CancellationToken token)
    {
        Find(key);
        long bytes = 0, configBytes = 0;
        int count = 0, configs = 0;
        foreach (var dir in new[] { CopyRoot(key), Retired(key) })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Files(dir, token))
            {
                bytes += file.Length;
                count++;
                if (Ids.Equals(file.Name, "config.json"))
                {
                    configs++;
                    configBytes += file.Length;
                }
            }
        }
        return new(bytes, count, configs, configBytes);
    }

    internal void Clean(Guid key, RescueMod[] mods, ProfileSpace preview, CancellationToken token)
    {
        var profile = Find(key);
        var home = CopyRoot(key);
        var retired = Retired(key);
        if (Measure(key, token) != preview) throw new IOException("方案文件已变化，请重新确认。");
        if (Directory.Exists(retired))
        {
            if (!File.Exists(ConfigFile(key))) throw new IOException("缺少上次清理保留的配置，已停止。");
            ValidateConfigs(Load<Dictionary<string, byte[]>>(ConfigFile(key), MaxFile), profile.Ids);
            token.ThrowIfCancellationRequested();
            Directory.Delete(retired, true);
            if (Directory.Exists(home)) throw new IOException("上次清理已完成，请重新检查当前副本。");
            return;
        }
        if (!Directory.Exists(home)) return;
        Plain(Path.Combine(home, "source"));
        var snapshot = Snapshot(profile, mods, token);
        if (preview.Configs != snapshot.Count || preview.ConfigBytes != snapshot.Values.Sum(b => (long)b.Length))
            throw new IOException("存在无法归属的配置，已保留副本。");
        token.ThrowIfCancellationRequested();
        // Persist config before retiring the copy. A failed delete remains measurable
        // and retryable, and is never selected as a launch directory.
        Save(ConfigFile(key), snapshot, MaxFile);
        if (File.Exists(Current) && Load<Ticket>(Current).Profile == key) File.Delete(Current);
        Directory.Move(home, retired);
        Directory.Delete(retired, true);
    }
}
