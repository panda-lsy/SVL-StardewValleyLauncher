using System.Reflection;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.CDN;
using SteamKit2.Discovery;
using SVL.Android;
using SVL.Core.Platform.Services;

if (args is ["--cdn-directory-smoke"])
{
    // Reproduce the empty regional response without logging in or downloading game data.
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var config = SvlAndroidSteamTransport.CreateConfiguration();
    var servers = await SteamMobileCdnDirectory.ResolveAsync(413150,
        _ => Task.FromResult<IReadOnlyCollection<Server>>([]),
        (cell, token) => SteamMobileCdnDirectory.LoadWebAsync(config, cell, token), Console.WriteLine, timeout.Token);
    Console.WriteLine($"Official directory: {servers.Length} unique eligible HTTPS endpoints.");
    return;
}

if (args.Length == 1 && args[0] == "--service-qr-recovery-smoke")
{
    // 调用生产登录服务；只创建未批准二维码，模拟网络断连，不输出挑战或令牌。
    using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(75));
    await using var service = new SvlSteamKitMobileDepotClient();
    var displayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var callbacks = 0;
    var login = service.LoginWithQrAsync(url =>
    {
        if (!string.IsNullOrEmpty(url)) { Interlocked.Increment(ref callbacks); displayed.TrySetResult(); }
    }, message =>
    {
        if (message.StartsWith("Steam 连接已恢复", StringComparison.Ordinal)) recovered.TrySetResult();
    }, cancellation.Token);
    try
    {
        var first = await Task.WhenAny(displayed.Task, login).WaitAsync(TimeSpan.FromSeconds(35), cancellation.Token);
        if (first == login) { await login; throw new InvalidOperationException("Unexpected login result."); }
        var field = typeof(SvlSteamKitMobileDepotClient).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Missing client field.");
        var client = (SteamClient?)field.GetValue(service) ?? throw new InvalidOperationException("Missing client.");
        var disconnect = typeof(SteamClient).BaseType?.GetMethod("Disconnect", BindingFlags.Instance | BindingFlags.NonPublic,
            null, [typeof(bool)], null) ?? throw new InvalidOperationException("Missing disconnect method.");
        disconnect.Invoke(client, [false]);
        var outcome = await Task.WhenAny(recovered.Task, login).WaitAsync(TimeSpan.FromSeconds(35), cancellation.Token);
        if (outcome == login) { await login; throw new InvalidOperationException("Login stopped before recovery."); }
        if (!ReferenceEquals(client, field.GetValue(service))) throw new InvalidOperationException("Auth session client changed.");
        var stable = await Task.WhenAny(login, Task.Delay(TimeSpan.FromSeconds(8), cancellation.Token));
        if (stable == login) { await login; throw new InvalidOperationException("Login stopped after recovery."); }
        Console.WriteLine($"Production QR flow recovered the same Steam client and kept waiting; QR updates: {callbacks}; no approval performed.");
    }
    finally
    {
        cancellation.Cancel();
        try { await login; } catch (OperationCanceledException) { }
    }
    return;
}

if (args.Length == 1 && args[0] == "--qr-stability-smoke")
{
    // 在没有批准登录的情况下观察短期 QR 会话，不输出 challenge 或令牌。
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(9) };
    var discovery = await SvlAndroidSteamCmDiscovery.GetCandidatesAsync(http, timeout.Token);
    var client = new SteamClient(SvlAndroidSteamTransport.CreateConfiguration());
    var callbacks = new CallbackManager(client);
    var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var lost = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    callbacks.Subscribe<SteamClient.ConnectedCallback>(_ => connected.TrySetResult(true));
    callbacks.Subscribe<SteamClient.DisconnectedCallback>(_ => lost.TrySetResult(true));
    var pump = Task.Run(() => { while (!timeout.IsCancellationRequested) callbacks.RunWaitCallbacks(TimeSpan.FromMilliseconds(200)); });
    try
    {
        client.Connect(ServerRecord.CreateWebSocketServer(discovery.Candidates[0].Authority));
        var first = await Task.WhenAny(connected.Task, lost.Task).WaitAsync(TimeSpan.FromSeconds(10), timeout.Token);
        if (first != connected.Task) throw new IOException("CM disconnected before QR.");
        var qr = await client.Authentication.BeginAuthSessionViaQRAsync(new AuthSessionDetails
        {
            DeviceFriendlyName = "SVL QR stability test",
            IsPersistentSession = false
        }).WaitAsync(TimeSpan.FromSeconds(12), timeout.Token);
        Console.WriteLine("QR challenge created; observing connection for 25 seconds (redacted).");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var polling = qr.PollingWaitForResultAsync(timeout.Token);
        var observation = Task.Delay(TimeSpan.FromSeconds(25), timeout.Token);
        var outcome = await Task.WhenAny(polling, lost.Task, observation);
        if (outcome == lost.Task)
            Console.WriteLine($"CM disconnected after {watch.Elapsed.TotalSeconds:F1} s while waiting for approval.");
        else if (outcome == polling)
        {
            try { await polling; Console.WriteLine("Unexpected approval."); }
            catch (Exception ex) { Console.WriteLine("Polling stopped: " + ex.GetType().Name); }
        }
        else Console.WriteLine("CM stayed connected for 25 s; no approval performed.");
    }
    finally
    {
        client.Disconnect();
        timeout.Cancel();
        try { await pump; } catch (OperationCanceledException) { }
    }
    return;
}

