using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class PcMgfxUpgraderTests
{
    [TestMethod]
    public void UpgradeIfNeeded_NonMgfxOrV10_ReturnsOriginal()
    {
        var nonMgfx = Encoding.ASCII.GetBytes("NOT_A_SHADER_FILE");
        var res1 = PcMgfxUpgrader.UpgradeIfNeeded(nonMgfx, 0, nonMgfx.Length, out var up1);
        Assert.IsFalse(up1);
        Assert.AreSame(nonMgfx, res1);

        var v10 = new byte[12];
        BitConverter.TryWriteBytes(v10, 0x5846474D);
        v10[4] = 10;
        v10[5] = 0;
        var res2 = PcMgfxUpgrader.UpgradeIfNeeded(v10, 0, v10.Length, out var up2);
        Assert.IsFalse(up2);
        Assert.AreSame(v10, res2);
    }

    [TestMethod]
    public void UpgradeIfNeeded_V9ToV10_PreservesEffectKeyExpandsCountsAndInjectsDerivatives()
    {
        // 构造一个包含 130 个常量缓冲区参数索引（触发 7-bit 多字节编码）、
        // 1 个含 dFdx/dFdy 的片元着色器、1 个参数与 1 个 vs=255 的 Pass。
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        const int expectedKey = unchecked((int)0xDEADBEEF);
        bw.Write(0x5846474D); // "MGFX"
        bw.Write((byte)9);
        bw.Write((byte)0); // OpenGL
        bw.Write(expectedKey);

        // ConstantBuffers: 1 CB with 130 params
        bw.Write7BitEncodedInt(1);
        bw.Write("$Globals");
        bw.Write((short)2080);
        bw.Write7BitEncodedInt(130);
        for (var i = 0; i < 130; i++)
        {
            bw.Write7BitEncodedInt(i);
            bw.Write((ushort)(i * 16));
        }

        // Shaders: 1 pixel shader using dFdx/dFdy
        bw.Write7BitEncodedInt(1);
        bw.Write(false); // isVertex = false (pixel shader)
        const string glsl = "#ifdef GL_ES\r\nprecision mediump float;\r\nprecision mediump int;\r\n#endif\r\nvoid main() { float g = dFdx(1.0) + dFdy(2.0); gl_FragColor = vec4(g); }\n";
        const string signedDivide = "ps_r0.y = 1.0 / ps_r0.y;\nps_r0.y = ((ps_r0.w >= 0.0) ? ps_r0.y : ps_c13.y);";
        var glslBytes = Encoding.ASCII.GetBytes(glsl + signedDivide);
        bw.Write(glslBytes.Length);
        bw.Write(glslBytes);
        bw.Write((byte)0); // samplers
        bw.Write((byte)1); // cbuffers
        bw.Write((byte)0);
        bw.Write((byte)0); // attributes

        // Parameters: 1 float parameter
        bw.Write7BitEncodedInt(1);
        bw.Write((byte)0); // class
        bw.Write((byte)3); // Single
        bw.Write("Tint");
        bw.Write("");
        bw.Write7BitEncodedInt(0); // annotations
        bw.Write((byte)1); // rows
        bw.Write((byte)4); // cols
        bw.Write7BitEncodedInt(0); // elements
        bw.Write7BitEncodedInt(0); // struct members
        bw.Write(1f);
        bw.Write(2f);
        bw.Write(3f);
        bw.Write(4f);

        // Techniques: 1 tech, 1 pass with vs=255 -> -1, ps=0
        bw.Write7BitEncodedInt(1);
        bw.Write("Main");
        bw.Write7BitEncodedInt(0); // annotations
        bw.Write7BitEncodedInt(1); // passes
        bw.Write("P0");
        bw.Write7BitEncodedInt(0); // annotations
        bw.Write((byte)255); // vs=none
        bw.Write((byte)0); // ps=0
        bw.Write(false); // blend
        bw.Write(false); // depth
        bw.Write(false); // rasterizer
        bw.Flush();

        var v9 = ms.ToArray();
        var v10 = PcMgfxUpgrader.UpgradeIfNeeded(v9, 0, v9.Length, out var upgraded);

        Assert.IsTrue(upgraded);
        using var rms = new MemoryStream(v10);
        using var br = new BinaryReader(rms, Encoding.UTF8);

        Assert.AreEqual(0x5846474D, br.ReadInt32());
        Assert.AreEqual((byte)10, br.ReadByte());
        Assert.AreEqual((byte)0, br.ReadByte());
        Assert.AreEqual(expectedKey, br.ReadInt32());

        Assert.AreEqual(1, br.ReadInt32());
        Assert.AreEqual("$Globals", br.ReadString());
        Assert.AreEqual((short)2080, br.ReadInt16());
        Assert.AreEqual(130, br.ReadInt32());
        for (var i = 0; i < 130; i++)
        {
            Assert.AreEqual(i, br.ReadInt32());
            Assert.AreEqual((ushort)(i * 16), br.ReadUInt16());
        }

        Assert.AreEqual(1, br.ReadInt32());
        Assert.IsFalse(br.ReadBoolean());
        var outGlsl = Encoding.ASCII.GetString(br.ReadBytes(br.ReadInt32()));
        StringAssert.Contains(outGlsl, signedDivide);
        StringAssert.Contains(outGlsl, "#extension GL_OES_standard_derivatives : enable");
        StringAssert.Contains(outGlsl, "#ifdef GL_FRAGMENT_PRECISION_HIGH\nprecision highp float;\nprecision highp sampler2D;");
        StringAssert.Contains(outGlsl, "#else\nprecision mediump float;\n#endif");
        StringAssert.Contains(outGlsl, "precision mediump int;");
        Assert.IsFalse(Encoding.ASCII.GetString(v9).Contains("highp"));
        Assert.AreEqual((byte)0, br.ReadByte());
        Assert.AreEqual((byte)1, br.ReadByte());
        Assert.AreEqual((byte)0, br.ReadByte());
        Assert.AreEqual((byte)0, br.ReadByte());

        Assert.AreEqual(1, br.ReadInt32());
        Assert.AreEqual((byte)0, br.ReadByte());
        Assert.AreEqual((byte)3, br.ReadByte());
        Assert.AreEqual("Tint", br.ReadString());
        Assert.AreEqual("", br.ReadString());
        Assert.AreEqual(0, br.ReadInt32());
        Assert.AreEqual((byte)1, br.ReadByte());
        Assert.AreEqual((byte)4, br.ReadByte());
        Assert.AreEqual(0, br.ReadInt32());
        Assert.AreEqual(0, br.ReadInt32());
        Assert.AreEqual(1f, br.ReadSingle());
        Assert.AreEqual(2f, br.ReadSingle());
        Assert.AreEqual(3f, br.ReadSingle());
        Assert.AreEqual(4f, br.ReadSingle());

        Assert.AreEqual(1, br.ReadInt32());
        Assert.AreEqual("Main", br.ReadString());
        Assert.AreEqual(0, br.ReadInt32());
        Assert.AreEqual(1, br.ReadInt32());
        Assert.AreEqual("P0", br.ReadString());
        Assert.AreEqual(0, br.ReadInt32());
        Assert.AreEqual(-1, br.ReadInt32());
        Assert.AreEqual(0, br.ReadInt32());
        Assert.IsFalse(br.ReadBoolean());
        Assert.IsFalse(br.ReadBoolean());
        Assert.IsFalse(br.ReadBoolean());
        // MGFX v10 trailing signature sentinel
        Assert.AreEqual(0x5846474D, br.ReadInt32());
        Assert.AreEqual(rms.Length, rms.Position);
    }

    [TestMethod]
    public void TranslateMojoShaderToEssl300_TranslatesVertexAndMrtPixelShaders()
    {
        const string vs = """
            #ifdef GL_ES
            precision highp float;
            #endif
            attribute vec4 vs_v0;
            varying vec2 xlv_TEXCOORD0;
            void main() { xlv_TEXCOORD0 = vs_v0.xy; gl_Position = vs_v0; }
            """;
        var vs300 = PcMgfxUpgrader.TranslateMojoShaderToEssl300(vs, isVertex: true);
        StringAssert.StartsWith(vs300, "#version 300 es\n");
        StringAssert.Contains(vs300, "in vec4 vs_v0;");
        StringAssert.Contains(vs300, "out vec2 xlv_TEXCOORD0;");
        Assert.IsFalse(vs300.Contains("attribute ", StringComparison.Ordinal));
        Assert.IsFalse(vs300.Contains("varying ", StringComparison.Ordinal));

        const string ps = """
            #ifdef GL_ES
            #extension GL_OES_standard_derivatives : enable
            precision highp float;
            #endif
            uniform sampler2D s0;
            varying vec2 xlv_TEXCOORD0;
            void main() {
                vec4 c = texture2D(s0, xlv_TEXCOORD0);
                vec4 d = texture2DLod(s0, xlv_TEXCOORD0, 0.0);
                gl_FragData[0] = c;
                gl_FragData[1] = d;
            }
            """;
        var ps300 = PcMgfxUpgrader.TranslateMojoShaderToEssl300(ps, isVertex: false);
        StringAssert.StartsWith(ps300, "#version 300 es\n");
        StringAssert.Contains(ps300, "in vec2 xlv_TEXCOORD0;");
        StringAssert.Contains(ps300, "layout(location = 0) out vec4 svl_fragData0;");
        StringAssert.Contains(ps300, "layout(location = 1) out vec4 svl_fragData1;");
        StringAssert.Contains(ps300, "texture(s0,");
        StringAssert.Contains(ps300, "textureLod(s0,");
        Assert.IsFalse(ps300.Contains("gl_FragData", StringComparison.Ordinal));
        Assert.IsFalse(ps300.Contains("GL_OES_standard_derivatives", StringComparison.Ordinal));
        Assert.IsFalse(ps300.Contains("texture2D(", StringComparison.Ordinal));
    }

    [TestMethod]
    public void UpgradeIfNeeded_RealDynamicShaderFiles_AllUpgradeCleanly()
    {
        var dir = Environment.GetEnvironmentVariable("SVL_TEST_DYNAMIC_SHADER_DIR") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".gemini", "antigravity", "brain", "639bac38-754b-40d4-b21e-05b4a1530edd",
            "scratch", "ds_inspect", "DynamicShader", "assets", "shaders");
        if (!Directory.Exists(dir))
            Assert.Inconclusive("DynamicShader scratch files not present.");

        var files = Directory.GetFiles(dir, "*.mgfxo");
        Assert.AreEqual(7, files.Length);
        foreach (var file in files)
        {
            var src = File.ReadAllBytes(file);
            var upgradedBytes = PcMgfxUpgrader.UpgradeIfNeeded(src, 0, src.Length, out var upgraded);
            Assert.IsTrue(upgraded, Path.GetFileName(file));
            Assert.AreEqual((byte)10, upgradedBytes[4]);
            if (Encoding.ASCII.GetString(src).Contains("precision mediump float;"))
                StringAssert.Contains(Encoding.ASCII.GetString(upgradedBytes), "precision highp sampler2D;");
            if (Path.GetFileName(file) == "SpriteLighting.mgfxo")
            {
                var ascii = Encoding.ASCII.GetString(upgradedBytes);
                StringAssert.Contains(ascii, "#extension GL_OES_standard_derivatives : enable");
            }
            static int GuardCount(byte[] bytes) => System.Text.RegularExpressions.Regex.Matches(
                Encoding.ASCII.GetString(bytes), @"1\.0 / max\(ps_r\d+\.[xyzw], 0\.00001\);").Count;
            Assert.AreEqual(Path.GetFileName(file) == "ShadowEffect.mgfxo" ? 2 : 0,
                GuardCount(upgradedBytes) - GuardCount(src), Path.GetFileName(file));
            if (Path.GetFileName(file) == "ShadowEffect.mgfxo")
            {
                var ascii = Encoding.ASCII.GetString(upgradedBytes);
                // BelowBuildingsShadowCompositePS 的两处条件倒数必须加固防 GLSL ES 除零
                StringAssert.Contains(ascii, "ps_r1.y = 1.0 / max(ps_r0.w, 0.00001);");
                StringAssert.Contains(ascii, "ps_r1.y = 1.0 / max(ps_r1.y, 0.00001);");
                Assert.IsFalse(ascii.Contains("ps_r1.y = 1.0 / ps_r0.w;", StringComparison.Ordinal));
            }
        }
    }
}
