using System.Text;
using System.Text.RegularExpressions;

namespace SVL.Core.Platform.Services;

/// <summary>
/// 将 MonoGame OpenGL MGFX v9（桌面 3.8.0）升级为 Android MonoGame 3.8.5.1 可读取的 v10，
/// 并为 OpenGL ES 补齐标准导数扩展与 ESSL 3.00 MRT 着色器翻译。
/// 纯托管实现，不修改磁盘上的原始 Mod 文件。
/// </summary>
public static partial class PcMgfxUpgrader
{
    private const int MgfxSignature = 0x5846474D; // "MGFX" little-endian
    private const byte SourceVersion = 9;
    private const byte TargetVersion = 10;
    private const byte OpenGlProfile = 0;

    private const string DerivativesExtensionBlock =
        "#ifdef GL_ES\n#extension GL_OES_standard_derivatives : enable\n#endif\n";

    // 只匹配 MojoShader 的默认精度声明，不覆盖显式的变量精度或桌面着色器。
    // 当世界/深度纹理宽度超过 2048 时，半精度的相邻采样坐标可能重合。
    private const string MobileFloatPrecision =
        "#ifdef GL_FRAGMENT_PRECISION_HIGH\nprecision highp float;\nprecision highp sampler2D;\n" +
        "#else\nprecision mediump float;\n#endif";

    [GeneratedRegex(@"(?m)^[ \t]*precision[ \t]+mediump[ \t]+float[ \t]*;[ \t]*(?=\r?$)", RegexOptions.CultureInvariant)]
    private static partial Regex DefaultFloatPrecisionRegex();

