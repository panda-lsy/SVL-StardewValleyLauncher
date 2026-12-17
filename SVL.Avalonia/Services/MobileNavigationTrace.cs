namespace SVL.Avalonia.Services;

/// <summary>Optional platform diagnostic sink; no page data, paths or account data.</summary>
public static class MobileNavigationTrace
{
    public static Action<string>? Sink { get; set; }

    public static void Report(string page, bool reused, double buildMs, double totalMs) =>
        Sink?.Invoke(FormattableString.Invariant(
            $"page={page} reused={reused} build={buildMs:F2}ms switch={totalMs:F2}ms"));

    public static void Stage(string stage, double elapsedMs) =>
        Sink?.Invoke(FormattableString.Invariant($"stage={stage} elapsed={elapsedMs:F2}ms"));
}
