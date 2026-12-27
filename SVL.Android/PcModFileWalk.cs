#nullable enable
using System.IO.Enumeration;

namespace SVL.Android;

/// <summary>One bounded breadth-first directory walk. Only the names are gathered
/// concurrently; SMAPI still checks each file, on its original thread, on every launch.</summary>
internal static class PcModFileWalk
{
    // Same semantics as Directory.EnumerateFiles(root, "*.*", AllDirectories):
    // Win32 *.* includes extensionless names. Never silently ignore inaccessible files.
    private static readonly EnumerationOptions Options = new()
    {
        AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false
    };

    private sealed class Batch
    {
        public readonly List<string> Files = new();
        public readonly List<string> Children = new();
    }

    // Only for SMAPI's pre-Entry DLL validation. The reviewed 4.5.2 lookup
    // enumerates "*" recursively and maps each relative path to its actual case.
    // Use the same completed security walk; ambiguous names go back to SMAPI.
    internal static Dictionary<string, string>? TryIndex(string mods, string root, List<string> files)
    {
        if (Path.GetDirectoryName(root) != mods) return null;
        var prefix = root + Path.DirectorySeparatorChar;
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in files)
        {
            if (!path.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string relative = path[prefix.Length..];
            if (!index.TryAdd(relative, relative)) return null;
        }
        return index.ContainsKey("manifest.json") ? index : null;
    }

    // Same-run directory names, including empty folders. No file bytes or
    // security decisions are reused. Fallback is the real SMAPI cache builder.
    internal sealed class Snapshot
    {
        private sealed class Group
        {
            internal readonly List<string> Files = new();
            internal readonly List<string> Dirs = new();
        }
        private readonly Dictionary<string, Group> _groups = new(StringComparer.Ordinal);
        private readonly string _mods;
        private readonly DateTime _cutoff;

        internal Snapshot(string mods, DateTime walkStart, List<string> files, List<string> directories)
        {
            _mods = mods;
            _cutoff = walkStart.AddSeconds(-2); // Play safe on coarse filesystem timestamps.
            var prefix = mods + Path.DirectorySeparatorChar;
            var roots = _groups.GetAlternateLookup<ReadOnlySpan<char>>();
            foreach (var dir in directories)
            {
                if (!dir.StartsWith(prefix, StringComparison.Ordinal)) continue;
                int split = dir.IndexOf(Path.DirectorySeparatorChar, prefix.Length);
                if (split < 0) _groups[dir] = new Group { Dirs = { dir } };
                else if (roots.TryGetValue(dir.AsSpan(0, split), out var group)) group.Dirs.Add(dir);
            }
            foreach (var file in files)
            {
                if (!file.StartsWith(prefix, StringComparison.Ordinal)) continue;
                int split = file.IndexOf(Path.DirectorySeparatorChar, prefix.Length);
                if (split >= 0 && roots.TryGetValue(file.AsSpan(0, split), out var group)) group.Files.Add(file);
            }
        }

        internal List<string>? FilesFor(string root) => _groups.GetValueOrDefault(root)?.Files;

        internal Dictionary<string, string>? TryPack(string root)
        {
            if (!_groups.TryGetValue(root, out var group)) return null;
            try
            {
                foreach (var path in group.Dirs)
                {
                    var info = new DirectoryInfo(path);
                    if (!info.Exists || info.LastWriteTimeUtc >= _cutoff ||
                        (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
                }
                var index = TryIndex(_mods, root, group.Files);
                if (index == null || index.Keys.Any(name =>
                    name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(Path.DirectorySeparatorChar + "manifest.json", StringComparison.OrdinalIgnoreCase))) return null;
                return index;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return null;
            }
        }
    }

    internal static List<string>? TryList(string root, int threshold = 96, int limit = 65536, bool parallel = true,
        List<string>? directories = null)
    {
        int remaining = limit;
        Batch Read(string path)
        {
            var batch = new Batch();
            var entries = new FileSystemEnumerable<(string Path, bool Directory)>(path,
                static (ref FileSystemEntry e) => (e.ToSpecifiedFullPath(), e.IsDirectory), Options);
            foreach (var entry in entries)
            {
                if (Interlocked.Decrement(ref remaining) < 0 || entry.Path.Length > 1024)
                    throw new IOException("Outside the startup walk budget.");
                (entry.Directory ? batch.Children : batch.Files).Add(entry.Path);
            }
            return batch;
        }

        try
        {
            var first = Read(root);
            if (first.Children.Count < threshold) return null;
            var files = first.Files;
            var level = first.Children;
            var options = new ParallelOptions { MaxDegreeOfParallelism = 4 };
            while (level.Count > 0)
            {
                directories?.AddRange(level);
                var results = new Batch[level.Count];
                if (parallel) Parallel.For(0, level.Count, options, i => results[i] = Read(level[i]));
                else for (int i = 0; i < level.Count; i++) results[i] = Read(level[i]);
                level.Clear();
                // Merge in parent order, independent of worker scheduling.
                foreach (var batch in results)
                {
                    files.AddRange(batch.Files);
                    level.AddRange(batch.Children);
                }
            }
            return files;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException ||
            e is AggregateException aggregate && aggregate.Flatten().InnerExceptions.All(
                inner => inner is IOException or UnauthorizedAccessException or NotSupportedException))
        {
            // Discard the entire attempt, including successful siblings. The caller
            // must use the original enumeration and propagate its errors.
            return null;
        }
    }
}
