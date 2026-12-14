using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace SVL.Android;

/// <summary>
/// PC MonoGame 的多显示器与纹理“原图尺寸”扩展，在 Android 单显示器上提供
/// 与当前 GameWindow/Texture2D 对应的兼容接口。
/// 不尝试移动 Android 全屏 Activity 到不存在的桌面显示器。
/// </summary>
public static class SvlPcGraphicsApiCompat
{
    private sealed class TextureImageSize
    {
        public int Width;
        public int Height;
    }

    private static readonly ConditionalWeakTable<Texture2D, TextureImageSize> ImageSizes = new();

    // GameRunner requests 1280×720 both during construction and LoadContent. Android's
    // ResetClientBounds uses that ratio, leaving a 16:9 viewport inside wider surfaces.
    // Keep the Android display's aspect ratio even when the PC options change resolution.
    public static void SetSurfaceWidth(GraphicsDeviceManager manager, int requested)
    {
        var display = manager.GraphicsDevice?.DisplayMode;
        manager.PreferredBackBufferWidth = display is { Width: > 0, Height: > 0 }
            ? Math.Max(display.Width, display.Height) : requested;
    }

    public static void SetSurfaceHeight(GraphicsDeviceManager manager, int requested)
    {
        var display = manager.GraphicsDevice?.DisplayMode;
        manager.PreferredBackBufferHeight = display is { Width: > 0, Height: > 0 }
            ? Math.Min(display.Width, display.Height) : requested;
        global::Android.Util.Log.Info("SVL.PcHost",
            $"横屏目标尺寸：{manager.PreferredBackBufferWidth}×{manager.PreferredBackBufferHeight}");
    }

    public static int GetDisplayIndex(GameWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        return 0; // 当前 Android GameHost 绑定的单个 Activity 显示器。
    }

    public static Rectangle GetDisplayBounds(GameWindow window, int displayIndex)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (displayIndex != 0)
            throw new ArgumentOutOfRangeException(nameof(displayIndex),
                "当前 SVL Android GameHost 只有一个有效的屏幕。");
        var bounds = window.ClientBounds;
        return new Rectangle(0, 0, Math.Max(1, bounds.Width), Math.Max(1, bounds.Height));
    }

    public static bool CenterOnDisplay(GameWindow window, int displayIndex)
    {
        ArgumentNullException.ThrowIfNull(window);
        // Android 使用横屏全屏窗口，没有 PC 桌面窗口居中的几何意义。
        return displayIndex == 0;
    }

    public static void SetImageSize(Texture2D texture, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(texture);
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "原图尺寸必须为正数。");
        var size = ImageSizes.GetOrCreateValue(texture);
        size.Width = width;
        size.Height = height;
    }

    public static int GetActualWidth(Texture2D texture)
    {
        ArgumentNullException.ThrowIfNull(texture);
        return ImageSizes.TryGetValue(texture, out var size) && size.Width > 0
            ? size.Width : texture.Width;
    }

    public static int GetActualHeight(Texture2D texture)
    {
        ArgumentNullException.ThrowIfNull(texture);
        return ImageSizes.TryGetValue(texture, out var size) && size.Height > 0
            ? size.Height : texture.Height;
    }
}
