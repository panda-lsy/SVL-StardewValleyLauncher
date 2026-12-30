using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SVL.Core.Platform.Services;

namespace SVL.Android;

public static class PcSmapiStatus
{
    internal static Action<string>? Report;
    internal static PcSessionMetrics? Metrics;
    internal static string? BaseDirectory;
    internal static string? InstanceDirectory;
    internal static string? TrialMods;
    internal static string ModsOf(string instance) => TrialMods ?? Path.Combine(instance, "Mods");
    private static readonly PcSmapiLoadSlices LoadSlices = new(ResumeOnMainLoop);
    private static global::Android.OS.Handler? _handler;

    private static bool ResumeOnMainLoop(Action resume)
    {
        var loop = global::Android.OS.Looper.MainLooper;
        if (loop is null || !loop.IsCurrentThread) return false;
        _handler ??= new global::Android.OS.Handler(loop);
        return _handler.Post(resume);
    }

    public static int BeforeLoadStep(object loader, byte gameMode, ref bool notified) =>
        (int)LoadSlices.BeforeStep(loader, gameMode, ref notified, Environment.TickCount64);

    public static long BeginAssetWork() => Metrics?.BeginWork() ?? 0;
    public static bool TrackMod(string phase) => Metrics is { BeforeFirstDraw: true } && PcSessionMetrics.TrackedEvent(phase);
    internal static long ThreadCpuNs()
    {
        try { return global::Android.OS.Debug.ThreadCpuTimeNanos(); }
        catch (Exception ex) when (ex is NotSupportedException or Java.Lang.RuntimeException) { return -1; }
    }
    public static object? BeginMod(string phase, string? id) => Metrics?.BeginCallback(phase, id, ThreadCpuNs());
    public static void EndMod(object? token)
    {
        if (token != null) Metrics?.EndCallback(token, ThreadCpuNs());
    }
    internal static volatile MethodInfo? IndexBuilder;
    internal static PcPackLookupWarmup? IndexWarmup;
    private static readonly object IndexGate = new();
    private static List<string>? _walk;
    private static PcModFileWalk.Snapshot? _snapshot;
    private static FieldInfo? _packRoot;
    private static int _snapshotBuilds;
    private static List<string>? _validationFiles;
    private static int _dllIndexes, _dllPaths;
    private static PcStartupPng? _png;
    private static PcStartupJson? _json;
    private static bool _finished;

