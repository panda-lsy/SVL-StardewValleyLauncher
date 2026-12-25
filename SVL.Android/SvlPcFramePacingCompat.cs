using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Xna.Framework;
using SVL.Core.Platform.Services;
#if SVL_A7_PCSMAPI_HARMONY || SVL_PCSMAPI_HARMONY
using HarmonyLib;
#endif

namespace SVL.Android;

/// <summary>
/// Android MonoGame 帧率上限与垂直同步（EGL eglSwapInterval）运行时控制层：
/// 1) 始终保持 Stardew Valley 的 DoUpdate 固定在 60 Hz，避免高刷加速或低帧变慢；
/// 2) 支持实时切换 30/45/60/90/120/无上限 渲染帧率；
/// 3) 直接通过 libEGL.so!eglSwapInterval 在 GL 渲染线程控制垂直同步开关（补齐 MonoGame Android 忽略 SynchronizeWithVerticalRetrace 的缺失）。
/// </summary>
internal static class SvlPcFramePacingCompat
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr EglGetCurrentDisplayFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EglSwapIntervalFn(IntPtr display, int interval);

    private static int _maxFps = 60;
    private static int _vsyncEnabled = 1;
    private static int _vsyncDirty = 1;
    private static long _retryVSyncAfter;
    private static bool _reportedVSyncFailure;
    private static bool _installed;
    private static Action<string>? _log;

    private static IntPtr _libEgl;
    private static EglGetCurrentDisplayFn? _eglGetCurrentDisplay;
    private static EglSwapIntervalFn? _eglSwapInterval;

    private static readonly PcFramePacingController Pacer = new();
    private static TimeSpan _drawTotalGameTime;
    private static bool _wasCustomPacing;

    private static Action<Game, GameTime>? _doUpdate;
    private static Action<Game, GameTime>? _doDraw;

    public static int MaxFps => PcDisplayOptions.NormalizeMaxFps(Volatile.Read(ref _maxFps));
    public static bool VSyncEnabled => Volatile.Read(ref _vsyncEnabled) != 0;

    public static void Configure(int maxFps, bool vsyncEnabled)
    {
        var normalized = PcDisplayOptions.NormalizeMaxFps(maxFps);
        Volatile.Write(ref _maxFps, normalized);
        var nextVsync = vsyncEnabled ? 1 : 0;
        var prevVsync = Interlocked.Exchange(ref _vsyncEnabled, nextVsync);
        if (prevVsync != nextVsync) MarkVSyncDirty();
    }

    public static void MarkVSyncDirty()
    {
        Volatile.Write(ref _retryVSyncAfter, 0);
        Volatile.Write(ref _vsyncDirty, 1);
    }

    public static void EnsureInstalled(Action<string> log)
    {
        _log = log;
        SvlPcShaderPacing.SetFrameLogger(log);
        if (_installed) return;

        try
        {
            if (NativeLibrary.TryLoad("libEGL.so", out _libEgl))
            {
                if (NativeLibrary.TryGetExport(_libEgl, "eglGetCurrentDisplay", out var getDispPtr) && getDispPtr != IntPtr.Zero)
                    _eglGetCurrentDisplay = Marshal.GetDelegateForFunctionPointer<EglGetCurrentDisplayFn>(getDispPtr);
                if (NativeLibrary.TryGetExport(_libEgl, "eglSwapInterval", out var swapPtr) && swapPtr != IntPtr.Zero)
                    _eglSwapInterval = Marshal.GetDelegateForFunctionPointer<EglSwapIntervalFn>(swapPtr);
            }

            _doUpdate = CompileGameTimeMethod("DoUpdate");
            _doDraw = CompileGameTimeMethod("DoDraw");

#if SVL_A7_PCSMAPI_HARMONY || SVL_PCSMAPI_HARMONY
            var harmony = new Harmony("io.qzz.svl.frame-pacing");

            var tickMethod = typeof(Game).GetMethod(nameof(Game.Tick), BindingFlags.Instance | BindingFlags.Public);
            var tickPrefix = typeof(SvlPcFramePacingCompat).GetMethod(nameof(PrefixGameTick),
                BindingFlags.Static | BindingFlags.NonPublic);
            if (tickMethod is not null && tickPrefix is not null && _doUpdate is not null && _doDraw is not null)
            {
                harmony.Patch(tickMethod, prefix: new HarmonyMethod(tickPrefix));
                log("Patched Game.Tick for simulation-safe FPS cap (30/45/60/90/120/unlimited).");
            }

            var gameViewType = typeof(Game).Assembly.GetType("Microsoft.Xna.Framework.MonoGameAndroidGameView", throwOnError: false);
            // The stock Android SyncContext.Send constructs a Handler, runnable
            // and ManualResetEvent per frame. Scope the replacement to this loop.
            var worker = gameViewType?.GetMethod("WorkerThreadFrameDispatcher",
                BindingFlags.Instance | BindingFlags.NonPublic, [typeof(SynchronizationContext)]);
            if (worker is not null)
            {
                const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
                var hooks = typeof(SvlPcFramePacingCompat);
                harmony.Patch(worker,
                    prefix: new HarmonyMethod(hooks.GetMethod(nameof(BeginFrameLoop), flags)),
                    finalizer: new HarmonyMethod(hooks.GetMethod(nameof(EndFrameLoop), flags)));
            }
            var createSurface = gameViewType?.GetMethod("CreateGLSurface", BindingFlags.Instance | BindingFlags.NonPublic);
            var surfacePostfix = typeof(SvlPcFramePacingCompat).GetMethod(nameof(PostfixCreateGLSurface),
                BindingFlags.Static | BindingFlags.NonPublic);
            if (createSurface is not null && surfacePostfix is not null)
            {
                harmony.Patch(createSurface, postfix: new HarmonyMethod(surfacePostfix));
                log("Patched MonoGameAndroidGameView.CreateGLSurface for EGL VSync application.");
            }
#endif
            _installed = true;
            Volatile.Write(ref _vsyncDirty, 1);
            log($"SvlPcFramePacingCompat installed (EGLSwapInterval={_eglSwapInterval is not null}, MaxFps={MaxFps}, VSync={VSyncEnabled}).");
        }
        catch (Exception ex)
        {
            log($"SvlPcFramePacingCompat init failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 必须在 GL 渲染线程调用（例如 FirstFrame.Draw 或 CreateGLSurface Postfix）。
    /// 无变更时仅一次 Volatile 读取，几乎零开销。
    /// </summary>
    public static void ApplyVSyncOnRenderThreadIfNeeded(Game? game = null)
    {
        if (Volatile.Read(ref _vsyncDirty) == 0)
            return;

        if (Environment.TickCount64 < Volatile.Read(ref _retryVSyncAfter) ||
            Interlocked.Exchange(ref _vsyncDirty, 0) == 0) return;
        if (_eglGetCurrentDisplay is null || _eglSwapInterval is null)
        {
            _log?.Invoke("EGL swap interval unavailable; keeping system default.");
            return;
        }

        try
        {
            var display = _eglGetCurrentDisplay();
            if (display == IntPtr.Zero)
            {
                MarkVSyncDirty();
                return;
            }

            var vsync = Volatile.Read(ref _vsyncEnabled) != 0;
            var interval = vsync ? 1 : 0;
            if (_eglSwapInterval(display, interval) == 0)
            {
                RetryVSync($"eglSwapInterval({interval}) returned EGL_FALSE");
                return;
            }
            _reportedVSyncFailure = false;
            SyncManagedVSyncState(game, vsync);
            _log?.Invoke($"EGL eglSwapInterval({interval}) applied (VSync={vsync}).");
        }
        catch (Exception ex)
        {
            RetryVSync($"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void RetryVSync(string reason)
    {
        Volatile.Write(ref _retryVSyncAfter, Environment.TickCount64 + 2000);
        Volatile.Write(ref _vsyncDirty, 1);
        if (_reportedVSyncFailure) return;
        _reportedVSyncFailure = true;
        _log?.Invoke($"EGL VSync not applied, will retry: {reason}");
    }

    private static void SyncManagedVSyncState(Game? game, bool vsync)
    {
        if (game is null) return;
        try
        {
            var mgr = game.Services.GetService(typeof(IGraphicsDeviceManager)) as GraphicsDeviceManager;
            if (mgr is not null && mgr.SynchronizeWithVerticalRetrace != vsync)
                mgr.SynchronizeWithVerticalRetrace = vsync;
        }
        catch
        {
        }
    }

    private static Action<Game, GameTime>? CompileGameTimeMethod(string name)
    {
        try
        {
            var method = typeof(Game).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic, [typeof(GameTime)]);
            if (method is null) return null;
            var gameParam = Expression.Parameter(typeof(Game), "game");
            var timeParam = Expression.Parameter(typeof(GameTime), "time");
            return Expression.Lambda<Action<Game, GameTime>>(
                Expression.Call(gameParam, method, timeParam), gameParam, timeParam).Compile();
        }
        catch
        {
            return null;
        }
    }

#if SVL_A7_PCSMAPI_HARMONY || SVL_PCSMAPI_HARMONY
    private sealed class FrameLoopState : IDisposable
    {
        public PcFrameDispatchContext? Dispatcher;
        public bool RestoreBackground;

        public void Dispose()
        {
            Dispatcher?.Dispose();
            Dispatcher = null;
            if (RestoreBackground)
            {
                try { Thread.CurrentThread.IsBackground = true; }
                catch { }
                RestoreBackground = false;
            }
        }
    }

    private static bool TrySyncStardewMainThreadId(int threadId)
    {
        try
        {
            var stardew = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "Stardew Valley", StringComparison.Ordinal));
            var field = stardew?.GetType("StardewValley.DebugTools", throwOnError: false)?
                .GetField("_mainThreadId", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (field is null) return false;
            field.SetValue(null, threadId);
            return true;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"DebugTools._mainThreadId sync failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static void BeginFrameLoop(ref SynchronizationContext __0, out FrameLoopState? __state)
    {
        var state = new FrameLoopState();
        if (Game.Activity is { RenderOnUIThread: false })
        {
            var current = Thread.CurrentThread;
            if (current.IsBackground)
            {
                try
                {
                    current.IsBackground = false;
                    state.RestoreBackground = true;
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"Failed to promote game loop thread to foreground: {ex.GetType().Name}: {ex.Message}");
                }
            }
            var tid = current.ManagedThreadId;
            var syncedDebugTools = TrySyncStardewMainThreadId(tid);
            _log?.Invoke($"Background game loop thread ready (tid={tid}, IsBackground={current.IsBackground}, debugToolsMainTidSynced={syncedDebugTools}).");
            __state = state;
            return;
        }

        __state = null;
        if (__0?.GetType().FullName != "Android.App.SyncContext" ||
            global::Android.OS.Looper.MainLooper is not { } main) return;
        state.Dispatcher = new PcFrameDispatchContext(main);
        __0 = state.Dispatcher;
        __state = state;
        _log?.Invoke("Reusable Android frame dispatcher active.");
    }

    private static void EndFrameLoop(FrameLoopState? __state)
    {
        if (__state?.RestoreBackground == true)
            _log?.Invoke("Background game loop exited.");
        __state?.Dispose();
    }

    private static void PostfixCreateGLSurface()
    {
        // Apply on the next Draw, when the Surface is current and the game is known.
        MarkVSyncDirty();
    }

    private static bool PrefixGameTick(
        Game __instance,
        ref System.Diagnostics.Stopwatch? ____gameTimer,
        ref TimeSpan ____accumulatedElapsedTime,
        ref long ____previousTicks,
        ref TimeSpan ____maxElapsedTime,
        GameTime ____gameTime,
        ref int ____updateFrameLag,
        ref bool ____suppressDraw,
        ref bool ____shouldExit)
    {
        // Use the same bounded fixed-step catch-up even at 60 Hz without shaders.
        if (!__instance.IsActive ||
            !__instance.IsFixedTimeStep ||
            ____shouldExit ||
            _doUpdate is null ||
            _doDraw is null)
        {
            if (_wasCustomPacing)
            {
                _wasCustomPacing = false;
                Pacer.Reset();
            }
            return true;
        }

        if (____gameTimer is null)
        {
            ____gameTimer = new System.Diagnostics.Stopwatch();
            ____gameTimer.Start();
        }

        if (!_wasCustomPacing)
        {
            _wasCustomPacing = true;
            Pacer.Reset(____gameTimer.Elapsed.Ticks);
            _drawTotalGameTime = ____gameTime.TotalGameTime;
        }

        var fixedStepTicks = __instance.TargetElapsedTime.Ticks;
        var maxElapsedTicks = ____maxElapsedTime.Ticks;

        while (true)
        {
            if (!__instance.IsActive || ____shouldExit)
                return true;

            var liveCap = Volatile.Read(ref _maxFps);
            var currentTicks = ____gameTimer.Elapsed.Ticks;
            var deltaTicks = currentTicks - ____previousTicks;
            if (deltaTicks > 0)
                ____accumulatedElapsedTime += TimeSpan.FromTicks(deltaTicks);
            ____previousTicks = currentTicks;

            var accTicks = ____accumulatedElapsedTime.Ticks;
            var decision = Pacer.Step(
                currentTicks,
                ref accTicks,
                fixedStepTicks,
                maxElapsedTicks,
                liveCap);
            ____accumulatedElapsedTime = TimeSpan.FromTicks(accTicks);

            if (decision.ShouldWait)
            {
                if (decision.SleepMs > 0)
                    Thread.Sleep(decision.SleepMs);
                else
                    Thread.Yield();
                continue;
            }

            if (decision.UpdateSteps > 0)
            {
                var updateStart = System.Diagnostics.Stopwatch.GetTimestamp();
                var updateAllocStart = GC.GetAllocatedBytesForCurrentThread();
                var fixedStep = __instance.TargetElapsedTime;
                ____gameTime.ElapsedGameTime = fixedStep;
                var stepsExecuted = 0;
                for (var i = 0; i < decision.UpdateSteps && !____shouldExit; i++)
                {
                    ____gameTime.TotalGameTime += fixedStep;
                    stepsExecuted++;
                    _doUpdate(__instance, ____gameTime);
                }

                ____updateFrameLag += Math.Max(0, stepsExecuted - 1);
                if (____gameTime.IsRunningSlowly)
                {
                    if (____updateFrameLag == 0)
                        ____gameTime.IsRunningSlowly = false;
                }
                else if (____updateFrameLag >= 5)
                {
                    ____gameTime.IsRunningSlowly = true;
                }

                if (stepsExecuted == 1 && ____updateFrameLag > 0)
                    ____updateFrameLag--;

                ____gameTime.ElapsedGameTime = TimeSpan.FromTicks(fixedStep.Ticks * stepsExecuted);
                SvlPcShaderPacing.RecordUpdateWithAlloc(updateStart, updateAllocStart);
            }

            if (____shouldExit)
            {
                // 跳过原生 Tick 的等待/Update/Draw，直接走 MonoGame 的 OnExiting/UnloadContent/EndRun。
                ____accumulatedElapsedTime = __instance.TargetElapsedTime;
                ____suppressDraw = true;
                return true;
            }

            if (____suppressDraw)
            {
                ____suppressDraw = false;
            }
            else if (decision.ShouldDraw)
            {
                var drawElapsed = TimeSpan.FromTicks(Math.Max(1L, decision.DrawElapsedTicks));
                var nextDrawTotal = _drawTotalGameTime + drawElapsed;
                if (nextDrawTotal < ____gameTime.TotalGameTime)
                    nextDrawTotal = ____gameTime.TotalGameTime;
                if (nextDrawTotal <= _drawTotalGameTime)
                    nextDrawTotal = _drawTotalGameTime + TimeSpan.FromTicks(1);
                _drawTotalGameTime = nextDrawTotal;

                // Game1._update keeps this same object in Game1.currentGameTime.
                // DynamicShader reads that reference, not the argument to Draw.
                var logicTotal = ____gameTime.TotalGameTime;
                var logicElapsed = ____gameTime.ElapsedGameTime;
                try
                {
                    ____gameTime.ElapsedGameTime = drawElapsed;
                    ____gameTime.TotalGameTime = _drawTotalGameTime;
                    SvlPcShaderPacing.BeforeDraw();
                    var start = System.Diagnostics.Stopwatch.GetTimestamp();
                    _doDraw(__instance, ____gameTime);
                    SvlPcShaderPacing.AfterDraw(start);
                }
                finally
                {
                    ____gameTime.ElapsedGameTime = logicElapsed;
                    ____gameTime.TotalGameTime = logicTotal;
                }
            }

            return false;
        }
    }
#endif
}
