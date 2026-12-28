using System.IO.Enumeration;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SVL.Avalonia.Services;

// Owned by one refresh. Do not retain mod metadata between instances, refreshes or installs.
internal sealed class ModDirectoryIndex
{
    internal sealed class Folder(string path)
    {
        internal string Path { get; } = path;
        internal List<Folder> Children { get; } = [];
        internal string? ManifestPath;
        internal JsonElement? Manifest;
        internal bool HasNestedManifest;
        internal bool HasSource, HasLegacy;
        internal string? SourceText;
        internal JsonObject? Source;

        internal void LoadSource()
        {
            SourceText = null;
            Source = null;
            if (!HasSource) return;
            try
            {
                SourceText = ManifestTextReader.ReadAllText(System.IO.Path.Combine(Path, "svl-source.json"));
                Source = JsonNode.Parse(SourceText) as JsonObject;
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        }
    }

    private static readonly EnumerationOptions Options = new()
    {
        AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false
    };
    private static readonly StringComparison FileComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly Dictionary<string, Folder> _folders = new(OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    internal IReadOnlyList<Folder> Roots { get; }
    internal Folder this[string path] => _folders[path];
    internal bool TryGet(string path, out Folder? folder) => _folders.TryGetValue(path, out folder);
    internal int Count => _folders.Count;
    internal int ManifestCount { get; }
    internal int RepairedFiles { get; private set; }

    internal ModDirectoryIndex(IReadOnlyList<string> roots, bool parallel, JsonDocumentOptions jsonOptions)
    {
        var trees = roots.Select(path => new Folder(System.IO.Path.GetFullPath(path))).ToArray();
        Roots = trees;
        var level = new List<Folder>(trees);
        var ancestors = new List<Folder>();
        var options = new ParallelOptions { MaxDegreeOfParallelism = 6 };
        while (level.Count > 0)
        {
            if (parallel && level.Count > 1)
                Parallel.ForEach(level, options, folder => Read(folder, jsonOptions));
            else
                foreach (var folder in level) Read(folder, jsonOptions);

            // Merge in enumeration order so the order of duplicate IDs and legacy groups
            // never depends on which worker finished first.
            var next = new List<Folder>();
            foreach (var folder in level)
            {
                _folders[folder.Path] = folder;
                if (folder.ManifestPath != null) ManifestCount++;
                if (folder.Children.Count != 0) ancestors.Add(folder);
                next.AddRange(folder.Children);
            }
            level = next;
        }

        // Weak, name-only manifests must not hide an inner Mod. Propagate this
        // once, without rescanning subtrees for the installer and the list.
        for (int i = ancestors.Count - 1; i >= 0; --i)
            ancestors[i].HasNestedManifest = ancestors[i].Children.Any(
                child => child.ManifestPath != null || child.HasNestedManifest);
    }

    private static void Read(Folder folder, JsonDocumentOptions jsonOptions)
    {
        try
        {
            if ((File.GetAttributes(folder.Path) & FileAttributes.ReparsePoint) != 0) return;
            // Test names before attributes: /sdcard may require an extra system call per asset.
            var entries = new FileSystemEnumerable<(string Name, bool Directory)>(folder.Path,
                static (ref FileSystemEntry item) => (item.FileName.ToString(), item.IsDirectory), Options)
            {
                ShouldIncludePredicate = static (ref FileSystemEntry item) =>
                    item.IsDirectory ||
                    ((item.FileName.Equals("manifest.json", StringComparison.OrdinalIgnoreCase) ||
                     item.FileName.Equals("svl-source.json", FileComparison) ||
                     item.FileName.Equals(".source.json", FileComparison)) &&
                     (item.Attributes & FileAttributes.ReparsePoint) == 0)
            };
            foreach (var (name, directory) in entries)
            {
                if (directory) folder.Children.Add(new(System.IO.Path.Combine(folder.Path, name)));
                else if (name.Equals("svl-source.json", FileComparison)) folder.HasSource = true;
                else if (name.Equals(".source.json", FileComparison)) folder.HasLegacy = true;
                else if (folder.ManifestPath == null || name == "manifest.json")
                    folder.ManifestPath = System.IO.Path.Combine(folder.Path, name);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

        if (folder.ManifestPath != null)
        {
            try
            {
                var json = ManifestTextReader.ReadAllText(folder.ManifestPath);
                folder.Manifest = JsonElement.Parse(json, jsonOptions);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        }
        folder.LoadSource();
    }

    // Repair can partially succeed. Reload only its write set, even on a failed write.
    internal void RefreshSources(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            var folder = this[path];
            folder.HasSource = File.Exists(System.IO.Path.Combine(path, "svl-source.json"));
            folder.LoadSource();
            RepairedFiles++;
        }
    }
}