    public static IEnumerable<string> EnumerateModFiles(string path, string pattern, SearchOption depth)
    {
        if (pattern == "*.*" && depth == SearchOption.AllDirectories &&
            Metrics is { BeforeFirstDraw: true } && InstanceDirectory is { } instance &&
            path == PcSmapiStatus.ModsOf(instance))
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            var walkStart = DateTime.UtcNow;
            var directories = PcStartupOptions.Disabled("PackSnapshot") ? null : new List<string>();
            var files = PcModFileWalk.TryList(path, parallel: !PcStartupOptions.Disabled("ParallelWalk"),
                directories: directories);
            if (files != null)
            {
                var snapshot = directories == null ? null : new PcModFileWalk.Snapshot(path, walkStart, files, directories);
                lock (IndexGate)
                {
                    if (!_finished)
                    {
                        _walk = files;
                        Volatile.Write(ref _snapshot, snapshot);
                    }
                }
                PcSmapiLogBuffer.Session?.Write("SVL.Startup",
                    $"walkFiles={files.Count}; walkMs={started.ElapsedMilliseconds}");
                return files;
            }
        }
        return Directory.EnumerateFiles(path, pattern, depth);
    }

    public static Stream OpenPng(string path) => Volatile.Read(ref _png)?.Open(path) ?? File.OpenRead(path);
    public static object? ReusePixels(Stream input, out int width, out int height)
    {
        width = height = 0;
        return Volatile.Read(ref _png)?.Reuse<Color>(input, out width, out height);
    }
    public static void RememberPixels(Stream input, object data, int width, int height)
    {
        if (data is Color[] pixels) Volatile.Read(ref _png)?.Remember(input, pixels, width, height);
    }
    public static string ReadJsonText(string path) => Volatile.Read(ref _json)?.Read(path) ?? File.ReadAllText(path);

    internal static void BeginManifestReads(string instance)
    {
        lock (IndexGate)
            if (!_finished && _json == null)
                Volatile.Write(ref _json, new PcStartupJson(PcSmapiStatus.ModsOf(instance),
                    compactReads: !PcStartupOptions.Disabled("SmallReads"),
                    dataReads: !PcStartupOptions.Disabled("DataReads")));
    }

    private static void StartPngReads()
    {
        lock (IndexGate)
        {
            if (_finished || _walk is not { } files || InstanceDirectory is not { } instance) return;
            _walk = null;
            // Only the probe-off control needs an alternate estimate of the workload.
            _largeWalk = PcStartupOptions.Disabled("ManifestProbe") && files
                .Where(path => Path.GetFileName(path.AsSpan()).Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
                .Skip(127).Any();
            if (IndexBuilder != null && !(AppContext.TryGetSwitch("SVL.DisableDllIndexes", out var skip) && skip))
                Volatile.Write(ref _validationFiles, files);
            _json?.QueuePacks(files);
            if (AppContext.TryGetSwitch("SVL.DisablePngWarmup", out var off) && off) return;
            if (global::Android.App.Application.Context.CacheDir?.AbsolutePath is { } cache)
                Volatile.Write(ref _png, new PcStartupPng(PcSmapiStatus.ModsOf(instance), cache, files,
                    compactReads: !PcStartupOptions.Disabled("SmallReads"),
                    cachePixels: !PcStartupOptions.Disabled("PixelReuse") && !DisableCopies));
        }
    }

    internal static Dictionary<string, string>? TryValidationIndex(string root)
    {
        if (Volatile.Read(ref _validationFiles) is not { } files || InstanceDirectory is not { } instance)
            return null;
        var index = PcModFileWalk.TryIndex(PcSmapiStatus.ModsOf(instance), root,
            Volatile.Read(ref _snapshot)?.FilesFor(root) ?? files);
        if (index != null)
        {
            Interlocked.Increment(ref _dllIndexes);
            Interlocked.Add(ref _dllPaths, index.Count);
        }
        return index;
    }

    private static bool _largeWalk;
    public static void WarmPack(object? lookup)
    {
        if (lookup is null || Metrics is not { BeforeFirstDraw: true } metrics ||
            (!metrics.LargeModList && !_largeWalk) || PcStartupOptions.Disabled("PackWarmup") ||
            IndexBuilder is not { } builder || builder.DeclaringType != lookup.GetType()) return;
        try
        {
            var build = builder.CreateDelegate<Func<SearchOption, Dictionary<string, string>>>(lookup);
            if (Volatile.Read(ref _snapshot) is { } snapshot &&
                (_packRoot ??= lookup.GetType().GetField("RootPath", BindingFlags.Instance | BindingFlags.NonPublic))
                    ?.GetValue(lookup) is string root)
            {
                var original = build;
                build = depth =>
                {
                    if (depth == SearchOption.AllDirectories && snapshot.TryPack(root) is { } ready)
                    {
                        Interlocked.Increment(ref _snapshotBuilds);
                        return ready;
                    }
                    return original(depth);
                };
            }
            lock (IndexGate)
            {
                if (IndexBuilder == builder)
                    (IndexWarmup ??= new PcPackLookupWarmup()).Enqueue(lookup, build);
            }
        }
        catch (Exception e) when (e is ArgumentException or MemberAccessException or NotSupportedException)
        {
            IndexBuilder = null;
        }
    }

    internal static void FinishIndexes(bool firstDraw = false)
    {
        PcPackLookupWarmup? warm;
        PcStartupPng? png;
        PcStartupJson? json;
        lock (IndexGate)
        {
            _finished = true;
            _walk = null;
            Volatile.Write(ref _snapshot, null);
            Volatile.Write(ref _validationFiles, null);
            png = Interlocked.Exchange(ref _png, null);
            json = Interlocked.Exchange(ref _json, null);
            IndexBuilder = null;
            warm = Interlocked.Exchange(ref IndexWarmup, null);
        }
        if (json is not null)
        {
            json.Dispose();
            PcSmapiLogBuffer.Session?.Write("SVL.Startup", json.Summary);
        }
        if (png is not null)
        {
            png.Dispose();
            if (firstDraw) _ = png.SaveHistoryAsync();
            PcSmapiLogBuffer.Session?.Write("SVL.Startup", png.Summary);
        }
        if (warm is null) return;
        warm.Dispose();
        PcSmapiLogBuffer.Session?.Write("SVL.Startup", $"{warm.Summary}; packSnapshots={_snapshotBuilds}");
    }

    public static void EndAssetWork(long start, int phase)
    {
        if (start != 0) Metrics?.EndWork(start, (PcSessionMetrics.Work)phase);
    }

    // The original branch stays in SMAPI. Compare the first bitmap of each layout
    // on this device, including MonoGame's actual in-memory channel ordering.
    private static int _rgba, _bgra;
    private static bool DisableCopies => AppContext.TryGetSwitch("SVL.DisableDirectPixels", out var off) && off;
    public static object? CopyStartupPixels(object source, out int width, out int height)
    {
        width = height = 0;
        if (DisableCopies || Metrics is not { } metrics || !metrics.BeforeFirstDraw ||
            source is not SkiaSharp.SKBitmap bitmap) return null;
        ref int state = ref (bitmap.ColorType == SkiaSharp.SKColorType.Rgba8888 ? ref _rgba : ref _bgra);
        if (Volatile.Read(ref state) < 0) return null;
        try
        {
            var colors = PcPremultipliedPixels.TryCopy<Color>(bitmap);
            if (colors == null) return null;
            if (Volatile.Read(ref state) == 0)
            {
                var reference = SkiaSharp.SKPMColor.PreMultiply(bitmap.Pixels);
                for (int i = 0; i < reference.Length; i++)
                {
                    var c = reference[i];
                    if (colors[i] == (c.Alpha == 0 ? Color.Transparent : new Color(c.Red, c.Green, c.Blue, c.Alpha))) continue;
                    Volatile.Write(ref state, -1);
                    return null;
                }
                Interlocked.CompareExchange(ref state, 1, 0);
            }
            width = bitmap.Width;
            height = bitmap.Height;
            metrics.RecordCopy(colors.Length);
            return colors;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            Volatile.Write(ref state, -1);
            return null;
        }
    }

    // MonoGame 由 APK 提供，SMAPI 从内存加载。Cecil 需要的是原始桌面 API
    // 元数据，不能把 APK 内的模块名当作根目录下的 DLL，也不能执行 PC MonoGame。
    public static string MetadataPath(Assembly assembly) => assembly.GetName().Name switch
    {
        "MonoGame.Framework" => Path.Combine(BaseDirectory!, "MonoGame.Framework.dll"),
        "Stardew Valley" => Path.Combine(BaseDirectory!, "Stardew Valley.dll"),
        "StardewModdingAPI" => Path.Combine(InstanceDirectory!, PcSmapiInstance.Entry),
        "SMAPI.Toolkit" => Path.Combine(InstanceDirectory!, "smapi-internal", "SMAPI.Toolkit.dll"),
        "SMAPI.Toolkit.CoreInterfaces" => Path.Combine(InstanceDirectory!, "smapi-internal", "SMAPI.Toolkit.CoreInterfaces.dll"),
        _ => throw new NotSupportedException($"SMAPI 请求了不支持的程序集元数据：{assembly.GetName().Name}")
    };

    public static string ModulePath(System.Reflection.Module module) => MetadataPath(module.Assembly);
    // 只把启动阶段传给遮罩；浮窗与实例日志共享消息源，不把 Mod 日志转发给系统 logcat。
    public static void Observe(string source, string? message, int level)
    {
        PcSmapiLogBuffer.Append(source, message, level);
        if (level == 4 && Metrics?.StartupTypeFailure(message) is { } failure)
            PcSmapiLogBuffer.Session?.Write("SVL.Startup", failure);
        if (Metrics?.Observe(source, message, level) is { } stage)
            Report?.Invoke(stage);
        if (source == "SMAPI" && message is "Loading mod metadata..." or "Loading mods..." or
            "Launching mods..." or "Mods loaded and ready!")
        {
            string checkpoint = $"checkpoint={message}; gc0={GC.CollectionCount(0)}; major={GC.CollectionCount(GC.MaxGeneration)}";
            PcSmapiLogBuffer.Session?.Write("SVL.Startup", checkpoint);
            global::Android.Util.Log.Info("SVL.PcHost", checkpoint);
        }
        // SMAPI reaches metadata only after completing its loose-file checks.
        if (source == "SMAPI" && message == "Loading mod metadata...") StartPngReads();
        if (source == "SMAPI" && message == "Launching mods...") Volatile.Write(ref _snapshot, null);
        if (source == "SMAPI" && message == "Loading mods..." &&
            Interlocked.Exchange(ref _validationFiles, null) != null)
            PcSmapiLogBuffer.Session?.Write("SVL.Startup", $"dllIndexes={_dllIndexes}; dllPaths={_dllPaths}");
    }
}

