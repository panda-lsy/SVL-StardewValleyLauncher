using global::Android.App;
using global::Android.Content.PM;
using global::Android.OS;
using global::Android.Views;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>
/// 非导出的独立游戏进程，只加载 SVL 私有目录中的 Steam Base 和明确选择的实例。
/// </summary>
[Activity(
    Label = "SVL · Steam PC",
    Process = ":pcgame",
    Theme = "@android:style/Theme.NoTitleBar.Fullscreen",
    Exported = false,
    MainLauncher = false,
    ScreenOrientation = ScreenOrientation.SensorLandscape,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize
        | ConfigChanges.KeyboardHidden)]
public sealed class PcGameHostProbeActivity : AndroidGameActivity
{
    public const string ExtraGameDirectory = "svl.pc.gameDirectory";
    public const string ExtraDebug = "svl.pc.debug";
    public const string ExtraSmapi = "svl.pc.smapi";
    internal const string ExtraTrial = "svl.pc.trial";
    public const string ExtraVersion = "svl.pc.version";
    // 两项仅用于主动发起的隔离实验，不代表 PC 游戏兼容层已通过验收。
    public const string ExtraTryGameRunner = "svl.pc.tryGameRunner";
    public const string ExtraProbeXactAudio = "svl.pc.probeXactAudio";
    private Game? _game;
    // Hold the lease across pause/resume and the complete lifetime of the separate :pcgame process.
    private PcSaveLibrary? _saveLibrary;
    private SvlPcManagedEntryLoader? _entryLoader;
    private PcTouchOverlay? _controls;
    private PcFpsTracker? _fpsTracker;
    private PcFpsHudOverlay? _fpsHud;
    private PcInGameMenuOverlay? _inGameMenu;
    private PcSmapiLogOverlay? _logOverlay;
    private PcCharacterInput? _characterInput;
    private PcDisplayOptions _displayOptions = new();
    private string _displayOptionsPath = "";
    private SurfaceView? _gameSurfaceView;
    private bool _resumed;
    private int _resumeGeneration;
    private Action? _pendingStart;
    private PcLaunchOverlay? _launchOverlay;
    private bool _smapiSession;

#if SVL_PC_PREVIEW
    // Some devices omit the game process from logcat. Only expose an existing
    // aggregate for this Activity, never the launch arguments or raw SMAPI log.
    public override void Dump(string prefix, Java.IO.FileDescriptor? fd, Java.IO.PrintWriter writer, string[]? args)
    {
        if (args?.Contains("svl-pc-summary", StringComparer.Ordinal) == true)
        {
            writer.Println(prefix + (_entryLoader?.Metrics.LastDrawSample ?? "PC no draw sample"));
            return;
        }
        base.Dump(prefix, fd, writer, args);
    }
#endif

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        // 将 MonoGame + SMAPI + 游戏主循环移至专用后台线程，彻底避免大整合包加载（>5s）
        // 或重负载帧阻塞 Android MainLooper 触发 5s 输入 ANR，同时保持浮窗/日志/加载页全程可交互。
        RenderOnUIThread = false;
        SvlBoundedPause = true;
        var directory = Intent?.GetStringExtra(ExtraGameDirectory);
        var smapi = _smapiSession = Intent?.GetBooleanExtra(ExtraSmapi, false) == true;
        var version = Intent?.GetStringExtra(ExtraVersion);
        var trial = Intent?.GetStringExtra(ExtraTrial);
        var execute = Intent?.GetBooleanExtra(ExtraTryGameRunner, false) == true;
        PcSmapiLogBuffer.Clear();
        if (AndroidSvlStorage.HasAllFilesAccess())
        {
            PcSmapiLogBuffer.Session = new(AndroidSvlStorage.LogsPath, true);
            PcSmapiLogBuffer.Session.Write("SVL", smapi ? $"PC SMAPI 实例：{version}" : "Steam PC 原版");
            PcSmapiLogBuffer.Session.Write(
                "SVL.GC",
                $"MONO_GC_PARAMS={System.Environment.GetEnvironmentVariable("MONO_GC_PARAMS") ?? "(default)"}; heapKiB={GC.GetTotalMemory(false) / 1024}");
            PcSmapiLogBuffer.Session.Write("SVL.Host", $"RenderOnUIThread={RenderOnUIThread}");
        }
        var root = new global::Android.Widget.FrameLayout(this);
        var overlay = _launchOverlay = new PcLaunchOverlay(this, smapi, Intent?.GetBooleanExtra(ExtraDebug, false) == true);
        var logOverlay = _logOverlay = new PcSmapiLogOverlay(this);
        overlay.ShowLogsRequested += () => logOverlay.Toggle();
        root.AddView(overlay, new ViewGroup.LayoutParams(-1, -1));
        root.AddView(logOverlay, new ViewGroup.LayoutParams(-1, -1));
        SetContentView(root);
        LauncherActivity.EnableImmersiveLandscape(Window);
        overlay.Report("正在检查游戏版本");
        var storageRoot = AndroidSvlStorage.RootPath;
        var globalDisplayPath = AndroidPcSession.DisplayOptionsPath(storageRoot);
        _displayOptionsPath = globalDisplayPath;
        root.Post(async () =>
        {
            SvlPcManagedEntryLoader? loader = null;
            try
            {
                SvlPcGameContentSource? content = null;
                PcTouchProfiles? profiles = null;
                var profilePath = AndroidPcSession.ProfilePath(storageRoot);
                var displayPath = globalDisplayPath;
                PcDisplayOptions loadedDisplay = new();
                await Task.Run(() =>
                {
                    if (!AndroidSvlStorage.HasAllFilesAccess())
                        throw new UnauthorizedAccessException("请先授予 SVL「所有文件访问权限」，才能从 /storage/emulated/0/SVL 启动游戏。");
                    if (!execute && string.IsNullOrEmpty(directory))
                    {
                        loadedDisplay = PcDisplayOptions.Load(globalDisplayPath);
                        return;
                    }
                    if (string.IsNullOrWhiteSpace(directory) || directory != Path.GetFileName(directory) ||
                        !directory.StartsWith("game-", StringComparison.Ordinal) ||
                        directory.IndexOfAny(['/', '\\', ':', '\0']) >= 0)
                        throw new IOException("无效的游戏版本名。");
                    var candidate = Path.Combine(storageRoot, "games", directory);
                    SteamMobileDepotInstallPaths.EnsureRegularDirectoryOrMissing(candidate);
                    if (execute && !AndroidPcSession.IsSteamGame(storageRoot, candidate))
                        throw new IOException("Steam Base 缺失或已移动，请重新选择版本。");
                    var instance = smapi ? PcSmapiInstance.Resolve(candidate, version) : null;
                    var versionDir = instance ?? candidate;
                    // Acquire the same lease as profile cleanup before resolving a launch ticket.
                    if (execute) _saveLibrary = new PcSaveLibrary(PcSaveLibrary.GameDataPath);
                    var reportMode = global::SVL.Avalonia.Services.StartupMode.Normal;
                    string? trialMods = null;
                    if (trial != null)
                    {
                        if (instance == null || !Guid.TryParseExact(trial, "N", out var run))
                            throw new IOException("无效的 SMAPI 排障请求。");
                        trialMods = global::SVL.Avalonia.Services.ModTrial.ResolveLaunch(
                            System.IO.Path.Combine(instance, "Mods"), run, out var isProfile);
                        reportMode = isProfile ? global::SVL.Avalonia.Services.StartupMode.Profile :
                            global::SVL.Avalonia.Services.StartupMode.Trial;
                        var count = Directory.EnumerateFiles(trialMods, "manifest.json", SearchOption.AllDirectories).Count();
                        overlay.Report(isProfile ? $"配置方案 · {count} 份清单" : $"排障副本 · {count} 份清单，请勿载入个人存档");
                        PcSmapiLogBuffer.Session?.Write("SVL", isProfile ? $"SVL.Profile manifests={count}" : $"SVL.Trial manifests={count}");
                    }
                    if (instance != null)
                        PcSmapiLogBuffer.Session?.Write("SVL", global::SVL.Avalonia.Services.ModRescueLog.InstanceMarker(
                            System.IO.Path.Combine(instance, "Mods")));
                    displayPath = PcDisplayOptions.GetVersionOptionsPath(versionDir);
                    loadedDisplay = PcDisplayOptions.LoadEffective(versionDir, globalDisplayPath);
                    if (trial == null && instance is not null && PcSmapiInstance.TryRemoveEmptyStaging(instance))
                        overlay.Report("已清理历史空 Mod 暂存目录");
                    if (trial == null && instance is not null && PcSmapiInstance.TryIsolateDownloadCache(instance))
                        overlay.Report("已整理实例下载缓存");
                    overlay.Report("正在挂载 Base 游戏资源");
                    content = new SvlPcGameContentSource(candidate);
                    overlay.Report($"已挂载 {content.AssetCount} 个 XNB 资源");
                    if (!execute) return;
                    overlay.Report("正在检查存档与启动前备份");
                    var backedUp = _saveLibrary!.BeforeGame();
                    if (backedUp > 0) overlay.Report($"已备份 {backedUp} 个有变化的农场");
                    loader = new SvlPcManagedEntryLoader(candidate, content);
                    loader.Metrics.OnStartupMeasured = (metrics, managed) =>
                        metrics.CreateStartupSample(smapi, reportMode, managed).QueueSave(versionDir);
#if SVL_PC_PREVIEW
                    if (smapi) loader.Metrics.EnableErrorGroups();
#endif
                    loader.Prepare(instance, overlay.Report, () => IsFinishing || IsDestroyed, trialMods);
                    if (IsFinishing || IsDestroyed) return;
                    overlay.Report("正在读取触控配置");
                    profiles = PcTouchProfiles.Load(profilePath);
                    if (!string.IsNullOrWhiteSpace(loadedDisplay.PreferredTouchProfileName))
                    {
                        var matched = Array.FindIndex(profiles.Profiles, p =>
                            string.Equals(p.Name, loadedDisplay.PreferredTouchProfileName, StringComparison.Ordinal));
                        if (matched >= 0)
                            profiles = profiles with { Active = matched };
                    }
                });
                _displayOptionsPath = displayPath;
                _displayOptions = loadedDisplay;
                if (IsFinishing || IsDestroyed) { loader?.Dispose(); return; }
                _entryLoader = loader;
                void Start()
                {
                    overlay.Report("正在初始化游戏与音频");
                    // 先把新阶段交给 UI，再进入必须在主线程执行的 Game 构造。
                    root.PostDelayed(() =>
                    {
                        if (IsFinishing || IsDestroyed) return;
                        if (!_resumed) { _pendingStart = Start; return; }
                        StartGame(root, overlay, content, profiles, profilePath);
                    }, 32);
                }
                if (_resumed) Start();
                else _pendingStart = Start;
            }
            catch (Exception ex)
            {
                if (_entryLoader != loader) loader?.Dispose();
                ShowFailure(overlay, ex);
            }
        });
    }

    protected override void OnResume()
    {
        base.OnResume();
        _resumed = true;
        var generation = ++_resumeGeneration;
        if (SvlPauseAck != null) ResumeAfterPause(generation);
        RecordMemory("resume");
        _launchOverlay?.SetForeground(true);
        if (_game is not null)
        {
            SvlPcFramePacingCompat.MarkVSyncDirty();
            ApplyDisplayFrameRatePreference(_displayOptions.MaxFps);
        }
        var start = _pendingStart;
        _pendingStart = null;
        start?.Invoke();
    }

    private void ResumeAfterPause(int generation)
    {
        if (!_resumed || generation != _resumeGeneration || IsFinishing || IsDestroyed) return;
        var ack = SvlPauseAck;
        if (ack == null) return;
        if (!ack.WaitOne(0))
        {
            if (SvlRenderTask?.IsCompleted == true) return;
            Window?.DecorView?.PostDelayed(() => ResumeAfterPause(generation), 50);
            return;
        }
        SvlPauseAck = null;
        SvlResumeGame();
        PcSmapiLogBuffer.Session?.Write("SVL.Host", "render pause acknowledged; game resumed");
    }

    private (int Width, int Height) GetPhysicalLandscapeSize()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(30) && WindowManager?.CurrentWindowMetrics?.Bounds is { } bounds)
        {
            return (Math.Max(bounds.Width(), bounds.Height()), Math.Min(bounds.Width(), bounds.Height()));
        }
        var dm = Resources?.DisplayMetrics;
        if (dm is { WidthPixels: > 0, HeightPixels: > 0 })
            return (Math.Max(dm.WidthPixels, dm.HeightPixels), Math.Min(dm.WidthPixels, dm.HeightPixels));
        return (1280, 720);
    }

    private (int Width, int Height) PreviewRenderScale(int scalePercent)
    {
        var (physW, physH) = GetPhysicalLandscapeSize();
        return PcDisplayOptions.ComputeScaledSize(physW, physH, scalePercent);
    }

    private void ApplyFramePacingLive(int maxFps, bool vsyncEnabled)
    {
        var normalized = PcDisplayOptions.NormalizeMaxFps(maxFps);
        _displayOptions = _displayOptions with { MaxFps = normalized, VSyncEnabled = vsyncEnabled };
        SvlPcFramePacingCompat.Configure(normalized, vsyncEnabled);
        ApplyDisplayFrameRatePreference(normalized);
        var msg = $"帧率与同步已更新：上限={PcDisplayOptions.DescribeMaxFps(normalized)}，垂直同步={(vsyncEnabled ? "开启" : "关闭")}";
        global::Android.Util.Log.Info("SVL.PcHost", msg);
        PcSmapiLogBuffer.Session?.Write("SVL", msg);
    }

    private void ApplyDisplayFrameRatePreference(int maxFps)
    {
        RunOnUiThread(() =>
        {
            if (IsFinishing || IsDestroyed) return;
            try
            {
                var normalized = PcDisplayOptions.NormalizeMaxFps(maxFps);
                var selectedRefreshRate = 60f;
                Display? display = null;
                if (OperatingSystem.IsAndroidVersionAtLeast(30))
                {
                    display = Display;
                }
                else
                {
#pragma warning disable CA1422
                    display = WindowManager?.DefaultDisplay;
#pragma warning restore CA1422
                }

                if (display is not null && Window?.Attributes is { } attrs)
                {
                    var currentMode = display.GetMode();
                    var modes = display.GetSupportedModes();
                    Display.Mode? bestMode = null;
                    if (currentMode is not null && modes is { Length: > 0 })
                    {
                        var sameRes = modes
                            .Where(m => m.PhysicalWidth == currentMode.PhysicalWidth &&
                                        m.PhysicalHeight == currentMode.PhysicalHeight)
                            .OrderBy(m => m.RefreshRate)
                            .ToArray();
                        if (sameRes.Length > 0)
                        {
                            bestMode = normalized switch
                            {
                                0 => sameRes[^1],
                                > 60 => sameRes.FirstOrDefault(m => m.RefreshRate >= normalized - 1f) ?? sameRes[^1],
                                _ => sameRes.OrderBy(m => MathF.Abs(m.RefreshRate - 60f)).First()
                            };
                        }
                    }

                    if (bestMode is not null)
                    {
                        selectedRefreshRate = bestMode.RefreshRate;
                        if (attrs.PreferredDisplayModeId != bestMode.ModeId)
                        {
                            attrs.PreferredDisplayModeId = bestMode.ModeId;
                            Window.Attributes = attrs;
                        }
                    }
                    else if (currentMode is not null)
                    {
                        selectedRefreshRate = currentMode.RefreshRate;
                    }
                }

                if (OperatingSystem.IsAndroidVersionAtLeast(30) &&
                    _gameSurfaceView?.Holder?.Surface is { IsValid: true } surf)
                {
                    // FRAME_RATE_COMPATIBILITY_DEFAULT = 0：允许 SurfaceFlinger 按精确值或整数倍刷新率匹配（支持高刷与 LTPO）。
                    var desiredHz = normalized > 0 ? (float)normalized : MathF.Max(60f, selectedRefreshRate);
                    surf.SetFrameRate(desiredHz, 0);
                }
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn("SVL.PcHost", $"应用高刷/帧率提示失败：{ex.GetType().Name}: {ex.Message}");
            }
        });
    }

    private void StartGame(global::Android.Widget.FrameLayout root, PcLaunchOverlay overlay,
        SvlPcGameContentSource? content, PcTouchProfiles? preparedProfiles, string profilePath)
    {
        if (IsFinishing || IsDestroyed) return;
        try
        {
            overlay.Report("正在初始化游戏与音频");
            var (physW, physH) = GetPhysicalLandscapeSize();
            var effectivePercent = _displayOptions.ResolveRenderScalePercent(physW, physH);
            var (scaledW, scaledH) = SvlPcGraphicsApiCompat.ConfigureRenderScale(physW, physH, effectivePercent);
            SvlPcFramePacingCompat.Configure(_displayOptions.MaxFps, _displayOptions.VSyncEnabled);
            SvlPcShaderPacing.Configure(_displayOptions.AdaptiveShader);
#if SVL_A7_PCSMAPI_HARMONY || SVL_PCSMAPI_HARMONY
            SvlAndroidMonoModSystem.EnsureInstalled(msg => global::Android.Util.Log.Info("SVL.PcHost", msg));
            SvlPcGraphicsApiCompat.EnsureDisplayModePatchInstalled(msg => global::Android.Util.Log.Info("SVL.PcHost", msg));
            SvlPcGraphicsApiCompat.EnsureUiScalePatchInstalled(msg =>
            {
                PcSmapiLogBuffer.Append("SVL.Display", msg, 1);
                global::Android.Util.Log.Info("SVL.PcHost", msg);
            });
            SvlPcAndroidGlCompat.EnsureInstalled(msg =>
            {
                PcSmapiLogBuffer.Append("SVL.GL", msg, 1);
                global::Android.Util.Log.Info("SVL.PcHost", msg);
            });
            SvlPcFramePacingCompat.EnsureInstalled(msg =>
            {
                PcSmapiLogBuffer.Append("SVL.Pacing", msg, 1);
                global::Android.Util.Log.Info("SVL.PcHost", msg);
            });
            SvlPcAndroidGamepadCompat.EnsureInstalled(msg =>
            {
                PcSmapiLogBuffer.Append("SVL.Gamepad", msg, 1);
                global::Android.Util.Log.Info("SVL.PcHost", msg);
            });
            SvlPcAndroidMouseBridge.TryPatchMonoGameMouse(msg =>
            {
                PcSmapiLogBuffer.Append("SVL.Input", msg, 1);
                global::Android.Util.Log.Info("SVL.PcHost", msg);
            });
#endif
            _game = _entryLoader?.CreateGameRunner() ?? new SvlMonoGameProbeGame(content,
                probeAudio: Intent?.GetBooleanExtra(ExtraProbeXactAudio, false) == true);
            var surface = _game.Services.GetService(typeof(View)) as View
                ?? throw new InvalidOperationException("MonoGame Android 未提供图形表面。");
            _gameSurfaceView = surface as SurfaceView;
            root.AddView(surface, 0, new ViewGroup.LayoutParams(-1, -1));
            if (_gameSurfaceView?.Holder is { } holder && SvlPcGraphicsApiCompat.TryGetScaledBackBuffer(out var sw, out var sh))
            {
                holder.SetFixedSize(sw, sh);
                var msg = $"已启用硬件渲染分辨率缩放：{sw}×{sh} ({effectivePercent}%)";
                global::Android.Util.Log.Info("SVL.PcHost", msg);
                PcSmapiLogBuffer.Session?.Write("SVL", msg);
            }
            ApplyDisplayFrameRatePreference(_displayOptions.MaxFps);
            _fpsTracker = new PcFpsTracker();
            if (_entryLoader != null)
            {
                var profiles = preparedProfiles ?? throw new InvalidOperationException("触控配置尚未准备。");
                _controls = new PcTouchOverlay(this, _game, profiles, profilePath);
                _characterInput = PcCharacterInput.Attach(_game, this, _controls);
                PcToolbarTouchController.Attach(_game, _controls.Zoom);
                root.AddView(_controls, 1, new ViewGroup.LayoutParams(-1, -1));
                _fpsHud = new PcFpsHudOverlay(this, _game, _fpsTracker, _displayOptions, _controls);
                root.AddView(_fpsHud, 2, new ViewGroup.LayoutParams(-1, -1));
                if (_logOverlay is not null)
                {
                    _inGameMenu = new PcInGameMenuOverlay(
                        this, _game, _controls, _logOverlay, _fpsTracker, _fpsHud,
                        _displayOptions, _displayOptionsPath, PreviewRenderScale, ApplyFramePacingLive, _smapiSession,
                        () => _gameSurfaceView?.RequestFocus());
                    root.AddView(_inGameMenu, 3, new ViewGroup.LayoutParams(-1, -1));
                    _logOverlay.BringToFront();
                }
                overlay.Report($"已加载 {profiles.Current.Keys.Length} 个虚拟按键");
            }
            surface.RequestFocus();
            overlay.Report("正在等待游戏首帧");
            var frame = new FirstFrame(_game, overlay, _entryLoader?.Metrics, _fpsTracker,
                () => ApplyDisplayFrameRatePreference(_displayOptions.MaxFps),
                Intent?.GetBooleanExtra(ExtraDebug, false) == true);
            _game.Components.Add(frame);
            // Under RenderOnUIThread = false, WorkerThreadFrameDispatcher runs immediately on the
            // background thread. Transition _internalState from Exited_GameThread to Resuming_UIThread
            // before _game.Run() spawns it, otherwise RunIteration() cancels cts and exits silently.
            SvlResumeGame();
            _game.Run();
            ObserveStart(frame, overlay, SvlRenderTask);
        }
        catch (Exception ex)
        {
            // 不能用 XNB 测试画面冒充 PC 游戏成功启动，原异常完整输出到日志。
            ShowFailure(overlay, ex);
        }
    }

    private async void ObserveStart(FirstFrame frame, PcLaunchOverlay overlay, Task? rendering)
    {
        var timeoutSeconds = PcLaunchFailure.GetFirstFrameTimeoutSeconds(_smapiSession);
        var maxTicks = timeoutSeconds * 2;
        for (var i = 0; i < maxTicks; i++)
        {
            await Task.Delay(500);
            if (IsFinishing || IsDestroyed || frame.HasDrawn) return;
            if (rendering?.Exception is { } error) { ShowFailure(overlay, error); return; }
            if (rendering?.IsCanceled == true && _resumed)
            {
                ShowFailure(overlay, new InvalidOperationException("游戏渲染任务在首帧前取消。"));
                return;
            }
            if (rendering?.IsCompleted == true && _resumed)
            {
                ShowFailure(overlay, new InvalidOperationException("游戏渲染循环在首帧前提前退出。"));
                return;
            }
            if (!_resumed) i--;
        }
        ShowFailure(overlay, new TimeoutException($"{timeoutSeconds} 秒内未收到游戏首帧，请检查版本和 Mod。"));
    }

    private void ShowFailure(PcLaunchOverlay overlay, Exception ex)
    {
        LogError(ex.ToString());
        PcSmapiLogBuffer.Session?.Write("ERROR SVL", ex.ToString());
        if (IsFinishing || IsDestroyed) return;
        try
        {
            File.WriteAllText(Path.Combine(CacheDir!.AbsolutePath, "pc-start-error.txt"), ex.ToString());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        overlay.Fail(ex);
    }

    private sealed class FirstFrame(Game game, PcLaunchOverlay overlay, PcSessionMetrics? metrics, PcFpsTracker fpsTracker, Action? onFirstFrame, bool monitor)
        : DrawableGameComponent(game)
    {
        public bool HasDrawn { get; private set; }
        private readonly List<double> _intervals = new(720);
        private long _first, _last;
        private double _sampleAt = 30;
        private bool _pacingDone;
        private void Sample(bool writeLog = true)
        {
            if (metrics is null) return;
            var descriptors = -1;
            var audioCounters = "";
#if SVL_PC_PREVIEW
            audioCounters = SvlPcXact.Sample();
#endif
            if (metrics.HasPreviewSummary)
            {
                try { descriptors = Directory.EnumerateFileSystemEntries("/proc/self/fd").Count(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            var summary = metrics.DrawSample(SvlAndroidExternalContentManager.OpenedAssets, GC.GetTotalMemory(false),
                SvlAndroidExternalContentManager.DetachedAssets, descriptors, audioCounters);
            if (writeLog) global::Android.Util.Log.Info("SVL.PcHost", summary);
            if (writeLog) PcSmapiLogBuffer.Session?.Write("SVL", summary);
        }
        public override void Initialize()
        {
            metrics?.Mark(PcSessionMetrics.Stage.ComponentInit);
            base.Initialize();
        }
        protected override void LoadContent()
        {
            metrics?.Mark(PcSessionMetrics.Stage.ComponentContent);
            base.LoadContent();
        }
        public override void Update(GameTime gameTime)
        {
            if (!HasDrawn) metrics?.Mark(PcSessionMetrics.Stage.FirstUpdate);
            SvlPcMonoGameCompatHooks.FlushPendingTextInput(Game.Window);
        }

        public override void Draw(GameTime gameTime)
        {
            SvlPcFramePacingCompat.ApplyVSyncOnRenderThreadIfNeeded(Game);
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            fpsTracker.RecordFrame(now, System.Diagnostics.Stopwatch.Frequency);
            if (!HasDrawn)
            {
                HasDrawn = true;
                _first = now;
                onFirstFrame?.Invoke();
                overlay.Report("游戏首帧已绘制");
                overlay.Complete();
                SvlAndroidExternalContentManager.FinishStartup();
                PcSmapiStatus.FinishIndexes(firstDraw: true);
                Sample();
                if (metrics is not null)
                {
                    PcSmapiLogBuffer.Session?.Write("SVL.Startup", metrics.StartupSummary());
                    PcSmapiLogBuffer.Session?.Write("SVL.Startup", metrics.WorkSummary());
                    foreach (var row in metrics.CallbackSummary())
                        PcSmapiLogBuffer.Session?.Write("SVL.Startup", row);
                }
            }

            // A short post-start sample only; no changes to GameTime or fixed simulation step.
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_first, now).TotalSeconds;
            if (_pacingDone)
            {
                if (elapsed >= _sampleAt)
                {
                    Sample(writeLog: monitor);
                    _sampleAt = elapsed + 30;
                }
                return;
            }
            if (elapsed < 3) return;
            if (_last != 0) _intervals.Add(System.Diagnostics.Stopwatch.GetElapsedTime(_last, now).TotalMilliseconds);
            _last = now;
            if (elapsed < 13 && _intervals.Count < 1440) return;
            _pacingDone = true;
            // 保持 Draw 回调常驻，确保悬浮菜单和 Sodium 风格帧率浮窗全程获得实时帧率。
            Visible = true;
            Sample();
            var result = "game Draw callback pacing (not GPU presented FPS) " +
                FrameIntervalSummary.FromMilliseconds(_intervals, 1000d / 60).Format();
            global::Android.Util.Log.Info("SVL.FramePacing", result);
            var cache = global::Android.App.Application.Context.CacheDir?.AbsolutePath;
            if (cache is not null)
                _ = Task.Run(() =>
                {
                    try { File.WriteAllText(Path.Combine(cache, "game-frame-pacing.txt"), result); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                });
        }
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (hasFocus) LauncherActivity.EnableImmersiveLandscape(Window);
        else _controls?.ResetInput();
    }

    protected override void OnPause()
    {
        _resumed = false;
        RecordMemory("pause");
        _launchOverlay?.SetForeground(false);
        _controls?.ResetInput();
        SvlPcAndroidGamepadCompat.CancelAllVibration();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        base.OnPause();
        PcSmapiLogBuffer.Session?.Write("SVL.Host",
            $"pauseMs={System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} pending={SvlPauseAck?.WaitOne(0) == false}");
    }

    protected override void OnStop()
    {
        RecordMemory("stop");
        base.OnStop();
    }

    public override void OnTrimMemory(global::Android.Content.TrimMemory level)
    {
        base.OnTrimMemory(level);
        RecordMemory("trim", (int)level);
        // Release only speculative indexes. Never dispose live game resources or
        // force a collection from a lifecycle callback on the Android UI thread.
        PcSmapiStatus.FinishIndexes();
    }

    private void RecordMemory(string phase, int level = -1) =>
        PcSmapiLogBuffer.Session?.Write("SVL.Memory",
            $"phase={phase}; level={level}; resumed={_resumed}; managedBytes={GC.GetTotalMemory(false)}; " +
            $"gc0={GC.CollectionCount(0)}; gcMajor={GC.CollectionCount(GC.MaxGeneration)}");

    public override bool OnKeyDown(global::Android.Views.Keycode keyCode,
        global::Android.Views.KeyEvent? e)
    {
        if (SvlPcAndroidGamepadCompat.TryForwardKeyDown(keyCode, e))
            return true;
        // 实体键盘字符经宿主输入桥转交 PC 游戏。
        // 角色创建页的软键盘由 PcCharacterInput 在原生编辑器完成组合输入。
        var codePoint = e?.UnicodeChar ?? 0;
        if (codePoint >= 32 && codePoint <= char.MaxValue && _game is not null)
            SvlPcMonoGameCompatHooks.EnqueueTextInput(_game.Window, (char)codePoint);
        return base.OnKeyDown(keyCode, e);
    }

    public override bool OnKeyUp(global::Android.Views.Keycode keyCode,
        global::Android.Views.KeyEvent? e)
    {
        if (SvlPcAndroidGamepadCompat.TryForwardKeyUp(keyCode, e))
            return true;
        return base.OnKeyUp(keyCode, e);
    }

    public override bool OnGenericMotionEvent(MotionEvent? e)
    {
        if (SvlPcAndroidGamepadCompat.TryForwardGenericMotion(e))
            return true;
        return base.OnGenericMotionEvent(e);
    }

    protected override void OnDestroy()
    {
        ++_resumeGeneration;
        SvlPauseAck = null;
        RecordMemory(IsFinishing ? "finish" : "destroy");
        _pendingStart = null;
        _logOverlay?.DisposeOverlay();
        _logOverlay = null;
        _fpsHud?.DisposeOverlay();
        _fpsHud = null;
        _inGameMenu?.DisposeOverlay();
        _inGameMenu = null;
        _gameSurfaceView = null;
        _launchOverlay?.StopMonitoring();
        _launchOverlay = null;
        _characterInput?.CloseEditor();
        PcMenuScrollState.Current = PcScrollableMenuBounds.Inactive;
        SvlPcAndroidMouseBridge.Reset(resetScrollWheel: true);
        SvlPcAndroidKeyboardBridge.Reset();
        SvlPcAndroidGamepadCompat.CancelAllVibration();
        _entryLoader?.Dispose();
        _entryLoader = null;
        _game = null; // MonoGame AndroidGameActivity 自行管理 Game 的释放。
        var session = Interlocked.Exchange(ref PcSmapiLogBuffer.Session, null);
        session?.Write("SVL", "游戏会话结束");
        session?.Dispose();
        base.OnDestroy();
        _saveLibrary?.Dispose();
        _saveLibrary = null;
        // .NET 默认加载上下文及游戏静态字段不可重新初始化。只回收独立游戏进程，避免重试时混用前一个实例。
        if (IsFinishing && OperatingSystem.IsAndroidVersionAtLeast(28) &&
            global::Android.App.Application.ProcessName?.EndsWith(":pcgame", StringComparison.Ordinal) == true)
            global::Android.OS.Process.KillProcess(global::Android.OS.Process.MyPid());
    }

    private static void LogError(string text) =>
        global::Android.Util.Log.Error("SVL.PcHost", text);
}

/// <summary>仅验证 MonoGame GraphicsDevice、渲染帧循环和生命周期。</summary>
internal sealed class SvlMonoGameProbeGame : Game
{
    private readonly GraphicsDeviceManager _graphics;
    private readonly SvlPcGameContentSource? _gameContent;
    private readonly bool _probeAudio;
    private SvlAndroidXactAudioHost? _audio;
    private SvlAndroidPcmAudioProbe? _pcmAudio;
    private SpriteBatch? _spriteBatch;
    private Texture2D? _decodedSample;
    private bool _firstFrameLogged;

    public SvlMonoGameProbeGame(SvlPcGameContentSource? gameContent = null, bool probeAudio = false)
    {
        _gameContent = gameContent;
        _probeAudio = probeAudio;
        if (gameContent is not null)
            Content = new SvlAndroidExternalContentManager(Services, gameContent);

        _graphics = new GraphicsDeviceManager(this)
        {
            IsFullScreen = true,
            SupportedOrientations = DisplayOrientation.LandscapeLeft | DisplayOrientation.LandscapeRight
        };
        IsMouseVisible = false;
    }

    protected override void Initialize()
    {
        global::Android.Util.Log.Info("SVL.PcHost", "SVL 独立 MonoGame GraphicsDevice 初始化成功。");
        base.Initialize();
    }

    protected override void LoadContent()
    {
        base.LoadContent();
        if (_probeAudio)
        {
            // 先独立确认 Android MonoGame SoundEffect/AudioDevice 能运行，
            // 再评估 PC XACT 音频库（两项验证不能互相代替）。
            try
            {
                _pcmAudio = new SvlAndroidPcmAudioProbe();
                _pcmAudio.Play();
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn("SVL.PcAudio", "Android 原生 PCM 音频探针失败：" + ex);
                _pcmAudio?.Dispose();
                _pcmAudio = null;
            }
        }
        if (_gameContent is null) return;
        _spriteBatch = new SpriteBatch(GraphicsDevice);

        if (_probeAudio)
        {
            // XACT 诊断是显式 opt-in；不得在普通图形探针启动时打开数百 MB Wave Bank。
            try
            {
                _audio = new SvlAndroidXactAudioHost();
                _audio.Initialize(Path.GetDirectoryName(_gameContent.ContentDirectory)!);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn("SVL.PcAudio", "Android XACT 音频探针初始化失败：" + ex);
                _audio?.Dispose();
                _audio = null;
            }
        }

        // 仅在用户自己的游戏文件已经导入私有目录时，尝试通过真正的
        // Android MonoGame ContentManager 解码一个可识别的示例 XNB 纹理。
        const string sample = "Animals/BabyBlue Chicken";
        if (!_gameContent.AssetNames.Contains(sample, StringComparer.OrdinalIgnoreCase)) return;
        try
        {
            var header = _gameContent.ReadHeader(sample);
            global::Android.Util.Log.Info("SVL.PcHost",
                $"开始测试真实资源：XNB{header.Platform} / v{header.FormatVersion} / compressed={header.IsCompressed}。");
            _decodedSample = Content.Load<Texture2D>(sample);
            global::Android.Util.Log.Info("SVL.PcHost",
                $"SVL Android MonoGame XNB 解码成功：{_decodedSample.Width}x{_decodedSample.Height}。");
        }
        catch (Exception ex)
        {
            // 此兼容诊断不能令应用崩溃；失败信息将指导 XNBw/LZX 与 reader 适配。
            global::Android.Util.Log.Warn("SVL.PcHost",
                "SVL Android MonoGame 无法直接解码 PC XNB：" + ex);
        }
    }

    protected override void Update(GameTime gameTime)
    {
        try { _audio?.Update(); }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("SVL.PcAudio", "XACT 更新失败：" + ex);
            _audio?.Dispose();
            _audio = null;
        }
        base.Update(gameTime);
    }

    protected override void UnloadContent()
    {
        _pcmAudio?.Dispose();
        _pcmAudio = null;
        _audio?.Dispose();
        _audio = null;
        _decodedSample?.Dispose();
        _spriteBatch?.Dispose();
        base.UnloadContent();
    }

    protected override void Draw(GameTime gameTime)
    {
        GraphicsDevice.Clear(Color.DarkSlateBlue);
        // 使用从 SVL 私有游戏文件加载的 GPU 纹理做一次 SpriteBatch 绘制。
        // 这仅是游戏资源的渲染链验证，不等同于执行 Stardew Valley 游戏代码。
        if (_decodedSample is { } texture && _spriteBatch is { } spriteBatch)
        {
            var width = texture.Width * 4;
            var height = texture.Height * 4;
            var viewport = GraphicsDevice.Viewport;
            var target = new Rectangle((viewport.Width - width) / 2,
                (viewport.Height - height) / 2, width, height);
            spriteBatch.Begin(samplerState: SamplerState.PointClamp);
            spriteBatch.Draw(texture, target, Color.White);
            spriteBatch.End();
        }
        if (!_firstFrameLogged)
        {
            _firstFrameLogged = true;
            global::Android.Util.Log.Info("SVL.PcHost",
                _decodedSample is null
                    ? "SVL 自有 MonoGame Android 首帧已绘制；未执行星露谷游戏代码。"
                    : "SVL 自有 MonoGame Android 已绘制真实 PC 版 XNB 纹理首帧；未执行星露谷游戏代码。");
        }
        base.Draw(gameTime);
    }
}
