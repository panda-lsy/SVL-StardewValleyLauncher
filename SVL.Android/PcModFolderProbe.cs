namespace SVL.Android;

/// <summary>SMAPI 4.5.2 的 IsModSearchFolder 只在目录内有子目录且没有相关文件时递归。
/// 存在 manifest.json 就已足以否定这个条件。未命中时，仍交给 SMAPI 原样判断。</summary>
internal static class PcModFolderProbe
{
    public static bool HasDirectManifest(DirectoryInfo root, DirectoryInfo folder)
    {
        // Only direct, non-link children. Never assume a grouping directory is a Mod.
        if (!string.Equals(folder.Parent?.FullName, root.FullName, StringComparison.Ordinal))
            return false;
        try
        {
            if ((folder.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
                return false;
            var manifest = new FileInfo(Path.Combine(folder.FullName, "manifest.json"));
            return manifest.Exists && (manifest.Attributes & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
