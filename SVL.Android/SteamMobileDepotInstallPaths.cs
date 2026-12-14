using System.Globalization;

namespace SVL.Android;

internal static class SteamMobileDepotInstallPaths
{
    internal static string Resolve(string privateFiles, ulong manifestId)
    {
        if (manifestId == 0) throw new ArgumentOutOfRangeException(nameof(manifestId));
        var root = Path.GetFullPath(Path.Combine(privateFiles, "games"));
        var name = "game-steam-" + manifestId.ToString(CultureInfo.InvariantCulture);
        var destination = Path.Combine(root, name);
        EnsureRegularDirectoryOrMissing(root);
        if (!Directory.Exists(root)) return destination;
        EnsureRegularDirectoryOrMissing(destination);
        if (Directory.Exists(destination)) return destination;

        // Earlier builds committed to game-steam-{manifestId}-{guid:N}. Keep the registered path.
        var prefix = name + "-";
        return Directory.EnumerateDirectories(root, prefix + "*")
            .Where(path => Path.GetFileName(path).StartsWith(prefix, StringComparison.Ordinal) &&
                Guid.TryParseExact(Path.GetFileName(path)[prefix.Length..], "N", out _) &&
                IsRegularDirectory(path) && HasGameLayout(path))
            .Order(StringComparer.Ordinal)
            .FirstOrDefault() ?? destination;
    }

    internal static void EnsureRegularDirectoryOrMissing(string path)
    {
        try
        {
            if (!IsDirectory(File.GetAttributes(path)))
                throw new IOException("Steam 安装或暂存路径已被文件或链接占用：" + path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
    }

    internal static bool HasGameLayout(string path)
    {
        // Earlier MonoGame and 32-bit XNA versions may not contain StardewValley.GameData.dll.
        // The stricter requirements for actually running a PC build on Android are enforced separately.
        var content = Path.Combine(path, "Content");
        return IsRegularDirectory(path) && IsRegularDirectory(content) &&
            (IsRegularFile(Path.Combine(path, "Stardew Valley.dll")) ||
             IsRegularFile(Path.Combine(path, "Stardew Valley.exe"))) &&
            Directory.EnumerateFiles(content, "*.xnb", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.ReparsePoint
            }).Any();
    }

    private static bool IsDirectory(FileAttributes attributes) =>
        (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    private static bool IsRegularDirectory(string path) => Directory.Exists(path) && IsDirectory(File.GetAttributes(path));

    private static bool IsRegularFile(string path) => File.Exists(path) &&
        (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
}