/// <summary>仅适配用户导入的 SMAPI 4.5.2 Linux 托管入口。Android 持有异步游戏循环的所有权。</summary>
internal sealed class PcSmapiHost : IDisposable
{
    private const string Core = "StardewModdingAPI.Framework.SCore";
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const string EntryHash = "D0D40338AFCE227C7C69AF555D7ABD4A7077A4C9CF5FE2C2A94AE685CC79D88A";
#if SVL_A7_PCSMAPI_HARMONY || SVL_PCSMAPI_HARMONY
    private static bool _harmonyDiagInstalled;
    private static int _harmonyDiagCount;
    [ThreadStatic]
    private static bool _inHarmonyDiag;
#endif
    private readonly string _instance;
    private readonly string _libraries;
    private readonly Action<string> _report;
    private readonly byte[] _entry;
    private IDisposable? _core;
    private const int JsonToolkitReady = 1, CoreConstructed = 2;
    private int _manifestReadiness;

    private void MarkManifestReady(int stage)
    {
        // The resolver can run on another thread. Only the second distinct
        // transition can start the read, even for nested resolution.
        if ((Interlocked.Or(ref _manifestReadiness, stage) ^ stage) == (JsonToolkitReady | CoreConstructed))
            PcSmapiStatus.BeginManifestReads(_instance);
    }
    private Type? _coreType;
    private MethodInfo? _runMethod;
    private FieldInfo? _gameField;

