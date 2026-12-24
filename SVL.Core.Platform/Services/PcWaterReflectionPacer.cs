namespace SVL.Core.Platform.Services;

/// <summary>
/// 水面倒影稳态节流器：在开启自动稳帧且目标帧率 &gt; 30 FPS 时，
/// 相机静止或微动期间以隔帧（30 Hz）频率刷新倒影，复用上一帧已准备的 SurfaceOutput；
/// 切地图、视口尺寸变化、大幅平移（&gt;= 24px）或无有效缓存时立即刷新。
/// </summary>
public sealed class PcWaterReflectionPacer
{
    public const int DefaultCameraMoveThresholdPixels = 24;

    private bool _hasLast;
    private int _lastLocationId;
    private int _lastX;
    private int _lastY;
    private int _lastWidth;
    private int _lastHeight;
    private int _skippedSinceLastRefresh;

    public void Reset()
    {
        _hasLast = false;
        _lastLocationId = 0;
        _lastX = 0;
        _lastY = 0;
        _lastWidth = 0;
        _lastHeight = 0;
        _skippedSinceLastRefresh = 0;
    }

    public bool ShouldRefresh(
        int locationId,
        int viewportX,
        int viewportY,
        int viewportWidth,
        int viewportHeight,
        bool hasValidPreparedOutput,
        int maxFps,
        bool automaticEnabled)
    {
        var mustRefresh =
            !automaticEnabled ||
            maxFps is > 0 and <= 30 ||
            !hasValidPreparedOutput ||
            !_hasLast ||
            locationId != _lastLocationId ||
            viewportWidth != _lastWidth ||
            viewportHeight != _lastHeight ||
            Math.Abs(viewportX - _lastX) + Math.Abs(viewportY - _lastY) >= DefaultCameraMoveThresholdPixels ||
            _skippedSinceLastRefresh >= 1;

        if (mustRefresh)
        {
            _hasLast = true;
            _lastLocationId = locationId;
            _lastX = viewportX;
            _lastY = viewportY;
            _lastWidth = viewportWidth;
            _lastHeight = viewportHeight;
            _skippedSinceLastRefresh = 0;
            return true;
        }

        _skippedSinceLastRefresh++;
        return false;
    }
}
