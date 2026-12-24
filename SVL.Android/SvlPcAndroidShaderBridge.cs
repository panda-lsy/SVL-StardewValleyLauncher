#if SVL_A7_PCSMAPI_HARMONY || SVL_PCSMAPI_HARMONY
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>
/// Android OpenGL ES 3.x 着色器与多目标渲染（MRT）兼容桥：
/// 1) 将 Mod 携带的桌面 MGFX v9 Effect 字节流即时升级为 v10（含导数扩展注入）；
/// 2) 将含 gl_FragData[N] 的 MojoShader ESSL 1.00 代码翻译为 ESSL 3.00 后编译链接；
/// 3) 在 GraphicsDevice.PlatformApplyRenderTargets 后为多渲染目标调用 glDrawBuffers。
/// </summary>
internal static class SvlPcAndroidShaderBridge
{
    private const int GlColorAttachment0 = 0x8CE0;
    private const int GlVertexShader = 35633;
    private const int GlFragmentShader = 35632;
    private const int GlCompileStatus = 35713;
    private const int GlLinkStatus = 35714;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlDrawBuffersFn(int count, IntPtr buffers);

    private static bool _installed;
    private static readonly Dictionary<int, Array> DrawBufferArrays = new();
    private static readonly IntPtr[] NativeDrawBufferPtrs = new IntPtr[9];
    private static GlDrawBuffersFn? _nativeGlDrawBuffers;
    private static IntPtr _libGles;

    private static FieldInfo? _shaderGlslField;
    private static MethodInfo? _shaderGetVertexAttrs;
    private static MethodInfo? _shaderApplySamplers;
    private static FieldInfo? _gdRtCountField;
    private static FieldInfo? _spcGdField;
    private static MethodInfo? _gdDisposeProgram;
    private static MethodInfo? _gdDisposeShader;

    private static FieldInfo? _glDrawBuffersField;
    private static Type? _drawBuffersEnumType;
    private static FieldInfo? _glCreateShaderField;
    private static FieldInfo? _glShaderSourceField;
    private static FieldInfo? _glCompileShaderField;
    private static FieldInfo? _glGetShaderivField;
    private static FieldInfo? _glCreateProgramField;
    private static FieldInfo? _glAttachShaderField;
    private static FieldInfo? _glLinkProgramField;
    private static FieldInfo? _glUseProgramField;
    private static FieldInfo? _glGetProgramivField;
    private static FieldInfo? _glDetachShaderField;
    private static MethodInfo? _glGetShaderMethod;
    private static MethodInfo? _glGetProgramMethod;
    private static Type? _shaderParamEnumType;
    private static Type? _programParamEnumType;
    private static MethodInfo? _glShaderSourceMethod;
    private static MethodInfo? _glGetShaderInfoLog;
    private static MethodInfo? _glGetProgramInfoLog;
    private static ConstructorInfo? _shaderProgramCtor;
    private static Action<string>? _log;
#if SVL_PC_PREVIEW
    private static int _mrtLogged;
#endif