    public PcSmapiHost(string gameRoot, string instance, Action<string> report, string? trialMods = null)
    {
        _instance = instance;
        PcSmapiStatus.TrialMods = trialMods;
        _libraries = Path.Combine(instance, "smapi-internal");
        _report = report;
        var source = File.ReadAllBytes(Path.Combine(instance, PcSmapiInstance.Entry));
        if (Convert.ToHexString(SHA256.HashData(source)) != EntryHash)
            throw new InvalidDataException("SMAPI 运行文件不匹配，请用官方 4.5.2 安装包新建实例。");
        _entry = AdaptEntry(source, gameRoot, _libraries);
    }

    private Assembly? Resolve(AssemblyLoadContext context, AssemblyName name)
    {
#if SVL_A7_PCSMAPI_HARMONY || SVL_PCSMAPI_HARMONY
        Assembly? hostHarmony = name.Name switch
        {
            "0Harmony" => typeof(HarmonyLib.Harmony).Assembly,
            "MonoMod.Core" => typeof(MonoMod.Core.Platforms.PlatformTriple).Assembly,
            "MonoMod.Utils" => typeof(MonoMod.Utils.DynamicMethodDefinition).Assembly,
            _ => null
        };
        if (hostHarmony is not null)
        {
            global::Android.Util.Log.Info("SVL.PcHost", $"Redirected {name.Name} ({name.Version}) -> {hostHarmony.GetName().Version}");
            return hostHarmony;
        }
#endif
        if (name.Name is not ("SMAPI.Toolkit" or "SMAPI.Toolkit.CoreInterfaces" or "Markdig" or
            "0Harmony" or "MonoMod.Common" or "Mono.Cecil.Mdb" or "Mono.Cecil.Pdb" or
            "Newtonsoft.Json" or "Pathoschild.Http.Client" or "Pintail" or
            "System.Net.Http.Formatting" or "TMXTile" or "VdfConverter")) return null;
        var path = Path.Combine(_libraries, name.Name + ".dll");
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
        if (name.Name == "SMAPI.Toolkit" && !(AppContext.TryGetSwitch("SVL.DisableJsonWarmup", out var off) && off))
        {
            try
            {
                var bytes = PcSmapiStartupPatch.AdaptToolkit(File.ReadAllBytes(path),
                    typeof(PcSmapiStatus).GetMethod(nameof(PcSmapiStatus.ReadJsonText))!,
                    _libraries, PcSmapiStatus.BaseDirectory!);
                if (bytes != null)
                {
                    using var patched = new MemoryStream(bytes, writable: false);
                    var toolkit = context.LoadFromStream(patched);
                    // Avoid starting directory enumeration inside the assembly resolver
                    // while SCore initializes serializers. Handle late toolkit loads too.
                    MarkManifestReady(JsonToolkitReady);
                    return toolkit;
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                var reason = e is AssemblyResolutionException resolution ? resolution.AssemblyReference.Name : e.GetType().Name;
                PcSmapiLogBuffer.Session?.Write("SVL.Startup", $"JSON warmup unavailable: {reason}");
            }
        }
        try
        {
            return context.LoadFromAssemblyPath(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            using var stream = File.OpenRead(path);
            return context.LoadFromStream(stream);
        }
    }

    // 先解析固定版本入口及成员；不执行静态构造器、Mod 或游戏对象构造。
    public void PrepareEntry(PcSessionMetrics metrics, Action? startXml = null)
    {
        _report("正在解析 SMAPI 入口程序集");
        PcSmapiStatus.Report = _report;
        PcSmapiStatus.Metrics = metrics;
        PcSmapiStatus.BaseDirectory = PcSmapiInstance.BaseOf(_instance);
        PcSmapiStatus.InstanceDirectory = _instance;
        AssemblyLoadContext.Default.Resolving += Resolve;
        startXml?.Invoke();
#if SVL_A7_PCSMAPI_HARMONY || SVL_PCSMAPI_HARMONY
        metrics.Mark(PcSessionMetrics.Stage.HarmonyStart);
        SvlAndroidMonoModSystem.EnsureInstalled(msg => global::Android.Util.Log.Info("SVL.PcHost", msg));
        SvlPcAndroidMouseBridge.TryPatchMonoGameMouse(msg => global::Android.Util.Log.Info("SVL.PcHost", msg));
        SvlPcAndroidShaderBridge.EnsureInstalled(msg =>
        {
            PcSmapiLogBuffer.Append("SVL.Shader", msg, 1);
            global::Android.Util.Log.Info("SVL.PcHost", msg);
        });
        SvlPcAndroidGlCompat.EnsureInstalled(msg =>
        {
            PcSmapiLogBuffer.Append("SVL.GL", msg, 1);
            global::Android.Util.Log.Info("SVL.PcHost", msg);
        });
        if (!_harmonyDiagInstalled)
        {
            _harmonyDiagInstalled = true;
            AppDomain.CurrentDomain.FirstChanceException += (_, args) =>
            {
                if (_inHarmonyDiag || _harmonyDiagCount >= 15) return;
                if (args.Exception is not HarmonyLib.HarmonyException) return;
                _inHarmonyDiag = true;
                try
                {
                    var n = Interlocked.Increment(ref _harmonyDiagCount);
                    if (n > 15) return;
                    var detail = args.Exception.ToString();
                    PcSmapiLogBuffer.Append("SVL.Harmony", $"#{n} {detail}", 4);
                    global::Android.Util.Log.Warn("SVL.PcHost", $"[SVL.Harmony #{n}] {detail}");
                }
                finally
                {
                    _inHarmonyDiag = false;
                }
            };
        }
        metrics.SetHarmony(typeof(HarmonyLib.Harmony).Assembly.GetName().Version,
            System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled);
        metrics.Mark(PcSessionMetrics.Stage.HarmonyEnd);
        global::Android.Util.Log.Info("SVL.PcHost", $"Host Harmony active: {metrics.Harmony}");
#endif
        using var input = new MemoryStream(_entry, writable: false);
        var assembly = AssemblyLoadContext.Default.LoadFromStream(input);
        _coreType = assembly.GetType(Core, true)!;
        _runMethod = _coreType.GetMethod("RunInteractively", Members)
            ?? throw new MissingMethodException(Core, "RunInteractively");
        _gameField = _coreType.GetField("Game", Members)
            ?? throw new MissingFieldException(Core, "Game");
    }

    // 在后台线程构造 SCore（主要耗时为解析 smapi-internal 元数据与日志器），
    // 不创建 Game/Surface，避免阻塞 Android UI 线程触发心跳延迟或卡住取消按钮。
    public void CreateCore()
    {
        if (_core is not null) return;
        var type = _coreType ?? throw new InvalidOperationException("SMAPI 入口尚未准备。");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        _report("正在构造 SMAPI 核心");
        _core = (IDisposable)Activator.CreateInstance(type, Members, null,
            [PcSmapiStatus.ModsOf(_instance), false, null], null)!;
        PcSmapiLogBuffer.Session?.Write("SVL.Startup", $"coreCtorMs={watch.ElapsedMilliseconds}");
        MarkManifestReady(CoreConstructed);
#if SVL_A7_PCSMAPI_HARMONY || SVL_PCSMAPI_HARMONY
        TryInstallManifestProbe();
#endif
        _report($"SMAPI 核心构造完成（{watch.Elapsed.TotalSeconds:F1} 秒）");
    }

#if SVL_A7_PCSMAPI_HARMONY || SVL_PCSMAPI_HARMONY
    private static void TryInstallManifestProbe()
    {
        // Only the reviewed Linux 4.5.2 Toolkit. No change to file checking,
        // manifest parsing, dependency resolution or load order.
        try
        {
            var toolkit = AssemblyLoadContext.Default.Assemblies.FirstOrDefault(a => a.GetName().Name == "SMAPI.Toolkit");
            if (toolkit?.ManifestModule.ModuleVersionId != new Guid("8d332f72-b6bf-4b27-b883-4408276176ca")) return;
            if (!PcStartupOptions.Disabled("ParallelWalk") || !PcStartupOptions.Disabled("PngWarmup") ||
                !PcStartupOptions.Disabled("JsonWarmup") || !PcStartupOptions.Disabled("DllIndexes") ||
                !PcStartupOptions.Disabled("PackWarmup"))
                TryInstallWalk(toolkit);
            var scanner = toolkit.GetType("StardewModdingAPI.Toolkit.Framework.ModScanning.ModScanner");
            var method = scanner?.GetMethod("IsModSearchFolder", BindingFlags.Instance | BindingFlags.NonPublic,
                null, [typeof(DirectoryInfo), typeof(DirectoryInfo)], null);
            if (method?.ReturnType == typeof(bool) && !PcStartupOptions.Disabled("ManifestProbe"))
            {
                var prefix = typeof(PcSmapiHost).GetMethod(nameof(CheckDirectManifest), BindingFlags.Static | BindingFlags.NonPublic)!;
                new HarmonyLib.Harmony("io.qzz.svl.android-manifest-probe").Patch(method, prefix: new HarmonyLib.HarmonyMethod(prefix));
            }
            if (PcStartupOptions.Disabled("PackWarmup") && PcStartupOptions.Disabled("DllIndexes")) return;
            var lookup = toolkit.GetType("StardewModdingAPI.Toolkit.Utilities.PathLookups.CaseInsensitiveFileLookup");
            var build = lookup?.GetMethod("GetRelativePathCache", BindingFlags.Instance | BindingFlags.NonPublic,
                null, [typeof(SearchOption)], null);
            if (build?.ReturnType != typeof(Dictionary<string, string>)) return;
            var take = typeof(PcSmapiHost).GetMethod(nameof(TakePackIndex), BindingFlags.Static | BindingFlags.NonPublic)!;
            new HarmonyLib.Harmony("io.qzz.svl.android-pack-index").Patch(build, prefix: new HarmonyLib.HarmonyMethod(take));
            PcSmapiStatus.IndexBuilder = build;
        }
        catch (Exception ex)
        {
            PcSmapiLogBuffer.Append("SVL.Startup", $"部分 Mod 目录优化不可用：{ex.GetType().Name}", 3);
        }
    }

    private static void TryInstallWalk(Assembly toolkit)
    {
        try
        {
            var iterator = toolkit.GetType("StardewModdingAPI.Toolkit.Framework.ModBlacklistData.ModBlacklist+<CheckLooseFiles>d__6");
            var move = iterator?.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic);
            if (move?.ReturnType != typeof(bool)) return;
            var patch = typeof(PcSmapiHost).GetMethod(nameof(ReplaceDirectoryWalk), BindingFlags.Static | BindingFlags.NonPublic)!;
            new HarmonyLib.Harmony("io.qzz.svl.android-mod-walk").Patch(move,
                transpiler: new HarmonyLib.HarmonyMethod(patch));
        }
        catch (Exception ex)
        {
            PcSmapiLogBuffer.Append("SVL.Startup", $"目录并行读取不可用：{ex.GetType().Name}", 3);
        }
    }

    private static IEnumerable<HarmonyLib.CodeInstruction> ReplaceDirectoryWalk(IEnumerable<HarmonyLib.CodeInstruction> instructions)
    {
        var code = instructions.ToArray();
        var enumerate = typeof(Directory).GetMethod(nameof(Directory.EnumerateFiles),
            [typeof(string), typeof(string), typeof(SearchOption)])!;
        var calls = code.Where(i => i.opcode == System.Reflection.Emit.OpCodes.Call && enumerate.Equals(i.operand)).ToArray();
        if (calls.Length == 1)
            calls[0].operand = typeof(PcSmapiStatus).GetMethod(nameof(PcSmapiStatus.EnumerateModFiles))!;
        return code;
    }

    private static bool TakePackIndex(object __instance, SearchOption __0, string ___RootPath,
        ref Dictionary<string, string> __result)
    {
        if (__0 == SearchOption.AllDirectories && PcSmapiStatus.TryValidationIndex(___RootPath) is { } validated)
        {
            __result = validated;
            return false;
        }
        if (PcSmapiStatus.IndexWarmup is not { } warm || !warm.TryTake(__instance, __0, out var index)) return true;
        __result = index!;
        return false;
    }

    private static bool CheckDirectManifest(DirectoryInfo __0, DirectoryInfo __1, ref bool __result)
    {
        var instance = PcSmapiStatus.InstanceDirectory;
        if (instance is null || !string.Equals(__0.FullName, PcSmapiStatus.ModsOf(instance), StringComparison.Ordinal)
            || !PcModFolderProbe.HasDirectManifest(__0, __1)) return true;
        PcSmapiStatus.Metrics?.RecordManifestHit();
        __result = false;
        return false;
    }
#endif

    public Game CreateRunner()
    {
        CreateCore();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        _report("正在初始化 SMAPI 与 Mod");
        _runMethod!.Invoke(_core, null);
        _report($"SMAPI 初始化完成（{watch.Elapsed.TotalSeconds:F1} 秒）");
        var runner = _gameField!.GetValue(_core) as Game
            ?? throw new InvalidOperationException("SMAPI 未建立游戏实例。");
        _report("已创建 SMAPI 游戏入口");
        return runner;
    }

    // 在内存中改写经过哈希校验的固定版本，保留原始文件，不使用桌面可执行文件。
    internal static byte[] AdaptEntry(byte[] source, string root, string libraries) =>
        AdaptEntry(source, root, libraries, !PcStartupOptions.Disabled("ModTimings"));

    private static byte[] AdaptEntry(byte[] source, string root, string libraries, bool modTimings)
    {
        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(libraries);
        resolver.AddSearchDirectory(root);
        using var input = new MemoryStream(source);
        using var module = ModuleDefinition.ReadModule(input, new ReaderParameters { AssemblyResolver = resolver });
        static void Replace(Instruction instruction, OpCode code, object? operand = null)
        {
            instruction.OpCode = code;
            instruction.Operand = operand;
        }

        var early = module.GetType("StardewModdingAPI.EarlyConstants").Methods.Single(m => m.Name == ".cctor");
        var code = early.Body.Instructions;
        if (code.Count <= 13 ||
            code[3].Operand is not FieldReference { Name: "<GamePath>k__BackingField" } ||
            code[5].Operand as string != "smapi-internal" ||
            code[10].Operand is not MethodReference { Name: "DetectPlatform" } ||
            code[13].Operand is not FieldReference { Name: "<Platform>k__BackingField" })
            throw new InvalidDataException("SMAPI 路径或平台初始化结构不匹配。");
        Replace(code[0], OpCodes.Ldstr, root);
        Replace(code[1], OpCodes.Nop);
        Replace(code[2], OpCodes.Nop);
        code[5].Operand = libraries;
        // SVL 运行的是 PC Steam 版 Stardew Valley.dll + .NET 10（StructModel、layoutRecipes、
        // 4 参 warpFarmer），并非手机版 APK 或旧版 Mono 4.x XmlTypeMapMember。
        // 将 SMAPI TargetPlatform 固定为 PC POSIX（Linux），避免 SpaceCore 等 Mod 误入手机分支。
        Replace(code[10], OpCodes.Ldstr, "Linux");
        var core = module.GetType(Core);
        PcSmapiLoadPatch.Apply(core, typeof(PcSmapiStatus).GetMethod(nameof(PcSmapiStatus.BeforeLoadStep))!);
        if (modTimings)
        {
            try
            {
                PcSmapiStartupPatch.MeasureMods(module, typeof(PcSmapiStatus).GetMethod(nameof(PcSmapiStatus.TrackMod))!,
                    typeof(PcSmapiStatus).GetMethod(nameof(PcSmapiStatus.BeginMod))!,
                    typeof(PcSmapiStatus).GetMethod(nameof(PcSmapiStatus.EndMod))!);
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException)
            {
                // Discard the whole in-memory module, including any partial hook.
                // The original hash and required compatibility checks still apply.
                PcSmapiLogBuffer.Session?.Write("SVL.Startup", $"Mod timings unavailable: {ex.GetType().Name}");
                return AdaptEntry(source, root, libraries, modTimings: false);
            }
        }
        bool reuse = !PcStartupOptions.Disabled("PixelReuse") && !PcStartupOptions.Disabled("PngWarmup")
            && !PcStartupOptions.Disabled("DirectPixels");
        PcSmapiStartupPatch.Apply(module, typeof(PcSmapiStatus).GetMethod(nameof(PcSmapiStatus.BeginAssetWork))!,
            typeof(PcSmapiStatus).GetMethod(nameof(PcSmapiStatus.EndAssetWork))!,
            typeof(PcSmapiStatus).GetMethod(nameof(PcSmapiStatus.CopyStartupPixels))!,
            typeof(PcSmapiStatus).GetMethod(nameof(PcSmapiStatus.WarmPack))!,
            typeof(PcSmapiStatus).GetMethod(nameof(PcSmapiStatus.OpenPng))!,
            reuse ? typeof(PcSmapiStatus).GetMethod(nameof(PcSmapiStatus.ReusePixels)) : null,
            reuse ? typeof(PcSmapiStatus).GetMethod(nameof(PcSmapiStatus.RememberPixels)) : null,
            directPixels: !PcStartupOptions.Disabled("DirectPixels"));
        var mapPath = module.ImportReference(typeof(PcSmapiStatus).GetMethod(nameof(PcSmapiStatus.ModulePath))!);
        var metadataPath = module.ImportReference(typeof(PcSmapiStatus).GetMethod(nameof(PcSmapiStatus.MetadataPath))!);
        foreach (var type in module.GetTypes().Where(t => t.FullName.StartsWith(
                     "StardewModdingAPI.Framework.ModLoading.PlatformAssemblyMap", StringComparison.Ordinal) ||
                     t.FullName == "StardewModdingAPI.Constants"))
        foreach (var method in type.Methods.Where(m => m.HasBody))
        foreach (var i in method.Body.Instructions)
        {
            if (i.Operand is MethodReference { DeclaringType.FullName: "System.Reflection.Module", Name: "get_FullyQualifiedName" })
                Replace(i, OpCodes.Call, mapPath);
            if (i.Operand is MethodReference { DeclaringType.FullName: "System.Reflection.Assembly", Name: "get_Location" })
                Replace(i, OpCodes.Call, metadataPath);
        }
        var monitor = module.GetType("StardewModdingAPI.Framework.Monitor");
        var log = monitor.Methods.Single(m => m.Name == "Log");
        var il = log.Body.GetILProcessor();
        var first = log.Body.Instructions[0];
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, monitor.Fields.Single(f => f.Name == "Source")));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_2));
        il.InsertBefore(first, il.Create(OpCodes.Call, module.ImportReference(
            typeof(PcSmapiStatus).GetMethod(nameof(PcSmapiStatus.Observe))!)));
        var run = core.Methods.Single(m => m.Name == "RunInteractively");
        var call = run.Body.Instructions.Single(i => i.Operand is MethodReference
            { Name: "Run", DeclaringType.FullName: "Microsoft.Xna.Framework.Game" });
        if (call.Next.Next.Next.Operand is not MethodReference { Name: "Dispose" })
            throw new InvalidDataException("SMAPI 游戏循环入口不匹配。");
        // 桌面 Run 是阻塞式；Android 需先挂载 Surface，不能在 Run 返回时释放 SCore。
        Replace(call, OpCodes.Pop);
        Replace(call.Next, OpCodes.Nop);
        Replace(call.Next.Next, OpCodes.Nop);
        Replace(call.Next.Next.Next, OpCodes.Nop);
        // Android 没有控制台。把初始化错误交给加载页显示，不等待键盘输入。
        var initCatch = run.Body.ExceptionHandlers.First(e => e.HandlerType == ExceptionHandlerType.Catch);
        Replace(initCatch.HandlerStart, OpCodes.Pop);
        Replace(initCatch.HandlerStart.Next, OpCodes.Rethrow);
        foreach (var method in core.Methods.Where(m => m.Name == "Dispose" && m.HasBody))
            foreach (var item in method.Body.Instructions)
                if (item.Operand is MethodReference { Name: "Exit", DeclaringType.FullName: "System.Environment" }
                    or MethodReference { Name: "Dispose", DeclaringType.FullName: "Microsoft.Xna.Framework.Game" })
                    Replace(item, OpCodes.Pop);
        foreach (var method in core.Methods.Where(m => m.Name == "UpdateWindowTitles"))
        {
            method.Body = new Mono.Cecil.Cil.MethodBody(method);
            method.Body.GetILProcessor().Emit(OpCodes.Ret);
        }
        // Android 没有 stdin 控制台。即使旧实例或用户编辑后的 config.user.json 未禁用
        // ListenForConsoleInput，也不能让后台线程调用 Console.ReadLine 触发未捕获的
        // PlatformNotSupportedException 终止整个游戏进程。
        var logManager = module.GetType("StardewModdingAPI.Framework.Logging.LogManager")
            ?? throw new InvalidDataException("SMAPI 日志管理器类型不匹配。");
        var consoleLoop = logManager.Methods.Single(m => m.Name == "RunConsoleInputLoop" &&
            m.ReturnType.MetadataType == MetadataType.Void && m.Parameters.Count == 4);
        consoleLoop.Body = new Mono.Cecil.Cil.MethodBody(consoleLoop);
        consoleLoop.Body.GetILProcessor().Emit(OpCodes.Ret);
        using var adapted = new MemoryStream();
        module.Write(adapted);
        return adapted.ToArray();
    }

    public void Dispose()
    {
        try { _core?.Dispose(); }
        catch (Exception ex) { global::Android.Util.Log.Warn("SVL.PcHost", ex.Message); }
        finally
        {
            PcSmapiStatus.Report = null;
            PcSmapiStatus.FinishIndexes();
            PcSmapiStatus.Metrics = null;
            PcSmapiStatus.BaseDirectory = PcSmapiStatus.InstanceDirectory = PcSmapiStatus.TrialMods = null;
            AssemblyLoadContext.Default.Resolving -= Resolve;
        }
    }
}
