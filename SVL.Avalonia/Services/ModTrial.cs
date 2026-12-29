using System.Buffers;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Threading;
using System.Collections.Generic;
using System.Text.Json;

namespace SVL.Avalonia.Services;

// A round tests a prefix of dependency-ordered groups. Good is the last passing
// prefix; Bad is the first failing one (N+1 until the full set has been tried).
internal sealed record TrialRound(string Signature, int Good, int Bad, int Count, Guid Run)
{
    internal bool Safe => Count == -1;
    internal bool Finished => !Safe && Bad == Good + 1;
}

public sealed class ModTrial
{
    private readonly string _root;
    private readonly string _home;
    private readonly string _signature;
    private readonly RescueMod[][] _groups;
    private readonly RescueMod[] _active;
    private readonly HashSet<string> _manifestDirs;
    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    internal int Size => _groups.Length;
    internal string StateFile => Path.Combine(_home, "round.json");

    private readonly string? _extra;

    // A profile can have a second, launcher-owned source. All other paths
    // still go through the normal instance containment and link checks.
    internal static string SourceRoot(string root, string? extra, string path)
        => extra != null && Path.GetFullPath(path).StartsWith(extra + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ? extra : root;

    internal ModTrial(string root, RescueMod[] mods, string? storage = null, string? extra = null)
    {
        _extra = extra;
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _home = Home(_root, storage);
        _manifestDirs = mods.Select(m => Path.GetFullPath(m.Path)).ToHashSet(Paths);
        var active = mods.Where(m => m.Enabled && !ModRescue.HasDisabledParent(SourceRoot(_root, extra, m.Path), m.Path))
            .OrderBy(m => m.Path, StringComparer.Ordinal).ToArray();
        _active = active;
        _signature = Signature();
        _groups = ModTrialGroups.Order(active, Paths);
    }

    private string Signature(bool requireManifest = false)
    {
        // Match the list's case-insensitive discovery on case-sensitive volumes.
        // Include the grouping rules and package ownership so old prefix counts cannot be reused.
        long ManifestTime(string directory)
        {
            var file = new FileInfo(Path.Combine(directory, "manifest.json"));
            if (!file.Exists && Directory.Exists(directory))
                file = new DirectoryInfo(directory).EnumerateFiles().FirstOrDefault(candidate =>
                    candidate.Name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)) ?? file;

            if (requireManifest && !file.Exists)
                throw new IOException("排障期间清单已移除，请刷新 Mod 列表。");
            return file.LastWriteTimeUtc.Ticks;
        }

        var fingerprint = _active.Select(m => new { m.Path, m.Id, m.Version, m.Requires, m.PackageParentPath,
            Time = ManifestTime(m.Path) });
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { GroupingVersion = 2, Mods = fingerprint })));
    }

    private static string Home(string root, string? storage) => Path.Combine(
        storage ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SVL", "ModTrials", ModRescueLog.InstanceMarker(root).Split('=')[1]);

    internal TrialRound Start(bool safe)
    {
        if (!safe && Size == 0) throw new InvalidOperationException("没有可排查的启用 Mod。");
        return new(_signature, 0, Size + 1, safe ? -1 : (Size + 1) / 2, Guid.NewGuid());
    }

    internal TrialRound Advance(TrialRound round, bool failed)
    {
        Validate(round);
        if (round.Safe || round.Finished) throw new InvalidOperationException("本轮无需判定。");
        var good = failed ? round.Good : round.Count;
        var bad = failed ? round.Count : round.Bad;
        return new(_signature, good, bad, (good + bad) / 2, Guid.NewGuid());
    }

    internal string Describe(TrialRound round)
    {
        if (round.Finished)
        {
            if (round.Bad > Size) return "全部分组均未复现。请检查原配置、测试场景和加载日志。";
            var names = string.Join("、", _groups[round.Bad - 1]
                .GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                .Select(group =>
                {
                    if (group.Count() == 1) return group.Key;
                    var ids = group.Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var labels = ids.Count == group.Count() && !ids.Contains("")
                        ? group.Select(m => m.Id)
                        : group.Select(m => Path.GetRelativePath(_root, m.Path));
                    return $"{group.Key}（{string.Join("、", labels)}）";
                }));
            return $"候选组 · {names}。也可能与前面分组冲突，请单独复核。原 Mod 未禁用。";
        }
        if (round.Safe) return "安全模式 · 空 Mods。若仍复现，请先检查游戏、SMAPI 和启动日志。";
        return $"二分排障 · 本轮启用前 {round.Count}/{Size} 组（{_groups.Take(round.Count).Sum(g => g.Length)} 个目录）。退出后标记结果，自动启动下一轮。";
    }

    private void Validate(TrialRound round)
    {
        if (round.Signature != _signature || round.Run == Guid.Empty ||
            round.Good < 0 || round.Bad > Size + 1 || round.Good >= round.Bad ||
            (round.Count != (round.Good + round.Bad) / 2 &&
             !(round.Safe && round.Good == 0 && round.Bad == Size + 1)))
            throw new InvalidDataException("Mod 清单已变化或进度失效，请结束排障后重试。");
    }

    internal TrialRound? Read()
    {
        if (!File.Exists(StateFile)) return null;
        var round = ReadState(StateFile);
        Validate(round);
        return round;
    }

    private static TrialRound ReadState(string path)
    {
        CheckRegular(path);
        if (new FileInfo(path).Length > 4096) throw new InvalidDataException("排障记录损坏。");
        return JsonSerializer.Deserialize<TrialRound>(File.ReadAllBytes(path)) ??
            throw new InvalidDataException("排障记录损坏。");
    }

    private static void CheckRegular(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("排障副本不支持链接，请检查目录。");
    }

    // Both Android processes independently derive the private path. The Intent
    // only carries a one-time round ID, never an arbitrary directory to load.
    public static string Resolve(string root, Guid run) => Resolve(root, run, null);

    internal static string Resolve(string root, Guid run, string? storage)
    {
        var home = Home(root, storage);
        CheckRegular(home);
        var round = ReadState(Path.Combine(home, "round.json"));
        if (run == Guid.Empty || round.Run != run || round.Finished)
            throw new IOException("排障轮次失效，请重新启动。");
        var dir = Path.Combine(home, run.ToString("N"));
        CheckRegular(dir);
        if (File.Exists(Path.Combine(dir, ".moving"))) throw new IOException("上次排障准备中断，请重试本轮。");
        var mods = Path.Combine(dir, "Mods");
        CheckRegular(mods);
        return mods;
    }

    // A stamp never supplies a path. Only the current scan of the source tree can
    // select files. A Mod may have added, removed or changed files in its last run.
    private sealed record Stamp(int Group, long Length, long Modified, string Digest);
    private sealed record Work(int Group, string Relative, string Source, long Length, long Modified, string Target,
        string? Prior, bool Active)
    {
        internal Stamp? Result;
        internal bool Reuse;
    }

    internal sealed record Statistics(int Copied, int Reused, int Parked, long TotalMs,
        long ScanMs, long VerifyCopyMs, long MoveMs, long CleanupMs, int Directories, int ScanWorkers);
    internal Statistics? LastPreparation { get; private set; }

    // Called under the game lease. Keep the old round launchable until all expensive
    // reads have succeeded. No links to original files, even for read-only assets.
    internal void Prepare(TrialRound round, CancellationToken token = default, Action<int, int>? progress = null)
    {
        LastPreparation = null;
        var watch = Stopwatch.StartNew();
        Validate(round);
        token.ThrowIfCancellationRequested();
        if (!round.Safe && Signature(requireManifest: true) != _signature)
            throw new IOException("排障期间清单已更改，请重新检查 Mod。");
        if (!round.Safe && !round.Finished) ModTrialGroups.CheckSelection(_groups, round.Count);
        Directory.CreateDirectory(_home);
        CheckRegular(_home);
        var stage = Path.Combine(_home, round.Run.ToString("N"));
        if (Directory.Exists(stage)) throw new IOException("排障副本已存在，请重试。");
        var temp = stage + ".tmp";
        var pending = new List<Work>();
        long scanned = 0, verified = 0, published;
        int copied = 0, reused = 0, parked = 0, directories = 0;
        int scanWorkers = Math.Clamp(Environment.ProcessorCount, 2, 6);
        try
        {
            var previous = round.Safe || round.Finished ? null : Read();
            string? prior = previous is { Safe: false, Finished: false }
                ? Path.Combine(_home, previous.Run.ToString("N")) : null;
            var old = ReadIndex(prior);
            if (!round.Finished)
            {
                Directory.CreateDirectory(Path.Combine(stage, "Mods"));
                var jobs = PlanFiles(stage, round.Count, round.Bad, prior, previous?.Count ?? 0, old,
                    token, scanWorkers, out directories);
                scanned = watch.ElapsedMilliseconds;
                ProcessFiles(jobs, old, token, progress);
                var index = new Dictionary<string, Stamp>(jobs.Count, Paths);
                foreach (var job in jobs)
                {
                    if (job.Result == null) continue;
                    index.Add(job.Relative, job.Result);
                    if (job.Reuse)
                    {
                        pending.Add(job);
                        if (job.Active) reused++;
                        else parked++;
                    }
                    else copied++;
                }
                // Kept outside Mods. If lost or damaged, the next round simply copies afresh.
                using var ledger = new FileStream(Path.Combine(stage, "inventory.json"), FileMode.CreateNew);
                JsonSerializer.Serialize(ledger, index);
                verified = watch.ElapsedMilliseconds;
            }
            token.ThrowIfCancellationRequested();
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                JsonSerializer.Serialize(file, round);
            Publish(prior, pending, temp, token);
            published = watch.ElapsedMilliseconds;
        }
        catch
        {
            if (Directory.Exists(stage)) DeleteStage(stage);
            File.Delete(temp);
            throw;
        }
        CleanupExcept(round.Run);
        var total = watch.ElapsedMilliseconds;
        LastPreparation = new(copied, reused, parked, total, scanned, verified - scanned, published - verified,
            total - published, directories, scanWorkers);
    }

    private static Dictionary<string, Stamp> ReadIndex(string? prior)
    {
        if (prior == null || !RegularFolder(prior) || File.Exists(Path.Combine(prior, ".moving"))) return [];
        var path = Path.Combine(prior, "inventory.json");
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                info.Length is 0 or > 33554432) return [];
            using var stream = info.OpenRead();
            var data = JsonSerializer.Deserialize<Dictionary<string, Stamp>>(stream);
            if (data == null || data.Values.Any(v => v == null)) return [];
            return new(data, Paths);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }

    private static bool RegularFolder(string path)
    {
        var dir = new DirectoryInfo(path);
        return dir.Exists && !dir.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    private sealed record Folder(string Source, string Target, string? Prior, string Relative,
        int Group, bool Active);

    private static readonly EnumerationOptions ScanOptions = new()
    {
        AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false
    };

    private readonly record struct Entry(string Name, bool Directory, long Length, long Modified);

    // Read metadata while the enumerator has it. Never cache source listings across rounds.
    private static Entry ReadEntry(ref FileSystemEntry item)
    {
        if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Mod 内含链接，已停止复制。");
        return item.IsDirectory
            ? new(item.FileName.ToString(), true, 0, 0)
            : new(item.FileName.ToString(), false, item.Length, item.LastWriteTimeUtc.UtcTicks);
    }

    private List<Work> PlanFiles(string stage, int count, int bad, string? prior, int lastCount,
        Dictionary<string, Stamp> old, CancellationToken token, int workers, out int directories)
    {
        directories = 0;
        if (count < 0) return [];
        var jobs = new List<Work>(old.Count);
        var cachedGroups = old.Values.Select(v => v.Group).ToHashSet();
        var level = new List<Folder>();
        CheckRegular(_root);
        var checkedParents = new HashSet<string>(Paths);
        var previousMods = PreviousTree("Mods");
        var previousStandby = PreviousTree("Standby");
        for (var group = 1; group < bad; group++)
        {
            var active = group <= count;
            // Park only previously materialized groups still inside the search range.
            // SMAPI only sees Mods, never Standby.
            if (!active && !cachedGroups.Contains(group)) continue;
            foreach (var mod in _groups[group - 1])
            {
                token.ThrowIfCancellationRequested();
                var source = SourceRoot(_root, _extra, mod.Path);
                if (source == _extra) CheckRegular(source);
                var relative = Path.GetRelativePath(source, mod.Path);
                var parts = relative.Split(Path.DirectorySeparatorChar);
                if (Path.IsPathRooted(relative) || parts.Any(p => p is "." or ".."))
                    throw new IOException("Mod 路径超出实例范围。");
                var candidate = cachedGroups.Contains(group)
                    ? (group <= lastCount ? previousMods : previousStandby) : null;
                foreach (var part in parts)
                {
                    source = Path.Combine(source, part);
                    if (checkedParents.Add(source)) CheckRegular(source);
                    if (candidate == null) continue;
                    candidate = Path.Combine(candidate, part);
                    if (!RegularFolder(candidate)) candidate = null;
                }
                level.Add(new(source, Path.Combine(stage, active ? "Mods" : "Standby", relative),
                    candidate, relative, group, active));
            }
        }
        // Parallelize across directories, including large single-Mod asset trees.
        // Only the join below mutates the plan; workers never move or publish files.
        var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = workers };
        while (level.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            directories += level.Count;
            var batches = new (List<Folder> Children, List<Work> Files)[level.Count];
            try
            {
                Parallel.For(0, level.Count, options, i => batches[i] = Scan(level[i]));
            }
            catch (AggregateException e)
            {
                token.ThrowIfCancellationRequested();
                throw new IOException("排障目录扫描失败。" + e.GetBaseException().Message, e);
            }
            level.Clear();
            foreach (var batch in batches)
            {
                level.AddRange(batch.Children);
                jobs.AddRange(batch.Files);
            }
        }
        return jobs;

        string? PreviousTree(string name)
        {
            if (prior == null || old.Count == 0) return null;
            var path = Path.Combine(prior, name);
            return RegularFolder(path) ? path : null;
        }

        (List<Folder>, List<Work>) Scan(Folder dir)
        {
            var children = new List<Folder>();
            var files = new List<Work>();
            if (!dir.Active && dir.Prior == null) return (children, files);
            Directory.CreateDirectory(dir.Target);
            foreach (var item in new FileSystemEnumerable<Entry>(dir.Source, ReadEntry, ScanOptions))
            {
                token.ThrowIfCancellationRequested();
                var source = Path.Combine(dir.Source, item.Name);
                var target = Path.Combine(dir.Target, item.Name);
                var path = Path.Combine(dir.Relative, item.Name);
                var last = dir.Prior == null ? null : Path.Combine(dir.Prior, item.Name);
                if (item.Directory)
                {
                    if (!_manifestDirs.Contains(source))
                        children.Add(new(source, target, last != null && RegularFolder(last) ? last : null,
                            path, dir.Group, dir.Active));
                }
                else files.Add(new(dir.Group, path, source, item.Length, item.Modified, target, last, dir.Active));
            }
            return (children, files);
        }
    }

    private static void ProcessFiles(List<Work> jobs, Dictionary<string, Stamp> old,
        CancellationToken token, Action<int, int>? progress)
    {
        int done = 0;
        progress?.Invoke(0, jobs.Count);
        try
        {
            Parallel.ForEach(jobs, new ParallelOptions
            {
                CancellationToken = token,
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4)
            }, job =>
            {
                if (job.Prior != null && old.TryGetValue(job.Relative, out var stamp) &&
                    stamp.Group == job.Group && stamp.Modified == job.Modified &&
                    stamp.Length == job.Length && IsPristine(job.Prior, stamp))
                {
                    job.Reuse = true;
                    job.Result = stamp;
                }
                else if (job.Active)
                {
                    var digest = CopyAndHash(job.Source, job.Target, token);
                    job.Result = new(job.Group, job.Length, job.Modified, digest);
                }
                int n = Interlocked.Increment(ref done);
                if (n % 256 == 0 || n == jobs.Count) progress?.Invoke(n, jobs.Count);
            });
        }
        catch (AggregateException e)
        {
            token.ThrowIfCancellationRequested();
            throw new IOException("排障副本准备失败。" + e.GetBaseException().Message, e);
        }
    }

    private static bool IsPristine(string path, Stamp stamp)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length != stamp.Length)
            return false;
        using var stream = file.OpenRead();
        return Convert.ToHexString(SHA256.HashData(stream)) == stamp.Digest;
    }

    private static string CopyAndHash(string source, string target, CancellationToken token)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            int length;
            while ((length = input.Read(buffer)) > 0)
            {
                token.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, length);
                output.Write(buffer, 0, length);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    // Only private files move. Cancel/failure rolls moves back in reverse order.
    // After a process interruption the marker forces a clean retry, never a partial launch.
    private void Publish(string? prior, List<Work> pending, string temp, CancellationToken token)
    {
        string? marker = null;
        var moved = 0;
        try
        {
            if (pending.Count > 0)
            {
                marker = Path.Combine(prior!, ".moving");
                using var guard = new FileStream(marker, FileMode.CreateNew, FileAccess.Write);
            }
            foreach (var job in pending)
            {
                token.ThrowIfCancellationRequested();
                File.Move(job.Prior!, job.Target);
                moved++;
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, StateFile, true);
        }
        catch
        {
            while (moved > 0)
            {
                var job = pending[--moved];
                File.Move(job.Target, job.Prior!);
            }
            if (marker != null) File.Delete(marker);
            throw;
        }
    }

    internal void CopyProfile(string stage, CancellationToken token, Action<int, int>? progress)
    {
        if (Size == 0 || Signature(requireManifest: true) != _signature)
            throw new IOException("Mod 清单已变化，请先刷新。");
        ModTrialGroups.CheckSelection(_groups, Size);
        var old = new Dictionary<string, Stamp>(Paths);
        Directory.CreateDirectory(Path.Combine(stage, "Mods"));
        var jobs = PlanFiles(stage, Size, Size + 1, null, 0, old, token, Math.Clamp(Environment.ProcessorCount, 2, 6), out _);
        ProcessFiles(jobs, old, token, progress);
        token.ThrowIfCancellationRequested();
    }

    public static string ResolveLaunch(string root, Guid run, out bool profile) =>
        ResolveLaunch(root, run, out profile, null);

    internal static string ResolveLaunch(string root, Guid run, out bool profile, string? storage)
    {
        // A damaged profile catalog must never prevent safe mode or rescue.
        profile = false;
        if (Directory.Exists(Path.Combine(Home(root, storage), run.ToString("N"))))
            return Resolve(root, run, storage);
        var selected = new ModProfiles(root, storage).TryResolve(run);
        profile = selected != null;
        return selected ?? Resolve(root, run, storage);
    }

    internal void Clear()
    {
        if (!Directory.Exists(_home)) return;
        CheckRegular(_home);
        CleanupExcept(Guid.Empty);
        File.Delete(StateFile);
    }

    private void CleanupExcept(Guid keep)
    {
        foreach (var dir in Directory.EnumerateDirectories(_home))
            if (Guid.TryParseExact(Path.GetFileName(dir), "N", out var id) && id != keep) DeleteStage(dir);
    }

    private void DeleteStage(string dir)
    {
        if (!Paths.Equals(Path.GetDirectoryName(Path.GetFullPath(dir)), _home) ||
            !Guid.TryParseExact(Path.GetFileName(dir), "N", out _)) throw new IOException("无效副本路径。");
        CheckRegular(dir);
        Directory.Delete(dir, recursive: true);
    }
}
