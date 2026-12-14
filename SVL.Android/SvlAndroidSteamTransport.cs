using System.Net.Http.Headers;
using SteamKit2;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>Steam CM WebSocket 与 Android 默认原生 HTTP 处理器分开配置。</summary>
internal static class SvlAndroidSteamTransport
{
    // Allow a continuously flowing 1 MiB chunk to finish on a slow connection. The CDN
    // handler still aborts after 20 seconds without body data.
    static SvlAndroidSteamTransport() => SteamKit2.CDN.Client.ResponseBodyTimeout = TimeSpan.FromMinutes(3);

    public static SteamConfiguration CreateConfiguration() => SteamConfiguration.Create(builder =>
        builder.WithProtocolTypes(ProtocolTypes.WebSocket).WithHttpClientFactory(CreateHttpClient));

    public static HttpClient CreateWebSocketClient() => CreateHttpClient(HttpClientPurpose.CMWebSocket);

    private static HttpClient CreateHttpClient(HttpClientPurpose purpose)
    {
        // SteamKit 3.5 将 HttpClient 传给 ClientWebSocket.ConnectAsync。
        // Android 默认原生 HTTP 处理器不能用于此 WebSocket 握手；显式使用 .NET Sockets 处理器。
        var client = purpose switch
        {
            HttpClientPurpose.CMWebSocket => new HttpClient(new SocketsHttpHandler()),
            HttpClientPurpose.CDN => new HttpClient(new SteamCdnDownloadHandler(new SocketsHttpHandler
            {
                MaxConnectionsPerServer = SteamDepotDownload.MaxConcurrentChunks,
                ConnectTimeout = TimeSpan.FromSeconds(8)
            })),
            _ => new HttpClient()
        };
        var version = typeof(SteamConfiguration).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("SteamKit", version));
        return client;
    }
}
