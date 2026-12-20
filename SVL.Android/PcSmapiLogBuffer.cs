namespace SVL.Android;

internal readonly record struct PcSmapiLogEntry(DateTimeOffset Time, string Source, string Message, int Level);

/// <summary>
/// 有界日志环形缓冲供浮窗使用；在截断浮窗消息之前分流到本次实例日志。
/// 不写入 Android 系统 logcat。
/// </summary>
internal static class PcSmapiLogBuffer
{
    private const int Capacity = 500;
    private static readonly object Gate = new();
    private static readonly Queue<PcSmapiLogEntry> Entries = new(Capacity);
    private static long _version;
    private static int _errorCount;
    private static int _warnCount;
    internal static SVL.Core.Platform.Diagnostics.SessionLog? Session;
    private static readonly string[] Levels = ["TRACE", "DEBUG", "INFO", "WARN", "ERROR", "ALERT"];

    public static long Version
    {
        get { lock (Gate) return _version; }
    }

    public static void Append(string? source, string? message, int level)
    {
        if (string.IsNullOrEmpty(message)) return;
        var src = string.IsNullOrWhiteSpace(source) ? "SMAPI" : source.Trim();
        Session?.Write($"{Levels[Math.Clamp(level, 0, Levels.Length - 1)]} {src}", message);
        var text = message.Length > 1024 ? message[..1024] + "…" : message;
        lock (Gate)
        {
            if (Entries.Count >= Capacity)
            {
                var dropped = Entries.Dequeue();
                if (dropped.Level >= 4) _errorCount = Math.Max(0, _errorCount - 1);
                else if (dropped.Level == 3) _warnCount = Math.Max(0, _warnCount - 1);
            }

            Entries.Enqueue(new PcSmapiLogEntry(DateTimeOffset.Now, src, text, level));
            if (level >= 4) _errorCount++;
            else if (level == 3) _warnCount++;
            _version++;
        }
    }

    public static void Clear()
    {
        lock (Gate)
        {
            Entries.Clear();
            _errorCount = 0;
            _warnCount = 0;
            _version++;
        }
    }

    public static (PcSmapiLogEntry[] Items, long Version, int Errors, int Warnings) Snapshot(long sinceVersion)
    {
        lock (Gate)
        {
            if (_version == sinceVersion) return ([], _version, _errorCount, _warnCount);
            return (Entries.ToArray(), _version, _errorCount, _warnCount);
        }
    }
}
