namespace SVL.Core.Platform.Services;

/// <summary>
/// Steam depot manifest 的文件名是外部网络数据。所有文件必须位于应用的独立临时目录，
/// 不允许绝对路径、路径穿越、NTFS Alternate Data Stream、符号链接或 Android 大小写碰撞。
/// </summary>
public static class SteamDepotFileSafety
{
    public const int MaxFiles = 100_000;
    public const long MaxTotalBytes = 8L * 1024 * 1024 * 1024;

    /// <summary>
    /// Manifest 的分块必须准确覆盖整个文件，不允许空洞、重叠或越界。
    /// 该校验在任何磁盘写入前运行，防止不可信的 CDN 元数据
    /// 通过稀疏文件或覆盖写入形成错误的“已下载”内容。
    /// </summary>
    public static void ValidateChunkLayout(long fileLength,
        IEnumerable<(long Offset, long Length)> chunks)
    {
        if (fileLength < 0 || fileLength > MaxTotalBytes)
            throw new InvalidDataException("Steam 文件大小无效或超限。");
        ArgumentNullException.ThrowIfNull(chunks);
        var sorted = chunks.OrderBy(x => x.Offset).ToArray();
        var expectedOffset = 0L;
        foreach (var (offset, length) in sorted)
        {
            if (offset != expectedOffset || length is <= 0 or > 32L * 1024 * 1024 ||
                length > fileLength - expectedOffset)
                throw new InvalidDataException("Steam Depot Chunk 有空洞、重叠、越界或非法长度。");
            expectedOffset = checked(expectedOffset + length);
        }
        if (expectedOffset != fileLength)
            throw new InvalidDataException("Steam Depot Chunk 未覆盖完整文件。");
    }

    public static string NormalizeRelativeFile(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 2048 || name.IndexOfAny(['\0', ':']) >= 0)
            throw new InvalidDataException("Depot 文件名过长或包含非法字符。");
        var normalized = name.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.EndsWith('/') ||
            normalized.Contains("//", StringComparison.Ordinal) ||
            normalized.Any(char.IsControl))
            throw new InvalidDataException("Depot 文件路径不是合法的相对文件路径。");
        var components = normalized.Split('/');
        if (components.Any(x => x is "." or ".." || x.Length == 0))
            throw new InvalidDataException("Depot 文件路径包含目录穿越。");
        return normalized;
    }

    public static string GetFullDestination(string root, string manifestName)
    {
        var relative = NormalizeRelativeFile(manifestName);
        var canonicalRoot = Path.GetFullPath(root);
        var result = Path.GetFullPath(Path.Combine(canonicalRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!result.StartsWith(canonicalRoot.TrimEnd(Path.DirectorySeparatorChar)
                + Path.DirectorySeparatorChar, comparison))
            throw new InvalidDataException("Depot 文件尝试离开私有下载目录。");
        return result;
    }

    public static void EnsureNoLinksAlongPath(string root, string relative)
    {
        var rootFull = Path.GetFullPath(root);
        if (Directory.Exists(rootFull) && (File.GetAttributes(rootFull) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Depot 下载根目录是链接。");
        var segments = NormalizeRelativeFile(relative).Split('/');
        var parent = rootFull;
        for (var i = 0; i < segments.Length; i++)
        {
            parent = Path.Combine(parent, segments[i]);
            if ((Directory.Exists(parent) || File.Exists(parent)) &&
                (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Depot 下载路径包含符号链接。");
        }
    }
}