    public static void EnsureInstalled(Action<string> log)
    {
        if (_installed) return;
        _log = log;
        try
        {
            var mg = typeof(Effect).Assembly;
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            var shaderType = mg.GetType("Microsoft.Xna.Framework.Graphics.Shader", throwOnError: true)!;
            _shaderGlslField = shaderType.GetField("_glslCode", any);
            _shaderGetVertexAttrs = shaderType.GetMethod("GetVertexAttributeLocations", any, [typeof(int)]);
            _shaderApplySamplers = shaderType.GetMethod("ApplySamplerTextureUnits", any, [typeof(int)]);

            _gdRtCountField = typeof(GraphicsDevice).GetField("_currentRenderTargetCount", any);
            _gdDisposeProgram = typeof(GraphicsDevice).GetMethod("DisposeProgram", any, [typeof(int)]);
            _gdDisposeShader = typeof(GraphicsDevice).GetMethod("DisposeShader", any, [typeof(int)]);

            var spcType = mg.GetType("Microsoft.Xna.Framework.Graphics.ShaderProgramCache", throwOnError: true)!;
            _spcGdField = spcType.GetField("_graphicsDevice", any);
            var spType = mg.GetType("Microsoft.Xna.Framework.Graphics.ShaderProgram", throwOnError: true)!;
            _shaderProgramCtor = spType.GetConstructor(any, binder: null, [typeof(int)], modifiers: null);

            var glType = mg.GetType("MonoGame.OpenGL.GL", throwOnError: true)!;
            _drawBuffersEnumType = mg.GetType("MonoGame.OpenGL.DrawBuffersEnum", throwOnError: true)!;
            _glDrawBuffersField = glType.GetField("DrawBuffers", any);

            // 直接解析 libGLESv3.so!glDrawBuffers 与预分配非托管附件数组，消除每次 MRT 切换的反射/装箱/DynamicInvoke。
            if (NativeLibrary.TryLoad("libGLESv3.so", out _libGles) &&
                NativeLibrary.TryGetExport(_libGles, "glDrawBuffers", out var drawBuffersPtr) &&
                drawBuffersPtr != IntPtr.Zero)
            {
                _nativeGlDrawBuffers = Marshal.GetDelegateForFunctionPointer<GlDrawBuffersFn>(drawBuffersPtr);
                for (var c = 2; c < NativeDrawBufferPtrs.Length; c++)
                {
                    var mem = Marshal.AllocHGlobal(c * sizeof(int));
                    for (var i = 0; i < c; i++)
                        Marshal.WriteInt32(mem, i * sizeof(int), GlColorAttachment0 + i);
                    NativeDrawBufferPtrs[c] = mem;
                }
            }
            _glCreateShaderField = glType.GetField("CreateShader", any);
            _glShaderSourceField = glType.GetField("ShaderSource", any) ?? glType.GetField("ShaderSourceInternal", any);
            _glCompileShaderField = glType.GetField("CompileShader", any);
            _glGetShaderivField = glType.GetField("GetShaderiv", any);
            _glCreateProgramField = glType.GetField("CreateProgram", any);
            _glAttachShaderField = glType.GetField("AttachShader", any);
            _glLinkProgramField = glType.GetField("LinkProgram", any);
            _glUseProgramField = glType.GetField("UseProgram", any);
            _glGetProgramivField = glType.GetField("GetProgramiv", any);
            _glDetachShaderField = glType.GetField("DetachShader", any);
            _glGetShaderInfoLog = glType.GetMethod("GetShaderInfoLog", any, [typeof(int)]);
            _glGetProgramInfoLog = glType.GetMethod("GetProgramInfoLog", any, [typeof(int)]);
            _glShaderSourceMethod = glType.GetMethod("ShaderSource", any, [typeof(int), typeof(string)]);
            _shaderParamEnumType = mg.GetType("MonoGame.OpenGL.ShaderParameter", throwOnError: true)!;
            _programParamEnumType = mg.GetType("MonoGame.OpenGL.GetProgramParameterName", throwOnError: true)!;
            _glGetShaderMethod = glType.GetMethod("GetShader", any, [typeof(int), _shaderParamEnumType, typeof(int).MakeByRefType()]);
            _glGetProgramMethod = glType.GetMethod("GetProgram", any, [typeof(int), _programParamEnumType, typeof(int).MakeByRefType()]);

            var harmony = new Harmony("io.qzz.svl.android-shader-bridge");

            // 1. Effect(GraphicsDevice, byte[], int, int)
            var effectCtor = typeof(Effect).GetConstructor(
                BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                [typeof(GraphicsDevice), typeof(byte[]), typeof(int), typeof(int)],
                modifiers: null);
            var effectPrefix = typeof(SvlPcAndroidShaderBridge).GetMethod(nameof(PrefixEffectCtor), any);
            if (effectCtor is not null && effectPrefix is not null)
                harmony.Patch(effectCtor, prefix: new HarmonyMethod(effectPrefix));
            else
                log("ShaderBridge warning: Effect..ctor not found.");

            // 2. ShaderProgramCache.Link(Shader, Shader)
            var linkMethod = spcType.GetMethod("Link", any, [shaderType, shaderType]);
            var linkPrefix = typeof(SvlPcAndroidShaderBridge).GetMethod(nameof(PrefixShaderLink), any);
            if (linkMethod is not null && linkPrefix is not null)
                harmony.Patch(linkMethod, prefix: new HarmonyMethod(linkPrefix));
            else
                log("ShaderBridge warning: ShaderProgramCache.Link not found.");

            // 3. GraphicsDevice.PlatformApplyRenderTargets()
            var applyRt = typeof(GraphicsDevice).GetMethod("PlatformApplyRenderTargets", any, Type.EmptyTypes);
            var applyRtPostfix = typeof(SvlPcAndroidShaderBridge).GetMethod(nameof(PostfixApplyRenderTargets), any);
            if (applyRt is not null && applyRtPostfix is not null)
                harmony.Patch(applyRt, postfix: new HarmonyMethod(applyRtPostfix));
            else
                log("ShaderBridge warning: GraphicsDevice.PlatformApplyRenderTargets not found.");

            _installed = true;
            log($"SvlPcAndroidShaderBridge installed (MGFX v9->v10, ESSL 3.00 MRT, glDrawBuffers native={_nativeGlDrawBuffers is not null}).");
        }
        catch (Exception ex)
        {
            log($"SvlPcAndroidShaderBridge failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void PrefixEffectCtor(ref byte[] effectCode, ref int index, ref int count)
    {
        try
        {
            var upgradedBytes = PcMgfxUpgrader.UpgradeIfNeeded(effectCode, index, count, out var upgraded);
            if (!upgraded) return;
            effectCode = upgradedBytes;
            index = 0;
            count = upgradedBytes.Length;
            _log?.Invoke($"Upgraded MGFX v9 -> v10 effect ({count} bytes).");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"MGFX v9 upgrade failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool PrefixShaderLink(object __instance, object vertexShader, object pixelShader, ref object? __result)
    {
        try
        {
            var psGlsl = _shaderGlslField?.GetValue(pixelShader) as string;
            if (string.IsNullOrEmpty(psGlsl) || !psGlsl.Contains("gl_FragData[", StringComparison.Ordinal))
                return true;

            var vsGlsl = _shaderGlslField?.GetValue(vertexShader) as string;
            if (string.IsNullOrEmpty(vsGlsl))
                return true;

            var vs300 = PcMgfxUpgrader.TranslateMojoShaderToEssl300(vsGlsl, isVertex: true);
            var ps300 = PcMgfxUpgrader.TranslateMojoShaderToEssl300(psGlsl, isVertex: false);

            var gd = _spcGdField?.GetValue(__instance) as GraphicsDevice;
            var vsHandle = CompileEssl300Shader(gd, GlVertexShader, vs300, "VS");
            var psHandle = CompileEssl300Shader(gd, GlFragmentShader, ps300, "PS");
            if (vsHandle == 0 || psHandle == 0)
            {
                if (vsHandle != 0) _gdDisposeShader?.Invoke(gd, [vsHandle]);
                if (psHandle != 0) _gdDisposeShader?.Invoke(gd, [psHandle]);
                return true;
            }

            var program = (int)_glCreateProgramField!.GetValue(null)!.GetType()
                .GetMethod("Invoke")!.Invoke(_glCreateProgramField.GetValue(null), null)!;
            var attach = (Delegate)_glAttachShaderField!.GetValue(null)!;
            attach.DynamicInvoke(program, vsHandle);
            attach.DynamicInvoke(program, psHandle);

            var link = (Delegate)_glLinkProgramField!.GetValue(null)!;
            link.DynamicInvoke(program);

            var use = (Delegate)_glUseProgramField!.GetValue(null)!;
            use.DynamicInvoke(program);

            _shaderGetVertexAttrs!.Invoke(vertexShader, [program]);
            _shaderApplySamplers!.Invoke(pixelShader, [program]);

            var linked = GetProgramInt(program, GlLinkStatus);
            var detach = (Delegate)_glDetachShaderField!.GetValue(null)!;
            detach.DynamicInvoke(program, vsHandle);
            detach.DynamicInvoke(program, psHandle);
            _gdDisposeShader?.Invoke(gd, [vsHandle]);
            _gdDisposeShader?.Invoke(gd, [psHandle]);

            if (linked == 0)
            {
                var info = _glGetProgramInfoLog?.Invoke(null, [program]) as string;
                _log?.Invoke($"ESSL 3.00 MRT program link failed: {info}");
                _gdDisposeProgram?.Invoke(gd, [program]);
                return true;
            }

            __result = _shaderProgramCtor!.Invoke([program]);
            _log?.Invoke($"Linked ESSL 3.00 MRT shader program #{program}.");
            return false;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"ESSL 3.00 MRT link bridge error: {ex.GetType().Name}: {ex.Message}");
            return true;
        }
    }

    private static int CompileEssl300Shader(GraphicsDevice? gd, int shaderType, string source, string label)
    {
        var create = (Delegate)_glCreateShaderField!.GetValue(null)!;
        var shader = (int)create.DynamicInvoke(Enum.ToObject(create.Method.GetParameters()[0].ParameterType, shaderType))!;

        if (_glShaderSourceMethod is not null)
        {
            _glShaderSourceMethod.Invoke(null, [shader, source]);
        }
        else
        {
            // 回退到底层 IntPtr ShaderSourceInternal(int, int, IntPtr, int*)
            var bytes = Encoding.UTF8.GetBytes(source + "\0");
            var handle = Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, handle, bytes.Length);
                var ptrArray = Marshal.AllocHGlobal(IntPtr.Size);
                try
                {
                    Marshal.WriteIntPtr(ptrArray, handle);
                    var srcDel = (Delegate)_glShaderSourceField!.GetValue(null)!;
                    srcDel.DynamicInvoke(shader, 1, ptrArray, IntPtr.Zero);
                }
                finally
                {
                    Marshal.FreeHGlobal(ptrArray);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(handle);
            }
        }

        var compile = (Delegate)_glCompileShaderField!.GetValue(null)!;
        compile.DynamicInvoke(shader);

        if (GetShaderInt(shader, GlCompileStatus) == 0)
        {
            var info = _glGetShaderInfoLog?.Invoke(null, [shader]) as string;
            _log?.Invoke($"ESSL 3.00 {label} compile failed: {info}");
            _gdDisposeShader?.Invoke(gd, [shader]);
            return 0;
        }

        return shader;
    }

    private static int GetShaderInt(int shader, int pname)
    {
        var args = new object[] { shader, Enum.ToObject(_shaderParamEnumType!, pname), 0 };
        _glGetShaderMethod!.Invoke(null, args);
        return (int)args[2];
    }

    private static int GetProgramInt(int program, int pname)
    {
        var args = new object[] { program, Enum.ToObject(_programParamEnumType!, pname), 0 };
        _glGetProgramMethod!.Invoke(null, args);
        return (int)args[2];
    }

    private static void PostfixApplyRenderTargets(GraphicsDevice __instance, int ____currentRenderTargetCount)
    {
        if (____currentRenderTargetCount <= 1) return;

        if (____currentRenderTargetCount < NativeDrawBufferPtrs.Length && _nativeGlDrawBuffers is not null)
        {
            _nativeGlDrawBuffers(____currentRenderTargetCount, NativeDrawBufferPtrs[____currentRenderTargetCount]);
#if SVL_PC_PREVIEW
            if (Interlocked.Exchange(ref _mrtLogged, 1) == 0)
            {
                SvlPcAndroidGlCompat.LogGlDriverCapabilitiesOnce();
                SvlPcAndroidGlCompat.LogMonoGameCapabilitiesOnce(__instance);
            }
#endif
            return;
        }

        try
        {
            if (_glDrawBuffersField is null || _drawBuffersEnumType is null)
                return;

            var del = _glDrawBuffersField.GetValue(null) as Delegate;
            if (del is null) return;

            var count = ____currentRenderTargetCount;
            if (!DrawBufferArrays.TryGetValue(count, out var buffers))
            {
                buffers = Array.CreateInstance(_drawBuffersEnumType, count);
                for (var i = 0; i < count; i++)
                    buffers.SetValue(Enum.ToObject(_drawBuffersEnumType, GlColorAttachment0 + i), i);
                DrawBufferArrays[count] = buffers;
            }

            del.DynamicInvoke(count, buffers);
#if SVL_PC_PREVIEW
            if (Interlocked.Exchange(ref _mrtLogged, 1) == 0)
            {
                SvlPcAndroidGlCompat.LogGlDriverCapabilitiesOnce();
                SvlPcAndroidGlCompat.LogMonoGameCapabilitiesOnce(__instance);
            }
#endif
        }
        catch (Exception ex)
        {
            _log?.Invoke($"glDrawBuffers postfix error: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
#endif
