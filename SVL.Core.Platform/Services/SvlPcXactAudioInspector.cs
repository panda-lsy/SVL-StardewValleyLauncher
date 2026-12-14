namespace SVL.Core.Platform.Services;

/// <summary>只读检查正版 PC 游戏的 XACT 数据布局；文件流只读取魔数，不打开整个 Wave Bank。</summary>
public sealed record SvlPcXactAudioManifest(
    string AudioDirectory,
    string EngineSettingsFile,
    string SoundBankFile,
    IReadOnlyList<string> WaveBankFiles,
    long TotalWaveBankBytes,
    IReadOnlyList<string> Problems)
{
    public bool CanInitialize => Problems.Count == 0;
    public bool RequiresStreaming => WaveBankFiles.Any(file =>
        new FileInfo(file).Length >= 16 * 1024 * 1024);
}

public static class SvlPcXactAudioInspector
{
    private static readonly (string Name, string Signature)[] RequiredFiles =
    [
        ("FarmerSounds.xgs", "XGSF"),
        ("Sound Bank.xsb", "SDBK"),
        ("Wave Bank.xwb", "WBND")
    ];

    public static SvlPcXactAudioManifest Inspect(string? gameDirectory)
    {
        var problems = new List<string>();
        var root = string.IsNullOrWhiteSpace(gameDirectory)
            ? string.Empty
            : Path.GetFullPath(Path.Combine(gameDirectory, "Content", "XACT"));
        var paths = new List<string>();
        var totalBytes = 0L;

        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root) ||
            (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
        {
            problems.Add("缺少可直接读取的 Content/XACT 目录");
            return new(root, string.Empty, string.Empty, paths, 0, problems);
        }

        foreach (var (name, signature) in RequiredFiles)
        {
            var path = Path.Combine(root, name);
            if (!CheckFile(path, signature, problems)) continue;
            if (name.EndsWith(".xwb", StringComparison.OrdinalIgnoreCase))
            {
                paths.Add(path);
                totalBytes += new FileInfo(path).Length;
            }
        }

        // 官方 PC 1.6 系列同时存在 Wave Bank.xwb 与 Wave Bank(1.4).xwb；
        // 第二个可能不存在于别的版本，因此仅在文件实际存在时检查。
        var legacy = Path.Combine(root, "Wave Bank(1.4).xwb");
        if (File.Exists(legacy) && CheckFile(legacy, "WBND", problems))
        {
            paths.Add(legacy);
            totalBytes += new FileInfo(legacy).Length;
        }

        return new(root, Path.Combine(root, "FarmerSounds.xgs"),
            Path.Combine(root, "Sound Bank.xsb"), paths, totalBytes, problems);
    }

    private static bool CheckFile(string path, string signature, List<string> problems)
    {
        if (!File.Exists(path))
        {
            problems.Add("缺少音频文件：" + Path.GetFileName(path));
            return false;
        }

        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("不允许符号链接或重解析点");
            using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> header = stackalloc byte[4];
            if (input.Read(header) != 4 ||
                header[0] != signature[0] || header[1] != signature[1] ||
                header[2] != signature[2] || header[3] != signature[3])
                throw new InvalidDataException("文件魔数错误，应为 " + signature);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            problems.Add(Path.GetFileName(path) + " 检查失败：" + ex.Message);
            return false;
        }
    }
}
