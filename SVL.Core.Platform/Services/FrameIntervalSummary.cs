namespace SVL.Core.Platform.Services;

/// <summary>Wall-clock frame interval statistics. Does not infer GPU presentation or simulation speed.</summary>
public readonly record struct FrameIntervalSummary(int Intervals, double Rate, double P95Ms, double MaxMs, int OverBudget)
{
    public static FrameIntervalSummary FromMilliseconds(IEnumerable<double> samples, double budgetMs)
    {
        if (!double.IsFinite(budgetMs) || budgetMs <= 0) throw new ArgumentOutOfRangeException(nameof(budgetMs));
        var values = samples.Where(x => double.IsFinite(x) && x > 0).Order().ToArray();
        if (values.Length == 0) return default;
        return new(values.Length, values.Length * 1000d / values.Sum(),
            values[(int)Math.Ceiling(values.Length * .95) - 1], values[^1],
            values.Count(x => x > budgetMs * 1.5));
    }

    public string Format() => FormattableString.Invariant(
        $"intervals={Intervals} rate={Rate:F1}/s p95={P95Ms:F2}ms max={MaxMs:F2}ms over1.5xBudget={OverBudget}");
}
