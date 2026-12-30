using System.IO.Compression;
using System.Text.Json;

namespace SVL.Avalonia.Services;

internal sealed record ProfileSource(string Platform, long Project, long File)
{
    internal bool Valid => Project > 0 && File > 0 && Platform switch
    {
        "Curseforge" => Project != 898372,
        "NexusMods" => Project != SmapiDownloadService.SmapiModId,
        _ => false
    };
}

public sealed partial class ModpackInstallService
{
    internal static ProfileSource? ProfileIdentity(string directory)
    {
        using var meta = ReadLocalCredential(directory);
        var (key, file) = ReadPackIdentity(meta.RootElement);
        if (key == null && TryGetSourceRelationProperty(meta.RootElement, "parentMod", out var parent) &&
            parent.ValueKind == JsonValueKind.Object)
            (key, file) = ReadPackIdentity(parent);
        if (key == null) return null;
        var source = new ProfileSource(key.Platform, key.Project, file);
        return source.Valid ? source : null;
    }
}

internal sealed partial class ModProfiles
{
    // The mobile PC host may not install the two optional SMAPI utilities.
    // Filter only absent identities on import, never installed/disabled copies.
    internal static ModProfileFile ForMobileHost(ModProfileFile file, RescueMod[] installed)
    {
        var extras = new HashSet<string>(["SMAPI.ConsoleCommands", "SMAPI.SaveBackup"], Ids);
        extras.ExceptWith(installed.Select(m => m.Id));
        var ids = file.Mods.Where(id => !extras.Contains(id)).ToArray();
        if (ids.Length == file.Mods.Length) return file;
        if (ids.Length == 0) throw new IOException("方案只包含本机未提供的 SMAPI 内置组件。");
        return file with
        {
            Mods = ids,
            Configs = file.Configs?.Where(x => !extras.Contains(x.Key)).ToDictionary(Ids),
            Sources = file.Sources?.Where(x => !extras.Contains(x.Key)).ToDictionary(Ids)
        };
    }

    private string SourceFile(Guid key) => CopyRoot(key) + ".sources";

    private static Dictionary<string, ProfileSource> ValidateSources(Dictionary<string, ProfileSource>? sources, string[] ids)
    {
        var result = new Dictionary<string, ProfileSource>(Ids);
        if (sources == null) return result;
        var allowed = ids.ToHashSet(Ids);
        foreach (var (id, source) in sources)
            if (source is not { Valid: true } || !allowed.Contains(id) || !result.TryAdd(id, source))
                throw new InvalidDataException("方案的下载来源无效、重复或不属于此方案。");
        return result;
    }

    private void SaveSources(Guid key, Dictionary<string, ProfileSource>? sources)
    {
        if (sources is { Count: > 0 }) Save(SourceFile(key), sources);
    }

    private Dictionary<string, ProfileSource> ReadSources(ModProfile profile)
    {
        string path = SourceFile(profile.Key);
        return ValidateSources(File.Exists(path) ? Load<Dictionary<string, ProfileSource>>(path) : null, profile.Ids);
    }

    private Dictionary<string, ProfileSource> CaptureSources(string[] ids, RescueMod[] mods, CancellationToken token)
    {
        var result = new Dictionary<string, ProfileSource>(Ids);
        var wanted = ids.ToHashSet(Ids);
        foreach (var group in mods.Where(m => wanted.Contains(m.Id)).GroupBy(m => m.Id, Ids))
        {
            token.ThrowIfCancellationRequested();
            if (group.Count() != 1) continue;
            var mod = group.First();
            try
            {
                var dir = ModFolder(_root, mod.Path);
                if (ModpackInstallService.ProfileIdentity(dir) is { } source) result.Add(mod.Id, source);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                // A missing or broken receipt must not prevent offline profiles.
            }
        }
        return result;
    }

