using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Services;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class MobileInteractionPerformanceTests
{
    [TestMethod]
    public void UnchangedTasks_DoNotRebuildVisualList()
    {
        var first = new object();
        var second = new object();
        var third = new object();
        var tasks = new ObservableCollection<object> { first, second };
        var changes = new List<NotifyCollectionChangedAction>();
        tasks.CollectionChanged += (_, e) => changes.Add(e.Action);
        ObservableListSync.Apply(tasks, new[] { first, second });
        Assert.AreEqual(0, changes.Count);
        ObservableListSync.Apply(tasks, new[] { second, third });
        CollectionAssert.AreEqual(new[] { second, third }, tasks.ToArray());
        Assert.IsFalse(changes.Contains(NotifyCollectionChangedAction.Reset));
        CollectionAssert.AreEqual(new[] { NotifyCollectionChangedAction.Remove, NotifyCollectionChangedAction.Add }, changes.ToArray());
    }

    [TestMethod]
    public void LauncherRefreshHint_RespectsSystemPeakAndPowerSaving()
    {
        float[] modes = [60, 90, 120, 144];
        Assert.AreEqual(120f, LauncherRefreshRatePolicy.Select(120, false, modes));
        Assert.AreEqual(144f, LauncherRefreshRatePolicy.Select(144, false, modes));
        Assert.AreEqual(0f, LauncherRefreshRatePolicy.Select(144, true, modes));
        Assert.AreEqual(0f, LauncherRefreshRatePolicy.Select(60, false, modes));
        Assert.AreEqual(0f, LauncherRefreshRatePolicy.Select(0, false, modes));
        Assert.AreEqual(0f, LauncherRefreshRatePolicy.Select(120, false, [60]));
    }

    [TestMethod]
    public void FrameTiming_UsesActualIntervalsAndFlagsLongFrames()
    {
        var result = FrameIntervalSummary.FromMilliseconds(new[] { 10d, 10d, 10d, 50d, 0d, double.NaN }, 16.667);
        Assert.AreEqual(4, result.Intervals);
        Assert.AreEqual(50d, result.Rate, .01);
        Assert.AreEqual(50d, result.P95Ms, .01);
        Assert.AreEqual(1, result.OverBudget);
        Assert.AreEqual(0, FrameIntervalSummary.FromMilliseconds(Array.Empty<double>(), 16.667).Intervals);
    }
}
