#if SVL_A7_PCSMAPI_HARMONY || SVL_PCSMAPI_HARMONY
using System.Diagnostics;
using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>
/// 针对 MonoGame 3.8.5.1 OpenGL ES 3.x 的通用渲染快路径：
/// 1) 将 SpriteBatcher.FlushVertexArray 的 PlatformDrawUserIndexedPrimitives 替换为
///    4 MiB 流式 Ring VBO + 静态 Quad IBO（优先 glDrawElementsBaseVertex，回退 glDrawElements），
///    消除每 flush 2x GCHandle.Alloc/Free、2x glBindBuffer(0)、客户端数组拷贝与冗余顶点属性切换；
/// 2) 对 ConstantBuffer.PlatformApply 按 (ShaderProgram, uniformLocation) 维度去重，
///    消除 VS/PS 常量缓冲区互抢单一静态 _lastConstantBufferApplied 导致的冗余 glUniform4fv。
/// </summary>
internal static unsafe class SvlPcGlesFastPath
{
    private const uint GlArrayBuffer = 0x8892;
    private const uint GlElementArrayBuffer = 0x8893;
    private const uint GlStaticDraw = 0x88E4;
    private const uint GlStreamDraw = 0x88E0;
    private const uint GlTriangles = 0x0004;
    private const uint GlUnsignedShort = 0x1403;
    private const uint GlMapWriteBit = 0x0002;
    private const uint GlMapUnsynchronizedBit = 0x0020;
    private const uint GlMapPersistentBitExt = 0x0040;
    private const uint GlMapCoherentBitExt = 0x0080;
    private const uint GlSyncGpuCommandsComplete = 0x9117;
    private const uint GlSyncFlushCommandsBit = 0x00000001;
    private const uint GlAlreadySignaled = 0x911A;
    private const uint GlConditionSatisfied = 0x911C;
    private const uint GlExtensions = 0x1F03;
    private const uint GlNumExtensions = 0x821D;
    private const uint GlTexture0 = 0x84C0;

