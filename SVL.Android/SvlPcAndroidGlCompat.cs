#if SVL_A7_PCSMAPI_HARMONY || SVL_PCSMAPI_HARMONY
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;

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

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr EglGetProcAddressFn([MarshalAs(UnmanagedType.LPUTF8Str)] string procName);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlTexParameteriFn(uint target, uint pname, int param);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlTexParameterivFn(uint target, uint pname, IntPtr paramsPtr);

    private static bool _installed;
    private static readonly HashSet<string> PatchedAssemblies = new(StringComparer.Ordinal);
    private static readonly object Sync = new();
    private static Action<string>? _log;

    private static IntPtr _libGles;
    private static IntPtr _libEgl;
    private static EglGetProcAddressFn? _eglGetProcAddress;
    private static GlTexParameteriFn? _glTexParameteri;
    private static GlTexParameterivFn? _realGlTexParameteriv;
    private static FieldInfo? _singleChannelTexParamIvField;
    private static Type? _singleChannelTexParamIvType;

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

            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
            foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies())
                TryPatchAssembly(loaded);

            _installed = true;
            log($"SvlPcAndroidGlCompat installed (GLESv3={_libGles != IntPtr.Zero}, EGL={_eglGetProcAddress is not null}, TexParamI={_glTexParameteri is not null}).");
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
        if (name is not ("DynamicShader" or "DynamicShader.Core"))
            return;

        lock (Sync)
        {
            if (!PatchedAssemblies.Add(name)) return;
        }

        try
        {
            var harmony = new Harmony("io.qzz.svl.android-gl-compat." + name);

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
        }
        catch (Exception ex)
        {
            _log?.Invoke($"GlProc patch failed for {name}: {ex.GetType().Name}: {ex.Message}");
        }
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
            var managed = typeof(SvlPcAndroidGlCompat).GetMethod(nameof(ManagedTexParameteriv),
                BindingFlags.NonPublic | BindingFlags.Static)!;
            var typedDelegate = Delegate.CreateDelegate(_singleChannelTexParamIvType, managed);
            _singleChannelTexParamIvField.SetValue(null, typedDelegate);
            _log?.Invoke("Installed SingleChannelTarget ES 3.0 swizzle delegate.");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Failed to install swizzle delegate: {ex.GetType().Name}: {ex.Message}");
        }
    }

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