    [GeneratedRegex(@"\b(dFdx|dFdy|fwidth)\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex DerivativesRegex();

    [GeneratedRegex(@"\bgl_FragData\s*\[\s*(\d+)\s*\]", RegexOptions.CultureInvariant)]
    private static partial Regex FragDataRegex();

    [GeneratedRegex(@"\bgl_FragColor\b", RegexOptions.CultureInvariant)]
    private static partial Regex FragColorRegex();

    [GeneratedRegex(@"(?m)^[ \t]*attribute[ \t]+", RegexOptions.CultureInvariant)]
    private static partial Regex AttributeRegex();

    [GeneratedRegex(@"(?m)^[ \t]*varying[ \t]+", RegexOptions.CultureInvariant)]
    private static partial Regex VaryingRegex();

    [GeneratedRegex(@"\btexture2DLod\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex Texture2DLodRegex();

    [GeneratedRegex(@"\b(texture2D|textureCube)\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex TextureSampleRegex();

    [GeneratedRegex(@"(?m)^[ \t]*#extension[ \t]+GL_OES_standard_derivatives[ \t]*:[^\r\n]*\r?\n?", RegexOptions.CultureInvariant)]
    private static partial Regex DerivativesExtensionDirectiveRegex();

    // Only the lower.a and (1 - upper.a) terms in BelowBuildingsShadowCompositePS
    // are non-negative. Other shaders use the same reciprocal/select for signed values.
    [GeneratedRegex(
        @"(ps_r0 = texture2D\(ps_s0, ps_v1\.xy\);\s+ps_r1\.x = ps_r0\.w \+ ps_c0\.w;\s+ps_r1\.y = 1\.0 / )ps_r0\.w" +
        @"(;\s+ps_r1\.x = \(\(ps_r1\.x >= 0\.0\) \? ps_r1\.y : ps_c0\.z\);\s+ps_r2 = texture2D\(ps_s1, ps_v1\.xy\);\s+" +
        @"ps_r1\.yz = -ps_r2\.ww \+ ps_c0\.xy;\s+ps_r0\.w = ps_r0\.w \+ -ps_r2\.w;\s+ps_r1\.y = 1\.0 / )ps_r1\.y" +
        @"(;\s+ps_r1\.y = \(\(ps_r1\.z >= 0\.0\) \? ps_r1\.y : ps_c0\.z\);)",
        RegexOptions.CultureInvariant)]
    private static partial Regex LowerShadowCompositeRegex();

    /// <summary>
    /// 若输入为 MGFX v9 / OpenGL，则升级为 MGFX v10 并返回新数组；
    /// 否则原样返回源数组并将 <paramref name="upgraded"/> 设为 false。
    /// </summary>
    public static byte[] UpgradeIfNeeded(byte[] source, int index, int count, out bool upgraded)
    {
        upgraded = false;
        ArgumentNullException.ThrowIfNull(source);
        if (count < 10 || index < 0 || index + count > source.Length)
            return source;

        if (BitConverter.ToInt32(source, index) != MgfxSignature ||
            source[index + 4] != SourceVersion ||
            source[index + 5] != OpenGlProfile)
        {
            return source;
        }

        using var input = new MemoryStream(source, index, count, writable: false);
        using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
        using var output = new MemoryStream(count + 256);
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);

        // Header: Signature(4), Version(1: 9->10), Profile(1: 0), EffectKey(4: preserve original)
        writer.Write(reader.ReadInt32());
        _ = reader.ReadByte();
        writer.Write(TargetVersion);
        writer.Write(reader.ReadByte());
        writer.Write(reader.ReadInt32());

        // Constant buffers
        var cbCount = reader.Read7BitEncodedInt();
        writer.Write(cbCount);
        for (var i = 0; i < cbCount; i++)
        {
            writer.Write(reader.ReadString());
            writer.Write(reader.ReadInt16()); // size
            var paramCount = reader.Read7BitEncodedInt();
            writer.Write(paramCount);
            for (var p = 0; p < paramCount; p++)
            {
                writer.Write(reader.Read7BitEncodedInt()); // param index
                writer.Write(reader.ReadUInt16()); // offset
            }
        }

        // Shaders (v10 does NOT include v11's SourceFile/Entrypoint strings)
        var shaderCount = reader.Read7BitEncodedInt();
        writer.Write(shaderCount);
        for (var i = 0; i < shaderCount; i++)
        {
            // MGFX 二进制中 true = Vertex (ShaderStage.Vertex=0), false = Pixel (ShaderStage.Pixel=1)
            var isVertex = reader.ReadBoolean();
            writer.Write(isVertex);

            var bytecodeLen = reader.ReadInt32();
            var bytecode = reader.ReadBytes(bytecodeLen);
            if (bytecode.Length > 0)
            {
                var glsl = Encoding.ASCII.GetString(bytecode);
                // 两个阶段一起转换，保持 varying 的插值精度一致；仅修改内存中的 v9 副本。
                var patched = glsl.Contains("#ifdef GL_ES", StringComparison.Ordinal)
                    ? DefaultFloatPrecisionRegex().Replace(glsl, MobileFloatPrecision)
                    : glsl;
                if (!isVertex)
                {
                    patched = LowerShadowCompositeRegex().Replace(patched,
                        "$1max(ps_r0.w, 0.00001)$2max(ps_r1.y, 0.00001)$3");
                    if (NeedsDerivativesExtension(patched))
                        patched = InjectDerivativesExtension(patched);
                }
                if (patched != glsl) bytecode = Encoding.ASCII.GetBytes(patched);
            }

            writer.Write(bytecode.Length);
            writer.Write(bytecode);

            // Samplers
            var samplerCount = reader.ReadByte();
            writer.Write(samplerCount);
            for (var s = 0; s < samplerCount; s++)
            {
                writer.Write(reader.ReadByte()); // type
                writer.Write(reader.ReadByte()); // textureSlot
                writer.Write(reader.ReadByte()); // samplerSlot
                var hasState = reader.ReadBoolean();
                writer.Write(hasState);
                if (hasState)
                    writer.Write(reader.ReadBytes(20)); // AddressU/V/W(3)+Border(4)+Filter(1)+MaxAniso(4)+MaxMip(4)+Bias(4)
                writer.Write(reader.ReadString()); // name
                writer.Write(reader.ReadByte()); // parameter
            }

            // Constant buffer indices
            var shaderCbCount = reader.ReadByte();
            writer.Write(shaderCbCount);
            if (shaderCbCount > 0)
                writer.Write(reader.ReadBytes(shaderCbCount));

            // Vertex attributes
            var attrCount = reader.ReadByte();
            writer.Write(attrCount);
            for (var a = 0; a < attrCount; a++)
            {
                writer.Write(reader.ReadString()); // name
                writer.Write(reader.ReadBytes(4)); // usage(1)+index(1)+location(2)
            }
        }

        // Parameters (recursive)
        CopyParameters(reader, writer);

        // Techniques
        var techCount = reader.Read7BitEncodedInt();
        writer.Write(techCount);
        for (var t = 0; t < techCount; t++)
        {
            writer.Write(reader.ReadString());
            CopyAnnotations(reader, writer);

            var passCount = reader.Read7BitEncodedInt();
            writer.Write(passCount);
            for (var p = 0; p < passCount; p++)
            {
                writer.Write(reader.ReadString());
                CopyAnnotations(reader, writer);

                var vs = reader.ReadByte();
                var ps = reader.ReadByte();
                writer.Write(vs == byte.MaxValue ? -1 : vs);
                writer.Write(ps == byte.MaxValue ? -1 : ps);

                // Optional BlendState (18B), DepthStencilState (25B), RasterizerState (12B)
                if (CopyBool(reader, writer)) writer.Write(reader.ReadBytes(18));
                if (CopyBool(reader, writer)) writer.Write(reader.ReadBytes(25));
                if (CopyBool(reader, writer)) writer.Write(reader.ReadBytes(12));
            }
        }

        // MonoGame MGFX v10 要求文件末尾附带 "MGFX" 4 字节校验哨兵。
        writer.Write(MgfxSignature);

        writer.Flush();
        upgraded = true;
        return output.ToArray();
    }

    /// <summary>
    /// 将 MojoShader 生成的 ESSL 1.00 代码翻译为 OpenGL ES 3.00（用于 gl_FragData 多目标渲染）。
    /// </summary>
    public static string TranslateMojoShaderToEssl300(string glsl, bool isVertex)
    {
        ArgumentNullException.ThrowIfNull(glsl);

        var body = glsl.Replace("\r\n", "\n", StringComparison.Ordinal);

        // 移除已有的 #version 与导数扩展（ESSL 3.00 内置导数）
        if (body.StartsWith("#version ", StringComparison.Ordinal))
        {
            var nl = body.IndexOf('\n');
            body = nl >= 0 ? body[(nl + 1)..] : string.Empty;
        }
        body = DerivativesExtensionDirectiveRegex().Replace(body, string.Empty);

        // attribute/varying 关键字升级
        body = AttributeRegex().Replace(body, "in ");
        body = VaryingRegex().Replace(body, isVertex ? "out " : "in ");

        // 纹理采样函数升级
        body = Texture2DLodRegex().Replace(body, "textureLod(");
        body = TextureSampleRegex().Replace(body, "texture(");

        var outputDecls = new StringBuilder();
        if (!isVertex)
        {
            var fragLocations = new SortedSet<int>();
            body = FragDataRegex().Replace(body, match =>
            {
                var loc = int.Parse(match.Groups[1].Value);
                fragLocations.Add(loc);
                return $"svl_fragData{loc}";
            });
            foreach (var loc in fragLocations)
                outputDecls.Append($"layout(location = {loc}) out vec4 svl_fragData{loc};\n");

            if (FragColorRegex().IsMatch(body))
            {
                body = FragColorRegex().Replace(body, "svl_fragColor");
                if (!fragLocations.Contains(0))
                    outputDecls.Append("layout(location = 0) out vec4 svl_fragColor;\n");
                else
                    outputDecls.Append("vec4 svl_fragColor;\n");
            }
        }

        if (outputDecls.Length == 0)
            return "#version 300 es\n" + body;

        // 将 layout(location = N) out vec4 ... 放在 #ifdef GL_ES ... #endif 块之后（保留 precision 语句在最前）
        var insertAt = FindAfterEsPrecisionBlock(body);
        return "#version 300 es\n" + body[..insertAt] + outputDecls + body[insertAt..];
    }

    private static int FindAfterEsPrecisionBlock(string body)
    {
        var idx = body.IndexOf("#ifdef GL_ES", StringComparison.Ordinal);
        if (idx >= 0)
        {
            var depth = 0;
            var pos = idx;
            while (pos < body.Length)
            {
                var lineEnd = body.IndexOf('\n', pos);
                var line = (lineEnd >= 0 ? body[pos..lineEnd] : body[pos..]).TrimStart();
                if (line.StartsWith("#if", StringComparison.Ordinal)) depth++;
                else if (line.StartsWith("#endif", StringComparison.Ordinal))
                {
                    depth--;
                    if (depth == 0)
                        return lineEnd >= 0 ? lineEnd + 1 : body.Length;
                }
                if (lineEnd < 0) break;
                pos = lineEnd + 1;
            }
        }

        // 若无 #ifdef GL_ES，则插在最后的 precision 语句之后
        var lastPrecisionEnd = 0;
        var scan = 0;
        while (scan < body.Length)
        {
            var lineEnd = body.IndexOf('\n', scan);
            var line = (lineEnd >= 0 ? body[scan..lineEnd] : body[scan..]).TrimStart();
            if (line.StartsWith("precision ", StringComparison.Ordinal))
                lastPrecisionEnd = lineEnd >= 0 ? lineEnd + 1 : body.Length;
            else if (line.Length > 0 && !line.StartsWith("#", StringComparison.Ordinal) && !line.StartsWith("//", StringComparison.Ordinal))
                break;
            if (lineEnd < 0) break;
            scan = lineEnd + 1;
        }
        return lastPrecisionEnd;
    }

    private static bool NeedsDerivativesExtension(string glsl) =>
        !glsl.Contains("gl_FragData[", StringComparison.Ordinal) &&
        !glsl.Contains("GL_OES_standard_derivatives", StringComparison.Ordinal) &&
        DerivativesRegex().IsMatch(glsl);

    private static string InjectDerivativesExtension(string glsl)
    {
        var normalized = glsl.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (normalized.StartsWith("#version ", StringComparison.Ordinal))
        {
            var nl = normalized.IndexOf('\n');
            if (nl >= 0)
                return normalized[..(nl + 1)] + DerivativesExtensionBlock + normalized[(nl + 1)..];
        }
        return DerivativesExtensionBlock + normalized;
    }

    private static bool CopyBool(BinaryReader reader, BinaryWriter writer)
    {
        var value = reader.ReadBoolean();
        writer.Write(value);
        return value;
    }

    private static int CopyParameters(BinaryReader reader, BinaryWriter writer)
    {
        var count = reader.Read7BitEncodedInt();
        writer.Write(count);
        for (var i = 0; i < count; i++)
        {
            writer.Write(reader.ReadByte()); // class
            var typ = reader.ReadByte();
            writer.Write(typ);
            writer.Write(reader.ReadString()); // name
            writer.Write(reader.ReadString()); // semantic
            CopyAnnotations(reader, writer);
            var rows = reader.ReadByte();
            var cols = reader.ReadByte();
            writer.Write(rows);
            writer.Write(cols);
            var elementCount = CopyParameters(reader, writer);
            var memberCount = CopyParameters(reader, writer);
            if (elementCount == 0 && memberCount == 0 && typ is 1 or 2 or 3)
            {
                var dataLen = rows * cols * 4;
                if (dataLen > 0)
                    writer.Write(reader.ReadBytes(dataLen));
            }
        }
        return count;
    }

    private static void CopyAnnotations(BinaryReader reader, BinaryWriter writer)
    {
        var count = reader.Read7BitEncodedInt();
        if (count != 0)
            throw new NotSupportedException($"暂不支持含 {count} 个非空注释的 MGFX v9 着色器。");
        writer.Write(0);
    }
}
