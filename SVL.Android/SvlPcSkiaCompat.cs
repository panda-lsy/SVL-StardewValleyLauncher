using SkiaSharp;

namespace SVL.Android;

/// <summary>
/// SkiaSharp 3 移除了 SkiaSharp 2 的 SKSurface.Create(int, int, SKColorType, SKAlphaType) 重载。
/// 为 PC Stardew Valley.dll（Game1.takeMapScreenshot 等）提供兼容桥接。
/// </summary>
public static class SvlPcSkiaCompat
{
    public static SKSurface CreateSurface(int width, int height, SKColorType colorType, SKAlphaType alphaType) =>
        SKSurface.Create(new SKImageInfo(width, height, colorType, alphaType));
}
