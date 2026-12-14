using System.Net.Sockets;
using System.Net.WebSockets;

namespace SVL.Core.Platform.Services;

/// <summary>只在建立 Steam 会话之前重试节点；取消操作与程序错误不会被吞掉。</summary>
public static class SteamCmConnectionStrategy
{
    public static async Task<T> ConnectAsync<T>(
        IReadOnlyList<Uri> candidates,
        Func<Uri, CancellationToken, Task<T>> connect,
        Action<int, int, Uri>? starting,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(connect);
        Exception? lastFailure = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = candidates[i];
            starting?.Invoke(i + 1, candidates.Count, candidate);
            try
            {
                return await connect(candidate, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                ex is IOException or TimeoutException or WebSocketException or SocketException or HttpRequestException)
            {
                lastFailure = ex;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new IOException("Steam 官方节点连接失败，已尝试 " + candidates.Count +
            " 个候选节点。请检查当前应用的 VPN 分流和网络设置。", lastFailure);
    }
}
