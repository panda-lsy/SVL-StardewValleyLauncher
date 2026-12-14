using System.Net;
using System.Net.WebSockets;
using Android.Content;
using Android.Net;
using SVL.Avalonia.Services;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>
/// Steam 登录前的 Android 诊断：遵循当前应用的默认网络和系统 VPN 路由，
/// 不擅自绑定物理网卡、绕过 VPN 或读取其他应用的认证信息。
/// </summary>
internal static class SvlAndroidSteamNetworkDiagnostics
{
    public static async Task<SteamMobileNetworkCheckResult> CheckAsync(
        CancellationToken cancellationToken)
    {
        var context = global::Android.App.Application.Context;
        var manager = context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;
        var network = manager?.ActiveNetwork;
        var caps = network is null ? null : manager?.GetNetworkCapabilities(network);
        var hasInternet = caps?.HasCapability(NetCapability.Internet) == true;
        var validated = caps?.HasCapability(NetCapability.Validated) == true;
        var usesVpn = caps?.HasTransport(TransportType.Vpn) == true;

        var route = !hasInternet
            ? "当前 SVL 应用没有可用的系统网络。"
            : usesVpn
                ? "当前应用默认网络为 VPN。"
                : "当前应用默认网络未检测到 VPN（可能未启用，或 SVL 被按应用分流排除）。";

        // Steam CM 的 WebSocket 节点由 SteamKit 选择，HTTPS 连通不代表 CM 可连。
        // 不携带 Steam 账号、Cookie、Guard 二维码或会话令牌。
        var hosts = new[]
        {
            (Name: "Steam 登录站点", Url: "https://login.steampowered.com/"),
            (Name: "Steam API 站点", Url: "https://api.steampowered.com/")
        };
        var results = new List<string>();
        var cdnCheck = ProbeCdnDirectoryAsync(cancellationToken);
        var success = 0;
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(9) };
        foreach (var endpoint in hosts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Head, endpoint.Url);
                using var response = await http.SendAsync(request,
                    HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                // 3xx/4xx 也是 DNS、TCP、TLS 成功的证据，绝非 Steam 账户认证成功。
                success++;
                results.Add(endpoint.Name + " HTTPS/TLS 可达（HTTP " +
                    (int)response.StatusCode + "）。");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                results.Add(endpoint.Name + " HTTPS 连接超时。");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Xamarin/Android 的 HTTPS handler 某些异常路径会直接抛出 WebException，
                // 而非 HttpRequestException；网络诊断必须继续输出剩余站点结果。
                results.Add(endpoint.Name + " 连接失败：" + Classify(ex) + "。");
            }
        }

        var cmCheck = await ProbeSteamCmWebSocketAsync(http, cancellationToken);
        results.Add(cmCheck.Message);
        results.Add(await cdnCheck);

        var verdict = cmCheck.Reachable
            ? "Steam CM WebSocket 握手已通过；这不是 Steam Guard 授权，下一步请扫码登录。"
            : "Steam CM 仍不可确认；如果开启 VPN，请确认 SVL 在应用代理名单中并尝试切换节点。";

        return new SteamMobileNetworkCheckResult(
            hasInternet, usesVpn, success == hosts.Length,
            route + (validated ? " Android 已验证互联网连接。" : " Android 未确认网络已通过互联网验证。") +
            "\n" + string.Join("\n", results) + "\n" + verdict);
    }

    private static async Task<string> ProbeCdnDirectoryAsync(CancellationToken token)
    {
        try
        {
            var servers = await SteamMobileCdnDirectory.ResolveWebOnlyAsync(
                SvlAndroidSteamTransport.CreateConfiguration(), token);
            return $"Steam 下载目录：找到 {servers.Length} 个 HTTPS 候选节点（未测试游戏授权或下载速度）。";
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            return "Steam 下载目录：" + (ex is IOException ? ex.Message : Classify(ex));
        }
    }

    /// <summary>
    /// 只从 Steam 公共 CM 目录获取节点并进行匿名 WSS 握手，不发送登录/会话消息。
    /// 验证 host 必须属于 steamserver.net，并使用目录公布的端口；防止访问任意目标。
    /// WebSocket 握手成功只是传输可达；不证明 SteamKit 已完成协议握手或账号登录。
    /// </summary>
    private static async Task<(bool Reachable, string Message)> ProbeSteamCmWebSocketAsync(
        HttpClient http, CancellationToken token)
    {
        var directory = await SvlAndroidSteamCmDiscovery.GetCandidatesAsync(http, token);
        var checks = await Task.WhenAll(directory.Candidates.Select(uri => ProbeOneAsync(uri, token)));
        var success = checks.FirstOrDefault(result => result.Reachable);
        if (success.Uri is not null)
            SvlAndroidSteamCmDiscovery.RememberReachable(success.Uri);

        var ports = checks.GroupBy(result => result.Uri.Port)
            .Select(group => group.Key + " 端口：" + group.Count(x => x.Reachable) +
                "/" + group.Count() + " 可达" +
                (group.All(x => !x.Reachable) ? "（" + group.First().Reason + "）" : ""));
        var directoryText = directory.DirectoryAvailable ? "" : "节点目录不可用，已尝试 SteamKit 备用节点。\n";
        return (success.Uri is not null,
            directoryText + "Steam CM WebSocket：" + string.Join("；", ports) + "。" +
            (success.Uri is not null ? "将优先用可达节点登录。" : "请检查应用代理和端口限制。"));
    }

    private static async Task<(System.Uri Uri, bool Reachable, string Reason)> ProbeOneAsync(
        System.Uri uri, CancellationToken token)
    {
        try
        {
            using var socket = new ClientWebSocket();
            // 与真实 SteamKit 会话使用完全相同的 WebSocket HTTP 处理器。
            using var http = SvlAndroidSteamTransport.CreateWebSocketClient();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(6));
            await socket.ConnectAsync(uri, http, limit.Token);
            return (uri, socket.State == WebSocketState.Open, "握手未完成");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return (uri, false, "连接超时");
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException or System.Net.Sockets.SocketException)
        {
            return (uri, false, Classify(ex));
        }
    }

    private static string Classify(Exception ex)
    {
        // 不包含异常的完整 URL、代理或设备内部地址，避免调试诊断泄漏敏感环境信息。
        for (var cursor = ex; cursor is not null; cursor = cursor.InnerException)
        {
            if (cursor is WebException web)
                return web.Status switch
                {
                    WebExceptionStatus.NameResolutionFailure => "DNS 解析失败",
                    WebExceptionStatus.ConnectFailure or WebExceptionStatus.ProxyNameResolutionFailure =>
                        "连接失败或代理无法访问",
                    WebExceptionStatus.Timeout => "连接超时",
                    WebExceptionStatus.TrustFailure or WebExceptionStatus.SecureChannelFailure =>
                        "TLS/证书校验失败",
                    _ => "HTTPS 网络错误"
                };
            if (cursor is System.Security.Authentication.AuthenticationException)
                return "TLS/证书校验失败";
            if (cursor is System.Net.Sockets.SocketException socket)
            {
                return socket.SocketErrorCode switch
                {
                    System.Net.Sockets.SocketError.HostNotFound
                        or System.Net.Sockets.SocketError.TryAgain => "DNS 解析失败",
                    System.Net.Sockets.SocketError.ConnectionRefused => "连接被拒绝",
                    System.Net.Sockets.SocketError.TimedOut => "连接超时",
                    System.Net.Sockets.SocketError.NetworkUnreachable
                        or System.Net.Sockets.SocketError.HostUnreachable => "网络不可达",
                    _ => "网络套接字错误"
                };
            }
        }
        return "连接或 WebSocket 握手失败";
    }
}