    private const int VertexStride = 24; // sizeof(VertexPositionColorTexture)
    private const int PersistentSegmentCount = 4;
    private const int PersistentSegmentBytes = 3 * 1024 * 1024;
    private const int PersistentSegmentVertices = PersistentSegmentBytes / VertexStride; // 131_072
    private const int PersistentTotalBytes = PersistentSegmentCount * PersistentSegmentVertices * VertexStride;
    private const int RingBufferBytes = 4 * 1024 * 1024;
    private const int RingCapacityVertices = RingBufferBytes / VertexStride; // 174_762
    private const int MaxStaticQuads = PcGlesRingBufferMath.DefaultMaxStaticQuads; // 16_384

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlGenBuffersFn(int n, out uint buffers);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlBindBufferFn(uint target, uint buffer);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlBufferDataFn(uint target, nint size, IntPtr data, uint usage);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlBufferSubDataFn(uint target, nint offset, nint size, IntPtr data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlBufferStorageExtFn(uint target, nint size, IntPtr data, uint flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr GlMapBufferRangeFn(uint target, nint offset, nint length, uint access);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte GlUnmapBufferFn(uint target);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr GlFenceSyncFn(uint condition, uint flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint GlClientWaitSyncFn(IntPtr sync, uint flags, ulong timeout);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlDeleteSyncFn(IntPtr sync);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint GlGetErrorFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr GlGetStringFn(uint name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr GlGetStringiFn(uint name, uint index);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlGetIntegervFn(uint pname, out int data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlDrawElementsFn(uint mode, int count, uint type, IntPtr indices);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlDrawElementsBaseVertexFn(uint mode, int count, uint type, IntPtr indices, int baseVertex);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlVertexAttribPointerFn(int index, int size, uint type, byte normalized, int stride, IntPtr pointer);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlEnableVertexAttribArrayFn(int index);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlDisableVertexAttribArrayFn(int index);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlActiveTextureFn(uint texture);

    private readonly struct AttrSpec
    {
        public readonly int Location;
        public readonly int Size;
        public readonly uint Type;
        public readonly byte Normalized;
        public readonly int Offset;

        public AttrSpec(int location, int size, uint type, bool normalized, int offset)
        {
            Location = location;
            Size = size;
            Type = type;
            Normalized = normalized ? (byte)1 : (byte)0;
            Offset = offset;
        }
    }

    private sealed class CachedDeclLayout
    {
        public readonly AttrSpec[] Elements;
        public readonly bool[] EnabledAttributes;
        public readonly uint EnabledMask;
        public readonly bool MaskFitsU32;

        public CachedDeclLayout(AttrSpec[] elements, bool[] enabledAttributes)
        {
            Elements = elements;
            EnabledAttributes = enabledAttributes;
            MaskFitsU32 = enabledAttributes.Length <= 32;
            uint mask = 0;
            if (MaskFitsU32)
            {
                for (var i = 0; i < enabledAttributes.Length; i++)
                {
                    if (enabledAttributes[i])
                        mask |= 1u << i;
                }
            }
            EnabledMask = mask;
        }
    }

    private readonly record struct LayoutKey(VertexDeclaration Decl, int ProgramHash);
    private readonly record struct CbSlotEntry(object Program, object Buffer);

    // 原生 GLES 函数
    private static GlGenBuffersFn? _glGenBuffers;
    private static GlBindBufferFn? _glBindBuffer;
    private static GlBufferDataFn? _glBufferData;
    private static GlBufferSubDataFn? _glBufferSubData;
    private static GlBufferStorageExtFn? _glBufferStorageExt;
    private static GlMapBufferRangeFn? _glMapBufferRange;
    private static GlUnmapBufferFn? _glUnmapBuffer;
    private static GlFenceSyncFn? _glFenceSync;
    private static GlClientWaitSyncFn? _glClientWaitSync;
    private static GlDeleteSyncFn? _glDeleteSync;
    private static GlGetErrorFn? _glGetError;
    private static GlGetStringFn? _glGetString;
    private static GlGetStringiFn? _glGetStringi;
    private static GlGetIntegervFn? _glGetIntegerv;
    private static GlDrawElementsFn? _glDrawElements;
    private static GlDrawElementsBaseVertexFn? _glDrawElementsBaseVertex;
    private static GlVertexAttribPointerFn? _glVertexAttribPointer;
    private static GlEnableVertexAttribArrayFn? _glEnableVertexAttribArray;
    private static GlDisableVertexAttribArrayFn? _glDisableVertexAttribArray;
    private static GlActiveTextureFn? _glActiveTexture;

    // 预编译 MonoGame 访问委托
    private static Action<GraphicsDevice, bool>? _applyState;
    private static Func<GraphicsDevice, object?>? _getVertexShader;
    private static Func<GraphicsDevice, int>? _getShaderProgramHash;
    private static Func<GraphicsDevice, bool>? _willApplyStateRebindIndexBuffer;
    private static Action<GraphicsDevice>? _markMgBuffersDirty;
    private static Func<List<int>?>? _getEnabledVertexAttributes;
    private static Action<GraphicsResource, GraphicsDevice>? _setResourceDevice;
    private static Func<VertexDeclaration, object, int, CachedDeclLayout?>? _buildDeclLayout;

    private static Func<object, int>? _getShaderProgramId;

    // 采样器脏位掩码快路径委托
    private static Func<TextureCollection, Texture[]?>? _getTextureCollectionArray;
    private static Func<Texture, SamplerState?>? _getTexLastSampler;
    private static Action<Texture, SamplerState?>? _setTexLastSampler;
    private static Action<SamplerState, GraphicsDevice, Texture>? _activateSamplerForTex;

    // 运行时 GL 状态（仅在游戏渲染线程使用）
    private static bool _installed;
    private static bool _vboFastPathReady;
    private static bool _cbDedupReady;
    private static bool _samplerFastPathReady;
    private static int _samplerCheckMask = -1;
    private static Action<string>? _log;
    private static GraphicsDevice? _ownerDevice;
    private static uint _ringVbo;
    private static uint _quadIbo;
    private static byte* _persistentPtr;
    private static bool _usingPersistent;
    private static readonly IntPtr[] SegmentFences = new IntPtr[PersistentSegmentCount];
    private static int _cursorVertices;
    private static bool _vboStateDirty = true;
    private static int _lastProgramHash;
    private static VertexDeclaration? _lastDecl;
    private static int _lastLayoutProgHash;
    private static VertexDeclaration? _lastLayoutDecl;
    private static CachedDeclLayout? _lastLayoutCached;
    private static readonly Dictionary<LayoutKey, CachedDeclLayout> LayoutCache = new();
    private static long _cbSlot0Key = -1;
    private static CbSlotEntry _cbSlot0Entry;
    private static long _cbSlot1Key = -1;
    private static CbSlotEntry _cbSlot1Entry;
    private static readonly Dictionary<long, CbSlotEntry> LastCbBySlot = new();

    [ThreadStatic]
    private static int _spriteBatchFlushDepth;

    // 8s 统计窗口计数
    private static int _windowFastDraws;
    private static int _windowOrphans;
    private static int _windowCbSkips;
    private static int _windowSamplerSkips;

    internal static void EnterSpriteBatchFlush() => _spriteBatchFlushDepth++;

    internal static void ExitSpriteBatchFlush()
    {
        if (_spriteBatchFlushDepth > 0)
            _spriteBatchFlushDepth--;
    }

    internal static (int FastDraws, int Orphans, int CbSkips, int SamplerSkips) TakeWindowStats()
    {
        var fast = _windowFastDraws;
        var orphans = _windowOrphans;
        var cbSkips = _windowCbSkips;
        var sampSkips = _windowSamplerSkips;
        _windowFastDraws = 0;
        _windowOrphans = 0;
        _windowCbSkips = 0;
        _windowSamplerSkips = 0;
        return (fast, orphans, cbSkips, sampSkips);
    }

    internal static void EnsureInstalled(Func<string, IntPtr> resolveRaw, Action<string> log)
    {
        if (_installed) return;
        _installed = true;
        _log = log;

        try
        {
            if (Unsafe.SizeOf<VertexPositionColorTexture>() != VertexStride)
            {
                log($"SvlPcGlesFastPath skipped: unexpected VertexPositionColorTexture size={Unsafe.SizeOf<VertexPositionColorTexture>()}.");
                return;
            }

            var harmony = new Harmony("io.qzz.svl.android-gles-fastpath");
            _vboFastPathReady = TryInstallRingVboFastPath(resolveRaw, harmony, log);
            _cbDedupReady = TryInstallConstantBufferDedup(harmony, log);
            _samplerFastPathReady = TryInstallSamplerFastPath(resolveRaw, harmony, log);

            log($"SvlPcGlesFastPath installed (RingVbo={_vboFastPathReady}, BaseVertex={_glDrawElementsBaseVertex is not null}, PersistentCap={_glBufferStorageExt is not null && _glMapBufferRange is not null && _glFenceSync is not null}, MapRange={_glMapBufferRange is not null}, CbDedup={_cbDedupReady}, SamplerFast={_samplerFastPathReady}).");
        }
        catch (Exception ex)
        {
            log($"SvlPcGlesFastPath init failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static T? BindGl<T>(Func<string, IntPtr> resolveRaw, string name) where T : Delegate
    {
        var ptr = resolveRaw(name);
        return ptr != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<T>(ptr) : null;
    }

    private static bool TryInstallRingVboFastPath(Func<string, IntPtr> resolveRaw, Harmony harmony, Action<string> log)
    {
        _glGenBuffers = BindGl<GlGenBuffersFn>(resolveRaw, "glGenBuffers");
        _glBindBuffer = BindGl<GlBindBufferFn>(resolveRaw, "glBindBuffer");
        _glBufferData = BindGl<GlBufferDataFn>(resolveRaw, "glBufferData");
        _glBufferSubData = BindGl<GlBufferSubDataFn>(resolveRaw, "glBufferSubData");
        _glBufferStorageExt = BindGl<GlBufferStorageExtFn>(resolveRaw, "glBufferStorageEXT");
        _glMapBufferRange = BindGl<GlMapBufferRangeFn>(resolveRaw, "glMapBufferRange");
        _glUnmapBuffer = BindGl<GlUnmapBufferFn>(resolveRaw, "glUnmapBuffer");
        _glFenceSync = BindGl<GlFenceSyncFn>(resolveRaw, "glFenceSync");
        _glClientWaitSync = BindGl<GlClientWaitSyncFn>(resolveRaw, "glClientWaitSync");
        _glDeleteSync = BindGl<GlDeleteSyncFn>(resolveRaw, "glDeleteSync");
        _glGetError = BindGl<GlGetErrorFn>(resolveRaw, "glGetError");
        _glGetString = BindGl<GlGetStringFn>(resolveRaw, "glGetString");
        _glGetStringi = BindGl<GlGetStringiFn>(resolveRaw, "glGetStringi");
        _glGetIntegerv = BindGl<GlGetIntegervFn>(resolveRaw, "glGetIntegerv");
        _glDrawElements = BindGl<GlDrawElementsFn>(resolveRaw, "glDrawElements");
        _glDrawElementsBaseVertex = BindGl<GlDrawElementsBaseVertexFn>(resolveRaw, "glDrawElementsBaseVertex");
        _glVertexAttribPointer = BindGl<GlVertexAttribPointerFn>(resolveRaw, "glVertexAttribPointer");
        _glEnableVertexAttribArray = BindGl<GlEnableVertexAttribArrayFn>(resolveRaw, "glEnableVertexAttribArray");
        _glDisableVertexAttribArray = BindGl<GlDisableVertexAttribArrayFn>(resolveRaw, "glDisableVertexAttribArray");

        if (_glGenBuffers is null || _glBindBuffer is null || _glBufferData is null ||
            _glBufferSubData is null || _glDrawElements is null ||
            _glVertexAttribPointer is null || _glEnableVertexAttribArray is null ||
            _glDisableVertexAttribArray is null)
        {
            log("SvlPcGlesFastPath RingVbo skipped: required GLES3 buffer/attrib functions missing.");
            return false;
        }

        if (!BindGraphicsDeviceAccessors(log))
            return false;

        const BindingFlags instAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        const BindingFlags statAny = BindingFlags.Static | BindingFlags.NonPublic;
        var gdType = typeof(GraphicsDevice);
        var self = typeof(SvlPcGlesFastPath);

        MethodInfo? drawUserGeneric = null;
        foreach (var m in gdType.GetMethods(instAny))
        {
            if (m.Name != "PlatformDrawUserIndexedPrimitives" || !m.IsGenericMethodDefinition)
                continue;
            var ps = m.GetParameters();
            if (ps.Length == 8 && ps[4].ParameterType == typeof(short[]))
            {
                drawUserGeneric = m;
                break;
            }
        }

        if (drawUserGeneric is null)
        {
            log("SvlPcGlesFastPath RingVbo skipped: PlatformDrawUserIndexedPrimitives<T>(short[]) not found.");
            return false;
        }

        var closedDrawUser = drawUserGeneric.MakeGenericMethod(typeof(VertexPositionColorTexture));
        var shaderType = gdType.Assembly.GetType("Microsoft.Xna.Framework.Graphics.Shader", throwOnError: false);
        if (shaderType is null)
        {
            log("SvlPcGlesFastPath RingVbo skipped: MonoGame Shader type not found.");
            return false;
        }
        var applyAttribs = gdType.GetMethod("ApplyAttribs", instAny, [shaderType, typeof(int)]);
        var vdApply = typeof(VertexDeclaration).GetMethod("Apply", instAny, [shaderType, typeof(IntPtr), typeof(int)]);
        var markDirty = self.GetMethod(nameof(PostfixMarkVboStateDirty), statAny);

        harmony.Patch(closedDrawUser,
            prefix: new HarmonyMethod(self.GetMethod(nameof(PrefixDrawUserIndexedVpct), statAny)));

        if (applyAttribs is not null && markDirty is not null)
            harmony.Patch(applyAttribs, postfix: new HarmonyMethod(markDirty));
        if (vdApply is not null && markDirty is not null)
            harmony.Patch(vdApply, postfix: new HarmonyMethod(markDirty));

        return true;
    }

    private static bool BindGraphicsDeviceAccessors(Action<string> log)
    {
        try
        {
            const BindingFlags instAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags statAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var gdType = typeof(GraphicsDevice);

            var applyState = gdType.GetMethod("ApplyState", instAny, [typeof(bool)]);
            var vertexShaderField = gdType.GetField("_vertexShader", instAny);
            var progHashProp = gdType.GetProperty("ShaderProgramHash", instAny)?.GetMethod;
            var idxDirtyField = gdType.GetField("_indexBufferDirty", instAny);
            var idxBufField = gdType.GetField("_indexBuffer", instAny);
            var vbDirtyField = gdType.GetField("_vertexBuffersDirty", instAny);
            var attribsDirtyField = gdType.GetField("_attribsDirty", statAny);
            var enabledAttribsField = gdType.GetField("_enabledVertexAttributes", statAny);
            var setResDevice = typeof(GraphicsResource).GetMethod("set_GraphicsDevice", instAny, [gdType]);

            var shaderType = gdType.Assembly.GetType("Microsoft.Xna.Framework.Graphics.Shader", throwOnError: false);
            var getAttrInfo = shaderType is not null
                ? typeof(VertexDeclaration).GetMethod("GetAttributeInfo", instAny, [shaderType, typeof(int)])
                : null;
            var attrInfoType = getAttrInfo?.ReturnType;
            var enabledArrField = attrInfoType?.GetField("EnabledAttributes", instAny);
            var elementsField = attrInfoType?.GetField("Elements", instAny);
            var elemType = elementsField?.FieldType.IsGenericType == true
                ? elementsField.FieldType.GetGenericArguments()[0]
                : null;
            var elOffsetField = elemType?.GetField("Offset", instAny);
            var elLocField = elemType?.GetField("AttributeLocation", instAny);
            var elNumField = elemType?.GetField("NumberOfElements", instAny);
            var elTypeField = elemType?.GetField("VertexAttribPointerType", instAny);
            var elNormField = elemType?.GetField("Normalized", instAny);

            if (applyState is null || vertexShaderField is null || progHashProp is null ||
                idxDirtyField is null || idxBufField is null || vbDirtyField is null ||
                attribsDirtyField is null || enabledAttribsField is null || setResDevice is null ||
                getAttrInfo is null || attrInfoType is null || enabledArrField is null ||
                elementsField is null || elemType is null || elOffsetField is null ||
                elLocField is null || elNumField is null || elTypeField is null || elNormField is null)
            {
                log("SvlPcGlesFastPath skipped: one or more MonoGame GraphicsDevice/VertexDeclaration members missing.");
                return false;
            }

            var gdParam = Expression.Parameter(gdType, "gd");
            var boolParam = Expression.Parameter(typeof(bool), "flag");
            var resParam = Expression.Parameter(typeof(GraphicsResource), "res");

            _applyState = Expression.Lambda<Action<GraphicsDevice, bool>>(
                Expression.Call(gdParam, applyState, boolParam), gdParam, boolParam).Compile();
            _getVertexShader = Expression.Lambda<Func<GraphicsDevice, object?>>(
                Expression.Convert(Expression.Field(gdParam, vertexShaderField), typeof(object)), gdParam).Compile();
            _getShaderProgramHash = Expression.Lambda<Func<GraphicsDevice, int>>(
                Expression.Call(gdParam, progHashProp), gdParam).Compile();
            _willApplyStateRebindIndexBuffer = Expression.Lambda<Func<GraphicsDevice, bool>>(
                Expression.AndAlso(
                    Expression.Field(gdParam, idxDirtyField),
                    Expression.NotEqual(Expression.Field(gdParam, idxBufField), Expression.Constant(null, idxBufField.FieldType))),
                gdParam).Compile();
            _markMgBuffersDirty = Expression.Lambda<Action<GraphicsDevice>>(
                Expression.Block(
                    Expression.Assign(Expression.Field(gdParam, vbDirtyField), Expression.Constant(true)),
                    Expression.Assign(Expression.Field(gdParam, idxDirtyField), Expression.Constant(true)),
                    Expression.Assign(Expression.Field(null, attribsDirtyField), Expression.Constant(true))),
                gdParam).Compile();
            _getEnabledVertexAttributes = Expression.Lambda<Func<List<int>?>>(
                Expression.Field(null, enabledAttribsField)).Compile();
            _setResourceDevice = Expression.Lambda<Action<GraphicsResource, GraphicsDevice>>(
                Expression.Call(resParam, setResDevice, gdParam), resParam, gdParam).Compile();

            var vdParam = Expression.Parameter(typeof(VertexDeclaration), "vd");
            var shParam = Expression.Parameter(typeof(object), "sh");
            var phParam = Expression.Parameter(typeof(int), "ph");
            var getAttrInfoObj = Expression.Lambda<Func<VertexDeclaration, object, int, object>>(
                Expression.Convert(Expression.Call(vdParam, getAttrInfo, Expression.Convert(shParam, shaderType!), phParam), typeof(object)),
                vdParam, shParam, phParam).Compile();

            var infoParam = Expression.Parameter(typeof(object), "info");
            var getEnabledArr = Expression.Lambda<Func<object, bool[]>>(
                Expression.Field(Expression.Convert(infoParam, attrInfoType), enabledArrField), infoParam).Compile();
            var getElementsObj = Expression.Lambda<Func<object, System.Collections.IList>>(
                Expression.Convert(Expression.Field(Expression.Convert(infoParam, attrInfoType), elementsField), typeof(System.Collections.IList)),
                infoParam).Compile();

            var elemParam = Expression.Parameter(typeof(object), "el");
            var elemCast = Expression.Convert(elemParam, elemType);
            var readAttrSpec = Expression.Lambda<Func<object, AttrSpec>>(
                Expression.New(
                    typeof(AttrSpec).GetConstructors().Single(),
                    Expression.Field(elemCast, elLocField),
                    Expression.Field(elemCast, elNumField),
                    Expression.Convert(Expression.Field(elemCast, elTypeField), typeof(uint)),
                    Expression.Field(elemCast, elNormField),
                    Expression.Field(elemCast, elOffsetField)),
                elemParam).Compile();

            _buildDeclLayout = (decl, shader, progHash) =>
            {
                var info = getAttrInfoObj(decl, shader, progHash);
                if (info is null) return null;
                var enabled = getEnabledArr(info);
                var list = getElementsObj(info);
                if (enabled is null || list is null || list.Count == 0) return null;
                var specs = new AttrSpec[list.Count];
                for (var i = 0; i < list.Count; i++)
                {
                    var item = list[i];
                    if (item is null) return null;
                    specs[i] = readAttrSpec(item);
                }
                return new CachedDeclLayout(specs, enabled);
            };

            return true;
        }
        catch (Exception ex)
        {
            log($"SvlPcGlesFastPath accessor bind failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool TryInstallConstantBufferDedup(Harmony harmony, Action<string> log)
    {
        try
        {
            const BindingFlags instAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags statAny = BindingFlags.Static | BindingFlags.NonPublic;
            var mgAsm = typeof(GraphicsDevice).Assembly;
            var cbType = mgAsm.GetType("Microsoft.Xna.Framework.Graphics.ConstantBuffer", throwOnError: false);
            var spType = mgAsm.GetType("Microsoft.Xna.Framework.Graphics.ShaderProgram", throwOnError: false);
            var platformApply = cbType?.GetMethod("PlatformApply", instAny, [typeof(GraphicsDevice), spType!]);
            var spProgField = spType?.GetField("Program", instAny);

            if (cbType is null || spType is null || platformApply is null || spProgField is null)
            {
                log("SvlPcGlesFastPath CbDedup skipped: ConstantBuffer/ShaderProgram members missing.");
                return false;
            }

            var objParam = Expression.Parameter(typeof(object), "o");
            _getShaderProgramId = Expression.Lambda<Func<object, int>>(
                Expression.Field(Expression.Convert(objParam, spType), spProgField), objParam).Compile();

            var self = typeof(SvlPcGlesFastPath);
            harmony.Patch(platformApply,
                prefix: new HarmonyMethod(self.GetMethod(nameof(PrefixConstantBufferApply), statAny)),
                postfix: new HarmonyMethod(self.GetMethod(nameof(PostfixConstantBufferApply), statAny)));
            return true;
        }
        catch (Exception ex)
        {
            log($"SvlPcGlesFastPath CbDedup failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool TryInstallSamplerFastPath(Func<string, IntPtr> resolveRaw, Harmony harmony, Action<string> log)
    {
        try
        {
            _glActiveTexture = BindGl<GlActiveTextureFn>(resolveRaw, "glActiveTexture");
            if (_glActiveTexture is null)
            {
                log("SvlPcGlesFastPath SamplerFast skipped: glActiveTexture missing.");
                return false;
            }

            const BindingFlags instAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags statAny = BindingFlags.Static | BindingFlags.NonPublic;

            var tcType = typeof(TextureCollection);
            var texType = typeof(Texture);
            var ssType = typeof(SamplerState);
            var sscType = typeof(SamplerStateCollection);

            var texturesField = tcType.GetField("_textures", instAny);
            var glLastSamplerField = texType.GetField("glLastSamplerState", instAny);
            var glTargetField = texType.GetField("glTarget", instAny);
            var levelCountProp = texType.GetProperty("LevelCount", instAny)?.GetMethod;
            var activateMethod = ssType.GetMethod("Activate", instAny);

            var setTexturesMethod = tcType.GetMethod("PlatformSetTextures", instAny, [typeof(GraphicsDevice)]);
            var setSamplerStateMethod = sscType.GetMethod("PlatformSetSamplerState", instAny, [typeof(int)]);
            var clearSamplersMethod = sscType.GetMethod("PlatformClear", instAny, Type.EmptyTypes);
            var dirtySamplersMethod = sscType.GetMethod("PlatformDirty", instAny, Type.EmptyTypes);
            var setSamplersMethod = sscType.GetMethod("PlatformSetSamplers", instAny, [typeof(GraphicsDevice)]);

            if (texturesField is null || glLastSamplerField is null || glTargetField is null ||
                levelCountProp is null || activateMethod is null || setTexturesMethod is null ||
                setSamplerStateMethod is null || clearSamplersMethod is null ||
                dirtySamplersMethod is null || setSamplersMethod is null)
            {
                log("SvlPcGlesFastPath SamplerFast skipped: one or more MonoGame Texture/Sampler members missing.");
                return false;
            }

            var tcParam = Expression.Parameter(tcType, "tc");
            var texParam = Expression.Parameter(texType, "tex");
            var ssParam = Expression.Parameter(ssType, "ss");
            var gdParam = Expression.Parameter(typeof(GraphicsDevice), "gd");

            _getTextureCollectionArray = Expression.Lambda<Func<TextureCollection, Texture[]?>>(
                Expression.Field(tcParam, texturesField), tcParam).Compile();
            _getTexLastSampler = Expression.Lambda<Func<Texture, SamplerState?>>(
                Expression.Field(texParam, glLastSamplerField), texParam).Compile();
            _setTexLastSampler = Expression.Lambda<Action<Texture, SamplerState?>>(
                Expression.Assign(Expression.Field(texParam, glLastSamplerField), ssParam), texParam, ssParam).Compile();
            _activateSamplerForTex = Expression.Lambda<Action<SamplerState, GraphicsDevice, Texture>>(
                Expression.Call(
                    ssParam,
                    activateMethod,
                    gdParam,
                    Expression.Field(texParam, glTargetField),
                    Expression.GreaterThan(Expression.Call(texParam, levelCountProp), Expression.Constant(1))),
                ssParam, gdParam, texParam).Compile();

            var self = typeof(SvlPcGlesFastPath);
            harmony.Patch(setTexturesMethod,
                prefix: new HarmonyMethod(self.GetMethod(nameof(PrefixNoteDirtyTextures), statAny)));
            harmony.Patch(setSamplerStateMethod,
                postfix: new HarmonyMethod(self.GetMethod(nameof(PostfixSamplerSlotDirty), statAny)));
            harmony.Patch(clearSamplersMethod,
                postfix: new HarmonyMethod(self.GetMethod(nameof(PostfixSamplerAllDirty), statAny)));
            harmony.Patch(dirtySamplersMethod,
                postfix: new HarmonyMethod(self.GetMethod(nameof(PostfixSamplerAllDirty), statAny)));
            harmony.Patch(setSamplersMethod,
                prefix: new HarmonyMethod(self.GetMethod(nameof(PrefixPlatformSetSamplers), statAny)));

            return true;
        }
        catch (Exception ex)
        {
            log($"SvlPcGlesFastPath SamplerFast failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static void PrefixNoteDirtyTextures(int ____dirty)
    {
        if (____dirty != 0)
            _samplerCheckMask |= ____dirty;
    }

    private static void PostfixSamplerSlotDirty(int __0)
    {
        if ((uint)__0 < 32u)
            _samplerCheckMask |= 1 << __0;
    }

    private static void PostfixSamplerAllDirty()
    {
        _samplerCheckMask = -1;
    }

    private static bool PrefixPlatformSetSamplers(
        SamplerStateCollection __instance,
        GraphicsDevice? __0,
        SamplerState[]? ____actualSamplers)
    {
        if (__0 is null || ____actualSamplers is null || !ReferenceEquals(__instance, __0.SamplerStates))
            return true;

        var mask = _samplerCheckMask;
        if (mask == 0)
        {
            _windowSamplerSkips++;
            return false;
        }

        _samplerCheckMask = 0;
        var textures = _getTextureCollectionArray!(__0.Textures);
        if (textures is null)
        {
            _samplerCheckMask = -1;
            return true;
        }

        var limit = Math.Min(____actualSamplers.Length, textures.Length);
        if (mask == 1)
        {
            if (limit > 0)
            {
                var sampler0 = ____actualSamplers[0];
                var tex0 = textures[0];
                if (sampler0 is not null && tex0 is not null && !ReferenceEquals(sampler0, _getTexLastSampler!(tex0)))
                {
                    _glActiveTexture!(GlTexture0);
                    _activateSamplerForTex!(sampler0, __0, tex0);
                    _setTexLastSampler!(tex0, sampler0);
                    return false;
                }
            }
            _windowSamplerSkips++;
            return false;
        }

        var umask = (uint)mask;
        var activated = false;
        while (umask != 0u)
        {
            var i = BitOperations.TrailingZeroCount(umask);
            umask &= umask - 1u;
            if (i >= limit) break;
            var sampler = ____actualSamplers[i];
            var tex = textures[i];
            if (sampler is not null && tex is not null && !ReferenceEquals(sampler, _getTexLastSampler!(tex)))
            {
                _glActiveTexture!(GlTexture0 + (uint)i);
                _activateSamplerForTex!(sampler, __0, tex);
                _setTexLastSampler!(tex, sampler);
                activated = true;
            }
        }
        if (!activated)
            _windowSamplerSkips++;
        return false;
    }

    private static bool PrefixConstantBufferApply(
        object __instance,
        object? __1,
        object? ____shaderProgram,
        int ____location,
        bool ____dirty)
    {
        if (__1 is null || _getShaderProgramId is null)
            return true;

        if (!ReferenceEquals(____shaderProgram, __1))
            return true;

        if (____location < 0)
            return false;

        if (!____dirty)
        {
            var progId = _getShaderProgramId(__1);
            var key = ((long)progId << 32) | (uint)____location;
            if ((key == _cbSlot0Key && ReferenceEquals(_cbSlot0Entry.Program, __1) && ReferenceEquals(_cbSlot0Entry.Buffer, __instance)) ||
                (key == _cbSlot1Key && ReferenceEquals(_cbSlot1Entry.Program, __1) && ReferenceEquals(_cbSlot1Entry.Buffer, __instance)))
            {
                _windowCbSkips++;
                return false;
            }
            if (LastCbBySlot.TryGetValue(key, out var entry) &&
                ReferenceEquals(entry.Program, __1) &&
                ReferenceEquals(entry.Buffer, __instance))
            {
                if (_cbSlot0Key != key && _cbSlot1Key != key)
                {
                    _cbSlot1Key = _cbSlot0Key;
                    _cbSlot1Entry = _cbSlot0Entry;
                    _cbSlot0Key = key;
                    _cbSlot0Entry = entry;
                }
                _windowCbSkips++;
                return false;
            }
        }

        return true;
    }

    private static void PostfixConstantBufferApply(
        object __instance,
        object? __1,
        object? ____shaderProgram,
        int ____location)
    {
        if (__1 is null || _getShaderProgramId is null)
            return;

        if (!ReferenceEquals(____shaderProgram, __1))
            return;

        if (____location < 0)
            return;

        var progId = _getShaderProgramId(__1);
        var key = ((long)progId << 32) | (uint)____location;
        var entry = new CbSlotEntry(__1, __instance);
        if (key == _cbSlot0Key)
        {
            _cbSlot0Entry = entry;
        }
        else if (key == _cbSlot1Key)
        {
            _cbSlot1Entry = entry;
        }
        else
        {
            _cbSlot1Key = _cbSlot0Key;
            _cbSlot1Entry = _cbSlot0Entry;
            _cbSlot0Key = key;
            _cbSlot0Entry = entry;
        }
        LastCbBySlot[key] = entry;
    }

    private static void PostfixMarkVboStateDirty()
    {
        _vboStateDirty = true;
    }

    private static bool HasExtension(string target)
    {
        if (_glGetIntegerv is not null && _glGetStringi is not null)
        {
            _glGetIntegerv(GlNumExtensions, out var count);
            for (var i = 0; i < count && i < 1024; i++)
            {
                var p = _glGetStringi(GlExtensions, (uint)i);
                if (p == IntPtr.Zero) continue;
                var ext = Marshal.PtrToStringUTF8(p);
                if (string.Equals(ext, target, StringComparison.Ordinal))
                    return true;
            }
        }

        if (_glGetString is not null)
        {
            var allPtr = _glGetString(GlExtensions);
            if (allPtr != IntPtr.Zero)
            {
                var all = Marshal.PtrToStringUTF8(allPtr);
                if (!string.IsNullOrEmpty(all))
                {
                    foreach (var ext in all.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (string.Equals(ext, target, StringComparison.Ordinal))
                            return true;
                    }
                }
            }
        }

        return false;
    }

    private static void DrainGlErrors()
    {
        if (_glGetError is null) return;
        for (var i = 0; i < 8 && _glGetError() != 0; i++) { }
    }

    private static void EnsureBuffers(GraphicsDevice gd)
    {
        if (ReferenceEquals(_ownerDevice, gd) && _ringVbo != 0 && _quadIbo != 0)
            return;

        if (_glDeleteSync is not null)
        {
            for (var i = 0; i < SegmentFences.Length; i++)
            {
                if (SegmentFences[i] != IntPtr.Zero)
                {
                    _glDeleteSync(SegmentFences[i]);
                    SegmentFences[i] = IntPtr.Zero;
                }
            }
        }
        else
        {
            Array.Clear(SegmentFences);
        }

        _ownerDevice = gd;
        _persistentPtr = null;
        _usingPersistent = false;
        _cursorVertices = 0;
        _vboStateDirty = true;
        _samplerCheckMask = -1;
        _lastProgramHash = 0;
        _lastDecl = null;
        _lastLayoutProgHash = 0;
        _lastLayoutDecl = null;
        _lastLayoutCached = null;
        LayoutCache.Clear();
        _cbSlot0Key = -1;
        _cbSlot0Entry = default;
        _cbSlot1Key = -1;
        _cbSlot1Entry = default;
        LastCbBySlot.Clear();

        _glGenBuffers!(1, out _ringVbo);
        _glBindBuffer!(GlArrayBuffer, _ringVbo);

        if (_glBufferStorageExt is not null && _glMapBufferRange is not null && HasExtension("GL_EXT_buffer_storage"))
        {
            const uint persistentFlags = GlMapWriteBit | GlMapPersistentBitExt | GlMapCoherentBitExt;
            DrainGlErrors();
            _glBufferStorageExt(GlArrayBuffer, PersistentTotalBytes, IntPtr.Zero, persistentFlags);
            var storageErr = _glGetError?.Invoke() ?? 0;
            if (storageErr == 0)
            {
                var ptr = _glMapBufferRange(GlArrayBuffer, 0, PersistentTotalBytes, persistentFlags);
                var mapErr = _glGetError?.Invoke() ?? 0;
                if (ptr != IntPtr.Zero && mapErr == 0)
                {
                    _persistentPtr = (byte*)ptr;
                    _usingPersistent = true;
                    _log?.Invoke($"SvlPcGlesFastPath ring mode: PersistentCoherent ({PersistentSegmentCount}x{PersistentSegmentBytes / (1024 * 1024)}MiB, verts={PersistentSegmentCount * PersistentSegmentVertices}).");
                }
                else
                {
                    _log?.Invoke($"SvlPcGlesFastPath persistent map failed (ptr={ptr != IntPtr.Zero}, err=0x{mapErr:X}), recreating mutable VBO for MapRangeUnsync.");
                    _glGenBuffers(1, out _ringVbo);
                    _glBindBuffer(GlArrayBuffer, _ringVbo);
                }
            }
            else
            {
                _log?.Invoke($"SvlPcGlesFastPath glBufferStorageEXT failed (err=0x{storageErr:X}), falling back to MapRangeUnsync.");
            }
        }

        if (!_usingPersistent)
        {
            _glBufferData!(GlArrayBuffer, RingBufferBytes, IntPtr.Zero, GlStreamDraw);
            _log?.Invoke($"SvlPcGlesFastPath ring mode: MapRangeUnsync ({RingBufferBytes / (1024 * 1024)}MiB, verts={RingCapacityVertices}).");
        }

        _glGenBuffers(1, out _quadIbo);
        _glBindBuffer(GlElementArrayBuffer, _quadIbo);
        var indices = PcGlesRingBufferMath.BuildStaticQuadIndices(MaxStaticQuads);
        fixed (short* pIdx = indices)
        {
            _glBufferData!(GlElementArrayBuffer, indices.Length * sizeof(short), (IntPtr)pIdx, GlStaticDraw);
        }
    }

    private static bool PrefixDrawUserIndexedVpct(
        GraphicsDevice __instance,
        PrimitiveType __0,
        VertexPositionColorTexture[]? __1,
        int __2,
        int __3,
        short[]? __4,
        int __5,
        int __6,
        VertexDeclaration? __7)
    {
        if (_spriteBatchFlushDepth <= 0 || !_vboFastPathReady ||
            __0 != PrimitiveType.TriangleList || __1 is null || __4 is null || __7 is null)
            return true;

        if (__5 != 0 || __6 <= 0 || (__6 & 1) != 0 || __3 != __6 * 2 || (__3 & 3) != 0)
            return true;

        var numQuads = __3 >> 2;
        if (numQuads > MaxStaticQuads ||
            __2 < 0 || __2 + __3 > __1.Length || __4.Length < __6 * 3 ||
            __7.VertexStride != VertexStride)
            return true;

        EnsureBuffers(__instance);
        if (_ringVbo == 0 || _quadIbo == 0)
            return true;

        if (_usingPersistent)
        {
            if (__3 > PersistentSegmentVertices)
                return true;
        }
        else if (__3 > RingCapacityVertices)
        {
            return true;
        }

        var hadIndexBuffer = _willApplyStateRebindIndexBuffer!(__instance);
        var t0 = Stopwatch.GetTimestamp();
        _applyState!(__instance, true);
        var t1 = Stopwatch.GetTimestamp();
        SvlPcShaderPacing.RecordEngineApplyState(t0, t1);

        var vertexShader = _getVertexShader!(__instance);
        if (vertexShader is null)
            return true;

        var progHash = _getShaderProgramHash!(__instance);
        if (!ReferenceEquals(__7.GraphicsDevice, __instance))
            _setResourceDevice!(__7, __instance);

        CachedDeclLayout? layout;
        if (_lastLayoutCached is not null && _lastLayoutProgHash == progHash && ReferenceEquals(_lastLayoutDecl, __7))
        {
            layout = _lastLayoutCached;
        }
        else
        {
            var layoutKey = new LayoutKey(__7, progHash);
            if (!LayoutCache.TryGetValue(layoutKey, out layout))
            {
                layout = _buildDeclLayout!(__7, vertexShader, progHash);
                if (layout is null)
                    return true;
                LayoutCache[layoutKey] = layout;
            }
            _lastLayoutProgHash = progHash;
            _lastLayoutDecl = __7;
            _lastLayoutCached = layout;
        }

        var useBaseVertex = _glDrawElementsBaseVertex is not null;
        var needBindBuffers = _vboStateDirty || hadIndexBuffer;
        if (needBindBuffers)
        {
            _glBindBuffer!(GlArrayBuffer, _ringVbo);
            _glBindBuffer(GlElementArrayBuffer, _quadIbo);
        }

        var byteLength = (nint)((long)__3 * VertexStride);
        int baseVertex;
        nint byteOffset;
        if (_usingPersistent)
        {
            var pSlice = PcGlesRingBufferMath.AllocatePersistentSlice(
                ref _cursorVertices, PersistentSegmentVertices, PersistentSegmentCount, __3);
            if (pSlice.CompletedSegment >= 0 && _glFenceSync is not null)
            {
                var prevFence = SegmentFences[pSlice.CompletedSegment];
                if (prevFence != IntPtr.Zero && _glDeleteSync is not null)
                    _glDeleteSync(prevFence);
                SegmentFences[pSlice.CompletedSegment] = _glFenceSync(GlSyncGpuCommandsComplete, 0);
            }
            if (pSlice.WaitSegment >= 0)
            {
                var waitFence = SegmentFences[pSlice.WaitSegment];
                if (waitFence != IntPtr.Zero && _glClientWaitSync is not null && _glDeleteSync is not null)
                {
                    var status = _glClientWaitSync(waitFence, 0u, 0UL);
                    if (status != GlAlreadySignaled && status != GlConditionSatisfied)
                    {
                        _glClientWaitSync(waitFence, GlSyncFlushCommandsBit, 1_000_000_000UL);
                        _windowOrphans++;
                    }
                    _glDeleteSync(waitFence);
                    SegmentFences[pSlice.WaitSegment] = IntPtr.Zero;
                }
            }
            baseVertex = pSlice.BaseVertex;
            byteOffset = (nint)((long)baseVertex * VertexStride);
            fixed (VertexPositionColorTexture* pVerts = &__1[__2])
            {
                Buffer.MemoryCopy(pVerts, _persistentPtr + byteOffset, byteLength, byteLength);
            }
        }
        else
        {
            var slice = PcGlesRingBufferMath.AllocateSlice(ref _cursorVertices, RingCapacityVertices, __3);
            if (slice.ShouldOrphan)
            {
                _glBufferData!(GlArrayBuffer, RingBufferBytes, IntPtr.Zero, GlStreamDraw);
                _windowOrphans++;
            }
            baseVertex = slice.BaseVertex;
            byteOffset = (nint)((long)baseVertex * VertexStride);
            var wrote = false;
            fixed (VertexPositionColorTexture* pVerts = &__1[__2])
            {
                if (_glMapBufferRange is not null && _glUnmapBuffer is not null)
                {
                    var mapped = _glMapBufferRange(GlArrayBuffer, byteOffset, byteLength, GlMapWriteBit | GlMapUnsynchronizedBit);
                    if (mapped != IntPtr.Zero)
                    {
                        Buffer.MemoryCopy(pVerts, (void*)mapped, byteLength, byteLength);
                        if (_glUnmapBuffer(GlArrayBuffer) == 0)
                            _cursorVertices = RingCapacityVertices;
                        wrote = true;
                    }
                }
                if (!wrote)
                    _glBufferSubData!(GlArrayBuffer, byteOffset, byteLength, (IntPtr)pVerts);
            }
        }

        var needAttribs = !useBaseVertex || needBindBuffers || _lastProgramHash != progHash || !ReferenceEquals(_lastDecl, __7);
        if (needAttribs)
        {
            var baseByteOffset = useBaseVertex ? (nint)0 : byteOffset;
            var elements = layout.Elements;
            for (var i = 0; i < elements.Length; i++)
            {
                ref readonly var el = ref elements[i];
                _glVertexAttribPointer!(el.Location, el.Size, el.Type, el.Normalized, VertexStride, baseByteOffset + el.Offset);
            }

            SyncEnabledVertexAttributes(layout);
            _lastProgramHash = progHash;
            _lastDecl = __7;
        }

        var indexCount = __6 * 3;
        if (useBaseVertex)
        {
            _glDrawElementsBaseVertex!(GlTriangles, indexCount, GlUnsignedShort, IntPtr.Zero, baseVertex);
        }
        else
        {
            _glDrawElements!(GlTriangles, indexCount, GlUnsignedShort, IntPtr.Zero);
        }

        // 通知 MonoGame 下一次非快路径绘制必须重新绑定其自己的 VBO/IBO/顶点属性状态。
        _markMgBuffersDirty!(__instance);
        _vboStateDirty = false;

        _windowFastDraws++;
        SvlPcShaderPacing.RecordEngineDrawUser(t1);
        return false;
    }

    private static void SyncEnabledVertexAttributes(CachedDeclLayout layout)
    {
        var enabledList = _getEnabledVertexAttributes!();
        if (enabledList is null) return;

        var target = layout.EnabledAttributes;
        if (layout.MaskFitsU32)
        {
            uint currentMask = 0;
            for (var i = 0; i < enabledList.Count; i++)
            {
                var loc = enabledList[i];
                if ((uint)loc < 32u)
                    currentMask |= 1u << loc;
                else
                    _glDisableVertexAttribArray!(loc);
            }

            var targetMask = layout.EnabledMask;
            if (currentMask == targetMask)
                return;

            var toDisable = currentMask & ~targetMask;
            var toEnable = targetMask & ~currentMask;
            for (var loc = 0; loc < 32; loc++)
            {
                var bit = 1u << loc;
                if ((toDisable & bit) != 0)
                    _glDisableVertexAttribArray!(loc);
                else if ((toEnable & bit) != 0)
                    _glEnableVertexAttribArray!(loc);
            }

            enabledList.Clear();
            for (var loc = 0; loc < target.Length; loc++)
            {
                if (target[loc])
                    enabledList.Add(loc);
            }
            return;
        }

        for (var loc = 0; loc < target.Length; loc++)
        {
            var want = target[loc];
            var has = enabledList.Contains(loc);
            if (want && !has)
            {
                enabledList.Add(loc);
                _glEnableVertexAttribArray!(loc);
            }
            else if (!want && has)
            {
                enabledList.Remove(loc);
                _glDisableVertexAttribArray!(loc);
            }
        }
    }
}
#endif
