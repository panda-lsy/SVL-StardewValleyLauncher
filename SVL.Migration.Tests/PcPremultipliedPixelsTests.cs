using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;
using SVL.Android;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class PcPremultipliedPixelsTests
{
    [TestMethod]
    [DataRow(SKColorType.Rgba8888)]
    [DataRow(SKColorType.Bgra8888)]
    public void EveryAlphaAndChannelMatchesOriginal(SKColorType layout)
    {
        using var b = new SKBitmap(256, 256, layout, SKAlphaType.Premul);
        var colors = new SKColor[256 * 256];
        for (int i = 0; i < colors.Length; i++)
            colors[i] = new SKColor((byte)i, (byte)~i, (byte)(i * 7), (byte)(i >> 8));
        b.Pixels = colors;
        Verify(b);
    }

    [TestMethod]
    public void UnpremultipliedOrIncompatibleLayoutUsesNormalPath()
    {
        using var b = new SKBitmap(16, 16, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        Assert.IsNull(PcPremultipliedPixels.TryCopy<uint>(b));
        using var p = new SKBitmap(16, 16, SKColorType.Rgba8888, SKAlphaType.Premul);
        Assert.IsNull(PcPremultipliedPixels.TryCopy<ulong>(p));
    }

    [TestMethod]
    public void LocalTextureSamplesMatchOriginal()
    {
        var root = Environment.GetEnvironmentVariable("SVL_TEST_AT_MODS");
        if (!Directory.Exists(root)) Assert.Inconclusive("Optional Alternative Textures sample directory.");
        int checkedImages = 0;
        foreach (var folder in Directory.EnumerateDirectories(root).Where(p => Path.GetFileName(p).Contains("Kehaan")))
        foreach (var file in Directory.EnumerateFiles(folder, "texture*.png", SearchOption.AllDirectories))
        {
            using var stream = File.OpenRead(file);
            using var b = SKBitmap.Decode(stream);
            if (b == null || b.AlphaType != SKAlphaType.Premul) continue;
            Verify(b);
            checkedImages++;
        }
        Console.WriteLine($"Validated {checkedImages} images.");
        Assert.IsTrue(checkedImages > 0);
    }

    private static void Verify(SKBitmap b)
    {
        var pixels = PcPremultipliedPixels.TryCopy<uint>(b);
        Assert.IsNotNull(pixels);
        var original = SKPMColor.PreMultiply(b.Pixels);
        Assert.AreEqual(original.Length, pixels.Length);
        for (int i = 0; i < original.Length; i++)
        {
            var c = original[i];
            uint expected = c.Alpha == 0 ? 0 : (uint)(c.Red | c.Green << 8 | c.Blue << 16 | c.Alpha << 24);
            if (expected != pixels[i]) Assert.Fail($"Mismatch at {i}: {expected:X8} != {pixels[i]:X8}");
        }
    }
}
