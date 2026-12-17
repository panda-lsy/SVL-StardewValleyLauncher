namespace SVL.Core.Platform.Services;

/// <summary>Optional window-level hint. Missing system preference or power saving leaves the OS in control.</summary>
public static class LauncherRefreshRatePolicy
{
    public static float Select(float systemPeak, bool powerSaving, IEnumerable<float> sameResolutionRates)
    {
        if (powerSaving || !float.IsFinite(systemPeak) || systemPeak <= 60.5f) return 0;
        return sameResolutionRates.Where(rate => float.IsFinite(rate) && rate > 60.5f &&
            rate <= systemPeak + 0.1f).DefaultIfEmpty(0).Max();
    }
}
