#if SVL_A7_PCSMAPI_HARMONY || SVL_PCSMAPI_HARMONY
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>
/// 将 Mod 通过 SDL2!SDL_GL_GetProcAddress 解析 GL 函数指针的调用（如 DynamicShader 的 GlProc）
/// 重定向到 Android libGLESv3.so / eglGetProcAddress，并在 SingleChannelTarget.TryLoad 后
/// 替换为托管 glTexParameteriv 委托以拆分 GL_TEXTURE_SWIZZLE_RGBA -> GL_TEXTURE_SWIZZLE_{R,G,B,A}
/// （避免 Mono 对跨委托类型的反向 P/Invoke 指针抛出 InvalidCastException）。
/// </summary>
internal static class SvlPcAndroidGlCompat
{
    private const uint GlTextureSwizzleRgba = 0x8E46;
    private const uint GlTextureSwizzleR = 0x8E42;
    private const uint GlFramebuffer = 0x8D40;
    private const int GlColorAttachment0 = 0x8CE0;
    private const int GlColorAttachment1 = 0x8CE1;
    private const int GlDepthAttachment = 0x8D00;
    private const int GlStencilAttachment = 0x8D20;

#if SVL_PC_PREVIEW
    private const uint GlVendor = 0x1F00;
    private const uint GlRenderer = 0x1F01;
    private const uint GlVersion = 0x1F02;
    private const uint GlExtensions = 0x1F03;
    private const uint GlShadingLanguageVersion = 0x8B8C;
    private const uint GlNumExtensions = 0x821D;
    private const uint GlMaxDrawBuffers = 0x8824;
    private const uint GlMaxColorAttachments = 0x8CDF;
#endif

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr EglGetProcAddressFn([MarshalAs(UnmanagedType.LPUTF8Str)] string procName);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlTexParameteriFn(uint target, uint pname, int param);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlTexParameterivFn(uint target, uint pname, IntPtr paramsPtr);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlInvalidateFramebufferFn(uint target, int numAttachments, IntPtr attachments);

#if SVL_PC_PREVIEW
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr GlGetStringFn(uint name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr GlGetStringiFn(uint name, uint index);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlGetIntegervFn(uint pname, out int data);
#endif

    private static bool _installed;
    private static readonly HashSet<string> PatchedAssemblies = new(StringComparer.Ordinal);
    private static readonly object Sync = new();
    private static Action<string>? _log;

    private static IntPtr _libGles;
    private static IntPtr _libEgl;
    private static EglGetProcAddressFn? _eglGetProcAddress;
    private static GlTexParameteriFn? _glTexParameteri;
    private static GlTexParameterivFn? _realGlTexParameteriv;
    private static GlInvalidateFramebufferFn? _glInvalidateFramebuffer;
    private static IntPtr _attColor0;
    private static IntPtr _attColor01;
    private static IntPtr _attDepthStencil;
    private static bool _presentTimerPatched;
    private static FieldInfo? _singleChannelTexParamIvField;
    private static Type? _singleChannelTexParamIvType;
    private static Delegate? _installedSwizzleDelegate;
    private static bool _renderTargetFeedbackGuardPatched;
    private static int _feedbackLoopDetachedCount;
    private static readonly Func<TextureCollection, Texture[]?>? GetBoundTexturesArray = BuildBoundTexturesGetter();

    // DynamicShader.DrawBelowBuildingsToScreen 后置清理委托（解除 UpperShadowTexture 与 Textures[1] 绑定）
    private static Func<object?>? _getActiveRenderRuntime;
    private static Func<object, object?>? _getGraphicsResources;
    private static Func<object, object?>? _getParameterBus;
    private static Func<object, GraphicsDevice?>? _getResourcesDevice;
    private static Func<object, Texture2D?>? _getUpperTarget;
    private static Action<object, Texture2D?>? _setUpperShadow;
    private static int _belowBuildingsCleanupLogged;

    // 稳态 30 Hz 水面倒影节流器与 Game1/WaterReflection 预编译读取委托
    private static readonly PcWaterReflectionPacer WaterPacer = new();
    private static Func<GraphicsDevice?>? _getGameGraphicsDevice;
    private static Func<object?>? _getCurrentLocation;
    private static Func<(int X, int Y, int Width, int Height, bool TakingScreenshot)>? _readWaterGameState;
    private static Func<object, (Texture2D? Surface, object? PreparedLocation, Microsoft.Xna.Framework.Rectangle PreparedBounds)>? _readWaterScreenState;
    private static bool _game1AccessorsBound;
    private static int _waterThrottleLogged;

    // 钓鱼透视锚定（鱼竿 / 鱼线 / 渔获气泡 / 手持鱼 / 蓄力条）预编译委托与线程局部状态
    private readonly record struct FishingRodState(
        object? LastUser,
        bool FishCaught,
        bool IsTimingCast,
        float CastingChosenCountdown,
        bool IsReeling,
        float EffectiveBobberY);

    private readonly record struct FishingToolAnchorState(
        object? Perspective,
        SpriteBatch? Batch,
        int StartCount,
        float FarmerGroundY);

    private struct FishingLineContext
    {
        public object? Perspective;
        public SpriteBatch? Batch;
        public float FarmerGroundY;
        public float BobberGroundY;
        public bool IsReeling;
        public int LineSegmentIndex;
    }

    private readonly record struct FishingRodDrawAnchorState(
        object? Perspective,
        SpriteBatch? Batch,
        int StartCount,
        float FarmerGroundY,
        bool AnchorWholeDraw,
        bool PrevLineActive,
        FishingLineContext PrevLineCtx);

    private static Func<object?>? _getActivePerspective;
    private static Func<object, bool>? _isPerspectiveProjectionActive;
    private static Func<object, SpriteBatch, int>? _getPerspectivePendingQuads;
    private static Action<object, SpriteBatch, int, float>? _anchorPerspectiveUprights;
    private static Func<SpriteBatch?>? _getGameSpriteBatch;
    private static Func<object, float>? _getFarmerStandingY;
    private static Func<object, object?>? _getFarmerCurrentTool;
    private static Type? _fishingRodType;
    private static Func<object, FishingRodState>? _readFishingRodState;
    private static Action<int, int, int, int, SpriteBatch, Microsoft.Xna.Framework.Color, float, int>? _invokeDrawLine;
    private static int _fishingAnchorLogged;

    [ThreadStatic]
    private static int _lastFishingRodDrawEndCount;

    [ThreadStatic]
    private static bool _fishingLineActive;

    [ThreadStatic]
    private static FishingLineContext _fishingLineCtx;

    [ThreadStatic]
    private static bool _inSubdividedFishingLine;

#if SVL_PC_PREVIEW
    private static GlGetStringFn? _glGetString;
    private static GlGetStringiFn? _glGetStringi;
    private static GlGetIntegervFn? _glGetIntegerv;
    private static int _glDriverCapsLogged;
    private static int _mgCapsLogged;
    private static int _sctFailLogged;
#endif

    public static void EnsureInstalled(Action<string> log)
    {
        if (_installed) return;
        _log = log;
        try
        {
            NativeLibrary.TryLoad("libGLESv3.so", out _libGles);
            if (NativeLibrary.TryLoad("libEGL.so", out _libEgl) &&
                NativeLibrary.TryGetExport(_libEgl, "eglGetProcAddress", out var eglAddr))
            {
                _eglGetProcAddress = Marshal.GetDelegateForFunctionPointer<EglGetProcAddressFn>(eglAddr);
            }

            var texParamI = ResolveRaw("glTexParameteri");
            if (texParamI != IntPtr.Zero)
                _glTexParameteri = Marshal.GetDelegateForFunctionPointer<GlTexParameteriFn>(texParamI);

            var texParamIv = ResolveRaw("glTexParameteriv");
            if (texParamIv != IntPtr.Zero)
                _realGlTexParameteriv = Marshal.GetDelegateForFunctionPointer<GlTexParameterivFn>(texParamIv);

            var invalidateFb = ResolveRaw("glInvalidateFramebuffer");
            if (invalidateFb != IntPtr.Zero)
            {
                _glInvalidateFramebuffer = Marshal.GetDelegateForFunctionPointer<GlInvalidateFramebufferFn>(invalidateFb);
                _attColor0 = AllocIntArray(GlColorAttachment0);
                _attColor01 = AllocIntArray(GlColorAttachment0, GlColorAttachment1);
                _attDepthStencil = AllocIntArray(GlDepthAttachment, GlStencilAttachment);
            }

#if SVL_PC_PREVIEW
            var getStr = ResolveRaw("glGetString");
            if (getStr != IntPtr.Zero)
                _glGetString = Marshal.GetDelegateForFunctionPointer<GlGetStringFn>(getStr);

            var getStri = ResolveRaw("glGetStringi");
            if (getStri != IntPtr.Zero)
                _glGetStringi = Marshal.GetDelegateForFunctionPointer<GlGetStringiFn>(getStri);

            var getIntv = ResolveRaw("glGetIntegerv");
            if (getIntv != IntPtr.Zero)
                _glGetIntegerv = Marshal.GetDelegateForFunctionPointer<GlGetIntegervFn>(getIntv);
#endif

            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
            foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies())
                TryPatchAssembly(loaded);

            InstallRenderTargetFeedbackGuard(log);
            InstallEngineProfilerHooks(log);
            SvlPcGlesFastPath.EnsureInstalled(ResolveRaw, log);
            InstallPresentTimer(log);

            _installed = true;
            log($"SvlPcAndroidGlCompat installed (GLESv3={_libGles != IntPtr.Zero}, EGL={_eglGetProcAddress is not null}, TexParamI={_glTexParameteri is not null}, InvalidateFb={_glInvalidateFramebuffer is not null}, FboGuard={_renderTargetFeedbackGuardPatched}, PresentTimer={_presentTimerPatched}).");
        }
        catch (Exception ex)
        {
            log($"SvlPcAndroidGlCompat init failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void OnAssemblyLoad(object? sender, AssemblyLoadEventArgs args)
    {
        TryPatchAssembly(args.LoadedAssembly);
    }

    private static void TryPatchAssembly(Assembly assembly)
    {
        var name = assembly.GetName().Name;
        if (string.IsNullOrEmpty(name)) return;
        if (name == "StardewModdingAPI")
        {
            lock (Sync)
            {
                if (!PatchedAssemblies.Add(name)) return;
            }
            InstallSmapiRenderFrameCompatHooks(assembly);
            return;
        }
        if (name == "SpaceCore")
        {
            lock (Sync)
            {
                if (!PatchedAssemblies.Add(name)) return;
            }
            InstallSpaceCoreCompatHooks(assembly);
            return;
        }
        if (name == "PelipperTown.Mod")
        {
            lock (Sync)
            {
                if (!PatchedAssemblies.Add(name)) return;
            }
            InstallPelipperTownCompatHooks(assembly);
            return;
        }
        if (name is not ("DynamicShader" or "DynamicShader.Core"))
            return;

        lock (Sync)
        {
            if (!PatchedAssemblies.Add(name)) return;
        }

        try
        {
            var harmony = new Harmony("io.qzz.svl.android-gl-compat." + name);
            if (name == "DynamicShader")
            {
                // Only shader profiling needs per-World/HUD timings. Don't rewrite the two
                // large Game1 draw methods during startup of every non-shader modpack.
                var gameAssembly = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => a.GetName().Name == "Stardew Valley");
                if (gameAssembly is not null) InstallGameEngineProfilerHooks(gameAssembly);
                InstallFishingCatchFix(harmony);
                InstallFishingPerspectiveAnchorFix(harmony, assembly);
            }
            InstallShaderPacing(harmony, assembly);
            InstallTbdrOptimizationsAndStageTimers(harmony, assembly, name);

            var glProcType = assembly.GetType("DynamicShader.Core.Rendering.GlProc", throwOnError: false);
            var addressMethod = glProcType?.GetMethod("Address",
                BindingFlags.Public | BindingFlags.Static, [typeof(string)]);
            if (addressMethod is not null)
            {
                var prefix = typeof(SvlPcAndroidGlCompat).GetMethod(nameof(PrefixGlProcAddress),
                    BindingFlags.NonPublic | BindingFlags.Static);
                harmony.Patch(addressMethod, prefix: new HarmonyMethod(prefix));
                _log?.Invoke($"Patched {name}!DynamicShader.Core.Rendering.GlProc.Address -> libGLESv3/EGL.");
            }

            // 在 SingleChannelTarget.TryLoad 完成后替换 _texParameteriv 为类型匹配的托管委托，
            // 将 GL_TEXTURE_SWIZZLE_RGBA 拆分为 4 次 glTexParameteri 调用。
            var sctType = assembly.GetType("DynamicShader.Core.Rendering.SingleChannelTarget", throwOnError: false);
            var tryLoad = sctType?.GetMethod("TryLoad",
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static, [typeof(string).MakeByRefType()]);
            _singleChannelTexParamIvField = sctType?.GetField("_texParameteriv",
                BindingFlags.NonPublic | BindingFlags.Static);
            _singleChannelTexParamIvType = sctType?.GetNestedType("TexParameterivFn",
                BindingFlags.Public | BindingFlags.NonPublic);
            if (tryLoad is not null && _singleChannelTexParamIvField is not null && _singleChannelTexParamIvType is not null)
            {
                var postfix = typeof(SvlPcAndroidGlCompat).GetMethod(nameof(PostfixSingleChannelTryLoad),
                    BindingFlags.NonPublic | BindingFlags.Static);
                harmony.Patch(tryLoad, postfix: new HarmonyMethod(postfix));
                _log?.Invoke($"Patched {name}!SingleChannelTarget.TryLoad for ES 3.0 swizzle proxy.");
            }

            // 在移动端 TBDR（Adreno/Mali）上，对 PreserveContents 阴影 RT 做局部 quad 清屏会触发完整 DDR->GMEM tile load
            // 且在行走时可能残留未清理边界；强制改为硬件全清屏（glClear），避免闪屏与额外带宽开销。
            try
            {
                var regionClearType = assembly.GetType("DynamicShader.Core.Rendering.RenderTargetRegionClearer", throwOnError: false);
                var clearMethod = regionClearType?.GetMethod("Clear",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (clearMethod is not null)
                {
                    var prefix = typeof(SvlPcAndroidGlCompat).GetMethod(nameof(PrefixRegionClearForceFull),
                        BindingFlags.NonPublic | BindingFlags.Static);
                    harmony.Patch(clearMethod, prefix: new HarmonyMethod(prefix));
                    _log?.Invoke($"Patched {name}!RenderTargetRegionClearer.Clear for 7 transient TBDR full clears.");
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"RenderTargetRegionClearer patch failed for {name}: {ex.GetType().Name}: {ex.Message}");
            }

            // All three providers share EnablePlayerShadow. A nearby NPC must
            // not reactivate the lower pass on entering a town or river scene.
            foreach (var provider in new[] { "FarmerShadowProvider", "FarmerArmShadowProvider", "NpcShadowProvider" })
            {
                try
                {
                    var build = assembly.GetType("DynamicShader.Core.Providers." + provider)?.GetMethod(
                        "TryBuild", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (build is null) continue;
                    var transpiler = typeof(SvlPcAndroidGlCompat).GetMethod(nameof(UseNormalFarmerShadow),
                        BindingFlags.NonPublic | BindingFlags.Static);
                    harmony.Patch(build, transpiler: new HarmonyMethod(transpiler));
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"Character shadow fallback {provider}: {ex.Message}");
                }
            }

            try
            {
                var shadowDrawerType = assembly.GetType("DynamicShader.Core.Rendering.ShadowDrawer", throwOnError: false);
                var drawBelowMethod = shadowDrawerType?.GetMethod("DrawBelowBuildingsToScreen",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (drawBelowMethod is not null && BindBelowBuildingsCleanupAccessors(assembly))
                {
                    var postfix = typeof(SvlPcAndroidGlCompat).GetMethod(nameof(PostfixDrawBelowBuildingsToScreen),
                        BindingFlags.NonPublic | BindingFlags.Static);
                    harmony.Patch(drawBelowMethod, postfix: new HarmonyMethod(postfix));
                    _log?.Invoke($"Patched {name}!ShadowDrawer.DrawBelowBuildingsToScreen to clear UpperShadowTexture & Textures[1].");
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"ShadowDrawer.DrawBelowBuildingsToScreen patch failed for {name}: {ex.GetType().Name}: {ex.Message}");
            }

#if SVL_PC_PREVIEW
            InstallReadOnlySingleChannelFailureHook(harmony, assembly, name);
#endif
        }
        catch (Exception ex)
        {
            _log?.Invoke($"GlProc patch failed for {name}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void InstallSpaceCoreCompatHooks(Assembly assembly)
    {
        try
        {
            var patchType = assembly.GetType("SpaceCore.Patches.AnimatedSpriteDrawExtrasPatch3", throwOnError: false);
            var transpiler = patchType?.GetMethod(
                "Transpiler",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                [typeof(IEnumerable<CodeInstruction>), typeof(ILGenerator), typeof(MethodBase)]);
            if (transpiler is null)
            {
                _log?.Invoke("SpaceCore NPC.draw IL compat skipped: AnimatedSpriteDrawExtrasPatch3.Transpiler not found.");
                return;
            }

            var postfix = typeof(SvlPcAndroidGlCompat).GetMethod(
                nameof(PostfixSpaceCoreNpcDrawTranspiler),
                BindingFlags.NonPublic | BindingFlags.Static);
            var harmony = new Harmony("io.qzz.svl.android-spacecore-compat");
            harmony.Patch(transpiler, postfix: new HarmonyMethod(postfix));
            _log?.Invoke("Patched SpaceCore!AnimatedSpriteDrawExtrasPatch3.Transpiler for ECMA-335 int32*float32 mul compat.");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"SpaceCore NPC.draw IL compat patch failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void PostfixSpaceCoreNpcDrawTranspiler(ref IEnumerable<CodeInstruction> __result)
    {
        if (__result is null) return;
        var list = __result as List<CodeInstruction> ?? __result.ToList();
        var descriptors = new IlOpDescriptor[list.Count];
        for (var i = 0; i < list.Count; i++)
        {
            var ins = list[i];
            descriptors[i] = new IlOpDescriptor(
                ins.opcode,
                ins.operand is LocalBuilder lb && lb.LocalType == typeof(float));
        }

        var sites = PcHarmonyIlPatchMath.FindInt32TimesSingleMulSites(descriptors);
        if (sites.Count == 0) return;

        for (var s = sites.Count - 1; s >= 0; s--)
        {
            var idx = sites[s];
            list.Insert(idx + 2, new CodeInstruction(OpCodes.Conv_I4));
            var convR4 = new CodeInstruction(OpCodes.Conv_R4);
            convR4.MoveLabelsFrom(list[idx]);
            convR4.MoveBlocksFrom(list[idx]);
            list.Insert(idx, convR4);
        }

        __result = list;
        _log?.Invoke($"SpaceCore NPC.draw IL compat fixed {sites.Count} int32*float32 mul site(s).");
    }

    private static bool PrefixGlProcAddress(string name, ref IntPtr __result)
    {
        __result = ResolveRaw(name);
        return false;
    }

    private static void PostfixSingleChannelTryLoad(bool __result)
    {
        if (!__result || _glTexParameteri is null ||
            _singleChannelTexParamIvField is null || _singleChannelTexParamIvType is null)
            return;

        try
        {
            if (_installedSwizzleDelegate is not null &&
                ReferenceEquals(_singleChannelTexParamIvField.GetValue(null), _installedSwizzleDelegate))
            {
#if SVL_PC_PREVIEW
                LogGlDriverCapabilitiesOnce();
#endif
                return;
            }

            var managed = typeof(SvlPcAndroidGlCompat).GetMethod(nameof(ManagedTexParameteriv),
                BindingFlags.NonPublic | BindingFlags.Static)!;
            var typedDelegate = Delegate.CreateDelegate(_singleChannelTexParamIvType, managed);
            _singleChannelTexParamIvField.SetValue(null, typedDelegate);
            _installedSwizzleDelegate = typedDelegate;
            _log?.Invoke("Installed SingleChannelTarget ES 3.0 swizzle delegate.");
#if SVL_PC_PREVIEW
            LogGlDriverCapabilitiesOnce();
#endif
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Failed to install swizzle delegate: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void InstallShaderPacing(Harmony harmony, Assembly assembly)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic;
        const string ns = "DynamicShader.Core.Rendering.";
        try
        {
            var world = assembly.GetType(ns + "Pipeline.FramePipeline")?.GetMethod("OnWorldDrawn", flags);
            if (world is null) return;
            void Gate(string renderer, string method, string hook)
            {
                var target = assembly.GetType(ns + renderer)?.GetMethod(method, flags);
                if (target?.ReturnType != typeof(bool)) throw new MissingMethodException(renderer, method);
                harmony.Patch(target, postfix: new HarmonyMethod(typeof(SvlPcAndroidGlCompat).GetMethod(hook, flags)));
            }

            // Apply to renderer decisions only. Neither GMCM nor the persisted
            // DynamicShader settings see a different value during a slowdown.
            Gate("DepthOfFieldRenderer", "get_Enabled", nameof(FilterBlur));
            Gate("SceneLightingRenderer", "get_Enabled", nameof(FilterLighting));
            Gate("Water.WaterReflectionRenderer", "IsFeatureActive", nameof(FilterReflection));
            harmony.Patch(world, postfix: new HarmonyMethod(typeof(SvlPcShaderPacing)
                .GetMethod(nameof(SvlPcShaderPacing.MarkWorld), flags)));
            SvlPcShaderPacing.InstalledHooks(_log);
            _log?.Invoke("DynamicShader world frame monitor installed.");
        }
        catch (Exception ex) { _log?.Invoke($"DynamicShader pacing unavailable: {ex.Message}"); }
    }

    private static void FilterBlur(ref bool __result) => __result &= SvlPcShaderPacing.Level < 1;
    private static void FilterLighting(ref bool __result) => __result &= SvlPcShaderPacing.Level < 2;
    private static void FilterReflection(ref bool __result) => __result &= SvlPcShaderPacing.Level < 3;

    private static void InstallFishingCatchFix(Harmony harmony)
    {
        try
        {
            var game = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == "Stardew Valley")?.GetType("StardewValley.Game1");
            var farmer = game?.Assembly.GetType("StardewValley.Farmer");
            if (game is null || farmer is null) return;
            var draw = game.GetMethod("drawTool", BindingFlags.Static | BindingFlags.NonPublic |
                BindingFlags.Public, [farmer, typeof(int)]);
            if (draw is null) return;
            harmony.Patch(draw, transpiler: new HarmonyMethod(typeof(SvlPcAndroidGlCompat)
                .GetMethod(nameof(SingleCatchPopup), BindingFlags.NonPublic | BindingFlags.Static)));
        }
        catch (Exception ex) { _log?.Invoke($"Catch popup fallback: {ex.Message}"); }
    }

    private static void InstallFishingPerspectiveAnchorFix(Harmony harmony, Assembly dynamicShaderAssembly)
    {
        try
        {
            const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            const BindingFlags anyFlat = any | BindingFlags.FlattenHierarchy;

            var perspType = dynamicShaderAssembly.GetType(
                "DynamicShader.Core.Rendering.Perspective.PerspectiveRenderer", throwOnError: false);
            var activeWorldGet = perspType?.GetProperty("ActiveWorld", any)?.GetMethod;
            var isProjActiveGet = perspType?.GetProperty("IsProjectionActive", any)?.GetMethod;
            var getPendingQuads = perspType?.GetMethod("GetPendingQuadCount", any, [typeof(SpriteBatch)]);
            var anchorUprights = perspType?.GetMethod("AnchorUprightDraws", any, [typeof(SpriteBatch), typeof(int), typeof(float)]);
            if (perspType is null || activeWorldGet is null || isProjActiveGet is null ||
                getPendingQuads is null || anchorUprights is null)
            {
                _log?.Invoke("Fishing perspective anchor skipped: PerspectiveRenderer members missing.");
                return;
            }

            var sdvAsm = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == "Stardew Valley");
            var game1Type = sdvAsm?.GetType("StardewValley.Game1", throwOnError: false);
            var farmerType = sdvAsm?.GetType("StardewValley.Farmer", throwOnError: false);
            var characterType = sdvAsm?.GetType("StardewValley.Character", throwOnError: false);
            var toolType = sdvAsm?.GetType("StardewValley.Tool", throwOnError: false);
            var rodType = sdvAsm?.GetType("StardewValley.Tools.FishingRod", throwOnError: false);
            var utilityType = sdvAsm?.GetType("StardewValley.Utility", throwOnError: false);
            var tasType = sdvAsm?.GetType("StardewValley.TemporaryAnimatedSprite", throwOnError: false);
            if (game1Type is null || farmerType is null || characterType is null ||
                toolType is null || rodType is null || utilityType is null || tasType is null)
            {
                _log?.Invoke("Fishing perspective anchor skipped: Stardew Valley types missing.");
                return;
            }

            var spriteBatchField = game1Type.GetField("spriteBatch", any);
            var drawToolMethod = game1Type.GetMethod("drawTool", any, [farmerType, typeof(int)]);
            var currentToolProp = farmerType.GetProperty("CurrentTool", anyFlat)?.GetMethod;
            var standingPixelProp = characterType.GetProperty("StandingPixel", anyFlat)?.GetMethod;
            var rodDrawMethod = rodType.GetMethod("draw", any, [typeof(SpriteBatch)]);
            var drawLineMethod = utilityType.GetMethod("drawLineWithScreenCoordinates", any,
                [typeof(int), typeof(int), typeof(int), typeof(int),
                 typeof(SpriteBatch), typeof(Microsoft.Xna.Framework.Color), typeof(float), typeof(int)]);

            var lastUserField = toolType.GetField("lastUser", any);
            var fishCaughtField = rodType.GetField("fishCaught", any);
            var isTimingCastField = rodType.GetField("isTimingCast", any);
            var countdownField = rodType.GetField("castingChosenCountdown", any);
            var isReelingField = rodType.GetField("isReeling", any);
            var isFishingField = rodType.GetField("isFishing", any);
            var bobberField = rodType.GetField("bobber", any);
            var whichFishField = rodType.GetField("whichFish", any);
            var animationsField = rodType.GetField("animations", any);

            PropertyInfo? FindPropertyRecursive(Type? t, string propName)
            {
                for (var cur = t; cur is not null; cur = cur.BaseType)
                {
                    var p = cur.GetProperty(propName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    if (p?.GetMethod is not null) return p;
                }
                return null;
            }

            var bobberValueProp = FindPropertyRecursive(bobberField?.FieldType, "Value")?.GetMethod;
            var animCountProp = FindPropertyRecursive(animationsField?.FieldType, "Count")?.GetMethod;
            var animGetItem = animationsField?.FieldType.GetMethod("get_Item", any, [typeof(int)]);
            var tasPositionField = tasType.GetField("position", any);

            if (spriteBatchField is null || drawToolMethod is null || currentToolProp is null ||
                standingPixelProp is null || rodDrawMethod is null || drawLineMethod is null ||
                lastUserField is null || fishCaughtField is null || isTimingCastField is null ||
                countdownField is null || isReelingField is null || isFishingField is null ||
                bobberField is null || bobberValueProp is null || whichFishField is null ||
                animationsField is null || animCountProp is null || animGetItem is null || tasPositionField is null)
            {
                _log?.Invoke("Fishing perspective anchor skipped: Stardew Valley fishing members missing.");
                return;
            }

            // 编译 DynamicShader 透视委托
            _getActivePerspective = Expression.Lambda<Func<object?>>(
                Expression.Convert(Expression.Call(activeWorldGet), typeof(object))).Compile();
            var perspParam = Expression.Parameter(typeof(object), "p");
            var sbParam = Expression.Parameter(typeof(SpriteBatch), "sb");
            var startParam = Expression.Parameter(typeof(int), "start");
            var groundYParam = Expression.Parameter(typeof(float), "groundY");
            _isPerspectiveProjectionActive = Expression.Lambda<Func<object, bool>>(
                Expression.Call(Expression.Convert(perspParam, perspType), isProjActiveGet),
                perspParam).Compile();
            _getPerspectivePendingQuads = Expression.Lambda<Func<object, SpriteBatch, int>>(
                Expression.Call(Expression.Convert(perspParam, perspType), getPendingQuads, sbParam),
                perspParam, sbParam).Compile();
            _anchorPerspectiveUprights = Expression.Lambda<Action<object, SpriteBatch, int, float>>(
                Expression.Call(Expression.Convert(perspParam, perspType), anchorUprights, sbParam, startParam, groundYParam),
                perspParam, sbParam, startParam, groundYParam).Compile();

            // 编译 Stardew Valley 零分配委托
            _fishingRodType = rodType;
            _getGameSpriteBatch = Expression.Lambda<Func<SpriteBatch?>>(
                Expression.Field(null, spriteBatchField)).Compile();
            var farmerParam = Expression.Parameter(typeof(object), "f");
            _getFarmerStandingY = Expression.Lambda<Func<object, float>>(
                Expression.Convert(
                    Expression.PropertyOrField(
                        Expression.Call(Expression.Convert(farmerParam, characterType), standingPixelProp),
                        "Y"),
                    typeof(float)),
                farmerParam).Compile();
            _getFarmerCurrentTool = Expression.Lambda<Func<object, object?>>(
                Expression.Convert(
                    Expression.Call(Expression.Convert(farmerParam, farmerType), currentToolProp),
                    typeof(object)),
                farmerParam).Compile();

            // 计算 effectiveBobberY：严格对齐 FishingRod.draw IL_056B..05DC
            var rodObjParam = Expression.Parameter(typeof(object), "r");
            var rodVar = Expression.Variable(rodType, "rod");
            var isFishingVar = Expression.Variable(typeof(bool), "isFishing");
            var bobberObjVar = Expression.Variable(bobberField.FieldType, "bobberObj");
            var animsObjVar = Expression.Variable(animationsField.FieldType, "animsObj");
            var baseBobberYVar = Expression.Variable(typeof(float), "baseBobberY");
            var bobberFromNet = Expression.Condition(
                Expression.NotEqual(bobberObjVar, Expression.Constant(null, bobberField.FieldType)),
                Expression.PropertyOrField(Expression.Call(bobberObjVar, bobberValueProp), "Y"),
                Expression.Constant(0f));
            var bobberFromAnim = Expression.Condition(
                Expression.AndAlso(
                    Expression.NotEqual(animsObjVar, Expression.Constant(null, animationsField.FieldType)),
                    Expression.GreaterThan(Expression.Call(animsObjVar, animCountProp), Expression.Constant(0))),
                Expression.Add(
                    Expression.PropertyOrField(
                        Expression.Field(
                            Expression.Call(animsObjVar, animGetItem, Expression.Constant(0)),
                            tasPositionField),
                        "Y"),
                    Expression.Constant(16f)),
                Expression.Constant(0f));
            var effectiveBobberY = Expression.Condition(
                Expression.NotEqual(Expression.Field(rodVar, whichFishField), Expression.Constant(null, whichFishField.FieldType)),
                Expression.Add(baseBobberYVar, Expression.Constant(32f)),
                baseBobberYVar);
            var rodStateCtor = typeof(FishingRodState).GetConstructors().Single();
            var readRodBody = Expression.Block(
                [rodVar, isFishingVar, bobberObjVar, animsObjVar, baseBobberYVar],
                Expression.Assign(rodVar, Expression.Convert(rodObjParam, rodType)),
                Expression.Assign(isFishingVar, Expression.Field(rodVar, isFishingField)),
                Expression.Assign(bobberObjVar, Expression.Field(rodVar, bobberField)),
                Expression.Assign(animsObjVar, Expression.Field(rodVar, animationsField)),
                Expression.Assign(baseBobberYVar, Expression.Condition(isFishingVar, bobberFromNet, bobberFromAnim)),
                Expression.New(rodStateCtor,
                    Expression.Convert(Expression.Field(rodVar, lastUserField), typeof(object)),
                    Expression.Field(rodVar, fishCaughtField),
                    Expression.Field(rodVar, isTimingCastField),
                    Expression.Field(rodVar, countdownField),
                    Expression.Field(rodVar, isReelingField),
                    effectiveBobberY));
            _readFishingRodState = Expression.Lambda<Func<object, FishingRodState>>(readRodBody, rodObjParam).Compile();

            _invokeDrawLine = (Action<int, int, int, int, SpriteBatch, Microsoft.Xna.Framework.Color, float, int>)
                Delegate.CreateDelegate(
                    typeof(Action<int, int, int, int, SpriteBatch, Microsoft.Xna.Framework.Color, float, int>),
                    drawLineMethod);

            var self = typeof(SvlPcAndroidGlCompat);
            harmony.Patch(drawToolMethod,
                prefix: new HarmonyMethod(self.GetMethod(nameof(PrefixDrawToolFishingAnchor), any)),
                finalizer: new HarmonyMethod(self.GetMethod(nameof(FinalizerDrawToolFishingAnchor), any)));
            harmony.Patch(rodDrawMethod,
                prefix: new HarmonyMethod(self.GetMethod(nameof(PrefixFishingRodDrawAnchor), any)),
                finalizer: new HarmonyMethod(self.GetMethod(nameof(FinalizerFishingRodDrawAnchor), any)));
            harmony.Patch(drawLineMethod,
                prefix: new HarmonyMethod(self.GetMethod(nameof(PrefixDrawFishingLineAnchor), any)),
                postfix: new HarmonyMethod(self.GetMethod(nameof(PostfixDrawFishingLineAnchor), any)));

            _log?.Invoke("Patched DynamicShader fishing perspective anchors (rod/line/catch popup).");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Fishing perspective anchor patch failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void PrefixDrawToolFishingAnchor(object? __0, out FishingToolAnchorState __state)
    {
        __state = default;
        if (__0 is null || _fishingRodType is null || _getFarmerCurrentTool is null ||
            _getActivePerspective is null || _isPerspectiveProjectionActive is null ||
            _getGameSpriteBatch is null || _getPerspectivePendingQuads is null || _getFarmerStandingY is null)
            return;

        if (!_fishingRodType.IsInstanceOfType(_getFarmerCurrentTool(__0)))
            return;

        var persp = _getActivePerspective();
        if (persp is null || !_isPerspectiveProjectionActive(persp))
            return;

        var batch = _getGameSpriteBatch();
        if (batch is null)
            return;

        _lastFishingRodDrawEndCount = -1;
        __state = new FishingToolAnchorState(
            persp,
            batch,
            _getPerspectivePendingQuads(persp, batch),
            _getFarmerStandingY(__0));
    }

    private static Exception? FinalizerDrawToolFishingAnchor(Exception? __exception, FishingToolAnchorState __state)
    {
        try
        {
            if (__exception is null && __state.Perspective is not null && __state.Batch is not null &&
                _getPerspectivePendingQuads is not null && _anchorPerspectiveUprights is not null)
            {
                var rodStart = _lastFishingRodDrawEndCount >= __state.StartCount
                    ? _lastFishingRodDrawEndCount
                    : __state.StartCount;
                var rodEnd = _getPerspectivePendingQuads(__state.Perspective, __state.Batch);
                if (rodEnd > rodStart)
                {
                    _anchorPerspectiveUprights(__state.Perspective, __state.Batch, rodStart, __state.FarmerGroundY);
                    if (Interlocked.Exchange(ref _fishingAnchorLogged, 1) == 0)
                        _log?.Invoke($"Fishing perspective anchor active (rodStart={rodStart}, rodEnd={rodEnd}, groundY={__state.FarmerGroundY:F1}).");
                }
            }
        }
        finally
        {
            _lastFishingRodDrawEndCount = -1;
        }
        return __exception;
    }

    private static void PrefixFishingRodDrawAnchor(object __instance, SpriteBatch? __0, out FishingRodDrawAnchorState __state)
    {
        __state = default;
        if (__0 is null || _getGameSpriteBatch is null || _getActivePerspective is null ||
            _isPerspectiveProjectionActive is null || _getPerspectivePendingQuads is null ||
            _readFishingRodState is null || _getFarmerStandingY is null)
            return;

        if (!ReferenceEquals(__0, _getGameSpriteBatch()))
            return;

        var persp = _getActivePerspective();
        if (persp is null || !_isPerspectiveProjectionActive(persp))
            return;

        var rodState = _readFishingRodState(__instance);
        if (rodState.LastUser is null)
            return;

        var farmerGroundY = _getFarmerStandingY(rodState.LastUser);
        var bobberGroundY = rodState.EffectiveBobberY > 0f ? rodState.EffectiveBobberY : farmerGroundY;
        var anchorWholeDraw = rodState.FishCaught || rodState.IsTimingCast || rodState.CastingChosenCountdown > 0f;

        __state = new FishingRodDrawAnchorState(
            persp,
            __0,
            _getPerspectivePendingQuads(persp, __0),
            farmerGroundY,
            anchorWholeDraw,
            _fishingLineActive,
            _fishingLineCtx);

        if (!anchorWholeDraw)
        {
            _fishingLineActive = true;
            _fishingLineCtx = new FishingLineContext
            {
                Perspective = persp,
                Batch = __0,
                FarmerGroundY = farmerGroundY,
                BobberGroundY = bobberGroundY,
                IsReeling = rodState.IsReeling,
                LineSegmentIndex = 0
            };
        }
    }

    private static Exception? FinalizerFishingRodDrawAnchor(Exception? __exception, FishingRodDrawAnchorState __state)
    {
        if (__state.Perspective is null)
            return __exception;

        _fishingLineActive = __state.PrevLineActive;
        _fishingLineCtx = __state.PrevLineCtx;

        if (__exception is null && __state.Batch is not null &&
            _getPerspectivePendingQuads is not null && _anchorPerspectiveUprights is not null)
        {
            if (__state.AnchorWholeDraw)
                _anchorPerspectiveUprights(__state.Perspective, __state.Batch, __state.StartCount, __state.FarmerGroundY);

            _lastFishingRodDrawEndCount = _getPerspectivePendingQuads(__state.Perspective, __state.Batch);
        }
        return __exception;
    }

    private static bool PrefixDrawFishingLineAnchor(
        int __0, int __1, int __2, int __3,
        SpriteBatch? __4, Microsoft.Xna.Framework.Color __5, float __6, int __7,
        out int __state)
    {
        __state = -1;
        if (!_fishingLineActive || _inSubdividedFishingLine || __4 is null ||
            _fishingLineCtx.Perspective is null || !ReferenceEquals(__4, _fishingLineCtx.Batch) ||
            _getPerspectivePendingQuads is null)
            return true;

        if (_fishingLineCtx.IsReeling)
        {
            var segments = PcFishingPerspectiveMath.ComputeReelingSegmentCount(__0, __1, __2, __3);
            if (segments > 1 && _invokeDrawLine is not null && _anchorPerspectiveUprights is not null)
            {
                var persp = _fishingLineCtx.Perspective;
                var farmerGroundY = _fishingLineCtx.FarmerGroundY;
                var bobberGroundY = _fishingLineCtx.BobberGroundY;
                _inSubdividedFishingLine = true;
                try
                {
                    for (var k = 0; k < segments; k++)
                    {
                        var seg = PcFishingPerspectiveMath.ComputeReelingSegment(
                            __0, __1, __2, __3, farmerGroundY, bobberGroundY, k, segments);
                        var before = _getPerspectivePendingQuads(persp, __4);
                        _invokeDrawLine(seg.X1, seg.Y1, seg.X2, seg.Y2, __4, __5, __6, __7);
                        _anchorPerspectiveUprights(persp, __4, before, seg.GroundY);
                    }
                }
                finally
                {
                    _inSubdividedFishingLine = false;
                }
                return false;
            }
        }

        __state = _getPerspectivePendingQuads(_fishingLineCtx.Perspective, __4);
        return true;
    }

    private static void PostfixDrawFishingLineAnchor(SpriteBatch? __4, int __state)
    {
        if (__state < 0 || !_fishingLineActive || _inSubdividedFishingLine || __4 is null ||
            _fishingLineCtx.Perspective is null || _anchorPerspectiveUprights is null)
            return;

        var segIndex = _fishingLineCtx.LineSegmentIndex++;
        var groundY = PcFishingPerspectiveMath.InterpolateLineGroundY(
            _fishingLineCtx.FarmerGroundY,
            _fishingLineCtx.BobberGroundY,
            segIndex,
            totalSegments: 40,
            isReeling: _fishingLineCtx.IsReeling);
        _anchorPerspectiveUprights(_fishingLineCtx.Perspective, __4, __state, groundY);
    }

    // DrawWorld draws the local rod once more in the foreground. Avoid baking
    // the catch popup into the depth-of-field pass as well. Leave casting,
    // reeling, the treasure animation and remote farmers alone.
    private static IEnumerable<CodeInstruction> SingleCatchPopup(
        IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase __originalMethod)
    {
        var code = instructions.ToList();
        var player = __originalMethod.DeclaringType?.GetMethod("get_player",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        if (player is null) return code;
        for (var i = 0; i + 9 < code.Count; i++)
        {
            if (code[i].operand is not FieldInfo { Name: "fishCaught" } caught ||
                caught.DeclaringType?.FullName != "StardewValley.Tools.FishingRod" ||
                code[i + 3].operand is not FieldInfo { Name: "showingTreasure" } ||
                code[i + 5].opcode != OpCodes.Ldarg_0 ||
                code[i + 6].operand is not MethodInfo { Name: "get_CurrentTool" } ||
                code[i + 8].operand is not MethodInfo { Name: "draw" } ||
                code[i + 9].opcode != OpCodes.Ret) continue;
            // At entry the rod is on the stack. Test the owner only when
            // fishCaught is true, not the adjacent treasure branch.
            var original = generator.DefineLabel();
            code[i].labels.Add(original);
            code.InsertRange(i, new CodeInstruction[]
            {
                new(OpCodes.Dup), new(OpCodes.Ldfld, caught), new(OpCodes.Brfalse_S, original),
                new(OpCodes.Ldarg_0), new(OpCodes.Call, player), new(OpCodes.Bne_Un_S, original),
                new(OpCodes.Pop), new(OpCodes.Ret)
            });
            _log?.Invoke("Single foreground catch popup enabled.");
            break;
        }
        return code;
    }

    private static void PrefixRegionClearForceFull(int passId, ref bool forceFullClear)
    {
        // 经 IL 核实的帧瞬态整帧清理通道（DynamicShader 1.1.1 RenderPassId）：
        // 6=StackedMaskClear, 7=ShadowTargetClear, 30=WaterSemanticClear, 32=WaterShoreSourceClear,
        // 33=WaterReflectionClear, 39=WaterSurfaceClear, 55=UiTargetClear。
        // 在移动端 TBDR（Adreno/Mali）上强制改为硬件全清屏，避免局部透明矩形触发整屏 DDR->GMEM 回载。
        if (passId is 6 or 7 or 30 or 32 or 33 or 39 or 55) forceFullClear = true;
    }

    private static IntPtr AllocIntArray(params int[] values)
    {
        var ptr = Marshal.AllocHGlobal(values.Length * sizeof(int));
        for (var i = 0; i < values.Length; i++)
            Marshal.WriteInt32(ptr, i * sizeof(int), values[i]);
        return ptr;
    }

    private static void InstallPresentTimer(Action<string> log)
    {
        if (_presentTimerPatched) return;
        try
        {
            var gameViewType = typeof(Microsoft.Xna.Framework.Game).Assembly
                .GetType("Microsoft.Xna.Framework.MonoGameAndroidGameView", throwOnError: false);
            var swapBuffers = gameViewType?.GetMethod("SwapBuffers",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, Type.EmptyTypes);
            var prefix = typeof(SvlPcAndroidGlCompat).GetMethod(nameof(PrefixStageTimer),
                BindingFlags.Static | BindingFlags.NonPublic);
            var postfix = typeof(SvlPcAndroidGlCompat).GetMethod(nameof(PostfixPresentStage),
                BindingFlags.Static | BindingFlags.NonPublic);
            if (swapBuffers is null || prefix is null || postfix is null) return;
            var harmony = new Harmony("io.qzz.svl.android-gl-present-timer");
            harmony.Patch(swapBuffers, prefix: new HarmonyMethod(prefix), postfix: new HarmonyMethod(postfix));
            _presentTimerPatched = true;
            log("Patched MonoGameAndroidGameView.SwapBuffers for true eglSwapBuffers timing.");
        }
        catch (Exception ex)
        {
            log($"SwapBuffers timer patch failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void BindGame1Accessors()
    {
        if (_game1AccessorsBound) return;
        try
        {
            var sdvAsm = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == "Stardew Valley");
            var game1 = sdvAsm?.GetType("StardewValley.Game1", throwOnError: false);
            if (game1 is null) return;

            const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            var graphicsField = game1.GetField("graphics", any);
            var gdProp = graphicsField?.FieldType.GetProperty("GraphicsDevice", any)?.GetMethod;
            if (graphicsField is not null && gdProp is not null)
            {
                _getGameGraphicsDevice = Expression.Lambda<Func<GraphicsDevice?>>(
                    Expression.Call(Expression.Field(null, graphicsField), gdProp)).Compile();
            }

            var currentLocMember = (MemberInfo?)game1.GetProperty("currentLocation", any) ?? game1.GetField("currentLocation", any);
            if (currentLocMember is not null)
            {
                _getCurrentLocation = Expression.Lambda<Func<object?>>(
                    Expression.Convert(Expression.MakeMemberAccess(null, currentLocMember), typeof(object))).Compile();
            }

            var vpField = game1.GetField("viewport", any);
            var game1InstField = game1.GetField("game1", any);
            var screenshotField = game1.GetField("takingMapScreenshot", any);
            if (vpField is not null && game1InstField is not null && screenshotField is not null)
            {
                var vpAccess = Expression.Field(null, vpField);
                var g1Inst = Expression.Field(null, game1InstField);
                var takingShot = Expression.AndAlso(
                    Expression.NotEqual(g1Inst, Expression.Constant(null, game1InstField.FieldType)),
                    Expression.Field(g1Inst, screenshotField));
                var tupleCtor = typeof(ValueTuple<int, int, int, int, bool>).GetConstructors().Single();
                _readWaterGameState = Expression.Lambda<Func<(int, int, int, int, bool)>>(
                    Expression.New(tupleCtor,
                        Expression.PropertyOrField(vpAccess, "X"),
                        Expression.PropertyOrField(vpAccess, "Y"),
                        Expression.PropertyOrField(vpAccess, "Width"),
                        Expression.PropertyOrField(vpAccess, "Height"),
                        takingShot)).Compile();
            }

            _game1AccessorsBound = true;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"BindGame1Accessors failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool BindWaterReflectionScreenStateAccessor(Assembly assembly)
    {
        try
        {
            const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
            var wrType = assembly.GetType("DynamicShader.Core.Rendering.Water.WaterReflectionRenderer", throwOnError: false);
            var statesField = wrType?.GetField("_screenStates", any);
            var valueProp = statesField?.FieldType.GetProperty("Value", any)?.GetMethod;
            var stateType = valueProp?.ReturnType;
            var targetsProp = stateType?.GetProperty("Targets", any)?.GetMethod;
            var surfaceProp = targetsProp?.ReturnType.GetProperty("SurfaceOutput", any)?.GetMethod;
            var prepLocProp = stateType?.GetProperty("PreparedLocation", any)?.GetMethod;
            var prepBoundsProp = stateType?.GetProperty("PreparedOutputWorldBounds", any)?.GetMethod;
            if (wrType is null || statesField is null || valueProp is null || stateType is null ||
                targetsProp is null || surfaceProp is null || prepLocProp is null || prepBoundsProp is null)
                return false;

            var instParam = Expression.Parameter(typeof(object), "inst");
            var stateVar = Expression.Variable(stateType, "state");
            var getState = Expression.Call(
                Expression.Field(Expression.Convert(instParam, wrType), statesField),
                valueProp);
            var tupleCtor = typeof(ValueTuple<Texture2D?, object?, Microsoft.Xna.Framework.Rectangle>).GetConstructors().Single();
            var emptyResult = Expression.New(tupleCtor,
                Expression.Constant(null, typeof(Texture2D)),
                Expression.Constant(null, typeof(object)),
                Expression.Default(typeof(Microsoft.Xna.Framework.Rectangle)));
            var targetsVar = Expression.Variable(targetsProp.ReturnType, "targets");
            var surface = Expression.Condition(
                Expression.NotEqual(targetsVar, Expression.Constant(null, targetsProp.ReturnType)),
                Expression.Convert(Expression.Call(targetsVar, surfaceProp), typeof(Texture2D)),
                Expression.Constant(null, typeof(Texture2D)));
            var prepLoc = Expression.Convert(Expression.Call(stateVar, prepLocProp), typeof(object));
            var prepBounds = Expression.Call(stateVar, prepBoundsProp);
            var populated = Expression.Block(
                [targetsVar],
                Expression.Assign(targetsVar, Expression.Call(stateVar, targetsProp)),
                Expression.New(tupleCtor, surface, prepLoc, prepBounds));
            var body = Expression.Block(
                [stateVar],
                Expression.Assign(stateVar, getState),
                Expression.Condition(
                    Expression.NotEqual(stateVar, Expression.Constant(null, stateType)),
                    populated,
                    emptyResult));
            _readWaterScreenState = Expression.Lambda<Func<object, (Texture2D?, object?, Microsoft.Xna.Framework.Rectangle)>>(
                body, instParam).Compile();
            return true;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"BindWaterReflectionScreenStateAccessor failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static void InstallTbdrOptimizationsAndStageTimers(Harmony harmony, Assembly assembly, string asmName)
    {
        const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        var self = typeof(SvlPcAndroidGlCompat);
        var stagePrefix = self.GetMethod(nameof(PrefixStageTimer), any);
        BindGame1Accessors();

        // TBDR 优化 B：恢复 Game1.screen 的硬件颜色全清屏（避免 Adreno 每帧 DDR->GMEM 回载）。
        try
        {
            var sbcType = assembly.GetType("DynamicShader.Core.Patches.ScreenBufferClearPatch", throwOnError: false);
            var sbcClear = sbcType?.GetMethod("Clear", any, [typeof(GraphicsDevice), typeof(Microsoft.Xna.Framework.Color)]);
            var sbcPrefix = self.GetMethod(nameof(PrefixScreenBufferClear), any);
            if (sbcClear is not null && sbcPrefix is not null)
            {
                harmony.Patch(sbcClear, prefix: new HarmonyMethod(sbcPrefix));
                _log?.Invoke($"Patched {asmName}!ScreenBufferClearPatch.Clear to restore full TBDR color clear.");
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"ScreenBufferClearPatch override failed for {asmName}: {ex.GetType().Name}: {ex.Message}");
        }

        // TBDR 优化 C：SceneLightingRenderer.Draw 在全屏 Opaque 覆写前失效颜色附件，省去 18 个 RGBA16F RT 回载。
        try
        {
            var slType = assembly.GetType("DynamicShader.Core.Rendering.SceneLightingRenderer", throwOnError: false);
            var slDraw = slType?.GetMethod("Draw", any, [typeof(Effect), typeof(string), typeof(Texture2D), typeof(RenderTarget2D)]);
            var slDrawPrefix = self.GetMethod(nameof(PrefixSceneLightingDraw), any);
            if (slDraw is not null && slDrawPrefix is not null && _glInvalidateFramebuffer is not null)
            {
                harmony.Patch(slDraw, prefix: new HarmonyMethod(slDrawPrefix));
                _log?.Invoke($"Patched {asmName}!SceneLightingRenderer.Draw for glInvalidateFramebuffer.");
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"SceneLightingRenderer.Draw invalidate failed for {asmName}: {ex.GetType().Name}: {ex.Message}");
        }

        // TBDR 优化 D + 阶段耗时：DepthOfFieldRenderer.DrawDepth 结束前丢弃瞬态 Depth+Stencil。
        try
        {
            var dofType = assembly.GetType("DynamicShader.Core.Rendering.DepthOfFieldRenderer", throwOnError: false);
            var drawDepth = dofType?.GetMethod("DrawDepth", any, [typeof(GraphicsDevice), typeof(Effect), typeof(int), typeof(int)]);
            var dofDepthPost = self.GetMethod(nameof(PostfixDofDepth), any);
            if (drawDepth is not null && stagePrefix is not null && dofDepthPost is not null)
            {
                harmony.Patch(drawDepth, prefix: new HarmonyMethod(stagePrefix), postfix: new HarmonyMethod(dofDepthPost));
                _log?.Invoke($"Patched {asmName}!DepthOfFieldRenderer.DrawDepth for timer + depth/stencil invalidate.");
            }

            // TBDR 优化 E：DepthOfFieldRenderer.DrawRegions 全屏 Opaque 覆写 8 个中间 RT 前失效颜色附件。
            var drawRegions = dofType?.GetMethod("DrawRegions", any,
                [typeof(GraphicsDevice), typeof(Effect), typeof(Texture2D), typeof(RenderTarget2D),
                 typeof(BlendState), typeof(SamplerState), typeof(bool)]);
            var drawRegionsPrefix = self.GetMethod(nameof(PrefixDofDrawRegions), any);
            if (drawRegions is not null && drawRegionsPrefix is not null && _glInvalidateFramebuffer is not null)
            {
                harmony.Patch(drawRegions, prefix: new HarmonyMethod(drawRegionsPrefix));
                _log?.Invoke($"Patched {asmName}!DepthOfFieldRenderer.DrawRegions for glInvalidateFramebuffer.");
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"DepthOfFieldRenderer TBDR patch failed for {asmName}: {ex.GetType().Name}: {ex.Message}");
        }

        // TBDR 优化 F：PerspectiveDepthBuffer.EndWorld 结束世界绘制时丢弃不再读取的 Game1.screen Depth24。
        try
        {
            var pdbType = assembly.GetType("DynamicShader.Core.Rendering.Perspective.PerspectiveDepthBuffer", throwOnError: false);
            var endWorld = pdbType?.GetMethod("EndWorld", any, Type.EmptyTypes);
            var endWorldPrefix = self.GetMethod(nameof(PrefixPerspectiveDepthEndWorld), any);
            if (endWorld is not null && endWorldPrefix is not null && _glInvalidateFramebuffer is not null && _getGameGraphicsDevice is not null)
            {
                harmony.Patch(endWorld, prefix: new HarmonyMethod(endWorldPrefix));
                _log?.Invoke($"Patched {asmName}!PerspectiveDepthBuffer.EndWorld for Depth24 invalidate.");
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"PerspectiveDepthBuffer.EndWorld patch failed for {asmName}: {ex.GetType().Name}: {ex.Message}");
        }

        // 水面倒影稳态 30 Hz 隔帧复用 + 阶段耗时钩子
        try
        {
            var wrType = assembly.GetType("DynamicShader.Core.Rendering.Water.WaterReflectionRenderer", throwOnError: false);
            var prepareNext = wrType?.GetMethods(any).FirstOrDefault(m => m.Name == "PrepareNextFrame" && m.GetParameters().Length == 1);
            var wrPrefix = self.GetMethod(nameof(PrefixWaterReflectionPrepare), any);
            var wrPostfix = self.GetMethod(nameof(PostfixWaterReflStage), any);
            if (prepareNext is not null && wrPrefix is not null && wrPostfix is not null)
            {
                var bound = BindWaterReflectionScreenStateAccessor(assembly);
                harmony.Patch(prepareNext, prefix: new HarmonyMethod(wrPrefix), postfix: new HarmonyMethod(wrPostfix));
                _log?.Invoke($"Patched {asmName}!WaterReflectionRenderer.PrepareNextFrame (timer + steady30Hz={bound}).");
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"WaterReflectionRenderer.PrepareNextFrame patch failed for {asmName}: {ex.GetType().Name}: {ex.Message}");
        }

        // 零堆分配分阶段耗时钩子
        void HookStage(string typeName, string methodName, int paramCount, string postfixName)
        {
            try
            {
                var type = assembly.GetType(typeName, throwOnError: false);
                var method = type?.GetMethods(any).FirstOrDefault(m => m.Name == methodName && m.GetParameters().Length == paramCount);
                var postfix = self.GetMethod(postfixName, any);
                if (method is not null && stagePrefix is not null && postfix is not null)
                    harmony.Patch(method, prefix: new HarmonyMethod(stagePrefix), postfix: new HarmonyMethod(postfix));
            }
            catch (Exception ex)
            {
                _log?.Invoke($"Stage timer {typeName}.{methodName} failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        HookStage("DynamicShader.Core.Rendering.ShadowDrawer", "RenderToTarget", 5, nameof(PostfixShadowStage));
        HookStage("DynamicShader.Core.Rendering.SceneLightingRenderer", "Prepare", 7, nameof(PostfixSceneLightStage));
        HookStage("DynamicShader.Core.Rendering.DepthOfFieldRenderer", "Apply", 1, nameof(PostfixDofTotalStage));
        HookStage("DynamicShader.Core.Rendering.Water.WaterSurfaceRenderer", "TryCompose", 18, nameof(PostfixWaterSurfStage));
        HookStage("DynamicShader.Core.Rendering.ScreenCompositeRenderer", "TryDraw", 7, nameof(PostfixCompositeStage));
        HookStage("DynamicShader.Core.Rendering.Perspective.PerspectiveBatchRewriter", "Rewrite", 4, nameof(PostfixPerspRewriteStage));
        HookStage("DynamicShader.Core.Rendering.Perspective.PerspectiveDepthBuffer", "BeforeFlush", 8, nameof(PostfixPerspDepthStage));
        HookStage("DynamicShader.Core.Rendering.Perspective.PerspectiveDepthBuffer", "AfterFlush", 0, nameof(PostfixPerspDepthStage));
        HookStage("DynamicShader.Core.Rendering.SpriteLightingRenderer", "ApplyToBatch", 6, nameof(PostfixSpriteLightStage));
        HookStage("DynamicShader.Core.Rendering.Perspective.PerspectiveRenderer", "OnDrawBatch", 2, nameof(PostfixOnDrawBatchStage));
    }

    private static bool PrefixScreenBufferClear(GraphicsDevice? __0, Microsoft.Xna.Framework.Color __1)
    {
        if (__0 is null) return true;
        __0.Clear(__1);
        return false;
    }

    private static void PrefixSceneLightingDraw(RenderTarget2D? __3)
    {
        if (_glInvalidateFramebuffer is null || __3?.GraphicsDevice is not { } gd) return;
        var rtCount = gd.RenderTargetCount;
        if (rtCount >= 2 && _attColor01 != IntPtr.Zero)
            _glInvalidateFramebuffer(GlFramebuffer, 2, _attColor01);
        else if (rtCount == 1 && _attColor0 != IntPtr.Zero)
            _glInvalidateFramebuffer(GlFramebuffer, 1, _attColor0);
    }

    private static void PrefixDofDrawRegions(GraphicsDevice? __0, BlendState? __4)
    {
        if (_glInvalidateFramebuffer is null || __0 is null || !ReferenceEquals(__4, BlendState.Opaque))
            return;
        var rtCount = __0.RenderTargetCount;
        if (rtCount >= 2 && _attColor01 != IntPtr.Zero)
            _glInvalidateFramebuffer(GlFramebuffer, 2, _attColor01);
        else if (rtCount == 1 && _attColor0 != IntPtr.Zero)
            _glInvalidateFramebuffer(GlFramebuffer, 1, _attColor0);
    }

    private static void PrefixPerspectiveDepthEndWorld()
    {
        if (_glInvalidateFramebuffer is null || _attDepthStencil == IntPtr.Zero || _getGameGraphicsDevice is null)
            return;
        var gd = _getGameGraphicsDevice();
        if (gd is not null && gd.RenderTargetCount == 1)
            _glInvalidateFramebuffer(GlFramebuffer, 2, _attDepthStencil);
    }

    private static bool PrefixWaterReflectionPrepare(object __instance, out long __state)
    {
        if (_readWaterScreenState is not null && _readWaterGameState is not null && _getCurrentLocation is not null)
        {
            var currentLoc = _getCurrentLocation();
            var (vpX, vpY, vpW, vpH, takingShot) = _readWaterGameState();
            if (currentLoc is not null && !takingShot)
            {
                var (surface, prepLoc, prepBounds) = _readWaterScreenState(__instance);
                var hasValidPrepared = surface is { IsDisposed: false } &&
                                       ReferenceEquals(prepLoc, currentLoc) &&
                                       prepBounds.Width > 0 && prepBounds.Height > 0;
                if (!WaterPacer.ShouldRefresh(
                        RuntimeHelpers.GetHashCode(currentLoc),
                        vpX, vpY, vpW, vpH,
                        hasValidPrepared,
                        SvlPcFramePacingCompat.MaxFps,
                        SvlPcShaderPacing.Automatic))
                {
                    if (Interlocked.Exchange(ref _waterThrottleLogged, 1) == 0)
                        _log?.Invoke("Water reflection steady 30Hz reuse active.");
                    __state = 0;
                    return false;
                }
            }
        }
        __state = Stopwatch.GetTimestamp();
        return true;
    }

    private static void PostfixDofDepth(long __state)
    {
        if (_glInvalidateFramebuffer is not null && _attDepthStencil != IntPtr.Zero)
            _glInvalidateFramebuffer(GlFramebuffer, 2, _attDepthStencil);
        SvlPcShaderPacing.RecordStage(PcShaderStage.DofDepth, __state);
    }

    private static void PrefixStageTimer(out long __state) => __state = Stopwatch.GetTimestamp();
    private static void PostfixShadowStage(long __state) => SvlPcShaderPacing.RecordStage(PcShaderStage.Shadow, __state);
    private static void PostfixSceneLightStage(long __state) => SvlPcShaderPacing.RecordStage(PcShaderStage.SceneLight, __state);
    private static void PostfixDofTotalStage(long __state) => SvlPcShaderPacing.RecordStage(PcShaderStage.DofTotal, __state);
    private static void PostfixWaterReflStage(long __state)
    {
        if (__state > 0)
            SvlPcShaderPacing.RecordStage(PcShaderStage.WaterRefl, __state);
    }
    private static void PostfixWaterSurfStage(long __state) => SvlPcShaderPacing.RecordStage(PcShaderStage.WaterSurf, __state);
    private static void PostfixCompositeStage(long __state) => SvlPcShaderPacing.RecordStage(PcShaderStage.Composite, __state);
    private static void PostfixPerspRewriteStage(long __state) => SvlPcShaderPacing.RecordEnginePersp(__state);
    private static void PostfixPerspDepthStage(long __state) => SvlPcShaderPacing.RecordEnginePerspDepth(__state);
    private static void PostfixSpriteLightStage(long __state) => SvlPcShaderPacing.RecordEngineSpriteLight(__state);
    private static void PostfixOnDrawBatchStage(long __state) => SvlPcShaderPacing.RecordEngineOnDrawBatch(__state);
    private static void PostfixPresentStage(long __state) => SvlPcShaderPacing.RecordStage(PcShaderStage.Present, __state);

    private static void InstallEngineProfilerHooks(Action<string> log)
    {
        try
        {
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var batcherType = typeof(SpriteBatch).Assembly.GetType("Microsoft.Xna.Framework.Graphics.SpriteBatcher", throwOnError: false);
            var drawBatch = batcherType?.GetMethod("DrawBatch", any, [typeof(SpriteSortMode), typeof(Effect)]);
            var flushArray = batcherType?.GetMethod("FlushVertexArray", any, [typeof(int), typeof(int), typeof(Effect), typeof(Texture)]);
            var self = typeof(SvlPcAndroidGlCompat);
            var harmony = new Harmony("io.qzz.svl.android-gl-engine-prof");
            var hooked = 0;

            if (drawBatch is not null)
            {
                harmony.Patch(drawBatch,
                    prefix: new HarmonyMethod(self.GetMethod(nameof(PrefixStageTimer), BindingFlags.Static | BindingFlags.NonPublic)),
                    postfix: new HarmonyMethod(self.GetMethod(nameof(PostfixEngineBatch), BindingFlags.Static | BindingFlags.NonPublic)));
                hooked++;
            }
            if (flushArray is not null)
            {
                harmony.Patch(flushArray,
                    prefix: new HarmonyMethod(self.GetMethod(nameof(PrefixEngineFlush), BindingFlags.Static | BindingFlags.NonPublic)),
                    postfix: new HarmonyMethod(self.GetMethod(nameof(PostfixEngineFlush), BindingFlags.Static | BindingFlags.NonPublic)),
                    finalizer: new HarmonyMethod(self.GetMethod(nameof(FinalizerEngineFlush), BindingFlags.Static | BindingFlags.NonPublic)));
                hooked++;
            }
            log($"Engine profiler MonoGame hooks installed ({hooked}/2).");
        }
        catch (Exception ex)
        {
            log($"Engine profiler MonoGame hooks failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void InstallGameEngineProfilerHooks(Assembly sdvAssembly)
    {
        try
        {
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var game1 = sdvAssembly.GetType("StardewValley.Game1", throwOnError: false);
            var gameTime = typeof(Microsoft.Xna.Framework.GameTime);
            var drawWorld = game1?.GetMethod("DrawWorld", any, [gameTime, typeof(RenderTarget2D)]);
            var drawHud = game1?.GetMethod("drawHUD", any, Type.EmptyTypes);
            var self = typeof(SvlPcAndroidGlCompat);
            var harmony = new Harmony("io.qzz.svl.android-gl-game-prof");
            var hooked = 0;

            if (drawWorld is not null)
            {
                harmony.Patch(drawWorld,
                    prefix: new HarmonyMethod(self.GetMethod(nameof(PrefixEngineTimeAlloc), BindingFlags.Static | BindingFlags.NonPublic)),
                    postfix: new HarmonyMethod(self.GetMethod(nameof(PostfixEngineWorld), BindingFlags.Static | BindingFlags.NonPublic)));
                hooked++;
            }
            if (drawHud is not null)
            {
                harmony.Patch(drawHud,
                    prefix: new HarmonyMethod(self.GetMethod(nameof(PrefixStageTimer), BindingFlags.Static | BindingFlags.NonPublic)),
                    postfix: new HarmonyMethod(self.GetMethod(nameof(PostfixEngineHud), BindingFlags.Static | BindingFlags.NonPublic)));
                hooked++;
            }
            _log?.Invoke($"Engine profiler Game1 hooks installed ({hooked}/2).");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Engine profiler Game1 hooks failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void PrefixEngineTimeAlloc(out (long Ts, long Alloc) __state) =>
        __state = (Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread());

    private static void PostfixEngineWorld((long Ts, long Alloc) __state) =>
        SvlPcShaderPacing.RecordEngineWorld(__state.Ts, __state.Alloc);

    private static void PostfixEngineHud(long __state) =>
        SvlPcShaderPacing.RecordEngineHud(__state);

    private static void PostfixEngineBatch(long __state) =>
        SvlPcShaderPacing.RecordEngineBatchTime(__state);

    private static void PrefixEngineFlush(out long __state)
    {
        SvlPcGlesFastPath.EnterSpriteBatchFlush();
        __state = Stopwatch.GetTimestamp();
    }

    private static void PostfixEngineFlush(int __0, int __1, long __state) =>
        SvlPcShaderPacing.RecordEngineFlushTime(__state, Math.Max(0, (__1 - __0) / 4));

    private static Exception? FinalizerEngineFlush(Exception? __exception)
    {
        SvlPcGlesFastPath.ExitSpriteBatchFlush();
        return __exception;
    }

    private static IEnumerable<CodeInstruction> UseNormalFarmerShadow(
        IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
    {
        var code = instructions.ToList();
        for (var i = 1; i < code.Count; i++)
        {
            if (code[i].opcode != OpCodes.Stfld ||
                code[i].operand is not FieldInfo { Name: "CompositeLayer" } field ||
                field.DeclaringType?.FullName != "DynamicShader.Core.Rendering.ShadowDrawRequest" ||
                !field.FieldType.IsEnum || Enum.GetName(field.FieldType, 1) != "BelowBuildings" ||
                Enum.GetName(field.FieldType, 0) != "AboveBuildings" ||
                code[i - 1].opcode != OpCodes.Ldc_I4_1) continue;

            code[i - 1].opcode = OpCodes.Ldc_I4_0;
            _log?.Invoke($"Mobile shadow union: {__originalMethod.DeclaringType?.Name}.");
            break;
        }
        return code;
    }

    private static Func<TextureCollection, Texture[]?>? BuildBoundTexturesGetter()
    {
        try
        {
            var field = typeof(TextureCollection).GetField("_textures", BindingFlags.Instance | BindingFlags.NonPublic);
            if (field is null || field.FieldType != typeof(Texture[])) return null;
            var param = Expression.Parameter(typeof(TextureCollection), "collection");
            return Expression.Lambda<Func<TextureCollection, Texture[]?>>(
                Expression.Field(param, field), param).Compile();
        }
        catch
        {
            return null;
        }
    }

    private static void InstallRenderTargetFeedbackGuard(Action<string> log)
    {
        if (_renderTargetFeedbackGuardPatched || GetBoundTexturesArray is null) return;
        try
        {
            var target = typeof(GraphicsDevice).GetMethod("PlatformApplyRenderTargets",
                BindingFlags.Instance | BindingFlags.NonPublic);
            var prefix = typeof(SvlPcAndroidGlCompat).GetMethod(nameof(PrefixStageTimer),
                BindingFlags.Static | BindingFlags.NonPublic);
            var postfix = typeof(SvlPcAndroidGlCompat).GetMethod(nameof(PostfixPlatformApplyRenderTargets),
                BindingFlags.Static | BindingFlags.NonPublic);
            if (target is null || prefix is null || postfix is null) return;

            var harmony = new Harmony("io.qzz.svl.android-gl-fbo-guard");
            harmony.Patch(target, prefix: new HarmonyMethod(prefix), postfix: new HarmonyMethod(postfix));
            _renderTargetFeedbackGuardPatched = true;
            log("Patched GraphicsDevice.PlatformApplyRenderTargets for GLES texture-FBO feedback loop guard + RT timer.");
        }
        catch (Exception ex)
        {
            log($"PlatformApplyRenderTargets feedback guard failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 通用 OpenGL ES 3.0 TBDR 纹理-FBO 反馈环防护：
    /// MonoGame 切换渲染目标时只将 Textures 标脏而不移除旧槽位引用；若待写入的 RenderTarget 仍留在
    /// Textures[0..15] 中，下一次绘制会将其重新绑定到采样器并同时作为当前 FBO 颜色附件，触发未定义瓦片损坏。
    /// </summary>
    private static void PostfixPlatformApplyRenderTargets(
        GraphicsDevice __instance,
        RenderTargetBinding[]? ____currentRenderTargetBindings,
        int ____currentRenderTargetCount,
        long __state)
    {
        SvlPcShaderPacing.RecordEngineRtSwitch(__state);
        if (____currentRenderTargetBindings is null || ____currentRenderTargetCount <= 0 || GetBoundTexturesArray is null)
            return;

        var textures = __instance.Textures;
        var bound = GetBoundTexturesArray(textures);
        if (bound is null) return;

        var maxSlots = Math.Min(bound.Length, 16);
        var rtCount = Math.Min(____currentRenderTargetCount, ____currentRenderTargetBindings.Length);
        for (var rtIdx = 0; rtIdx < rtCount; rtIdx++)
        {
            var rt = ____currentRenderTargetBindings[rtIdx].RenderTarget;
            if (rt is null) continue;
            for (var slot = 0; slot < maxSlots; slot++)
            {
                if (ReferenceEquals(bound[slot], rt))
                {
                    textures[slot] = null;
                    var count = Interlocked.Increment(ref _feedbackLoopDetachedCount);
                    if (count <= 5)
                    {
                        var dims = rt is Texture2D t2d ? $"{t2d.Width}x{t2d.Height}" : "?";
                        _log?.Invoke($"Detached GLES FBO feedback texture slot={slot} rt={dims} count={count}.");
                    }
                }
            }
        }
    }

    private static bool BindBelowBuildingsCleanupAccessors(Assembly assembly)
    {
        try
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
            var runtimeType = assembly.GetType("DynamicShader.Core.Rendering.RenderRuntime", throwOnError: false);
            var activeProp = runtimeType?.GetProperty("Active", flags)?.GetMethod;
            var grProp = runtimeType?.GetProperty("GraphicsResources", flags)?.GetMethod;
            var grType = grProp?.ReturnType;
            var busProp = grType?.GetProperty("ParameterBus", flags)?.GetMethod;
            var deviceProp = grType?.GetProperty("GraphicsDevice", flags)?.GetMethod;
            var targetProp = grType?.GetProperty("ShadowRenderTarget", flags)?.GetMethod;
            var busType = busProp?.ReturnType;
            var setUpper = busType?.GetMethod("SetUpperShadow", flags, [typeof(Texture2D)]);
            if (activeProp is null || grProp is null || busProp is null || deviceProp is null ||
                targetProp is null || setUpper is null)
                return false;

            _getActiveRenderRuntime = Expression.Lambda<Func<object?>>(
                Expression.Convert(Expression.Call(activeProp), typeof(object))).Compile();

            var rtParam = Expression.Parameter(typeof(object), "rt");
            _getGraphicsResources = Expression.Lambda<Func<object, object?>>(
                Expression.Convert(Expression.Call(Expression.Convert(rtParam, runtimeType!), grProp), typeof(object)),
                rtParam).Compile();

            var grParam = Expression.Parameter(typeof(object), "gr");
            _getParameterBus = Expression.Lambda<Func<object, object?>>(
                Expression.Convert(Expression.Call(Expression.Convert(grParam, grType!), busProp), typeof(object)),
                grParam).Compile();
            _getResourcesDevice = Expression.Lambda<Func<object, GraphicsDevice?>>(
                Expression.Call(Expression.Convert(grParam, grType!), deviceProp),
                grParam).Compile();
            _getUpperTarget = Expression.Lambda<Func<object, Texture2D?>>(
                Expression.Call(Expression.Convert(grParam, grType!), targetProp), grParam).Compile();

            var busParam = Expression.Parameter(typeof(object), "bus");
            var texParam = Expression.Parameter(typeof(Texture2D), "tex");
            _setUpperShadow = Expression.Lambda<Action<object, Texture2D?>>(
                Expression.Call(Expression.Convert(busParam, busType!), setUpper, texParam),
                busParam, texParam).Compile();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void PostfixDrawBelowBuildingsToScreen(bool ____lowerRenderedThisFrame)
    {
        if (!____lowerRenderedThisFrame) return;
        try
        {
            var runtime = _getActiveRenderRuntime?.Invoke();
            if (runtime is null) return;
            var resources = _getGraphicsResources?.Invoke(runtime);
            if (resources is null) return;
            var device = _getResourcesDevice?.Invoke(resources);
            var target = _getUpperTarget?.Invoke(resources);
            if (device is null || target is null || !ReferenceEquals(device.Textures[1], target)) return;
            device.Textures[1] = null;
            var bus = _getParameterBus?.Invoke(resources);
            if (bus is not null)
                _setUpperShadow?.Invoke(bus, null);
            if (Interlocked.Exchange(ref _belowBuildingsCleanupLogged, 1) == 0)
                _log?.Invoke("ShadowDrawer.DrawBelowBuildingsToScreen cleanup active (UpperShadowTexture & Textures[1] cleared).");
        }
        catch
        {
        }
    }

#if SVL_PC_PREVIEW
    internal static void LogGlDriverCapabilitiesOnce()
    {
        if (Interlocked.Exchange(ref _glDriverCapsLogged, 1) != 0)
            return;

        try
        {
            string ReadGlStr(uint pname)
            {
                if (_glGetString is null) return "?";
                var ptr = _glGetString(pname);
                return ptr != IntPtr.Zero ? (Marshal.PtrToStringUTF8(ptr) ?? "?") : "?";
            }

            var vendor = ReadGlStr(GlVendor);
            var renderer = ReadGlStr(GlRenderer);
            var version = ReadGlStr(GlVersion);
            var glsl = ReadGlStr(GlShadingLanguageVersion);

            int maxColorAttachments = -1;
            int maxDrawBuffers = -1;
            if (_glGetIntegerv is not null)
            {
                _glGetIntegerv(GlMaxColorAttachments, out maxColorAttachments);
                _glGetIntegerv(GlMaxDrawBuffers, out maxDrawBuffers);
            }

            var exts = new HashSet<string>(StringComparer.Ordinal);
            int extCount = 0;
            if (_glGetIntegerv is not null && _glGetStringi is not null)
            {
                _glGetIntegerv(GlNumExtensions, out extCount);
                for (var i = 0; i < extCount && i < 1024; i++)
                {
                    var p = _glGetStringi(GlExtensions, (uint)i);
                    if (p == IntPtr.Zero) continue;
                    var ext = Marshal.PtrToStringUTF8(p);
                    if (!string.IsNullOrEmpty(ext))
                        exts.Add(ext);
                }
            }

            if (exts.Count == 0 && _glGetString is not null)
            {
                var all = ReadGlStr(GlExtensions);
                if (!string.IsNullOrEmpty(all) && all != "?")
                {
                    foreach (var ext in all.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                        exts.Add(ext);
                }
            }

            bool Has(string ext) => exts.Contains(ext);
            _log?.Invoke(
                $"GLCaps vendor='{vendor}' renderer='{renderer}' version='{version}' glsl='{glsl}' " +
                $"maxColorAtt={maxColorAttachments} maxDrawBuf={maxDrawBuffers} extCount={exts.Count} " +
                $"floatBuf={Has("GL_EXT_color_buffer_float")} halfFloatBuf={Has("GL_EXT_color_buffer_half_float")} " +
                $"floatBlend={Has("GL_EXT_float_blend")} depth24={Has("GL_OES_depth24")} " +
                $"packedDS={Has("GL_OES_packed_depth_stencil")} qcomTiled={Has("GL_QCOM_tiled_rendering")} " +
                $"discardFb={Has("GL_EXT_discard_framebuffer")} drawBufIdx={Has("GL_EXT_draw_buffers_indexed")}");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"GLCaps probe failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static void LogMonoGameCapabilitiesOnce(GraphicsDevice? device)
    {
        if (device is null || Interlocked.Exchange(ref _mgCapsLogged, 1) != 0)
            return;

        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var caps = typeof(GraphicsDevice).GetProperty("GraphicsCapabilities", flags)?.GetValue(device);
            if (caps is null)
            {
                _log?.Invoke("MGCaps unavailable (GraphicsCapabilities property returned null).");
                return;
            }

            var ct = caps.GetType();
            bool? Flag(string prop)
            {
                var pi = ct.GetProperty(prop, flags);
                return pi?.GetValue(caps) is bool b ? b : null;
            }

            _log?.Invoke(
                $"MGCaps depth24={Flag("SupportsDepth24")} packedDS={Flag("SupportsPackedDepthStencil")} " +
                $"floatTex={Flag("SupportsFloatTextures")} halfFloatTex={Flag("SupportsHalfFloatTextures")} " +
                $"sepBlend={Flag("SupportsSeparateBlendStates")} depthClamp={Flag("SupportsDepthClamp")} " +
                $"fboARB={Flag("SupportsFramebufferObjectARB")} fboEXT={Flag("SupportsFramebufferObjectEXT")} " +
                $"fboIMG={Flag("SupportsFramebufferObjectIMG")} sRGB={Flag("SupportsSRgb")}");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"MGCaps probe failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void InstallReadOnlySingleChannelFailureHook(Harmony harmony, Assembly assembly, string asmName)
    {
        try
        {
            var type = assembly.GetType("DynamicShader.Core.Rendering.SingleChannelTarget", throwOnError: false);
            var target = type?.GetMethod("TryConvert", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (target is null) return;
            var postfix = typeof(SvlPcAndroidGlCompat).GetMethod(nameof(PostfixSingleChannelTryConvert),
                BindingFlags.NonPublic | BindingFlags.Static);
            harmony.Patch(target, postfix: new HarmonyMethod(postfix));
        }
        catch (Exception ex)
        {
            _log?.Invoke($"SingleChannelTarget.TryConvert hook failed for {asmName}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void PostfixSingleChannelTryConvert(RenderTarget2D? target, string? error, bool __result)
    {
        if (__result) return;
        if (Interlocked.Increment(ref _sctFailLogged) <= 8)
        {
            _log?.Invoke(
                $"SingleChannelTarget.TryConvert FAILED {target?.Width}x{target?.Height} " +
                $"fmt={target?.Format} depth={target?.DepthStencilFormat} err='{error ?? ""}'");
        }
    }
#endif

    private static void ManagedTexParameteriv(uint target, uint pname, int[] values)
    {
        if (values is null) return;
        if (pname == GlTextureSwizzleRgba && _glTexParameteri is not null && values.Length >= 4)
        {
            for (var i = 0; i < 4; i++)
                _glTexParameteri(target, GlTextureSwizzleR + (uint)i, values[i]);
            return;
        }

        if (_realGlTexParameteriv is not null && values.Length > 0)
        {
            var handle = GCHandle.Alloc(values, GCHandleType.Pinned);
            try
            {
                _realGlTexParameteriv(target, pname, handle.AddrOfPinnedObject());
            }
            finally
            {
                handle.Free();
            }
        }
    }

    private sealed class PokemonNpcDrawStamps
    {
        public readonly PcDrawFrameStamp Native = new();
        public readonly PcDrawFrameStamp Pokemon = new();
        public readonly PcDrawFrameStamp Shadow = new();
    }

    private static readonly ConditionalWeakTable<object, PokemonNpcDrawStamps> PelipperDrawStamps = new();

    private static void InstallPelipperTownCompatHooks(Assembly assembly)
    {
        try
        {
            var npcType = assembly.GetType("PelipperTown.PokemonNpc", throwOnError: false);
            if (npcType is null)
            {
                _log?.Invoke("PelipperTown.Mod: PokemonNpc type not found; skipping draw-tick stamp patch.");
                return;
            }

            var harmony = new Harmony("io.qzz.svl.android-gl-compat.PelipperTown");
            var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var hookFlags = BindingFlags.NonPublic | BindingFlags.Static;
            var self = typeof(SvlPcAndroidGlCompat);
            var patched = 0;

            void PatchAccessor(string targetName, string hookName, bool isPrefix)
            {
                var target = npcType.GetMethod(targetName, flags);
                var hook = self.GetMethod(hookName, hookFlags);
                if (target is null || hook is null) return;
                if (isPrefix)
                    harmony.Patch(target, prefix: new HarmonyMethod(hook));
                else
                    harmony.Patch(target, postfix: new HarmonyMethod(hook));
                patched++;
            }

            PatchAccessor("set_LastPokemonDrawTick", nameof(PostfixSetPokemonDrawTick), isPrefix: false);
            PatchAccessor("get_LastPokemonDrawTick", nameof(PrefixGetPokemonDrawTick), isPrefix: true);
            PatchAccessor("set_LastPokemonShadowDrawTick", nameof(PostfixSetPokemonShadowDrawTick), isPrefix: false);
            PatchAccessor("get_LastPokemonShadowDrawTick", nameof(PrefixGetPokemonShadowDrawTick), isPrefix: true);
            PatchAccessor("set_LastNativeDrawTick", nameof(PostfixSetNativeDrawTick), isPrefix: false);
            PatchAccessor("get_LastNativeDrawTick", nameof(PrefixGetNativeDrawTick), isPrefix: true);

            _log?.Invoke($"Patched PelipperTown.Mod!PokemonNpc draw-tick stamps ({patched}/6) for >60 FPS stability.");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"PelipperTown.Mod compat hook failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void PostfixSetPokemonDrawTick(object __instance, long __0) =>
        PelipperDrawStamps.GetOrCreateValue(__instance).Pokemon.Record(__0, SvlPcShaderPacing.DrawFrameId);

    private static bool PrefixGetPokemonDrawTick(object __instance, ref long __result)
    {
        __result = PelipperDrawStamps.TryGetValue(__instance, out var s)
            ? s.Pokemon.ReadForFrame(SvlPcShaderPacing.DrawFrameId)
            : -1L;
        return false;
    }

    private static void PostfixSetPokemonShadowDrawTick(object __instance, long __0) =>
        PelipperDrawStamps.GetOrCreateValue(__instance).Shadow.Record(__0, SvlPcShaderPacing.DrawFrameId);

    private static bool PrefixGetPokemonShadowDrawTick(object __instance, ref long __result)
    {
        __result = PelipperDrawStamps.TryGetValue(__instance, out var s)
            ? s.Shadow.ReadForFrame(SvlPcShaderPacing.DrawFrameId)
            : -1L;
        return false;
    }

    private static void PostfixSetNativeDrawTick(object __instance, long __0) =>
        PelipperDrawStamps.GetOrCreateValue(__instance).Native.Record(__0, SvlPcShaderPacing.DrawFrameId);

    private static bool PrefixGetNativeDrawTick(object __instance, ref long __result)
    {
        __result = PelipperDrawStamps.TryGetValue(__instance, out var s)
            ? s.Native.ReadForFrame(SvlPcShaderPacing.DrawFrameId)
            : -1L;
        return false;
    }

    private static readonly PcSmapiRenderFrameGate SmapiRenderGate = new();
    private static Func<object, object?>? _getSmapiLastRenderEventTick;
    private static Func<uint>? _getSmapiTicksElapsed;
    private static Func<object, uint>? _getPerScreenUint;
    private static Action<object, uint>? _setPerScreenUint;

    private static void InstallSmapiRenderFrameCompatHooks(Assembly assembly)
    {
        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static |
                                       BindingFlags.Public | BindingFlags.NonPublic;
            var sCoreType = assembly.GetType("StardewModdingAPI.Framework.SCore", throwOnError: false);
            var onRenderingStep = sCoreType?.GetMethod("OnRenderingStep", flags);
            var lastTickField = sCoreType?.GetField("LastRenderEventTick", flags);
            var ticksElapsedGetter = sCoreType?.GetProperty("TicksElapsed", flags)?.GetMethod;
            var perScreenType = lastTickField?.FieldType;
            var getValueMethod = perScreenType?.GetProperty("Value", flags)?.GetMethod;
            var setValueMethod = perScreenType?.GetProperty("Value", flags)?.SetMethod;
            if (sCoreType is null || onRenderingStep is null || lastTickField is null ||
                ticksElapsedGetter is null || perScreenType is null ||
                getValueMethod is null || setValueMethod is null)
            {
                _log?.Invoke("SMAPI render frame compat skipped: SCore.OnRenderingStep members missing.");
                return;
            }

            var coreParam = Expression.Parameter(typeof(object), "core");
            _getSmapiLastRenderEventTick = Expression.Lambda<Func<object, object?>>(
                Expression.Convert(Expression.Field(Expression.Convert(coreParam, sCoreType), lastTickField), typeof(object)),
                coreParam).Compile();

            _getSmapiTicksElapsed = Expression.Lambda<Func<uint>>(
                Expression.Call(ticksElapsedGetter)).Compile();

            var psGetParam = Expression.Parameter(typeof(object), "ps");
            _getPerScreenUint = Expression.Lambda<Func<object, uint>>(
                Expression.Call(Expression.Convert(psGetParam, perScreenType), getValueMethod),
                psGetParam).Compile();

            var psSetParam = Expression.Parameter(typeof(object), "ps");
            var valParam = Expression.Parameter(typeof(uint), "value");
            _setPerScreenUint = Expression.Lambda<Action<object, uint>>(
                Expression.Call(Expression.Convert(psSetParam, perScreenType), setValueMethod, valParam),
                psSetParam, valParam).Compile();

            SmapiRenderGate.Reset();
            var prefix = typeof(SvlPcAndroidGlCompat).GetMethod(
                nameof(PrefixSmapiOnRenderingStep),
                BindingFlags.NonPublic | BindingFlags.Static);
            if (prefix is null) return;

            var harmony = new Harmony("io.qzz.svl.android-smapi-render-compat");
            harmony.Patch(onRenderingStep, prefix: new HarmonyMethod(prefix));
            _log?.Invoke("Patched SMAPI!SCore.OnRenderingStep for per-draw Display.Rendering (>60 FPS compat).");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"SMAPI render frame compat patch failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void PrefixSmapiOnRenderingStep(object __instance)
    {
        if (_getSmapiLastRenderEventTick is null || _getSmapiTicksElapsed is null ||
            _getPerScreenUint is null || _setPerScreenUint is null)
            return;

        var perScreen = _getSmapiLastRenderEventTick(__instance);
        if (perScreen is null) return;

        var ticks = _getSmapiTicksElapsed();
        var lastTick = _getPerScreenUint(perScreen);
        if (SmapiRenderGate.ShouldResetLastRenderTick(SvlPcShaderPacing.DrawFrameId, lastTick, ticks, out var resetTick))
            _setPerScreenUint(perScreen, resetTick);
    }

    private static IntPtr ResolveRaw(string? name)
    {
        if (string.IsNullOrEmpty(name)) return IntPtr.Zero;
        if (_libGles != IntPtr.Zero && NativeLibrary.TryGetExport(_libGles, name, out var direct) && direct != IntPtr.Zero)
            return direct;
        if (_eglGetProcAddress is not null)
        {
            try
            {
                var ptr = _eglGetProcAddress(name);
                if (ptr != IntPtr.Zero) return ptr;
            }
            catch
            {
            }
        }
        return IntPtr.Zero;
    }
}
#endif
