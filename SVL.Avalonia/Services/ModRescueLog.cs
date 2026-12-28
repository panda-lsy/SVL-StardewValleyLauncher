using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SVL.Avalonia.Services;

public static class ModRescueLog
{
    public static string? MobileDirectory { get; set; }
    public static string InstanceMarker(string directory) => "SVL.ModsRoot=" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)))));

    private const int Limit = 1024 * 1024;
    private static readonly Regex Failure = new(
        @"^\[(?:\d\d:\d\d:\d\d(?:\.\d+)?(?: [+-]\d\d:\d\d)?\]?\s*\[?)?(?:ERROR|ALERT|FATAL)\s+(?<source>[^\]]{1,100})\]\s*(?<message>.*)$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static string Read(FileStream stream, long start, int count)
    {
        stream.Position = start;
        byte[] bytes = new byte[count];
        stream.ReadExactly(bytes);
        return Encoding.UTF8.GetString(bytes);
    }

    internal static string Append(string root, string? directory, bool mobile, RescueMod[] enabled, List<RescueIssue> issues)
    {
        const string none = "未找到匹配此实例的日志，仅检查本地 Mod。";
        if (!Directory.Exists(directory)) return none;
        try
        {
            var marker = "[SVL] " + InstanceMarker(root);
            var files = new DirectoryInfo(directory).EnumerateFiles(mobile ? "????????-??????-???-game-*.log" : "SMAPI-latest.txt")
                .Where(f => !f.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .OrderByDescending(f => f.LastWriteTimeUtc).Take(12);
            foreach (var file in files)
            {
                using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var size = stream.Length;
                var first = Read(stream, 0, (int)Math.Min(size, 32768));
                if (!first.Split('\n').Any(line => Matches(line.TrimEnd(), marker, root, mobile))) continue;
                var text = Read(stream, 0, (int)Math.Min(size, Limit));
                if (size > Limit)
                {
                    var tail = Read(stream, Math.Max(Limit, size - Limit), (int)Math.Min(size - Limit, Limit));
                    text += size <= Limit * 2 ? tail : "\n" + tail[(tail.IndexOf('\n') + 1)..];
                }
                var count = Summarize(text, enabled, issues);
                return $"实例日志 {file.LastWriteTime:MM-dd HH:mm} · {count} 条错误记录" +
                    (size > 2 * Limit ? "（仅分析开头和末尾各 1 MiB）" : "") + "。日志来源不一定是故障原因。";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "日志暂时无法读取，仅检查本地 Mod。";
        }
        return none;
    }

    private static bool Matches(string line, string marker, string root, bool mobile)
    {
        if (mobile) return line.EndsWith(marker, StringComparison.Ordinal);
        const string prefix = "SMAPI] Mods go here: ";
        int i = line.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (i < 0) return false;
        var path = line[(i + prefix.Length)..].Trim().Trim('"');
        return Path.TrimEndingDirectorySeparator(path).Equals(Path.TrimEndingDirectorySeparator(root),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static int Summarize(string text, RescueMod[] mods, List<RescueIssue> issues)
    {
        var counts = new Dictionary<string, (int Count, string Hint)>(StringComparer.OrdinalIgnoreCase);
        int total = 0;
        foreach (var line in text.Split('\n'))
        {
            var match = Failure.Match(line);
            if (!match.Success) continue;
            total++;
            var name = match.Groups["source"].Value.Trim();
            // Only display known manifest names or a generic label, never raw log data or paths.
            if (name.Length == 0 || counts.Count >= 100 && !counts.ContainsKey(name)) name = "其他";
            var msg = match.Groups["message"].Value;
            var hint = msg.Contains("because it requires", StringComparison.OrdinalIgnoreCase) ? "核对必需前置及版本。" :
                msg.Contains("incompatible", StringComparison.OrdinalIgnoreCase) ? "核对游戏和 SMAPI 兼容版本。" :
                msg.Contains("Skipped mods", StringComparison.OrdinalIgnoreCase) ? "存在被跳过的 Mod，请查看 SMAPI 的 Skipped mods 段。" :
                msg.Contains("OutOfMemoryException", StringComparison.OrdinalIgnoreCase) ? "内存不足，请减少大型内容包后重试。" : "";
            var prior = counts.GetValueOrDefault(name);
            counts[name] = (prior.Count + 1, string.IsNullOrEmpty(prior.Hint) ? hint : prior.Hint);
        }
        var names = mods.SelectMany(m => new[] { m.Name, m.OriginalName, m.Id }.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(n => (Name: n, Mod: m))).ToLookup(x => x.Name, x => x.Mod, StringComparer.OrdinalIgnoreCase);
        int unknown = 0;
        foreach (var (source, data) in counts.OrderByDescending(e => e.Value.Count))
        {
            bool smapi = source.Equals("SMAPI", StringComparison.OrdinalIgnoreCase);
            var mod = !smapi && names[source].Count() == 1 ? names[source].First() : null;
            if (!smapi && mod == null) { unknown += data.Count; continue; }
            issues.Add(new(RescueKind.Log, $"{mod?.Name ?? "SMAPI"} · {data.Count} 条错误",
                data.Hint.Length == 0 ? "查看最近一次启动日志，先排查第一条报错，再逐个停用可疑 Mod 验证。" : data.Hint,
                mod == null ? RescueAction.None : RescueAction.Details, mod?.Path ?? ""));
        }
        if (unknown > 0) issues.Add(new(RescueKind.Log, $"未定位来源 · {unknown} 条错误",
            "日志来源无法唯一匹配当前启用的 Mod。请在原日志中查看最早的 ERROR。"));
        return total;
    }
}
