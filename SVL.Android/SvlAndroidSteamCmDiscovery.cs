using System.Text.Json;
using SteamKit2.Discovery;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>获取 Steam 官方 CM 节点，不能根据远程内容访问任意主机。</summary>
internal static class SvlAndroidSteamCmDiscovery
{
    internal sealed record Result(IReadOnlyList<Uri> Candidates, bool DirectoryAvailable);
    private static Uri? _lastReachable;

    public static void RememberReachable(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (SteamCmEndpointSafety.TryGetWebSocketUri(endpoint.Authority, out var valid) && valid == endpoint)
            Volatile.Write(ref _lastReachable, valid);
    }

    public static async Task<Result> GetCandidatesAsync(HttpClient http, CancellationToken token)
    {
        var endpoints = new List<string?>();
        var available = false;
        try
        {
            // 小列表经常只返回非 443 端口，需获取足够的节点才能按端口选择。
            const string url = "https://api.steampowered.com/ISteamDirectory/GetCMListForConnect/v1/?cellid=0&cmtype=websockets&maxcount=100";
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > 512 * 1024)
                throw new InvalidDataException("Steam CM 节点目录过大。");
            await response.Content.LoadIntoBufferAsync(512 * 1024, token);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            if (json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("response", out var root) && root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("serverlist", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String &&
                        kind.GetString() == "websockets" &&
                        item.TryGetProperty("endpoint", out var endpoint) && endpoint.ValueKind == JsonValueKind.String)
                        endpoints.Add(endpoint.GetString());
                }
                available = true;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // 目录超时仍可尝试 SteamKit 自带的备用节点。
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or System.Net.WebException)
        {
            // 返回明确的目录状态，避免把目录错误误报为账号认证失败。
        }

        token.ThrowIfCancellationRequested();
        var candidates = SteamCmEndpointSafety.SelectCandidates(
            endpoints, SmartCMServerList.DefaultServerWebsocket).ToList();
        // 复用本次进程中网络检测成功的节点，避免检测成功后登录随机选到不通的节点。
        var previous = Volatile.Read(ref _lastReachable);
        if (previous is not null)
        {
            candidates.RemoveAll(uri => uri == previous);
            candidates.Insert(0, previous);
        }
        return new Result(candidates.Take(6).ToArray(), available);
    }
}
