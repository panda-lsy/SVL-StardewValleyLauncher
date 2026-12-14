#nullable enable
using SteamKit2;
using SteamKit2.CDN;

namespace SVL.Android;

internal static class SteamMobileCdnDirectory
{
    // SteamKit uses the virtual host for HTTPS and the origin host for the CDN ticket.
    // Keep both from the same record. Never promote an HTTP route to an HTTPS one.
    internal static async Task<Server[]> ResolveAsync(uint appId,
        Func<CancellationToken, Task<IReadOnlyCollection<Server>>> regional,
        Func<uint, CancellationToken, Task<IReadOnlyCollection<Server>>> web,
        Action<string> status, CancellationToken token)
    {
        var candidates = new List<Server>(12);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var regionalResult = await LoadAsync(regional);
        if (candidates.Count < 3)
        {
            status($"Steam 区域目录：{regionalResult}，正在补充官方 HTTPS 节点…");
            var webResult = await LoadAsync(ct => web(0, ct));
            var extra = "";
            if (candidates.Count < 3)
            {
                // Some access networks advertise only HTTP in both the login cell and the
                // default Web directory. Ask Steam for alternate delivery cells, never fixed
                // third-party hosts. This changes only download preferences, not the account.
                status("默认区域 HTTPS 节点不足，正在向 Steam 查询备用下载区域…");
                var secondary = await Task.WhenAll(new uint[] { 33, 32 }.Select(async cell =>
                    (Cell: cell, Result: await QueryAsync(ct => web(cell, ct)))));
                var lists = secondary.Select(x => x.Result.Rows.OrderBy(s => s.WeightedLoad).ToArray()).ToArray();
                var combined = Enumerable.Range(0, lists.Max(l => l.Length))
                    .SelectMany(i => lists.Where(l => i < l.Length).Select(l => l[i])).ToArray();
                extra = "，备用区域：" + Add(combined);
                if (combined.Length == 0)
                    extra = "，备用区域：" + string.Join("、", secondary.Select(x => $"{x.Cell} {x.Result.Error ?? "无记录"}"));
            }
            if (candidates.Count == 0)
                throw new IOException($"未取得可用的 Steam HTTPS 下载节点（区域目录：{regionalResult}，Web 目录：{webResult}{extra}）。请检查网络后继续。");
        }
        token.ThrowIfCancellationRequested();
        return candidates.ToArray();

        async Task<string> LoadAsync(Func<CancellationToken, Task<IReadOnlyCollection<Server>>> load)
        {
            var (rows, error) = await QueryAsync(load);
            return error ?? Add(rows.OrderBy(s => s.WeightedLoad).ToArray());
        }

        async Task<(IReadOnlyCollection<Server> Rows, string? Error)> QueryAsync(
            Func<CancellationToken, Task<IReadOnlyCollection<Server>>> load)
        {
            token.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            IReadOnlyCollection<Server> rows;
            try
            {
                rows = await load(timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is TimeoutException or OperationCanceledException or HttpRequestException or IOException or
                    AsyncJobFailedException or System.Net.WebException or SteamKitWebRequestException)
            {
                return ([], ex is OperationCanceledException or TimeoutException ? "请求超时" : "请求失败");
            }
            token.ThrowIfCancellationRequested();
            return (rows, null);
        }

        string Add(IReadOnlyCollection<Server> rows)
        {
            var before = candidates.Count;
            var https = rows.Count(s => s.Protocol == Server.ConnectionProtocol.HTTPS);
            foreach (var server in rows)
            {
                if (server.Protocol != Server.ConnectionProtocol.HTTPS) continue;
                if (server.UseAsProxy || server.SteamChinaOnly ||
                    !(string.Equals(server.Type, "SteamCache", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(server.Type, "CDN", StringComparison.OrdinalIgnoreCase)) ||
                    server.AllowedAppIds is { Length: > 0 } ids && !ids.Contains(appId) ||
                    string.IsNullOrWhiteSpace(server.Host) || string.IsNullOrWhiteSpace(server.VHost) ||
                    !seen.Add(server.VHost)) continue;
                candidates.Add(server);
                if (candidates.Count == 12) break;
            }
            return $"返回 {rows.Count}，HTTPS {https}，新增可用 {candidates.Count - before}";
        }
    }

    internal static Task<IReadOnlyCollection<Server>> LoadWebAsync(SteamConfiguration configuration, uint cell, CancellationToken token) =>
        ContentServerDirectoryService.LoadAsync(configuration, cell, 100, token);

    internal static Task<Server[]> ResolveWebOnlyAsync(SteamConfiguration configuration, CancellationToken token) =>
        ResolveAsync(413150, _ => Task.FromResult<IReadOnlyCollection<Server>>([]),
            (cell, ct) => LoadWebAsync(configuration, cell, ct), _ => { }, token);
}
