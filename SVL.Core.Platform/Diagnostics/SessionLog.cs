using System.Text;
using System.Threading.Channels;

namespace SVL.Core.Platform.Diagnostics;

/// <summary>One bounded, single-writer log per session. Never block a render callback on storage.</summary>
public sealed class SessionLog : IDisposable
{
    private readonly Channel<string> _lines = Channel.CreateBounded<string>(2048);
    private readonly Task _writer;
    private int _lost;
    private static readonly string[] PrivateMarkers =
    [
        "://", "authorization", "cookie", "token", "password", "passwd", "apikey", "api_key",
        "api-key", "api key", "secret", "bearer ", "code=", "ticket=", "sessionid", "steamguard", "steam guard",
        "登录码", "密码", "验证码", "令牌", "二维码", "密钥", "access_key", "refreshkey", "invitecode",
        "connectionstring", "signedurl", "key=", "PRIVATE KEY"
    ];

    public SessionLog(string directory, bool game)
    {
        var name = $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{(game ? "game" : "launcher")}-{Environment.ProcessId}.log";
        _writer = Task.Run(() => DrainAsync(directory, name));
    }

    public void Write(string source, string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        var line = $"[{DateTimeOffset.Now:HH:mm:ss.fff zzz}] [{source}] {message}";
        if (!_lines.Writer.TryWrite(line.Length > 32768 ? line[..32768] + "…" : line))
            Interlocked.Increment(ref _lost);
    }

    internal static string SafeLine(string line)
    {
        foreach (var marker in PrivateMarkers)
            if (line.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return (line.Length > 20 && line[0] == '[' && line[20] == ']' ? line[..21] : "") +
                    " [已隐藏含链接或认证信息的日志]";
        return line;
    }

    private async Task DrainAsync(string directory, string name)
    {
        try
        {
            Directory.CreateDirectory(directory);
            using var file = new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            using var output = new StreamWriter(file, new UTF8Encoding(false));
            while (await _lines.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                var lost = Interlocked.Exchange(ref _lost, 0);
                if (lost > 0) output.WriteLine($"[SVL] 日志队列已满，跳过 {lost} 条");
                for (var i = 0; i < 128 && _lines.Reader.TryRead(out var line); i++)
                    output.WriteLine(SafeLine(line));
                output.Flush();
                if (file.Position >= 16 * 1024 * 1024)
                {
                    output.WriteLine("[SVL] 单次日志达到 16 MiB，已停止记录。");
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Loss of shared storage must not take down the launcher or the game.
        }
        finally { _lines.Writer.TryComplete(); }
    }

    public void Dispose()
    {
        _lines.Writer.TryComplete();
        try { _writer.Wait(350); } // the game process is reclaimed immediately after Activity.OnDestroy
        catch (AggregateException) { /* logging must not interrupt process shutdown */ }
    }
}