    // Released before network I/O. Retry with a new catalog lock, rechecking the
    // profile and dependency closure, and publish only once all packages validate.
    private sealed class MissingPackages(Dictionary<string, ProfileSource> requests) : Exception
    {
        internal Dictionary<string, ProfileSource> Requests { get; } = requests;
    }

    internal static bool ContainsProfileMod(string path, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            Plain(path);
            using var zip = ZipFile.OpenRead(path);
            return Packages(path, zip, token).Count(p => Ids.Equals(id, p.Id)) == 1;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal async Task<ModProfile> RepairOnlineAsync(Guid key, RescueMod[] mods,
        Func<PackTarget, string, long, CancellationToken, Task<string>> download,
        CancellationToken token, Func<IDisposable>? acquire = null,
        IEnumerable<string>? caches = null)
    {
        var fetched = new Dictionary<ProfileSource, string>();
        DirectoryInfo? scratch = null;
        long budget = 512L * 1024 * 1024;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    return await Task.Run(() =>
                    {
                        using var lease = acquire?.Invoke();
                        return Repair(key, mods, token, caches: caches, fetched: fetched);
                    }, token).ConfigureAwait(false);
                }
                catch (MissingPackages needed)
                {
                    if (needed.Requests.Values.Except(fetched.Keys).Count() > 512 - fetched.Count)
                        throw new IOException("本次补齐的文件数超出限制。");
                    foreach (var (id, source) in needed.Requests)
                    {
                        token.ThrowIfCancellationRequested();
                        if (fetched.ContainsKey(source)) continue;
                        scratch ??= Directory.CreateTempSubdirectory("svl-profile-download-");
                        ModpackInstallService.CheckPackSpace(scratch.FullName, 1048576);
                        var path = Path.Combine(scratch.FullName, Guid.NewGuid().ToString("N") + ".zip");
                        var target = new PackTarget(source.Platform, source.Project, source.File, id, "", null, 0);
                        var zip = await download(target, path, budget, token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        Plain(zip);
                        if ((budget -= new FileInfo(zip).Length) < 0) throw new IOException("补齐下载总量超过 512 MiB。");
                        fetched.Add(source, zip);
                    }
                }
            }
        }
        finally { scratch?.Delete(true); }
    }

    private static void ResolvePackages(Dictionary<string, ProfileSource> sources, HashSet<string> missing,
        Dictionary<string, List<Package>> index, Dictionary<ProfileSource, string>? fetched, CancellationToken token)
    {
        var local = missing.Where(id => !sources.ContainsKey(id)).ToArray();
        var ambiguous = local.Where(id => index.TryGetValue(id, out var hits) && hits.Count > 1).ToArray();
        if (ambiguous.Length != 0)
            throw new IOException($"缓存有多个版本或重复包：{string.Join("、", ambiguous.Take(8))}。请用「从 ZIP 补齐」指定版本。");
        var unknown = local.Where(id => !index.ContainsKey(id)).ToArray();
        if (unknown.Length > 0)
            throw new IOException($"缓存缺失：{string.Join("、", unknown.Take(8))}。{(fetched == null ? "请选择对应 ZIP 或使用自动补齐。" : "方案没有精确下载来源，请从 ZIP 补齐或先下载。")}");
        var requests = new Dictionary<string, ProfileSource>(Ids);
        foreach (var group in missing.Where(sources.ContainsKey).GroupBy(id => sources[id]))
        {
            if (!fetched!.TryGetValue(group.Key, out var path))
            {
                foreach (var id in group) requests[id] = group.Key;
                continue;
            }
            using var zip = ZipFile.OpenRead(path);
            var packages = Packages(path, zip, token).ToLookup(p => p.Id, Ids);
            foreach (var id in group)
            {
                var hits = packages[id].ToList();
                if (hits.Count != 1) throw new InvalidDataException($"下载包中未找到唯一匹配的 {id}，未应用补齐。");
                index[id] = hits;
            }
        }
        if (requests.Count > 0) throw new MissingPackages(requests);
    }
}
