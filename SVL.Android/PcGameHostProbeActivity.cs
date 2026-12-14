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
    public const string ExtraVersion = "svl.pc.version";
    // 两项仅用于主动发起的隔离实验，不代表 PC 游戏兼容层已通过验收。
    public const string ExtraTryGameRunner = "svl.pc.tryGameRunner";
    public const string ExtraProbeXactAudio = "svl.pc.probeXactAudio";
    private Game? _game;
    private SvlPcManagedEntryLoader? _entryLoader;
    private PcTouchOverlay? _controls;
    private PcCharacterInput? _characterInput;
    private bool _resumed;
    private Action? _pendingStart;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        var directory = Intent?.GetStringExtra(ExtraGameDirectory);
        var smapi = Intent?.GetBooleanExtra(ExtraSmapi, false) == true;
        var version = Intent?.GetStringExtra(ExtraVersion);
        var execute = Intent?.GetBooleanExtra(ExtraTryGameRunner, false) == true;
        var root = new global::Android.Widget.FrameLayout(this);
        var overlay = new PcLaunchOverlay(this, smapi, Intent?.GetBooleanExtra(ExtraDebug, false) == true);
        root.AddView(overlay, new ViewGroup.LayoutParams(-1, -1));
        SetContentView(root);
        MainActivity.EnableImmersiveLandscape(Window);
        overlay.Report("正在检查游戏版本");
        var files = FilesDir!.AbsolutePath;
        root.Post(async () =>
        {
            try
            {
                SvlPcGameContentSource? content = null;
                SvlPcManagedEntryLoader? loader = null;
                await Task.Run(() =>
                {
                    if (!execute && string.IsNullOrEmpty(directory)) return;
                    if (string.IsNullOrWhiteSpace(directory) || directory != Path.GetFileName(directory) ||
                        !directory.StartsWith("game-", StringComparison.Ordinal) ||
                        directory.IndexOfAny(['/', '\\', ':', '\0']) >= 0)
                        throw new IOException("无效的游戏版本名。");
                    var candidate = Path.Combine(files, "games", directory);
                    SteamMobileDepotInstallPaths.EnsureRegularDirectoryOrMissing(candidate);
                    if (execute && !AndroidPcSession.IsSteamGame(files, candidate))
                        throw new IOException("Steam Base 缺失或已移动，请重新选择版本。");
                    var instance = smapi ? PcSmapiInstance.Resolve(candidate, version) : null;
                    overlay.Report("正在挂载 Base 游戏资源");
                    content = new SvlPcGameContentSource(candidate);
                    overlay.Report($"已挂载 {content.AssetCount} 个 XNB 资源");
                    if (!execute) return;
                    loader = new SvlPcManagedEntryLoader(candidate, content);
                    loader.Prepare(instance, overlay.Report);
                });
                if (IsFinishing || IsDestroyed) { loader?.Dispose(); return; }
                _entryLoader = loader;
                void Start() => StartGame(root, overlay, content);
                if (_resumed) Start();
                else _pendingStart = Start;
            }
            catch (Exception ex)
            {
                ShowFailure(overlay, ex);
            }
        });
    }

    protected override void OnResume()
    {
        base.OnResume();
        _resumed = true;
        var start = _pendingStart;
        _pendingStart = null;
        start?.Invoke();
    }

    private void StartGame(global::Android.Widget.FrameLayout root, PcLaunchOverlay overlay,
        SvlPcGameContentSource? content)
    {
        try
        {
            overlay.Report("正在初始化游戏与音频");
            _game = _entryLoader?.CreateGameRunner() ?? new SvlMonoGameProbeGame(content,
                probeAudio: Intent?.GetBooleanExtra(ExtraProbeXactAudio, false) == true);
            var surface = _game.Services.GetService(typeof(View)) as View
                ?? throw new InvalidOperationException("MonoGame Android 未提供图形表面。");
            root.AddView(surface, 0, new ViewGroup.LayoutParams(-1, -1));
            if (_entryLoader != null)
            {
                var layout = PcTouchProfiles.Load(AndroidPcSession.ProfilePath(FilesDir!.AbsolutePath)).Current;
                _controls = new PcTouchOverlay(this, _game, layout);
                _characterInput = PcCharacterInput.Attach(_game, this, _controls);
                root.AddView(_controls, 1, new ViewGroup.LayoutParams(-1, -1));
                overlay.Report($"已加载 {layout.Keys.Length} 个虚拟按键");
            }
            surface.RequestFocus();
            overlay.Report("正在等待游戏首帧");
            var frame = new FirstFrame(_game, overlay);
            _game.Components.Add(frame);
            _game.Run();
            SvlResumeGame();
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
        for (var i = 0; i < 180; i++)
        {
            await Task.Delay(500);
            if (IsFinishing || IsDestroyed || !frame.Visible) return;
            if (rendering?.Exception is { } error) { ShowFailure(overlay, error); return; }
            if (!_resumed) i--;
        }
        ShowFailure(overlay, new TimeoutException("90 秒内未收到游戏首帧，请检查版本和 Mod。"));
    }

    private void ShowFailure(PcLaunchOverlay overlay, Exception ex)
    {
        LogError(ex.ToString());
        if (IsFinishing || IsDestroyed) return;
        try
        {
            File.WriteAllText(Path.Combine(CacheDir!.AbsolutePath, "pc-start-error.txt"), ex.ToString());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        overlay.Fail(ex);
    }

    private sealed class FirstFrame(Game game, PcLaunchOverlay overlay) : DrawableGameComponent(game)
    {
        public override void Draw(GameTime gameTime)
        {
            Visible = false;
            overlay.Report("游戏首帧已绘制");
            overlay.Complete();
        }
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (hasFocus) MainActivity.EnableImmersiveLandscape(Window);
        else _controls?.ResetInput();
    }

    protected override void OnPause()
    {
        _resumed = false;
        _controls?.ResetInput();
        base.OnPause();
    }

    public override bool OnKeyDown(global::Android.Views.Keycode keyCode,
        global::Android.Views.KeyEvent? e)
    {
        // 实体键盘字符经宿主输入桥转交 PC 游戏。
        // 角色创建页的软键盘由 PcCharacterInput 在原生编辑器完成组合输入。
        var codePoint = e?.UnicodeChar ?? 0;
        if (codePoint >= 32 && codePoint <= char.MaxValue && _game is not null)
            SvlPcMonoGameCompatHooks.DispatchTextInput(_game.Window, (char)codePoint);
        return base.OnKeyDown(keyCode, e);
    }

    protected override void OnDestroy()
    {
        _pendingStart = null;
        _characterInput?.CloseEditor();
        SvlPcAndroidMouseBridge.Reset();
        SvlPcAndroidKeyboardBridge.Reset();
        _entryLoader?.Dispose();
        _entryLoader = null;
        _game = null; // MonoGame AndroidGameActivity 自行管理 Game 的释放。
        base.OnDestroy();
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
