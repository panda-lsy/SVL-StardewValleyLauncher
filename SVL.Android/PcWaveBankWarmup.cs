#nullable enable
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>Per-launch, one-shot XWB directory cache. No track data, device or open handle.</summary>
internal sealed class PcWaveBankWarmup
{
    private sealed record Entry(long Length, DateTime Modified, PcWaveBank Bank);
    private readonly Dictionary<string, Entry> _prepared = new(StringComparer.Ordinal);
    internal int Count => _prepared.Count;

    internal static PcWaveBankWarmup Prepare(string content, Func<bool>? cancelled)
    {
        var result = new PcWaveBankWarmup();
        var root = Path.Combine(content, "XACT");
        foreach (var file in new[] { "Wave Bank.xwb", "Wave Bank(1.4).xwb" })
        {
            if (cancelled?.Invoke() == true) break;
            try
            {
                var path = Path.Combine(root, file);
                using var stream = Open(root, path, file);
                var modified = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
                var length = stream.Length;
                var bank = new PcWaveBank(stream);
                if (length == stream.Length && modified == File.GetLastWriteTimeUtc(stream.SafeFileHandle))
                    result._prepared.Add(stream.Name, new(length, modified, bank));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                // Optional optimization: keep the normal audio loader's error/fallback behavior.
            }
        }
        return result;
    }

    internal PcWaveBank? Take(FileStream input)
    {
        if (!_prepared.Remove(input.Name, out var item) || input.Length != item.Length ||
            File.GetLastWriteTimeUtc(input.SafeFileHandle) != item.Modified)
            return null;
        return item.Bank;
    }

    internal static FileStream Open(string root, string path, string file)
    {
        if (path != Path.Combine(root, file) ||
            (File.GetAttributes(Path.GetDirectoryName(root)!) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("拒绝访问非当前游戏的音频资源。");
        return File.OpenRead(path);
    }
}
