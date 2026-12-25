using System.Text.Json;

namespace SVL.Core.Platform.Services;

public enum PcFpsHudPosition
{
    TopLeft = 0,
    BottomCenter = 1,
    TopRight = 2,
    BottomRight = 3
}

/// <summary>
/// Android PC 游戏宿主的显示与性能偏好设置（渲染分辨率缩放、帧率上限、垂直同步、Sodium 风格帧率浮窗）。
/// </summary>
public sealed record PcDisplayOptions(
    int RenderScalePercent = 0,
    bool ShowFpsHud = false,
    bool DetailedFpsHud = true,
    PcFpsHudPosition FpsHudPosition = PcFpsHudPosition.TopLeft,
    int MaxFps = 60,
    bool VSyncEnabled = true,
    bool AdaptiveShader = true,
    string PreferredTouchProfileName = "")
{
    public const string VersionPresetFileName = "svl-pc-display.json";
    public static readonly int[] AllowedRenderScales = [50, 65, 75, 85, 100];
    public static readonly int[] AllowedMaxFps = [30, 45, 60, 90, 120, 0];
    public const long HighDpiAutoScalePixelThreshold = 2_200_000;
    public const float MinCompensatedUiScale = 0.35f;
    public const float MaxUiRenderTargetDimension = 4096f;
    public const float DefaultMinZoomLevel = 0.75f;
    public const float MinCompensatedZoomLevel = 0.35f;
    public const float MaxWorldRenderTargetDimension = 3840f;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public int ResolveRenderScalePercent(int physicalWidth, int physicalHeight)
    {
        if (Array.IndexOf(AllowedRenderScales, RenderScalePercent) >= 0)
            return RenderScalePercent;

        var pixels = (long)Math.Max(1, physicalWidth) * Math.Max(1, physicalHeight);
        return pixels > HighDpiAutoScalePixelThreshold ? 75 : 100;
    }

    public static (int Width, int Height) ComputeScaledSize(int physicalWidth, int physicalHeight, int scalePercent)
    {
        var longSide = Math.Max(physicalWidth, physicalHeight);
        var shortSide = Math.Min(physicalWidth, physicalHeight);
        if (longSide <= 0 || shortSide <= 0)
            return (1280, 720);

        var clamped = Math.Clamp(scalePercent, 50, 100);
        if (clamped >= 100)
            return (longSide, shortSide);

        var w = (int)Math.Round(longSide * (clamped / 100.0));
        var h = (int)Math.Round(shortSide * (clamped / 100.0));
        w &= ~1;
        h &= ~1;
        w = Math.Clamp(w, Math.Min(640, longSide), longSide);
        h = Math.Clamp(h, Math.Min(360, shortSide), shortSide);
        return (w, h);
    }

    public static int NextRenderScalePercent(int currentEffectivePercent) => currentEffectivePercent switch
    {
        100 => 85,
        85 => 75,
        75 => 65,
        65 => 50,
        _ => 100
    };

    public static string DescribeScale(int percent) => percent switch
    {
        100 => "100% 原生",
        85 => "85% 超清",
        75 => "75% 高清",
        65 => "65% 流畅",
        50 => "50% 极速",
        _ => $"{percent}%"
    };

    public static PcFpsHudPosition NextPosition(PcFpsHudPosition pos) => pos switch
    {
        PcFpsHudPosition.TopLeft => PcFpsHudPosition.BottomCenter,
        PcFpsHudPosition.BottomCenter => PcFpsHudPosition.TopRight,
        PcFpsHudPosition.TopRight => PcFpsHudPosition.BottomRight,
        _ => PcFpsHudPosition.TopLeft
    };

    public static string DescribePosition(PcFpsHudPosition pos) => pos switch
    {
        PcFpsHudPosition.TopLeft => "左上",
        PcFpsHudPosition.BottomCenter => "底中",
        PcFpsHudPosition.TopRight => "右上",
        PcFpsHudPosition.BottomRight => "右下",
        _ => "左上"
    };

    public static int NormalizeMaxFps(int maxFps) =>
        Array.IndexOf(AllowedMaxFps, maxFps) >= 0 ? maxFps : 60;

    public static int NextMaxFps(int currentMaxFps) => NormalizeMaxFps(currentMaxFps) switch
    {
        60 => 90,
        90 => 120,
        120 => 0,
        0 => 30,
        30 => 45,
        _ => 60
    };

    public static string DescribeMaxFps(int maxFps) => NormalizeMaxFps(maxFps) switch
    {
        0 => "无上限",
        30 => "30 FPS 省电",
        45 => "45 FPS 均衡",
        60 => "60 FPS 标准",
        90 => "90 FPS 高刷",
        120 => "120 FPS 极致",
        var value => $"{value} FPS"
    };

    /// <summary>
    /// 当渲染分辨率低于 100% 时，按缩放比例补偿 Stardew Valley 的 Options.uiScale，
    /// 使游戏内 HUD/菜单保持与原生分辨率一致的物理尺寸，同时不影响世界渲染 RT 的降分辨率性能收益。
    /// </summary>
    public static float ComputeCompensatedUiScale(
        float baseUiScale,
        int effectiveScalePercent,
        int backBufferWidth,
        int backBufferHeight)
    {
        if (!float.IsFinite(baseUiScale) || baseUiScale <= 0f)
            return baseUiScale;
        if (effectiveScalePercent <= 0 || effectiveScalePercent >= 100)
            return baseUiScale;

        var factor = Math.Clamp(effectiveScalePercent, 50, 100) / 100f;
        var compensated = baseUiScale * factor;
        var maxDim = Math.Max(backBufferWidth, backBufferHeight);
        var minSafeScale = maxDim > 0
            ? MathF.Max(MinCompensatedUiScale, maxDim / MaxUiRenderTargetDimension)
            : MinCompensatedUiScale;
        if (baseUiScale <= minSafeScale)
            return baseUiScale;

        return Math.Clamp(compensated, minSafeScale, baseUiScale);
    }

    /// <summary>
    /// 当渲染分辨率低于 100% 时，按缩放比例同步下探星露谷世界最小缩放下限（默认 0.75），
    /// 并受最大世界 RT 尺寸（3840）保护，使低分辨率下仍可拉远获得与原生相近的视野范围。
    /// </summary>
    public static float ComputeMinZoomLevel(
        int effectiveScalePercent,
        int backBufferWidth,
        int backBufferHeight)
    {
        if (effectiveScalePercent <= 0 || effectiveScalePercent >= 100)
            return DefaultMinZoomLevel;

        var factor = Math.Clamp(effectiveScalePercent, 50, 100) / 100f;
        var scaledMin = DefaultMinZoomLevel * factor;
        var maxDim = Math.Max(backBufferWidth, backBufferHeight);
        var rtFloor = maxDim > 0
            ? maxDim / MaxWorldRenderTargetDimension
            : MinCompensatedZoomLevel;
        var raw = MathF.Max(scaledMin, rtFloor);
        var snapped = MathF.Ceiling(raw * 20f - 1e-4f) / 20f;
        return Math.Clamp(snapped, MinCompensatedZoomLevel, DefaultMinZoomLevel);
    }

    // Event.drawAfterMap renders in world pixels. When a dialogue is open the
    // game instead delivers mouse clicks in UI pixels. Map both rectangle edges.
    public static (int X, int Y, int Width, int Height) EventSkipBounds(
        int worldWidth, int worldHeight, int uiWidth, int uiHeight, bool uiMode)
    {
        var width = Math.Min(88, worldWidth);
        var height = Math.Min(60, worldHeight);
        var left = Math.Max(0, worldWidth - width - 8);
        var top = Math.Max(0, worldHeight - height - 4);
        if (!uiMode || worldWidth <= 0 || worldHeight <= 0 || uiWidth <= 0 || uiHeight <= 0)
            return (left, top, width, height);
        var x = left * uiWidth / worldWidth;
        var y = top * uiHeight / worldHeight;
        return (x, y, (left + width) * uiWidth / worldWidth - x,
            (top + height) * uiHeight / worldHeight - y);
    }

    public static string GetVersionOptionsPath(string instancePath) =>
        Path.Combine(instancePath, VersionPresetFileName);

    public static bool HasVersionOverride(string? instancePath) =>
        !string.IsNullOrWhiteSpace(instancePath) && File.Exists(GetVersionOptionsPath(instancePath));

    public static PcDisplayOptions LoadEffective(string? instancePath, string? globalFallbackPath)
    {
        if (HasVersionOverride(instancePath))
            return Load(GetVersionOptionsPath(instancePath!));
        if (!string.IsNullOrWhiteSpace(globalFallbackPath) && File.Exists(globalFallbackPath))
            return Load(globalFallbackPath);
        return new PcDisplayOptions();
    }

    public static void DeleteVersionOverride(string? instancePath)
    {
        if (string.IsNullOrWhiteSpace(instancePath))
            return;
        var path = GetVersionOptionsPath(instancePath);
        if (File.Exists(path))
            File.Delete(path);
    }

    public static PcDisplayOptions Load(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return new PcDisplayOptions();

            var json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize<PcDisplayOptions>(json, JsonOptions);
            if (parsed is null)
                return new PcDisplayOptions();

            var scale = parsed.RenderScalePercent == 0 ||
                        Array.IndexOf(AllowedRenderScales, parsed.RenderScalePercent) >= 0
                ? parsed.RenderScalePercent
                : 0;
            var pos = Enum.IsDefined(parsed.FpsHudPosition)
                ? parsed.FpsHudPosition
                : PcFpsHudPosition.TopLeft;
            var maxFps = NormalizeMaxFps(parsed.MaxFps);
            var touchProfile = (parsed.PreferredTouchProfileName ?? string.Empty).Trim();
            return parsed with
            {
                RenderScalePercent = scale,
                FpsHudPosition = pos,
                MaxFps = maxFps,
                PreferredTouchProfileName = touchProfile
            };
        }
        catch
        {
            return new PcDisplayOptions();
        }
    }

    public void Save(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(this, JsonOptions);
        var temp = path + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, path, overwrite: true);
    }
}
