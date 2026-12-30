using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Xna.Framework;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>
/// SVL 自有 PC GameRunner 入口加载器（实验性）。
/// 只从已导入的游戏私有目录读取用户自己的 .NET 程序集。
/// AndroidGameActivity 提供窗口/图形生命周期，不调用桌面 Program.Main。
/// 资源由 Base 只读提供，SMAPI 版本的 Mods 和运行文件独立存放。
/// </summary>
internal sealed class SvlPcManagedEntryLoader : IDisposable
{
    private readonly string _gameRoot;
    private readonly SvlPcGameContentSource _gameContent;
    private bool _activeContentSource;
    private bool _registered;
    private bool _disposed;
    private Game? _createdRunner;
    private Type? _runnerType;
    private ConstructorInfo? _baseConstructor;
    private PcWaveBankWarmup? _audioWarmup;
    internal PcSessionMetrics Metrics { get; } = new();
    private PcSmapiHost? _smapi;
    private string? _gameTypeName;
    private string? _assemblyPath;

    public SvlPcManagedEntryLoader(string gameDirectory, SvlPcGameContentSource? gameContent = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);
        _gameRoot = Path.GetFullPath(gameDirectory);
        if (!Directory.Exists(_gameRoot))
            throw new DirectoryNotFoundException("PC 游戏版本目录不存在：" + _gameRoot);
        _gameContent = gameContent ?? new SvlPcGameContentSource(_gameRoot);
        if (!Path.GetFullPath(_gameContent.ContentDirectory).Equals(
                Path.GetFullPath(Path.Combine(_gameRoot, "Content")),
                StringComparison.Ordinal))
            throw new InvalidOperationException("资源源目录与 SVL 私有游戏版本路径不一致。");
    }

    public void Prepare(string? smapiPath, Action<string> report, Func<bool>? shouldCancel = null, string? trialMods = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var entry = SvlPcGameEntryInspector.Inspect(_gameRoot);
        if (!entry.HasAndroidHostEntryCandidate)
            throw new InvalidOperationException(
                "无法识别 Android 可尝试的 PC 游戏入口：" + string.Join("; ", entry.Problems));
        var gameBinary = AndroidPcGameBinaryInspector.Inspect(_gameRoot);
        if (!gameBinary.IsEligibleForHostIntegration)
            throw new InvalidOperationException(gameBinary.Summary);

        report("正在准备 MonoGame 兼容层");
        if (smapiPath != null) PcStartupOptions.Configure();
        var binaryPath = Path.Combine(_gameRoot, "Stardew Valley.dll");
        var privateCache = global::Android.App.Application.Context.CacheDir?.AbsolutePath
            ?? throw new IOException("Android 私有缓存目录不存在。");
        var warmSerializers = smapiPath != null && Environment.ProcessorCount >= 4 &&
            !(AppContext.TryGetSwitch("SVL.DisableSerializerWarmup", out var disabled) && disabled);
        var patched = SvlPcMonoGameRuntimePatcher.PatchToPrivateCache(binaryPath, privateCache, warmSerializers);
        Metrics.Mark(PcSessionMetrics.Stage.GameCache);
        global::Android.Util.Log.Info("SVL.PcHost", patched.RemappedFields < 0
            ? "PC GameRunner 直接复用私有兼容缓存。"
            : $"PC GameRunner 兼容重写：字段 {patched.RemappedFields} 处，API/事件 {patched.RemappedMethods} 处。");
        _assemblyPath = patched.AssemblyPath;
        _gameTypeName = entry.GameTypeName;
        report(patched.RemappedFields < 0 ? "已复用兼容缓存" : "已生成兼容缓存");
        if (smapiPath != null)
        {
            report("正在准备独立 SMAPI 实例");
            _smapi = new PcSmapiHost(_gameRoot, smapiPath, report, trialMods);
            Metrics.Mark(PcSessionMetrics.Stage.EntryAdapted);
        }
        // 在后台线程完成托管类型解析与 SMAPI SCore 构造，仍不创建 Game、图形 Surface 或音频设备。
        if (shouldCancel?.Invoke() == true) return;
        report("正在解析游戏程序集");
        PrepareRunnerType();
        if (_smapi is null)
        {
            _baseConstructor = _runnerType!.GetConstructor(Type.EmptyTypes)
                ?? throw new MissingMethodException(_gameTypeName, ".ctor");
            // 1.6.15: GameRunner -> LocalMultiplayer.Initialize forces SaveGame's
            // five XML serializers to be generated synchronously. Only warm that
            // type, not GameRunner, graphics, or any actual save data.
            if (_runnerType.Assembly.GetType("StardewValley.SaveGame") is { } saveType &&
                saveType.GetField("serializer", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                    ?.FieldType == typeof(System.Xml.Serialization.XmlSerializer))
            {
                if (shouldCancel?.Invoke() == true) return;
                report("正在预热原版数据序列化器");
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(saveType.TypeHandle);
                report($"原版数据序列化器已就绪（{System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds:F1} 秒）");
            }
        }
        else if (warmSerializers && !PcStartupOptions.Disabled("EarlyXml") &&
                 _runnerType!.Assembly.GetType("StardewValley.SaveGame") is { } xmlType &&
                 xmlType.GetField(PcStartupSerializers.Verified,
                     BindingFlags.Static | BindingFlags.NonPublic)?.IsLiteral == true)
        {
            // Start after the resolver is available. Observe faults before any Mod loads.
            Task<string>? pending = null;
            _smapi.PrepareEntry(Metrics, () => pending = PcStartupSerializers.Start(xmlType, PcSmapiStatus.ThreadCpuNs));
            // Stay on the preparation thread until XML is ready. Waiting in
            // GameRunner would stall Android's main looper and loading overlay.
            var core = System.Diagnostics.Stopwatch.StartNew();
            if (shouldCancel?.Invoke() != true) _smapi.CreateCore();
            long coreMs = core.ElapsedMilliseconds;
            string summary = pending!.GetAwaiter().GetResult();
            PcSmapiLogBuffer.Session?.Write("SVL.Startup", summary +
                $"; xmlJoinMs={core.ElapsedMilliseconds - coreMs}; coreBuildMs={coreMs}");
        }
        else
        {
            _smapi.PrepareEntry(Metrics);
            if (shouldCancel?.Invoke() == true) return;
            if (warmSerializers)
            {
                using var serializers = new PcStartupSerializers(PcSmapiStatus.ThreadCpuNs, PcStartupOptions.ParallelXml);
                PcSmapiLogBuffer.Session?.Write("SVL.Startup", $"parallelXml={PcStartupOptions.ParallelXml}");
                _smapi.CreateCore();
                PcSmapiLogBuffer.Session?.Write("SVL.Startup", serializers.Summary);
            }
            else _smapi.CreateCore();
        }
        if (_smapi is not null) Metrics.Mark(PcSessionMetrics.Stage.CoreReady);
        if (shouldCancel?.Invoke() == true) return;
        // Both runners mount the same Base XACT banks. Pre-read only the index;
        // Take rechecks file length and modification time after any Mod setup.
        _audioWarmup = PcWaveBankWarmup.Prepare(_gameContent.ContentDirectory, shouldCancel);
        report($"已预读 {_audioWarmup.Count} 个游戏音频索引");
    }

    // 在后台线程提前解析类型与签名；不创建 Game、图形 Surface 或音频设备。
    private void PrepareRunnerType()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_assemblyPath == null || _gameTypeName == null) throw new InvalidOperationException("未准备游戏入口。");
        AssemblyLoadContext.Default.Resolving += ResolvePrivateGameDependency;
        _registered = true;
        var gameAssembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(_assemblyPath);
        var gameType = _runnerType = gameAssembly.GetType(_gameTypeName, throwOnError: true)
            ?? throw new TypeLoadException("找不到 " + _gameTypeName);
        if (!typeof(Game).IsAssignableFrom(gameType))
            throw new TypeLoadException(
                $"{_gameTypeName} 不是当前 Android MonoGame 的 Game；桌面 ABI 需要重写。");

        // 实验包里逐类检查 CLR 对游戏音频虚方法的加载能力，
        // 以找出 TypeLoadException: Could not resolve signature 的具体类型。
        foreach (var audioType in new[]
        {
            "StardewValley.Audio.AudioEngineWrapper",
            "StardewValley.Audio.DummyAudioEngine",
            "StardewValley.Audio.CueWrapper",
            "StardewValley.SoundBankWrapper",
            "StardewValley.DummySoundBank",
            "StardewValley.Game1"
        })
        {
            try
            {
                var target = gameAssembly.GetType(audioType, throwOnError: false);
                if (target is null)
                {
                    global::Android.Util.Log.Warn("SVL.PcAbi", audioType + " 未定义");
                    continue;
                }
                var methods = target.GetMethods(BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                global::Android.Util.Log.Info("SVL.PcAbi",
                    $"{audioType} 方法签名成功解析：{methods.Length}");
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error("SVL.PcAbi",
                    audioType + " 方法签名加载异常：" + ex);
            }
        }

    }

    public Game CreateGameRunner()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var gameType = _runnerType ?? throw new InvalidOperationException("游戏程序集尚未准备。");
        // 仅创建真实游戏 GameRunner；不执行 Windows Program.Main/Steam/SDL 启动器。
        // 原版 Program.Main 会设置 GameRunner.instance，随后才调用 Run/Initialize。
        // 缺少该步骤，Game1 构造器通过 GameRunner.instance.GetNewInstanceID() 会空引用。
        SvlAndroidExternalContentManager.Activate(_gameContent, Metrics);
        SvlPcXact.Mount(_gameContent.ContentDirectory, _audioWarmup);
        _audioWarmup = null;
        _activeContentSource = true;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var runner = (_smapi != null ? _smapi.CreateRunner() : _baseConstructor?.Invoke(null) as Game)
            ?? throw new InvalidOperationException("无法创建 PC 版 GameRunner 实例。");
        Metrics.ConstructorMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        Metrics.Mark(PcSessionMetrics.Stage.Runner);
        // GameRunner 原构造器保留 MonoGame 默认 APK ContentManager，只能搜索
        // APK Assets。运行原版 PC 资源前必须以 SVL 私有 XNB 内容源取代它。
        runner.Content = new SvlAndroidExternalContentManager(runner.Services, _gameContent);
        global::Android.Util.Log.Info("SVL.PcHost",
            $"GameRunner.Content 已重定向到 SVL 私有 PC 资源（{_gameContent.AssetCount} XNB）。");
        SvlPcGameRunnerBootstrapper.Bind(gameType, runner);
        _createdRunner = runner;
        global::Android.Util.Log.Info("SVL.PcHost",
            "已绑定 GameRunner.instance，准备创建主游戏实例。");
        return runner;
    }

    private Assembly? ResolvePrivateGameDependency(AssemblyLoadContext context, AssemblyName request)
    {
        var name = request.Name;
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (name.Equals("MonoGame.Framework", StringComparison.OrdinalIgnoreCase))
            return typeof(Game).Assembly;

        // 显式区分 Android 自带 BCL 与游戏私有的 System.Data.HashFunction.*，
        // 其余不受信任的程序集绝不覆盖 MonoGame、系统库或运行时。
        if (!SvlPcGameAssemblyResolutionPolicy.CanResolveFromPrivateGameDirectory(name))
            return null;
        var candidate = Path.GetFullPath(Path.Combine(_gameRoot, name + ".dll"));
        if (!candidate.StartsWith(_gameRoot.TrimEnd(Path.DirectorySeparatorChar) +
                Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return null;
        if (!File.Exists(candidate) ||
            (File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0)
            return null;

        try
        {
            return context.LoadFromAssemblyPath(candidate);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            using var stream = File.OpenRead(candidate);
            return context.LoadFromStream(stream);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_createdRunner is { } runner)
        {
            SvlPcGameRunnerBootstrapper.Unbind(_runnerType!, runner);
            _createdRunner = null;
        }
        _smapi?.Dispose();
        if (_activeContentSource)
        {
            SvlPcXact.Unmount();
            SvlAndroidExternalContentManager.Deactivate(_gameContent);
            _activeContentSource = false;
        }
        if (!_registered) return;
        AssemblyLoadContext.Default.Resolving -= ResolvePrivateGameDependency;
        _registered = false;
    }
}
