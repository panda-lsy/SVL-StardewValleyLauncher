using System.Security.Cryptography;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.CDN;
using SteamKit2.Discovery;
using SVL.Avalonia.Services;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>
/// SVL 自有 Android Steam 内容客户端下载器。使用 SteamKit2 的公开协议 API，不使用
/// SteamCMD、DepotDownloader GPL 实现，也不绕过 Steam 的账号/Depot 授权。
/// 仅持久化 Steam 已批准的刷新令牌和账号标识，密码、验证码及二维码保持临时使用。
/// 由 Steam 服务器提供的 DepotKey、ManifestRequestCode 和 CDN 校验负责授权下载。
/// </summary>
internal sealed class SvlSteamKitMobileDepotClient : ISteamMobileDepotBridge
{
    private const uint StardewAppId = 413150;
    private const uint WindowsDepotId = 413151;
    private SteamClient? _client;
    private SteamUser? _user;
    private SteamApps? _apps;
    private SteamContent? _content;
    private CancellationTokenSource? _pumpCancellation;
    private Task? _pump;
    private TaskCompletionSource<bool>? _connected;
    private TaskCompletionSource<bool>? _connectionLost;
    private TaskCompletionSource<ulong>? _loggedIn;
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly object _sessionGate = new();
    private CancellationTokenSource _sessionLifetime = new();
    private SteamMobileRefreshSession? _rememberedSession;
    private bool _ignoreSavedSession;
    private bool _disposed;
    private bool _isLoggedIn;

    public bool IsLoggedIn
    {
        get { lock (_sessionGate) return _isLoggedIn && _client is { IsConnected: true, SteamID: not null }; }
    }

    private CancellationTokenSource LinkSessionLifetime(CancellationToken token)
    {
        lock (_sessionGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return CancellationTokenSource.CreateLinkedTokenSource(token, _sessionLifetime.Token);
        }
    }

    public async Task<bool> RestoreSessionAsync(CancellationToken token)
    {
        using var lifetime = LinkSessionLifetime(token);
        await _operations.WaitAsync(lifetime.Token);
        try { return await RestoreLockedSessionAsync(lifetime.Token); }
        finally { _operations.Release(); }
    }