if (args.Length == 1 && args[0] == "--qr-reconnect-smoke")
{
    // 仅检验未批准的 Steam QR 会话能否跨 CM 重连继续轮询，不输出挑战和令牌。
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(9) };
    var discovery = await SvlAndroidSteamCmDiscovery.GetCandidatesAsync(http, timeout.Token);
    var client = new SteamClient(SvlAndroidSteamTransport.CreateConfiguration());
    var callbacks = new CallbackManager(client);
    var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var disconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    callbacks.Subscribe<SteamClient.ConnectedCallback>(_ => connected.TrySetResult(true));
    callbacks.Subscribe<SteamClient.DisconnectedCallback>(_ => disconnected.TrySetResult(true));
    var pump = Task.Run(() =>
    {
        while (!timeout.IsCancellationRequested)
            callbacks.RunWaitCallbacks(TimeSpan.FromMilliseconds(200));
    });
    try
    {
        var candidates = discovery.Candidates;
        var endpoint = await SteamCmConnectionStrategy.ConnectAsync(candidates, async (uri, token) =>
        {
            connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
            disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Connect(ServerRecord.CreateWebSocketServer(uri.Authority));
            var first = await Task.WhenAny(connected.Task, disconnected.Task).WaitAsync(TimeSpan.FromSeconds(12), token);
            if (first != connected.Task) throw new IOException("CM disconnected");
            return uri;
        }, null, timeout.Token);
        var qr = await client.Authentication.BeginAuthSessionViaQRAsync(new AuthSessionDetails
        {
            DeviceFriendlyName = "SVL reconnect test",
            IsPersistentSession = false
        }).WaitAsync(TimeSpan.FromSeconds(20), timeout.Token);
        if (await qr.PollAuthSessionStatusAsync().WaitAsync(TimeSpan.FromSeconds(10), timeout.Token) is not null)
            throw new InvalidOperationException("Unexpected approval during anonymous probe.");
        Console.WriteLine("QR session waiting; simulating CM disconnect (challenge redacted).");
        client.Disconnect();
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(10), timeout.Token);
        connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Connect(ServerRecord.CreateWebSocketServer(endpoint.Authority));
        var reconnect = await Task.WhenAny(connected.Task, disconnected.Task).WaitAsync(TimeSpan.FromSeconds(12), timeout.Token);
        if (reconnect != connected.Task) throw new IOException("CM disconnected during reconnect");
        if (await qr.PollAuthSessionStatusAsync().WaitAsync(TimeSpan.FromSeconds(12), timeout.Token) is not null)
            throw new InvalidOperationException("Unexpected approval during anonymous probe.");
        Console.WriteLine("Original QR session still polls after CM reconnect; no account authentication performed.");
    }
    finally
    {
        client.Disconnect();
        timeout.Cancel();
        try { await pump; } catch (OperationCanceledException) { }
    }
    return;
}

if (args.Length == 1 && args[0] == "--candidate-qr-smoke")
{
    // 只验证候选节点与二维码挑战，不输出挑战、不输入账号、不批准登录。
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(9) };
    var discovery = await SvlAndroidSteamCmDiscovery.GetCandidatesAsync(http, timeout.Token);
    if (discovery.Candidates.Count == 0) throw new IOException("No official CM candidate.");
    var candidates = discovery.Candidates.Prepend(discovery.Candidates[0]).ToArray();
    var calls = 0;
    var port = await SteamCmConnectionStrategy.ConnectAsync(candidates, async (endpoint, token) =>
    {
        if (Interlocked.Increment(ref calls) == 1)
            throw new IOException("Synthetic first-candidate failure");
        using var pumpCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var client = new SteamClient(SvlAndroidSteamTransport.CreateConfiguration());
        var callbacks = new CallbackManager(client);
        var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        callbacks.Subscribe<SteamClient.ConnectedCallback>(_ => connected.TrySetResult(true));
        callbacks.Subscribe<SteamClient.DisconnectedCallback>(_ =>
            connected.TrySetException(new IOException("CM disconnected")));
        var pump = Task.Run(() =>
        {
            while (!pumpCancellation.IsCancellationRequested)
                callbacks.RunWaitCallbacks(TimeSpan.FromMilliseconds(200));
        });
        try
        {
            client.Connect(ServerRecord.CreateWebSocketServer(endpoint.Authority));
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(12), token);
            var qr = await client.Authentication.BeginAuthSessionViaQRAsync(new AuthSessionDetails
            {
                DeviceFriendlyName = "SVL Steam QR SDK test",
                IsPersistentSession = false
            }).WaitAsync(TimeSpan.FromSeconds(20), token);
            if (string.IsNullOrEmpty(qr.ChallengeURL)) throw new InvalidDataException("Empty challenge.");
            return endpoint.Port;
        }
        finally
        {
            client.Disconnect();
            pumpCancellation.Cancel();
            try { await pump; } catch (OperationCanceledException) { }
        }
    }, (index, count, endpoint) => Console.WriteLine($"CM attempt {index}/{count}, port {endpoint.Port}"), timeout.Token);
    Console.WriteLine($"Retry succeeded on port {port}; QR challenge received (redacted), no authentication performed.");
    return;
}

