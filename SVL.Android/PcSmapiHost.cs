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

    // MonoGame 由 APK 提供，SMAPI 从内存加载。Cecil 需要的是原始桌面 API
    // 元数据，不能把 APK 内的模块名当作根目录下的 DLL，也不能执行 PC MonoGame。
    public static string MetadataPath(Assembly assembly) => assembly.GetName().Name switch
    {
        "MonoGame.Framework" => Path.Combine(BaseDirectory!, "MonoGame.Framework.dll"),
        "Stardew Valley" => Path.Combine(BaseDirectory!, "Stardew Valley.dll"),
        "StardewModdingAPI" => Path.Combine(InstanceDirectory!, PcSmapiInstance.Entry),
        "SMAPI.Toolkit.CoreInterfaces" => Path.Combine(InstanceDirectory!, "smapi-internal", "SMAPI.Toolkit.CoreInterfaces.dll"),
        _ => throw new NotSupportedException($"SMAPI 请求了不支持的程序集元数据：{assembly.GetName().Name}")
    };

    public static string ModulePath(System.Reflection.Module module) => MetadataPath(module.Assembly);
    // 只把启动阶段传给遮罩；浮窗与实例日志共享消息源，不把 Mod 日志转发给系统 logcat。
    public static void Observe(string source, string? message, int level)
    {
        PcSmapiLogBuffer.Append(source, message, level);
        if (Metrics?.Observe(source, message, level) is { } stage)
            Report?.Invoke(stage);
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
    private Type? _coreType;
    private MethodInfo? _runMethod;
    private FieldInfo? _gameField;

    public PcSmapiHost(string gameRoot, string instance, Action<string> report)
    {
        _instance = instance;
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
    public void PrepareEntry(PcSessionMetrics metrics)
    {
        _report("正在解析 SMAPI 入口程序集");
        PcSmapiStatus.Report = _report;
        PcSmapiStatus.Metrics = metrics;
        PcSmapiStatus.BaseDirectory = PcSmapiInstance.BaseOf(_instance);
        PcSmapiStatus.InstanceDirectory = _instance;
#if SVL_A7_PCSMAPI_HARMONY || SVL_PCSMAPI_HARMONY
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
        global::Android.Util.Log.Info("SVL.PcHost", $"Host Harmony active: {metrics.Harmony}");
#endif
        AssemblyLoadContext.Default.Resolving += Resolve;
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
            [Path.Combine(_instance, "Mods"), false, null], null)!;
        _report($"SMAPI 核心构造完成（{watch.Elapsed.TotalSeconds:F1} 秒）");
    }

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
    internal static byte[] AdaptEntry(byte[] source, string root, string libraries)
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
            PcSmapiStatus.Metrics = null;
            PcSmapiStatus.BaseDirectory = PcSmapiStatus.InstanceDirectory = null;
            AssemblyLoadContext.Default.Resolving -= Resolve;
        }
    }
}