    // Called with _operations held. Pausing a download leaves this record and the current session intact.
    private async Task<bool> RestoreLockedSessionAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (IsLoggedIn) return true;
        SteamMobileRefreshSession? remembered;
        lock (_sessionGate)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                remembered = _rememberedSession ??= _ignoreSavedSession ? null : AndroidSteamMobileSessionStore.Create().Read();
            }
            catch (Exception ex) when (IsStorageFailure(ex))
            {
                throw new IOException("暂时读不到本机 Steam 会话，请重试。");
            }
        }
        if (remembered is null) return false;

        try
        {
            var client = await ConnectForSavedSessionAsync(token);
            var (connectedClient, steamId) = await CompleteLoginAsync(client, remembered.AccountName,
                remembered.RefreshToken, null, token);
            lock (_sessionGate)
            {
                token.ThrowIfCancellationRequested();
                if (steamId != remembered.SteamId)
                {
                    ForgetSavedSession();
                    throw new IOException("Steam 返回的账号与本机会话不一致，请重新登录。");
                }
                ConfirmConnectedSession(connectedClient);
            }
            return true;
        }
        catch (SavedSteamLogOnException ex) when (SteamMobileRefreshSession.IsInvalidTokenResult(ex.Result))
        {
            Disconnect();
            lock (_sessionGate)
            {
                token.ThrowIfCancellationRequested();
                ForgetSavedSession();
            }
            return false;
        }
        catch
        {
            Disconnect();
            throw;
        }
    }

    private async Task<SteamClient> ConnectForSavedSessionAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(80));
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(9) };
            var directory = await SvlAndroidSteamCmDiscovery.GetCandidatesAsync(http, timeout.Token);
            return await SteamCmConnectionStrategy.ConnectAsync(directory.Candidates, CreateAndConnectCandidateAsync,
                null, timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("恢复 Steam 会话时连接超时，请检查网络后重试。");
        }
    }

    private void ForgetSavedSession()
    {
        _rememberedSession = null;
        _ignoreSavedSession = true;
        try { AndroidSteamMobileSessionStore.Create().Clear(); }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            throw new IOException("清除本机 Steam 会话失败，请重试。");
        }
    }

    private static bool IsStorageFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or CryptographicException or global::Java.Lang.Exception;

    public Task<SteamMobileNetworkCheckResult> CheckNetworkAsync(CancellationToken cancellationToken) =>
        SvlAndroidSteamNetworkDiagnostics.CheckAsync(cancellationToken);

    public bool TryOpenSteamApp()
    {
        try
        {
            var context = global::Android.App.Application.Context;
            using var intent = context.PackageManager?.GetLaunchIntentForPackage(
                "com.valvesoftware.android.steam.community");
            if (intent is null) return false;
            intent.AddFlags(global::Android.Content.ActivityFlags.NewTask);
            context.StartActivity(intent);
            return true;
        }
        catch (Exception ex) when (ex is global::Android.Content.ActivityNotFoundException or
            System.Security.SecurityException or global::Java.Lang.SecurityException or global::Android.OS.RemoteException)
        {
            return false;
        }
    }

    public async Task<string> LoginWithQrAsync(
        Action<string> challengeUrlChanged,
        Action<string> statusChanged,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(challengeUrlChanged);
        ArgumentNullException.ThrowIfNull(statusChanged);
        using var lifetime = LinkSessionLifetime(cancellationToken);
        cancellationToken = lifetime.Token;
        await _operations.WaitAsync(cancellationToken);
        try
        {
            Disconnect();
            statusChanged("正在获取 Steam 官方节点…");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(9) };
            var directory = await SvlAndroidSteamCmDiscovery.GetCandidatesAsync(http, cancellationToken);
            // 只在二维码展示前重试。二维码一旦展示，不自动更换会话或冒用用户批准。
            using var connecting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connecting.CancelAfter(TimeSpan.FromSeconds(80));
            QrAuthSession qrSession;
            try
            {
                qrSession = await SteamCmConnectionStrategy.ConnectAsync(
                    directory.Candidates, (endpoint, token) =>
                        ConnectCandidateAndCreateQrAsync(endpoint, statusChanged, token),
                    (index, count, endpoint) => statusChanged(
                        $"正在连接 Steam 节点 {index}/{count}（端口 {endpoint.Port}）…"),
                    connecting.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("连接 Steam 节点或申请二维码超时，请检查网络后重试。");
            }
            var sessionClient = _client ?? throw new IOException("Steam 会话已断开。");
            statusChanged("请使用 Steam 手机 App 扫描二维码并确认登录。");
            qrSession.ChallengeURLChanged = () =>
            {
                global::Android.Util.Log.Info("SVL.SteamAuth",
                    "Steam Guard QR challenge 已更新；URL 未写入日志。");
                challengeUrlChanged(qrSession.ChallengeURL);
            };
            global::Android.Util.Log.Info("SVL.SteamAuth",
                "Steam Guard QR challenge 已创建；等待用户在官方 Steam App 批准。");
            challengeUrlChanged(qrSession.ChallengeURL);

            using var polling = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            polling.CancelAfter(TimeSpan.FromMinutes(4));
            AuthPollResult approved;
            try
            {
                approved = await AwaitApprovalAsync(sessionClient, qrSession, null,
                    "请继续扫描当前二维码。", statusChanged, polling.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Steam 二维码等待确认超时，请重新开始登录。");
            }
            await CompleteApprovedLoginAsync(sessionClient, approved, statusChanged, cancellationToken);
            challengeUrlChanged(string.Empty);
            return approved.AccountName;
        }
        catch (SteamKit2.Authentication.AuthenticationException ex)
        {
            Disconnect();
            throw new IOException("Steam 扫码授权未完成（" + ex.Result + "），请重新开始登录。");
        }
        catch
        {
            Disconnect();
            throw;
        }
        finally { _operations.Release(); }
    }

    public async Task<string> LoginWithCredentialsAsync(string username, string password,
        bool preferGuardCode, Func<SteamMobileGuardPrompt, CancellationToken, Task<string>> requestGuardCode,
        Action<string> statusChanged, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrEmpty(password);
        ArgumentNullException.ThrowIfNull(requestGuardCode);
        ArgumentNullException.ThrowIfNull(statusChanged);
        using var lifetime = LinkSessionLifetime(cancellationToken);
        cancellationToken = lifetime.Token;
        await _operations.WaitAsync(cancellationToken);
        try
        {
            Disconnect();
            statusChanged("正在获取 Steam 官方节点…");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(9) };
            var directory = await SvlAndroidSteamCmDiscovery.GetCandidatesAsync(http, cancellationToken);
            using var connecting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connecting.CancelAfter(TimeSpan.FromSeconds(80));
            SteamClient client;
            try
            {
                // 密码提交前可切换节点；提交后不自动重复发送账号密码。
                client = await SteamCmConnectionStrategy.ConnectAsync(directory.Candidates,
                    CreateAndConnectCandidateAsync,
                    (index, count, endpoint) => statusChanged(
                        $"正在连接 Steam 节点 {index}/{count}（端口 {endpoint.Port}）…"),
                    connecting.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("连接 Steam 节点超时，请检查网络后重试。");
            }

            var authenticator = new SvlSteamMobileAuthenticator(preferGuardCode, requestGuardCode, statusChanged);
            var details = new AuthSessionDetails
            {
                Username = username.Trim(),
                Password = password,
                DeviceFriendlyName = "SVL Android",
                IsPersistentSession = true,
                Authenticator = authenticator
            };
            CredentialsAuthSession session;
            try
            {
                statusChanged("正在向 Steam 提交登录请求…");
                session = await BeginAuthAsync(client,
                    () => client.Authentication.BeginAuthSessionViaCredentialsAsync(details), cancellationToken);
            }
            finally
            {
                // 仅释放本应用的引用，不写配置、日志、剪贴板或持久化令牌。
                details.Password = null;
                password = string.Empty;
            }

            using var polling = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            polling.CancelAfter(TimeSpan.FromMinutes(4));
            AuthPollResult approved;
            try
            {
                approved = await AwaitApprovalAsync(client, session, authenticator,
                    "请继续完成 Steam Guard 验证。", statusChanged, polling.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Steam Guard 确认超时，请重新开始登录。");
            }
            catch (InvalidOperationException ex) when (preferGuardCode &&
                ex.Message.StartsWith("AcceptDeviceConfirmation returned false", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Steam 当前只提供 App 确认，请选择“Steam App 确认”。");
            }
            await CompleteApprovedLoginAsync(client, approved, statusChanged, cancellationToken);
            return approved.AccountName;
        }
        catch (SteamKit2.Authentication.AuthenticationException ex)
        {
            Disconnect();
            throw new UnauthorizedAccessException("Steam 未批准账号登录（" + ex.Result +
                "），请检查账号、密码与 Steam Guard 设置。");
        }
        catch
        {
            Disconnect();
            throw;
        }
        finally
        {
            password = string.Empty;
            _operations.Release();
        }
    }

    private async Task<QrAuthSession> ConnectCandidateAndCreateQrAsync(
        Uri endpoint, Action<string> statusChanged, CancellationToken token)
    {
        var sessionClient = await CreateAndConnectCandidateAsync(endpoint, token);
        try
        {
            statusChanged($"Steam 节点已连接（端口 {endpoint.Port}），正在申请扫码会话…");
            return await BeginAuthAsync(sessionClient,
                () => sessionClient.Authentication.BeginAuthSessionViaQRAsync(new AuthSessionDetails
                {
                    DeviceFriendlyName = "SVL Android",
                    IsPersistentSession = false
                }), token);
        }
        catch
        {
            Disconnect();
            throw;
        }
    }

    private async Task<SteamClient> CreateAndConnectCandidateAsync(Uri endpoint, CancellationToken token)
    {
        Disconnect();
        SteamClient sessionClient;
        lock (_sessionGate)
        {
            token.ThrowIfCancellationRequested();
            sessionClient = new SteamClient(SvlAndroidSteamTransport.CreateConfiguration());
            _user = sessionClient.GetHandler<SteamUser>()
                ?? throw new InvalidOperationException("SteamKit 没有 SteamUser 处理器。");
            _apps = sessionClient.GetHandler<SteamApps>()
                ?? throw new InvalidOperationException("SteamKit 没有 SteamApps 处理器。");
            _content = sessionClient.GetHandler<SteamContent>()
                ?? throw new InvalidOperationException("SteamKit 没有 SteamContent 处理器。");
            _client = sessionClient;
            _pumpCancellation = new CancellationTokenSource();
            _pump = StartCallbackPump(sessionClient, _pumpCancellation.Token);
        }

        try
        {
            await ConnectExistingAsync(sessionClient, endpoint, token);
            return sessionClient;
        }
        catch
        {
            Disconnect();
            throw;
        }
    }

    private Task StartCallbackPump(SteamClient client, CancellationToken token)
    {
        var callbacks = new CallbackManager(client);
        callbacks.Subscribe<SteamClient.ConnectedCallback>(_ =>
        {
            lock (_sessionGate)
            {
                if (ReferenceEquals(_client, client) && client.IsConnected) _connected?.TrySetResult(true);
            }
        });
        callbacks.Subscribe<SteamClient.DisconnectedCallback>(callback =>
        {
            lock (_sessionGate)
            {
                if (!ReferenceEquals(_client, client) || callback.UserInitiated || client.IsConnected) return;
                _isLoggedIn = false;
                _connected?.TrySetException(new IOException("Steam 网络连接已断开。"));
                _connectionLost?.TrySetResult(true);
            }
        });
        callbacks.Subscribe<SteamUser.LoggedOnCallback>(callback =>
        {
            lock (_sessionGate)
            {
                if (!ReferenceEquals(_client, client) || _loggedIn is not { } pending) return;
                if (callback.Result != EResult.OK)
                    pending.TrySetException(new SavedSteamLogOnException(callback.Result));
                else if (client.SteamID is { } steamId)
                    pending.TrySetResult(steamId.ConvertToUInt64());
                else
                    pending.TrySetException(new IOException("Steam 登录会话尚未建立。"));
            }
        });
        callbacks.Subscribe<SteamUser.LoggedOffCallback>(_ =>
        {
            lock (_sessionGate)
            {
                if (!ReferenceEquals(_client, client)) return;
                _isLoggedIn = false;
                _connectionLost?.TrySetResult(true);
            }
        });
        return Task.Run(() =>
        {
            while (!token.IsCancellationRequested)
            {
                try { callbacks.RunWaitCallbacks(TimeSpan.FromMilliseconds(250)); }
                catch (Exception)
                {
                    lock (_sessionGate)
                    {
                        if (!ReferenceEquals(_client, client) || token.IsCancellationRequested) return;
                        _isLoggedIn = false;
                        _connected?.TrySetException(new IOException("Steam 回调连接失败。"));
                        _loggedIn?.TrySetException(new IOException("Steam 回调连接失败。"));
                        _connectionLost?.TrySetResult(true);
                    }
                    return;
                }
            }
        }, token);
    }

    private async Task ConnectExistingAsync(SteamClient sessionClient, Uri endpoint, CancellationToken token)
    {
        var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sessionGate)
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_client, sessionClient)) throw new IOException("Steam 会话已关闭。");
            _connected = connected;
            _connectionLost = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        var record = ServerRecord.CreateWebSocketServer(endpoint.Authority);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        var attemptToken = attempt.Token;
        var connectTask = Task.Run(() =>
        {
            attemptToken.ThrowIfCancellationRequested();
            sessionClient.Connect(record);
            if (attemptToken.IsCancellationRequested) sessionClient.Disconnect();
        }, attemptToken);
        _ = connectTask.ContinueWith(static task => { _ = task.Exception; },
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted |
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            await connectTask.WaitAsync(TimeSpan.FromSeconds(12), token);
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(12), token);
            SvlAndroidSteamCmDiscovery.RememberReachable(endpoint);
        }
        catch
        {
            attempt.Cancel();
            try { sessionClient.Disconnect(); } catch { }
            throw;
        }
    }

    private async Task<T> BeginAuthAsync<T>(SteamClient client, Func<Task<T>> begin, CancellationToken token)
    {
        try
        {
            var lost = GetConnectionLostTask(client);
            var pending = begin();
            _ = pending.ContinueWith(static task => { _ = task.Exception; },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted |
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            var first = await Task.WhenAny(pending, lost).WaitAsync(TimeSpan.FromSeconds(25), token);
            if (pending.IsCompletedSuccessfully) return await pending;
            if (first == lost) throw new IOException("Steam 在创建授权会话前断开连接。");
            return await pending;
        }
        catch (Exception ex) when (!client.IsConnected &&
            ex is InvalidOperationException or AsyncJobFailedException)
        {
            throw new IOException("Steam 在创建授权会话前断开连接。", ex);
        }
    }

    private Task GetConnectionLostTask(SteamClient client)
    {
        lock (_sessionGate)
            return ReferenceEquals(_client, client) && client.IsConnected && _connectionLost is { } lost
                ? lost.Task : Task.CompletedTask;
    }

    private async Task ReconnectAsync(SteamClient client, int attempt, string resumeMessage,
        Action<string> statusChanged, CancellationToken token)
    {
        statusChanged($"Steam 连接中断，正在恢复原授权会话（{attempt}/3）…");
        await Task.Delay(TimeSpan.FromMilliseconds(350 * attempt), token);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(9) };
        var directory = await SvlAndroidSteamCmDiscovery.GetCandidatesAsync(http, token);
        await SteamCmConnectionStrategy.ConnectAsync(directory.Candidates, async (endpoint, current) =>
        {
            await ConnectExistingAsync(client, endpoint, current);
            return true;
        }, null, token);
        statusChanged("Steam 连接已恢复。" + resumeMessage);
    }

    private async Task<AuthPollResult> AwaitApprovalAsync(SteamClient client, AuthSession session,
        SvlSteamMobileAuthenticator? authenticator, string resumeMessage, Action<string> statusChanged,
        CancellationToken token)
    {
        var reconnected = false;
        return await SteamAuthSessionRecovery.WaitForResultAsync(
            async current =>
            {
                authenticator?.SetAttemptToken(current);
                if (reconnected)
                {
                    // 断线前用户可能刚完成确认；先查询原会话，避免重复索要已使用的验证码。
                    var status = session.PollAuthSessionStatusAsync();
                    _ = status.ContinueWith(static task => { _ = task.Exception; },
                        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted |
                        TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    var existing = await status.WaitAsync(TimeSpan.FromSeconds(15), current);
                    if (existing is not null) return existing;
                }
                return await session.PollingWaitForResultAsync(current);
            },
            () => GetConnectionLostTask(client),
            () => ReferenceEquals(_client, client) && client.IsConnected,
            ex => ex is IOException or TimeoutException or AsyncJobFailedException or InvalidOperationException or OperationCanceledException,
            async (attempt, current) =>
            {
                await ReconnectAsync(client, attempt, resumeMessage, statusChanged, current);
                reconnected = true;
            },
            token);
    }

    private async Task CompleteApprovedLoginAsync(SteamClient client, AuthPollResult approved,
        Action<string> statusChanged, CancellationToken token)
    {
        var (connectedClient, steamId) = await CompleteLoginAsync(client, approved.AccountName,
            approved.RefreshToken, statusChanged, token);
        bool saved;
        lock (_sessionGate)
        {
            token.ThrowIfCancellationRequested();
            ConfirmConnectedSession(connectedClient);
            var session = new SteamMobileRefreshSession(approved.AccountName, approved.RefreshToken, steamId);
            _rememberedSession = session;
            try
            {
                AndroidSteamMobileSessionStore.Create().Write(session);
                _ignoreSavedSession = false;
                saved = true;
            }
            catch (Exception ex) when (IsStorageFailure(ex) || ex is InvalidDataException)
            {
                // Keep this login usable in memory. An older account's saved login must not be reused.
                _ignoreSavedSession = true;
                try { AndroidSteamMobileSessionStore.Create().Clear(); }
                catch (Exception clearError) when (IsStorageFailure(clearError)) { }
                saved = false;
            }
        }
        statusChanged(saved ? "Steam 已登录，已加密保存本机登录状态。"
            : "Steam 已登录。设备未保存登录状态，重启后请重新登录。");
    }

    private void ConfirmConnectedSession(SteamClient client)
    {
        if (!ReferenceEquals(_client, client) || !client.IsConnected || client.SteamID is null)
            throw new IOException("Steam 已批准授权，但连接已断开，请重试。");
        _isLoggedIn = true;
    }

    private async Task<(SteamClient Client, ulong SteamId)> CompleteLoginAsync(SteamClient client,
        string accountName, string refreshToken, Action<string>? statusChanged, CancellationToken token)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (attempt != 0 || !client.IsConnected)
            {
                statusChanged?.Invoke("Steam 连接中断，正在恢复已批准的登录…");
                // After LogOn has been sent, replace the client so a late old reply cannot be
                // applied to the new request. The refresh token is already approved by Steam.
                client = await ConnectForSavedSessionAsync(token);
            }

            var loggedIn = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_sessionGate)
            {
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(_client, client)) throw new IOException("Steam 会话已关闭。");
                _loggedIn = loggedIn;
            }
            var lost = GetConnectionLostTask(client);
            if (!lost.IsCompleted)
            {
                var user = client.GetHandler<SteamUser>() ?? throw new IOException("Steam 会话已断开。");
                user.LogOn(new SteamUser.LogOnDetails
                {
                    Username = accountName,
                    AccessToken = refreshToken,
                    ShouldRememberPassword = true
                });
            }
            var first = await Task.WhenAny(loggedIn.Task, lost).WaitAsync(TimeSpan.FromSeconds(40), token);
            if (first == loggedIn.Task || loggedIn.Task.IsCompleted)
                return (client, await loggedIn.Task);
        }
        throw new IOException("Steam 连接多次中断，请检查网络后重试。");
    }

    private sealed class SavedSteamLogOnException(EResult result) : IOException("Steam 登录未获授权（" + result + "）。")
    {
        public EResult Result { get; } = result;
    }

    public async Task<IReadOnlyList<SteamMobileGameVersion>> GetWindowsGameVersionsAsync(CancellationToken token)
    {
        using var lifetime = LinkSessionLifetime(token);
        token = lifetime.Token;
        await _operations.WaitAsync(token);
        try
        {
            if (!await RestoreLockedSessionAsync(token)) throw new UnauthorizedAccessException("请先完成 Steam Guard 登录。");
            var (client, apps, _) = GetLoggedInSession();
            var entries = await GetWindowsDepotCatalogAsync(apps, token);
            EnsureCurrentSession(client);
            return entries.Select(entry => entry.Version).ToArray();
        }
        finally { _operations.Release(); }
    }

    public string GetWindowsGameInstallPath(SteamMobileGameVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return SteamMobileDepotInstallPaths.Resolve(AndroidSvlStorage.RootPath, version.ManifestId);
    }

    private static string GetStorageRoot()
    {
        if (!AndroidSvlStorage.HasAllFilesAccess())
            throw new UnauthorizedAccessException("请先授予 SVL「所有文件访问权限」，才能将游戏安装到 /storage/emulated/0/SVL。");
        AndroidSvlStorage.EnsureBaseDirectories();
        return AndroidSvlStorage.RootPath;
    }

    private (SteamClient Client, SteamApps Apps, SteamContent Content) GetLoggedInSession()
    {
        lock (_sessionGate)
        {
            if (_client is not { } client || _apps is not { } apps || _content is not { } content)
                throw new UnauthorizedAccessException("请先完成 Steam Guard 登录。");
            EnsureCurrentSession(client);
            return (client, apps, content);
        }
    }

    private void EnsureCurrentSession(SteamClient client)
    {
        lock (_sessionGate)
        {
            if (!ReferenceEquals(_client, client) || !IsLoggedIn)
                throw new IOException("当前 Steam 连接中断。可恢复本机会话后继续。");
        }
    }

    private static async Task<IReadOnlyList<SteamMobileDepotCatalog.Entry>> GetWindowsDepotCatalogAsync(
        SteamApps apps, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // 沿用登录会话的普通 PICS 请求，读取公开 AppInfo，不请求私有分支或分支密码。
        var productInfo = await apps.PICSGetProductInfo(new SteamApps.PICSRequest(StardewAppId), null, false)
            .ToTask().WaitAsync(TimeSpan.FromSeconds(45), token);
        if (!productInfo.Complete || productInfo.Results is null)
            throw new IOException("Steam PICS 未返回完整的应用元数据。");
        var product = productInfo.Results.SelectMany(x => x.Apps.Values)
            .Where(x => x.ID == StardewAppId).MaxBy(x => x.ChangeNumber)
            ?? throw new IOException("Steam 未返回《星露谷物语》的 AppInfo。");
        return SteamMobileDepotCatalog.Parse(product.KeyValues, WindowsDepotId);
    }

    public async Task<SteamMobileDepotDownloadResult> DownloadWindowsGameAsync(
        SteamMobileGameVersion version,
        Action<SteamMobileDownloadProgress> progressChanged,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(progressChanged);
        if (version.ManifestId == 0) throw new ArgumentOutOfRangeException(nameof(version));
        using var lifetime = LinkSessionLifetime(token);
        var cancellationToken = lifetime.Token;
        await _operations.WaitAsync(cancellationToken);
        try
        {
            using var recovery = new SteamDepotSessionRecovery(() => IsLoggedIn, RestoreLockedSessionAsync);
            DepotAuthorization authorization;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await recovery.EnsureAsync(cancellationToken);
                    authorization = await RequestDepotAuthorizationAsync(version,
                        message => progressChanged(new(0, 0, "") { RecoveryStatus = message }), cancellationToken);
                    break;
                }
                catch (Exception ex) when (attempt < 2 && !cancellationToken.IsCancellationRequested &&
                    ex is not SavedSteamLogOnException && (ex is TimeoutException or AsyncJobFailedException or
                        HttpRequestException or OperationCanceledException || ex is IOException && !IsLoggedIn))
                {
                    progressChanged(new(0, 0, "") { RecoveryStatus = $"正在重新请求 Steam 下载授权（{attempt + 1}/2）…" });
                    await CdnRetry.BackoffTransientAsync(attempt, cancellationToken);
                }
            }

            return await TransferDepotAsync(authorization, recovery, progressChanged, cancellationToken);
        }
        finally { _operations.Release(); }
    }

    private sealed record DepotAuthorization(SteamClient Client, ulong ManifestId, byte[] Key, ulong Code, Server[] Servers);

    private async Task<DepotAuthorization> RequestDepotAuthorizationAsync(SteamMobileGameVersion version,
        Action<string> status, CancellationToken cancellationToken)
    {
        var (client, apps, content) = GetLoggedInSession();
        // 即使传入过期或调用方自己构造的选项，也只下载当前账户 PICS 仍公布的 Manifest。
        var entries = await GetWindowsDepotCatalogAsync(apps, cancellationToken);
        EnsureCurrentSession(client);
        var entry = entries.FirstOrDefault(x => x.Version.ManifestId == version.ManifestId);
        if (entry is null)
            throw new IOException("Steam 当前未公布所选 Windows Depot Manifest，请刷新版本列表后重试。");

        var manifestId = entry.Version.ManifestId;
        var depotKey = await apps.GetDepotDecryptionKey(WindowsDepotId, StardewAppId)
            .ToTask().WaitAsync(TimeSpan.FromSeconds(40), cancellationToken);
        if (depotKey.Result != EResult.OK || depotKey.DepotID != WindowsDepotId ||
            depotKey.DepotKey is not { Length: 32 })
            throw new UnauthorizedAccessException(
                "Steam 未授权下载 Windows Depot 413151，可能未拥有游戏：" + depotKey.Result);
        var requestCode = await content.GetManifestRequestCode(
            WindowsDepotId, StardewAppId, manifestId, entry.Branch)
            .WaitAsync(TimeSpan.FromSeconds(40), cancellationToken);
        if (requestCode == 0)
            throw new UnauthorizedAccessException("Steam 未授权访问所选 Depot Manifest。");

        EnsureCurrentSession(client);
        var servers = await SteamMobileCdnDirectory.ResolveAsync(StardewAppId,
            _ => content.GetServersForSteamPipe(null, 100),
            (cell, token) => SteamMobileCdnDirectory.LoadWebAsync(client.Configuration, cell, token), status, cancellationToken);
        status($"已取得 {servers.Length} 个 Steam HTTPS 节点，正在读取文件清单…");
        return new(client, manifestId, depotKey.DepotKey, requestCode, servers);
    }

    private async Task<SteamMobileDepotDownloadResult> TransferDepotAsync(DepotAuthorization authorization,
        SteamDepotSessionRecovery recovery, Action<SteamMobileDownloadProgress> progressChanged,
        CancellationToken cancellationToken)
    {
        var (client, manifestId, key, requestCode, servers) = authorization;
        var privateFiles = GetStorageRoot();
        var destination = SteamMobileDepotInstallPaths.Resolve(privateFiles, manifestId);
        if (Directory.Exists(destination) && !SteamMobileDepotInstallPaths.HasGameLayout(destination))
            throw new IOException("Steam 安装目录已存在且游戏文件不完整，已保留原目录：" + destination);

        // SteamKit's CDN client owns an independent HTTP connection pool. A dropped CM
        // socket does not invalidate a signed CDN request. Sign-out cancels the lifetime.
        using var cdn = new Client(client);
        var routes = new SteamDepotRoutes(servers.Length);
        var retrying = 0;
        var tokenSlots = servers.Select(server => server.Host ?? string.Empty).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(host => host, _ => new CdnTokenSlot(), StringComparer.OrdinalIgnoreCase);

        async Task<CdnTokenSnapshot> GetCdnTokenAsync(string host, CdnTokenSlot slot, CancellationToken token)
        {
            if (Volatile.Read(ref slot.Cached) is { } cached && cached.Expires > DateTime.UtcNow)
                return cached;

            await slot.RefreshGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref slot.Cached) is { } current && current.Expires > DateTime.UtcNow)
                    return current;
                await recovery.EnsureAsync(token).ConfigureAwait(false);
                var (activeClient, _, content) = GetLoggedInSession();
                var pending = content.GetCDNAuthToken(StardewAppId, WindowsDepotId, host);
                _ = pending.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                await Task.WhenAny(pending, GetConnectionLostTask(activeClient))
                    .WaitAsync(TimeSpan.FromSeconds(20), token).ConfigureAwait(false);
                if (!pending.IsCompleted) throw new IOException("Steam 下载节点授权时连接中断。");
                var response = await pending.ConfigureAwait(false);
                var value = response.Result == EResult.OK ? response.Token : null;
                var expires = string.IsNullOrEmpty(value) ? DateTime.UtcNow.AddMinutes(5) : response.Expiration;
                var snapshot = new CdnTokenSnapshot(value, expires);
                Volatile.Write(ref slot.Cached, snapshot);
                return snapshot;
            }
            finally { slot.RefreshGate.Release(); }
        }

        async Task<T> FetchFromCdnAsync<T>(Func<Server, string?, Task<T>> fetch, string resource,
            CancellationToken token, SteamCdnTransferMeter? meter = null, long compressedBytes = 0)
        {
            int? pinned = null;
            var refreshedToken = false;
            Exception? lastError = null;
            const int maxAttempts = 7;
            for (var attempt = 0; attempt < maxAttempts; attempt++)
            {
                await CdnRetry.WaitForDispatchAsync(token).ConfigureAwait(false);
                var index = routes.Acquire(pinned);
                var failed = false;
                TimeSpan? elapsed = null;
                var server = servers[index];
                var host = server.Host ?? string.Empty;
                var slot = tokenSlots[host];
                CdnTokenSnapshot? usedToken = null;
                try
                {
                    usedToken = await GetCdnTokenAsync(host, slot, token).ConfigureAwait(false);
                    await CdnRetry.WaitForDispatchAsync(token).ConfigureAwait(false);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(12));
                    using var scope = SteamCdnDownloadHandler.TrackRequest(deadline.Token, meter);
                    var started = System.Diagnostics.Stopwatch.GetTimestamp();
                    var result = await fetch(server, usedToken.Value).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
                    return result;
                }
                catch (SteamKitWebRequestException ex) when (!token.IsCancellationRequested &&
                    ex.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                {
                    CdnRetry.ApplyRateLimit(ex.Headers?.RetryAfter, attempt);
                    lastError = ex;
                    pinned = index;
                    // A 429 holds the entire download on the same route. Do not rotate nodes to avoid it.
                    if (attempt >= 3)
                        throw new IOException($"Steam CDN 暂时限流（429），请至少等待 {Math.Ceiling(CdnRetry.RemainingCooldown.TotalSeconds)} 秒后继续。", ex);
                }
                catch (SteamKitWebRequestException ex) when (!token.IsCancellationRequested &&
                    ex.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                {
                    if (refreshedToken || usedToken is null || attempt + 1 == maxAttempts)
                        throw new UnauthorizedAccessException("Steam CDN 未授权当前会话读取游戏文件。", ex);
                    Interlocked.CompareExchange(ref slot.Cached, null, usedToken);
                    refreshedToken = true;
                    pinned = index;
                    lastError = ex;
                }
                catch (Exception ex) when (!token.IsCancellationRequested && IsCdnTransientFailure(ex))
                {
                    lastError = ex;
                    failed = true;
                    pinned = null;
                    refreshedToken = false;
                }
                finally { routes.Release(index, failed, elapsed, compressedBytes); }
                if (failed && attempt + 1 < maxAttempts)
                {
                    Interlocked.Increment(ref retrying);
                    try { await CdnRetry.BackoffTransientAsync(attempt, token).ConfigureAwait(false); }
                    finally { Interlocked.Decrement(ref retrying); }
                }
            }
            token.ThrowIfCancellationRequested();
            throw new IOException($"Steam CDN {resource}下载失败，已保留已校验的数据。", lastError);
        }

        var manifest = await FetchFromCdnAsync((server, cdnToken) => cdn.DownloadManifestAsync(
            WindowsDepotId, manifestId, requestCode, server, key, cdnAuthToken: cdnToken),
            "Manifest", cancellationToken);
        if (manifest.DepotID != WindowsDepotId || manifest.ManifestGID != manifestId ||
            manifest.FilenamesEncrypted)
            throw new InvalidDataException("Steam Manifest 的 Depot ID、Manifest ID 或解密状态不正确。");

        // 校验完整 Manifest 后，才写入用户私有暂存目录。
        var files = (manifest.Files ??
            throw new InvalidDataException("Steam Manifest 缺少文件列表。"))
            .Where(x => (x.Flags & EDepotFileFlag.Directory) == 0)
            .ToArray();
        if (files.Length is 0 or > SteamDepotFileSafety.MaxFiles ||
            manifest.TotalUncompressedSize > SteamDepotFileSafety.MaxTotalBytes)
            throw new InvalidDataException("Steam Depot 文件数/大小超出 SVL 安全上限。");
        var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;
        foreach (var file in files)
        {
            if (!string.IsNullOrEmpty(file.LinkTarget))
                throw new InvalidDataException("Steam Depot 不允许创建符号链接。");
            var relative = SteamDepotFileSafety.NormalizeRelativeFile(file.FileName);
            if (!distinct.Add(relative))
                throw new InvalidDataException("Steam Depot 文件路径存在大小写重复：" + relative);
            totalBytes = checked(totalBytes + (long)file.TotalSize);
            if (totalBytes > SteamDepotFileSafety.MaxTotalBytes)
                throw new InvalidDataException("Steam Depot 大小超过安全上限。");
            // Steam CDN 的分块元数据同样属于不可信输入。下载前保证文件完整覆盖，
            // 不允许稀疏文件、重叠块或偏移加法溢出。
            SteamDepotFileSafety.ValidateChunkLayout(
                checked((long)file.TotalSize),
                file.Chunks.Select(chunk =>
                    (checked((long)chunk.Offset), checked((long)chunk.UncompressedLength))));
        }
        if (Directory.Exists(destination))
        {
            // 旧版的随机目录名与新版的固定目录名都需通过当前 Manifest 校验才复用。
            await VerifyInstalledFilesAsync(destination, files, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            progressChanged(new(totalBytes, totalBytes, "已校验并复用现有 Steam 安装。") { SessionDownloadedBytes = 0 });
            return new(destination, manifestId, 0) { VerifiedRelativePaths = distinct.ToArray() };
        }

        var stagingRoot = Path.Combine(privateFiles, "steam-depot-staging");
        SteamMobileDepotInstallPaths.EnsureRegularDirectoryOrMissing(stagingRoot);
        var staging = Path.Combine(stagingRoot, $"depot-{WindowsDepotId}-{manifestId}");
        SteamMobileDepotInstallPaths.EnsureRegularDirectoryOrMissing(staging);
        Directory.CreateDirectory(staging);
        var meter = new SteamCdnTransferMeter();
        Task<int> FetchChunkAsync(DepotManifest.ChunkData chunk, byte[] buffer, CancellationToken token) =>
            FetchFromCdnAsync((server, cdnToken) => cdn.DownloadDepotChunkAsync(WindowsDepotId,
                chunk, server, buffer, key, cdnAuthToken: cdnToken),
                "分块", token, meter, chunk.CompressedLength);

        var downloadPlan = files.Select(file => new SteamDepotDownloadFile<DepotManifest.ChunkData>(
            file.FileName, checked((long)file.TotalSize), file.FileHash,
            file.Chunks.Select(chunk =>
            {
                if (chunk.CompressedLength is 0 or > 64U * 1024 * 1024)
                    throw new InvalidDataException("Steam Depot Chunk 压缩长度无效或超限。");
                if (chunk.ChunkID is not { Length: 20 } chunkHash)
                    throw new InvalidDataException("Steam Depot Chunk 缺少有效的 SHA-1。");
                return new SteamDepotDownloadChunk<DepotManifest.ChunkData>(checked((long)chunk.Offset),
                    checked((int)chunk.UncompressedLength), chunkHash, chunk);
            }).ToArray())).ToArray();
        // The largest unusual chunk determines the slot count so that parallel decompression
        // stays within a conservative Android buffer budget. Typical Steam chunks use all slots.
        var largestFootprint = downloadPlan.SelectMany(file => file.Chunks)
            .Select(chunk => 2L * chunk.Length + 4L * chunk.Source.CompressedLength)
            .DefaultIfEmpty(1).Max();
        var concurrentChunks = (int)Math.Clamp(128L * 1024 * 1024 / largestFootprint, 1,
            SteamDepotDownload.MaxConcurrentChunks);
        var progressGate = new object();
        var latest = new SteamDepotDownloadProgress(0, 0, string.Empty);
        void ReportDownloadProgress()
        {
            SteamDepotDownloadProgress progress;
            lock (progressGate) progress = latest;
            var sample = meter.Sample();
            progressChanged(new(progress.VerifiedBytes, totalBytes, progress.RelativePath)
            {
                SessionDownloadedBytes = progress.SessionDownloadedBytes,
                ActiveTransfers = sample.ActiveTransfers,
                NetworkBytesPerSecond = sample.NetworkBytesPerSecond,
                RecoveryStatus = recovery.IsRecovering ? "正在恢复 Steam 会话，已校验的分块会保留…"
                    : CdnRetry.RemainingCooldown is { TotalSeconds: > 0 } wait ? $"Steam 限流，{Math.Ceiling(wait.TotalSeconds)} 秒后重试…"
                    : Volatile.Read(ref retrying) > 0 ? "部分分块连接中断，正在重试…" : null
            });
        }

        using var stopReporting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        async Task ReportPeriodicallyAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
            try
            {
                while (await timer.WaitForNextTickAsync(stopReporting.Token).ConfigureAwait(false))
                    ReportDownloadProgress();
            }
            catch (OperationCanceledException) when (stopReporting.IsCancellationRequested) { }
        }

        var reporting = ReportPeriodicallyAsync();
        int completedFiles;
        try
        {
            completedFiles = await SteamDepotDownload.DownloadAsync(staging, downloadPlan, FetchChunkAsync,
                () =>
                {
                    using var space = new global::Android.OS.StatFs(privateFiles);
                    return space.AvailableBytes;
                }, progress => { lock (progressGate) latest = progress; }, cancellationToken, concurrentChunks);
        }
        finally
        {
            stopReporting.Cancel();
            await reporting.ConfigureAwait(false);
        }
        ReportDownloadProgress();

        // 已完成的 Depot 只允许包含本次 Manifest 列出的文件；旧 .partial、
        // 链接及额外文件不能被一并移动进已登记的游戏版本。
        var allowedFiles = files.Select(f => SteamDepotFileSafety.GetFullDestination(
            staging, f.FileName)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // 手动递归：先检查链接再进入目录；绝不能让默认的递归枚举跨越
        // staging 下的符号链接去读取或推广应用私有目录外的内容。
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(staging);
        while (pendingDirectories.Count > 0)
        {
            var current = pendingDirectories.Pop();
            foreach (var stagedPath in Directory.EnumerateFileSystemEntries(current))
            {
                var attributes = File.GetAttributes(stagedPath);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Steam 暂存目录包含符号链接。");
                if ((attributes & FileAttributes.Directory) != 0)
                    pendingDirectories.Push(stagedPath);
                else if (!allowedFiles.Contains(Path.GetFullPath(stagedPath)))
                    throw new InvalidDataException("Steam 暂存目录包含未通过 Manifest 验证的文件：" +
                        Path.GetRelativePath(staging, stagedPath));
            }
        }
        if (!SteamMobileDepotInstallPaths.HasGameLayout(staging))
            throw new InvalidDataException("Windows Steam Depot 缺少主程序或 Content 资源，暂存文件已保留。");

        cancellationToken.ThrowIfCancellationRequested();
        var gamesRoot = Path.GetDirectoryName(destination)!;
        SteamMobileDepotInstallPaths.EnsureRegularDirectoryOrMissing(gamesRoot);
        Directory.CreateDirectory(gamesRoot);
        // Move fails if another operation has created the destination. The verified staging is retained.
        Directory.Move(staging, destination);
        return new(destination, manifestId, completedFiles) { VerifiedRelativePaths = distinct.ToArray() };
    }

    private static readonly SteamCdnRetryPolicy CdnRetry = new();

    private sealed record CdnTokenSnapshot(string? Value, DateTime Expires);

    private sealed class CdnTokenSlot
    {
        public readonly SemaphoreSlim RefreshGate = new(1, 1);
        public CdnTokenSnapshot? Cached;
    }

    private static bool IsCdnTransientFailure(Exception ex) => ex switch
    {
        SteamKitWebRequestException response => (int)response.StatusCode is 404 or 408 or >= 500 and <= 599,
        SavedSteamLogOnException => false,
        SteamCdnRateLimitException => false,
        _ => ex is IOException or HttpRequestException or TimeoutException or OperationCanceledException or
            InvalidDataException or CryptographicException or AsyncJobFailedException
    };

    private static async Task VerifyInstalledFilesAsync(string directory,
        IEnumerable<DepotManifest.FileData> files, CancellationToken token)
    {
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            var relative = SteamDepotFileSafety.NormalizeRelativeFile(file.FileName);
            SteamDepotFileSafety.EnsureNoLinksAlongPath(directory, relative);
            var path = SteamDepotFileSafety.GetFullDestination(directory, relative);
            if (file.FileHash is not { Length: 20 } expectedHash || !File.Exists(path) ||
                new FileInfo(path).Length != checked((long)file.TotalSize) ||
                !CryptographicOperations.FixedTimeEquals(await GetSha1Async(path, token), expectedHash))
                throw new IOException("Steam 安装目录中的文件与 Manifest 不符，已保留原目录：" + relative);
        }
    }

    private static async Task<byte[]> GetSha1Async(string path, CancellationToken token)
    {
        await using var input = new FileStream(path, FileMode.Open,
            FileAccess.Read, FileShare.Read, 131072, FileOptions.SequentialScan | FileOptions.Asynchronous);
        return await SHA1.HashDataAsync(input, token);
    }

    public void SignOut()
    {
        DetachedConnection connection = default;
        try
        {
            lock (_sessionGate)
            {
                if (_disposed) return;
                CancelSessionLifetime();
                _sessionLifetime = new CancellationTokenSource();
                connection = DetachConnection();
                ForgetSavedSession();
            }
        }
        finally { CloseConnection(connection); }
    }

    private void CancelSessionLifetime()
    {
        try { _sessionLifetime.Cancel(); }
        catch (AggregateException) { /* Continue detaching the session if a cancellation callback failed. */ }
        finally { _sessionLifetime.Dispose(); }
    }

    private readonly record struct DetachedConnection(SteamClient? Client, SteamUser? User, bool WasLoggedIn, Task? Pump);

    private DetachedConnection DetachConnection()
    {
        // Called under _sessionGate. Detach the callback identity before closing the SDK connection.
        var detached = new DetachedConnection(_client, _user, _isLoggedIn, _pump);
        _isLoggedIn = false;
        _client = null;
        _user = null;
        _apps = null;
        _content = null;
        _pump = null;
        _pumpCancellation?.Cancel();
        _pumpCancellation?.Dispose();
        _pumpCancellation = null;
        _connected?.TrySetCanceled();
        _connectionLost?.TrySetResult(true);
        _loggedIn?.TrySetCanceled();
        _connected = null;
        _connectionLost = null;
        _loggedIn = null;
        return detached;
    }

    private static void CloseConnection(DetachedConnection connection)
    {
        if (connection.WasLoggedIn)
        {
            try { connection.User?.LogOff(); } catch (Exception) { }
        }
        try { connection.Client?.Disconnect(); } catch (Exception) { }
    }

    private void Disconnect()
    {
        DetachedConnection connection;
        lock (_sessionGate) connection = DetachConnection();
        CloseConnection(connection);
    }

    public async ValueTask DisposeAsync()
    {
        DetachedConnection connection;
        lock (_sessionGate)
        {
            if (_disposed) return;
            _disposed = true;
            CancelSessionLifetime();
            _rememberedSession = null;
            connection = DetachConnection();
        }
        CloseConnection(connection);
        if (connection.Pump is { } pump)
        {
            try { await pump; }
            catch (OperationCanceledException) { }
        }
        await _operations.WaitAsync();
        _operations.Release();
    }
}
