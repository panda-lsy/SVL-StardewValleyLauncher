using Android.App;
using Android.OS;
using Android.Widget;
using SteamKit2;
using SVL.Android;
using System.Net.WebSockets;

namespace SvlAndroidSteamTransportProbe;

[Activity(Label = "SVL Steam Transport QA", MainLauncher = true, Exported = true)]
public class MainActivity : Activity
{
    protected override async void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        var label = new TextView(this) { TextSize = 16, Text = "Testing local WebSocket..." };
        SetContentView(label);
        if (Intent?.GetBooleanExtra("cdn_only", false) == true)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                var configuration = SvlAndroidSteamTransport.CreateConfiguration();
                var servers = await SteamMobileCdnDirectory.ResolveAsync(413150,
                    _ => Task.FromResult<IReadOnlyCollection<SteamKit2.CDN.Server>>([]),
                    (cell, token) => SteamMobileCdnDirectory.LoadWebAsync(configuration, cell, token),
                    message => Android.Util.Log.Info("SVL.TRANSPORTQA", message), limit.Token);
                using var http = configuration.HttpClientFactory(HttpClientPurpose.CDN);
                var connections = await Task.WhenAll(servers.Take(3).Select(async s =>
                {
                    try
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Head, $"https://{s.VHost}/");
                        using var response = await http.SendAsync(request, limit.Token);
                        return (int)response.StatusCode;
                    }
                    catch (Exception) { return 0; }
                }));
                label.Text = $"CDN: {servers.Length} HTTPS candidates, HEAD status {string.Join(",", connections)}";
            }
            catch (Exception ex) { label.Text = "CDN FAIL: " + ex.GetType().Name + " " + ex.Message; }
            Android.Util.Log.Info("SVL.TRANSPORTQA", label.Text);
            return;
        }
        var output = new List<string>();
        var implicitOk = await Test("implicit", async (socket, uri, token) =>
            await socket.ConnectAsync(uri, token));
        // 此项用于显示 Android 默认 HTTP 处理器的兼容性，结果不作为测试必须失败的条件。
        await Test("default-httpclient", async (socket, uri, token) =>
        {
            using var http = new HttpClient();
            await socket.ConnectAsync(uri, http, token);
        });
        var steamOk = await Test("svl-steam-config", async (socket, uri, token) =>
        {
            using var http = SvlAndroidSteamTransport.CreateConfiguration()
                .HttpClientFactory(HttpClientPurpose.CMWebSocket);
            await socket.ConnectAsync(uri, http, token);
        });
        output.Add("RESULT: " + (implicitOk && steamOk ? "PASS" : "FAIL"));
        Android.Util.Log.Info("SVL.TRANSPORTQA", output[^1]);
        label.Text = string.Join("\n", output);

        async Task<bool> Test(string name, Func<ClientWebSocket, Uri, CancellationToken, Task> connect)
        {
            using var socket = new ClientWebSocket();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            try
            {
                await connect(socket, new Uri("ws://127.0.0.1:18765/cmsocket/"), timeout.Token);
                output.Add(name + ": " + socket.State);
            }
            catch (Exception ex)
            {
                output.Add(name + ": " + ex.GetType().Name + " / " + ex.InnerException?.GetType().Name);
            }
            Android.Util.Log.Info("SVL.TRANSPORTQA", output[^1]);
            return socket.State == WebSocketState.Open;
        }
    }
}
