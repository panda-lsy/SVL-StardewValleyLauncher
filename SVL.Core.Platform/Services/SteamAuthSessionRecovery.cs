namespace SVL.Core.Platform.Services;

/// <summary>连接中断时恢复同一认证会话；不得重复提交密码或悄悄换二维码。</summary>
public static class SteamAuthSessionRecovery
{
    public static async Task<T> WaitForResultAsync<T>(
        Func<CancellationToken, Task<T>> poll,
        Func<Task> connectionLost,
        Func<bool> isConnected,
        Func<Exception, bool> isTransportFailure,
        Func<int, CancellationToken, Task> reconnect,
        CancellationToken cancellationToken,
        int maxReconnects = 3)
    {
        ArgumentNullException.ThrowIfNull(poll);
        ArgumentNullException.ThrowIfNull(connectionLost);
        ArgumentNullException.ThrowIfNull(isConnected);
        ArgumentNullException.ThrowIfNull(isTransportFailure);
        ArgumentNullException.ThrowIfNull(reconnect);
        if (maxReconnects < 0) throw new ArgumentOutOfRangeException(nameof(maxReconnects));

        var reconnects = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lost = connectionLost();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var pending = poll(attempt.Token);
            _ = pending.ContinueWith(static task => { _ = task.Exception; },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted |
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            var first = await Task.WhenAny(pending, lost).WaitAsync(cancellationToken).ConfigureAwait(false);
            // 批准和断连几乎同时发生时，优先保留已经取得的授权结果。
            if (pending.IsCompletedSuccessfully)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return await pending.ConfigureAwait(false);
            }
            if (first == pending)
            {
                try
                {
                    var result = await pending.ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    return result;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                    (lost.IsCompleted || !isConnected()) && isTransportFailure(ex)) { }
            }

            attempt.Cancel();
            try
            {
                // 给已在途的授权结果一个很短的完成窗口，再恢复连接。
                var result = await pending.WaitAsync(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return result;
            }
            catch (TimeoutException) { }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && isTransportFailure(ex)) { }

            Exception? lastFailure = null;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (reconnects >= maxReconnects)
                    throw new IOException("Steam 连接多次中断，无法继续当前授权，请检查网络后重新登录。", lastFailure);
                try
                {
                    await reconnect(++reconnects, cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested && isTransportFailure(ex))
                {
                    // 短暂断网时整轮节点都可能失败；在上限内继续恢复原授权会话。
                    lastFailure = ex;
                }
            }
        }
    }
}
