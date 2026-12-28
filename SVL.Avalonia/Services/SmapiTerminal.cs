using Avalonia.Threading;
using System.Diagnostics;

namespace SVL.Avalonia.Services;

// Ownership of the process stays with the launch monitor. Never retain commands
// for a subsequent launch or send a command to the system shell.
internal sealed class SmapiTerminal
{
    internal static SmapiTerminal Instance { get; } = new();
    private Process? _current;
    internal Process? Current => Volatile.Read(ref _current);
    internal event Action? Changed;

    internal void Attach(Process process)
    {
        if (!process.StartInfo.RedirectStandardInput || process.StartInfo.UseShellExecute) return;
        Interlocked.Exchange(ref _current, process);
        try
        {
            process.Exited += (_, _) => Detach(process);
            process.EnableRaisingEvents = true;
            if (process.HasExited) Detach(process);
            else Notify();
        }
        catch (InvalidOperationException) { Detach(process); }
    }

    private void Detach(Process process)
    {
        if (Interlocked.CompareExchange(ref _current, null, process) == process) Notify();
    }

    private void Notify() => Dispatcher.UIThread.Post(() => Changed?.Invoke());

    internal async Task SendAsync(Process? target, string command)
    {
        if (target == null || Current != target) throw new InvalidOperationException("SMAPI 会话已结束。");
        if (string.IsNullOrWhiteSpace(command) || command.Length > 512 || command.Any(char.IsControl))
            throw new ArgumentException("请输入一行有效指令，最长 512 字符。");
        try
        {
            await Task.Run(async () =>
            {
                if (target.HasExited || target != Current) throw new IOException("SMAPI 已退出。");
                await target.StandardInput.WriteLineAsync(command.Trim()).ConfigureAwait(false);
                await target.StandardInput.FlushAsync().ConfigureAwait(false);
            }).WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException)
        {
            Detach(target);
            throw new IOException("SMAPI 输入连接已断开，请核对日志后重试。", e);
        }
    }
}