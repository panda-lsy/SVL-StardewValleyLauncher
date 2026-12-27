#nullable enable
using System.Runtime.InteropServices;
using SkiaSharp;

namespace SVL.Android;

internal static class PcPremultipliedPixels
{
    // Skia has already multiplied these channels by alpha. Don't round-trip through
    // SKColor[] and SKPMColor[] when the surface already has the target layout.
    public static T[]? TryCopy<T>(SKBitmap bitmap) where T : unmanaged
    {
        if (!BitConverter.IsLittleEndian || bitmap.AlphaType != SKAlphaType.Premul ||
            bitmap.ColorType is not (SKColorType.Rgba8888 or SKColorType.Bgra8888) ||
            System.Runtime.CompilerServices.Unsafe.SizeOf<T>() != 4)
            return null;

        int width = bitmap.Width, height = bitmap.Height;
        if (width <= 0 || height <= 0 || width > int.MaxValue / 4 / height ||
            bitmap.RowBytes != width * 4) return null;
        var source = bitmap.GetPixelSpan();
        if (source.Length != width * height * 4) return null;
        var result = GC.AllocateUninitializedArray<T>(width * height);
        var target = MemoryMarshal.AsBytes(result.AsSpan());
        if (bitmap.ColorType == SKColorType.Rgba8888)
            source.CopyTo(target);
        else
        {
            var src = MemoryMarshal.Cast<byte, uint>(source);
            var dst = MemoryMarshal.Cast<byte, uint>(target);
            for (int i = 0; i < dst.Length; i++)
            {
                uint p = src[i];
                dst[i] = (p & 0xff00ff00u) | ((p >> 16) & 255u) | ((p & 255u) << 16);
            }
        }
        GC.KeepAlive(bitmap);
        return result;
    }
}
