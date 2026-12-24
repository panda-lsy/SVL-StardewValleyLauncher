namespace SVL.Core.Platform.Services;

/// <summary>
/// DynamicShader 透视投影下的钓鱼线段细分与地面锚点插值纯算法。
/// </summary>
public static class PcFishingPerspectiveMath
{
    public readonly record struct ReelingLineSegment(int X1, int Y1, int X2, int Y2, float GroundY);

    /// <summary>
    /// 按屏幕像素长度（每 16px 一段，上限 16 段）计算收线直线分段数。
    /// </summary>
    public static int ComputeReelingSegmentCount(int x1, int y1, int x2, int y2)
    {
        float dx = x2 - x1;
        float dy = y2 - y1;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len <= 16f) return 1;
        return Math.Clamp((int)MathF.Ceiling(len / 16f), 1, 16);
    }

    /// <summary>
    /// 计算收线直线的第 segmentIndex 段起止像素坐标与透视地面锚点 Y。
    /// 保证相邻段首尾完全衔接（seg[k].X2 == seg[k+1].X1, seg[k].Y2 == seg[k+1].Y1）。
    /// </summary>
    public static ReelingLineSegment ComputeReelingSegment(
        int x1, int y1, int x2, int y2,
        float farmerGroundY, float bobberGroundY,
        int segmentIndex, int segmentCount)
    {
        segmentCount = Math.Max(1, segmentCount);
        segmentIndex = Math.Clamp(segmentIndex, 0, segmentCount - 1);

        float t0 = (float)segmentIndex / segmentCount;
        float t1 = (float)(segmentIndex + 1) / segmentCount;
        float tm = (segmentIndex + 0.5f) / segmentCount;

        int sx = segmentIndex == 0 ? x1 : (int)MathF.Round(x1 + (x2 - x1) * t0);
        int sy = segmentIndex == 0 ? y1 : (int)MathF.Round(y1 + (y2 - y1) * t0);
        int ex = segmentIndex == segmentCount - 1 ? x2 : (int)MathF.Round(x1 + (x2 - x1) * t1);
        int ey = segmentIndex == segmentCount - 1 ? y2 : (int)MathF.Round(y1 + (y2 - y1) * t1);
        float groundY = farmerGroundY + (bobberGroundY - farmerGroundY) * tm;

        return new ReelingLineSegment(sx, sy, ex, ey, groundY);
    }

    /// <summary>
    /// 计算贝塞尔鱼线段（或单段收线）在透视投影中的地面锚点 Y。
    /// </summary>
    public static float InterpolateLineGroundY(
        float farmerGroundY, float bobberGroundY,
        int segmentIndex, int totalSegments, bool isReeling)
    {
        if (isReeling || totalSegments <= 1)
            return (farmerGroundY + bobberGroundY) * 0.5f;

        float t = Math.Clamp((float)segmentIndex / (totalSegments - 1), 0f, 1f);
        return farmerGroundY + (bobberGroundY - farmerGroundY) * t;
    }
}
