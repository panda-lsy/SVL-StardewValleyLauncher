using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace SVL.Avalonia.Services;

internal sealed partial class ModProfiles
{
    private sealed record Package(string Path, string Prefix, string Id);
    private const int ArchiveFileLimit = 20000;

    private static IEnumerable<string> CacheZips()
    {
        foreach (var root in new[] { NexusDownloadCache.Root, CurseforgeDownloadCache.Root, NexusDownloadCache.LegacyRoot })
        {
            if (!Directory.Exists(root)) continue;
            Plain(root);
            foreach (var path in Directory.EnumerateFiles(root, "*.zip")) yield return path;
        }
    }

    private static Package[] Packages(string path, ZipArchive zip, CancellationToken token)
    {
        if (zip.Entries.Count > ArchiveFileLimit) throw new InvalidDataException("压缩包文件过多。");
        var result = new List<Package>();
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            var name = entry.FullName.Replace('\\', '/');
            if (!Ids.Equals(Path.GetFileName(name), "manifest.json")) continue;
            if (entry.Length > MaxConfig || result.Count >= 512) throw new InvalidDataException("清单过大或过多。");
            using var stream = entry.Open();
            var bytes = new byte[entry.Length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) throw new InvalidDataException("清单长度无效。");
            using var doc = JsonDocument.Parse(bytes.AsMemory(bytes.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
            var ids = doc.RootElement.EnumerateObject().Where(p => Ids.Equals(p.Name, "UniqueID")).Take(2).ToArray();
            if (ids.Length != 1 || ids[0].Value.ValueKind != JsonValueKind.String) continue;
            var id = ids[0].Value.GetString()!.Trim();
            if (id.Length > 0) result.Add(new(path, name[..^"manifest.json".Length], id));
        }
        return result.ToArray();
    }

    private static Dictionary<string, List<Package>> IndexPackages(IEnumerable<string> archives, string? picked,
        CancellationToken token)
    {
        var index = new Dictionary<string, List<Package>>(Ids);
        foreach (var path in archives.Distinct(StringComparer.Ordinal).Append(picked))
        {
            token.ThrowIfCancellationRequested();
            if (path == null) continue;
            try
            {
                Plain(path);
                using var zip = ZipFile.OpenRead(path);
                foreach (var package in Packages(path, zip, token).GroupBy(p => p.Id, Ids))
                {
                    if (!index.TryGetValue(package.Key, out var matches)) index[package.Key] = matches = [];
                    if (path == picked) matches.Clear();
                    matches.AddRange(package);
                }
            }
            catch (Exception e) when (path != picked && e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                // A malformed or unrelated cached download cannot supply a Mod.
            }
        }
        return index;
    }

    private static void Extract(Package package, string destination, ref long remaining, ref int files, CancellationToken token)
    {
        Plain(package.Path);
        using var zip = ZipFile.OpenRead(package.Path);
        var packages = Packages(package.Path, zip, token);
        if (packages.Count(p => p == package) != 1) throw new IOException("压缩包已变化。");
        var nested = packages.Where(p => p.Prefix.Length > package.Prefix.Length &&
            p.Prefix.StartsWith(package.Prefix, StringComparison.Ordinal)).ToArray();
        var names = new HashSet<string>(Ids);
        var buffer = new byte[81920];
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            var name = entry.FullName.Replace('\\', '/');
            if (name.StartsWith('/') || name.Contains(':') || name.Split('/').Any(s => s is "." or "..") ||
                ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000)
                throw new InvalidDataException("压缩包包含非法路径或链接。");
            if (name.EndsWith('/') || !name.StartsWith(package.Prefix, StringComparison.Ordinal) ||
                nested.Any(p => name.StartsWith(p.Prefix, StringComparison.Ordinal))) continue;
            var relative = name[package.Prefix.Length..];
            if (relative.Length > 512 || relative.Split('/').Any(s => s.Length == 0 || s.EndsWith(' ') || s.EndsWith('.') ||
                s.Any(char.IsControl)) || !names.Add(relative))
                throw new InvalidDataException("压缩包存在重复或无效路径。");
            if (++files > ArchiveFileLimit || entry.Length > remaining) throw new InvalidDataException("补齐文件超过限制。");
            var target = Path.GetFullPath(Path.Combine(destination, relative));
            if (!target.StartsWith(destination + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException("文件路径越界。");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = entry.Open();
            using var output = File.Open(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            long size = 0;
            int count;
            while ((count = input.Read(buffer)) != 0)
            {
                token.ThrowIfCancellationRequested();
                if ((size += count) > entry.Length || (remaining -= count) < 0)
                    throw new InvalidDataException("压缩包长度无效。");
                output.Write(buffer, 0, count);
            }
            if (size != entry.Length) throw new InvalidDataException("压缩包不完整。");
        }
    }

    private static void ValidateRecoveredEntry(RescueMod mod)
    {
        if (string.IsNullOrEmpty(mod.EntryDll)) return; // Content pack
        var entry = mod.EntryDll.Replace('\\', '/');
        if (entry.Contains(':') || entry.Split('/').Any(p => p is "" or "." or "..")
            || !File.Exists(Path.Combine(mod.Path, entry)))
            throw new InvalidDataException($"补齐包中 {mod.Id} 的入口文件缺失或路径无效，请更换压缩包。");
    }

    // The catalog lock also covers Prepare and Compare. Only this operation's newly
    // allocated directory is rolled back; no writes to the instance or an old copy.
    internal ModProfile Repair(Guid key, RescueMod[] mods, CancellationToken token, string? picked = null,
        IEnumerable<string>? caches = null, Dictionary<ProfileSource, string>? fetched = null)
    {
        using var writer = LockCatalog();
        var rows = Read();
        var i = Array.FindIndex(rows, p => p.Key == key && !p.Archived);
        if (i < 0) throw new IOException("请先选择未归档的方案。");
        var row = rows[i];
        var extra = Addons(key);
        // Interrupted extraction must never become visible to a later launch.
        var staging = Path.Combine(_home, Guid.NewGuid().ToString("N") + ".repair");
        var batch = Path.Combine(extra, "SVL-Recovered-" + Guid.NewGuid().ToString("N"));
        var existing = WithAddons(extra, mods, token);
        bool published = false;
        var index = new Dictionary<string, List<Package>>(Ids);
        var indexed = false;
        Dictionary<string, ProfileSource>? sources = null;
        var used = new HashSet<string>(Ids);
        long remaining = 512L * 1024 * 1024;
        int files = 0;
        bool committed = false;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var missing = new HashSet<string>(Ids);
                var selection = Resolve(WithAddons(staging, existing, token), row.Ids, _home, missing);
                if (missing.Count == 0 && row.Ids.ToHashSet(Ids).SetEquals(selection.Select(m => m.Id)) && used.Count == 0)
                    return row;
                if (Directory.Exists(CopyRoot(key))) throw new IOException("请先清理旧副本以保留配置，再补齐方案。");
                if (missing.Count == 0)
                {
                    token.ThrowIfCancellationRequested();
                    foreach (var mod in selection.Where(m => used.Contains(m.Id)))
                        ValidateRecoveredEntry(mod);
                    rows[i] = row with { Ids = selection.Select(m => m.Id).ToArray() };
                    token.ThrowIfCancellationRequested();
                    if (used.Count != 0)
                    {
                        Directory.CreateDirectory(extra);
                        Plain(extra);
                        Directory.Move(staging, batch);
                        published = true;
                    }
                    Save(Catalog, rows);
                    committed = true;
                    return rows[i];
                }
                var disabled = mods.FirstOrDefault(m => missing.Contains(m.Id));
                if (disabled != null) throw new IOException($"请自行检查已停用的 {disabled.Id}，不会自动启用。");
                // A manifest ID cannot distinguish different releases. For exact receipts,
                // the resolver uses the platform's project + file cache key before HTTP.
                sources ??= fetched == null ? new(Ids) : ReadSources(row);
                if (!indexed && missing.Any(id => !sources.ContainsKey(id)))
                {
                    index = IndexPackages(caches ?? CacheZips(), picked, token);
                    indexed = true;
                }
                ResolvePackages(sources, missing, index, fetched, token);
                foreach (var id in missing)
                {
                    if (!used.Add(id) || used.Count > 512) throw new IOException($"无法确认 {id} 的清单或依赖，请检查安装包。");
                    Extract(index[id].Single(), Path.Combine(staging, Guid.NewGuid().ToString("N")), ref remaining, ref files, token);
                }
            }
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            if (published && !committed) Directory.Delete(batch, recursive: true);
        }
    }
}