if (args.Length == 1 && args[0] == "--qr-challenge-smoke")
{
    // 只向官方 Steam 服务申请挑战，绝不记录 challenge URL、不传密码、
    // 不批准登录、不保存 token，也不尝试 Depot 内容下载。
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    var client = new SteamClient(SteamConfiguration.Create(
        b => b.WithProtocolTypes(ProtocolTypes.WebSocket)));
    var callbacks = new CallbackManager(client);
    var connection = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    callbacks.Subscribe<SteamClient.ConnectedCallback>(_ => connection.TrySetResult(true));
    callbacks.Subscribe<SteamClient.DisconnectedCallback>(_ =>
        connection.TrySetException(new IOException("CM disconnected")));
    var pump = Task.Run(() =>
    {
        while (!timeout.IsCancellationRequested)
            callbacks.RunWaitCallbacks(TimeSpan.FromMilliseconds(200));
    });
    try
    {
        client.Connect();
        await connection.Task.WaitAsync(TimeSpan.FromSeconds(20), timeout.Token);
        var qr = await client.Authentication.BeginAuthSessionViaQRAsync(
            new AuthSessionDetails
            {
                DeviceFriendlyName = "SVL Steam QR SDK test",
                IsPersistentSession = false
            }).WaitAsync(TimeSpan.FromSeconds(20), timeout.Token);
        var url = qr.ChallengeURL;
        if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("Steam QR challenge 非合法的 HTTPS URI。");
        Console.WriteLine("Steam Guard QR challenge received (URI redacted, no authentication performed)");
    }
    finally
    {
        client.Disconnect();
        timeout.Cancel();
        try { await pump; } catch (OperationCanceledException) { }
    }
    return;
}

if (args.Length == 1 && args[0] == "--connection-smoke")
{
    // 不使用任何 Steam 账号、密码、令牌；仅验证 CM 服务器握手与回调机制。
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
    var client = new SteamClient();
    var callbacks = new CallbackManager(client);
    var outcome = "Steam CM connection timeout";
    callbacks.Subscribe<SteamClient.ConnectedCallback>(_ => outcome = "Steam CM connected (unauthenticated)");
    callbacks.Subscribe<SteamClient.DisconnectedCallback>(_ =>
    {
        if (!outcome.StartsWith("Steam CM connected", StringComparison.Ordinal))
            outcome = "Steam CM disconnected before handshake";
    });
    client.Connect();
    while (!timeout.IsCancellationRequested && outcome == "Steam CM connection timeout")
        callbacks.RunWaitCallbacks(TimeSpan.FromMilliseconds(300));
    Console.WriteLine(outcome);
    client.Disconnect();
    return;
}
var types = new[] {
 typeof(SteamApps),typeof(SteamApps.PICSProductInfoCallback),typeof(SteamApps.PICSProductInfoCallback.PICSProductInfo),
 typeof(SteamApps.PICSRequest), typeof(SteamKit2.KeyValue), typeof(SteamKit2.AsyncJobMultiple<SteamApps.PICSProductInfoCallback>), typeof(SteamKit2.AsyncJobMultiple<SteamApps.PICSProductInfoCallback>.ResultSet),
 typeof(SteamApps.DepotKeyCallback),typeof(SteamContent),typeof(SteamContent.CDNAuthToken),
 typeof(SteamClient),typeof(QrAuthSession),typeof(AuthSessionDetails),
 typeof(Client),typeof(Server),typeof(DepotManifest),typeof(DepotManifest.FileData),typeof(DepotManifest.ChunkData)
};
foreach(var t in types) {
 Console.WriteLine("\n### "+t.FullName);
 foreach(var p in t.GetProperties(BindingFlags.Instance|BindingFlags.Public|BindingFlags.Static).Take(38))
   Console.WriteLine("PROPERTY "+p.PropertyType.Name+" "+p.Name);
 foreach(var f in t.GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.Static).Take(24))
   Console.WriteLine("FIELD "+f.FieldType.Name+" "+f.Name);
 foreach(var m in t.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.Static|BindingFlags.DeclaredOnly).Where(m=>!m.IsSpecialName && (m.Name.Contains("Depot")||m.Name.Contains("PICS")||m.Name.Contains("Manifest")||m.Name.Contains("Auth")||m.Name.Contains("QR")||m.Name.Contains("Connect")||m.Name.Contains("Log")||m.Name.Contains("Polling")||m.Name.Contains("RunWait")||m.Name.Contains("GetServers")||m.Name.Contains("Chunk")||m.Name.Contains("Dispose"))).Take(50))
   Console.WriteLine("METHOD "+m);
}
