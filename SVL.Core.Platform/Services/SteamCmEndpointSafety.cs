namespace SVL.Core.Platform.Services;

/// <summary>验证 Steam CM 目录中的 WebSocket 端点，不改变服务端公布的端口。</summary>
public static class SteamCmEndpointSafety
{
    public static bool TryGetWebSocketUri(string? endpoint, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(endpoint) ||
            !Uri.TryCreate("wss://" + endpoint, UriKind.Absolute, out var candidate) ||
            candidate.HostNameType != UriHostNameType.Dns ||
            !candidate.Host.EndsWith(".steamserver.net", StringComparison.OrdinalIgnoreCase) ||
            candidate.Port is <= 0 or > 65535 ||
            !string.IsNullOrEmpty(candidate.UserInfo) ||
            candidate.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(candidate.Query) ||
            !string.IsNullOrEmpty(candidate.Fragment))
            return false;

        uri = new Uri(candidate, "/cmsocket/");
        return true;
    }

    /// <summary>
    /// 优先选用目录公布的 443 端点，同时保留其他端口及 SteamKit 默认备用节点。
    /// 节点只能来自已验证的官方域名，不修改目录中端点的端口。
    /// </summary>
    public static IReadOnlyList<Uri> SelectCandidates(
        IEnumerable<string?> endpoints, string? fallbackEndpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var discovered = new List<Uri>();
        foreach (var endpoint in endpoints)
        {
            if (TryGetWebSocketUri(endpoint, out var uri) && seen.Add(uri!.AbsoluteUri))
                discovered.Add(uri);
        }

        var selected = discovered.Where(x => x.Port == 443).Take(3).ToList();
        if (TryGetWebSocketUri(fallbackEndpoint, out var fallback) &&
            selected.All(x => !string.Equals(x.AbsoluteUri, fallback!.AbsoluteUri,
                StringComparison.OrdinalIgnoreCase)))
            selected.Add(fallback!);
        selected.AddRange(discovered.Where(x => x.Port != 443).Take(2));
        return selected;
    }
}
