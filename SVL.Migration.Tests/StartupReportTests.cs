#nullable enable annotations
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Services;
using SVL.Avalonia.ViewModels;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class StartupReportTests
{
    [TestMethod]
    public void StartupRankUsesOnlyValidatedIdsAndKeepsFailuresOutOfComparisons()
    {
        var top = StartupModCost.Top([
            new("Author.Pack", 0, 100000, 0, 0), new("author.pack", 0, 0, 340000, 0),
            new("Bad/Private", 1000000, 0, 0, 0), new("Other.Small", 0, 0, 0, 30000)]);
        Assert.AreEqual(2, top.Length);
        Assert.AreEqual(440000L, top[0].TotalUs);
        var ok = Sample(4000, 2) with { ModCosts = top };
        var failed = Sample(8000, 1) with { ExitCode = unchecked((int)0xe0464645) };
        StartupHistory.Save(_storage.FullName, failed, _storage.FullName);
        StartupHistory.Save(_storage.FullName, failed with { ExitCode = null }, _storage.FullName);
        StartupHistory.Save(_storage.FullName, ok, _storage.FullName);
        var rows = StartupHistory.Read(_storage.FullName, _storage.FullName);
        Assert.AreEqual(2, rows.Length);
        var report = StartupBreakdown.Describe(rows)!;
        StringAssert.Contains(report.Advice, "启动事件");
        StringAssert.Contains(report.Ranking, "Author.Pack");
        StringAssert.Contains(report.Comparison, "暂无");
        StringAssert.Contains(report.History, "异常退出");
        StringAssert.Contains(StartupBreakdown.Describe([rows[1]])!.Advice, "E0464645");
    }

    [TestMethod]
    public void AndroidCallbackReportAggregatesModAndTracksItsDominantPhase()
    {
        var m = new global::SVL.Android.PcSessionMetrics();
        var entry = m.BeginCallback("Entry", "test.Example", 0);
        Thread.Sleep(2);
        m.EndCallback(entry, 1000);
        var update = m.BeginCallback("GameLoop.UpdateTicked", "test.Example", 0);
        Thread.Sleep(2);
        m.EndCallback(update, 2400);
        m.DrawSample(1, 1000);
        var costs = m.CreateStartupSample(true, StartupMode.Normal, 1000).ModCosts!.Single();
        Assert.IsTrue(costs.EntryUs > 0 && costs.TickUs > 0 && costs.LaunchUs == 0);
    }

    private readonly DirectoryInfo _storage = Directory.CreateTempSubdirectory("svl-timings-");
    [TestCleanup] public void Cleanup() => _storage.Delete(true);
    private StartupSample Sample(long ready, int order = 0) =>
        new(Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddMinutes(order), false, true, StartupMode.Normal,
            new() { [StartupPoint.Prepared] = 500, [StartupPoint.Process] = 560, [StartupPoint.ModsReady] = ready });

    [TestMethod]
    public void LateNotificationsMergeAndHistoryIsScopedAndBounded()
    {
        string path = Path.Combine(_storage.FullName, "private-farm");
        for (int i = 0; i < 12; i++) StartupHistory.Save(path, Sample(2000, i), _storage.FullName);
        var latest = Sample(2800, 13);
        StartupHistory.Save(path, latest, _storage.FullName);
        StartupHistory.Save(path, latest with { Offsets = new() { [StartupPoint.Window] = 1300 } }, _storage.FullName);
        StartupHistory.Save(path, latest with { Offsets = new() { [StartupPoint.Process] = 560 } }, _storage.FullName);
        var rows = StartupHistory.Read(path + Path.DirectorySeparatorChar, _storage.FullName);
        Assert.AreEqual(10, rows.Length);
        Assert.AreEqual(1, rows.Count(s => s.Id == latest.Id));
        Assert.AreEqual(2800L, rows[0].Total);
        Assert.AreEqual(1300L, rows[0].Offsets[StartupPoint.Window]);
        Assert.AreEqual(0, StartupHistory.Read(path + "2", _storage.FullName).Length);
        string file = _storage.GetFiles("*.json", SearchOption.AllDirectories).Single().FullName;
        Assert.IsFalse(File.ReadAllText(file).Contains("private-farm"));
        File.WriteAllText(file, "[null,{}]");
        Assert.AreEqual(0, StartupHistory.Read(path, _storage.FullName).Length);
    }

    [TestMethod]
    public void CompareOnlyEquivalentRunsAndUseIntervalsNotTotals()
    {
        var now = Sample(4000);
        var other = Sample(8000);
        StartupSample[] runs = [now, other with { Mode = StartupMode.Profile },
            other with { Offsets = new() { [StartupPoint.Window] = 4900 } },
            other with { Android = true, Offsets = new() { [StartupPoint.FirstDraw] = 8000 } }];
        var stats = StartupBreakdown.Describe(runs)!;
        StringAssert.Contains(stats.Comparison, "暂无");
        Assert.AreEqual(100d, stats.Intervals.Sum(s => s.Share), 0.001);
        Assert.AreEqual(3, stats.Intervals.Length);
        StringAssert.Contains(StartupBreakdown.Describe([..runs, Sample(4700)])!.Comparison, "快 700 ms");
        var measured = now with { Mods = 27, Packs = 419 };
        Assert.IsFalse(measured.Comparable(other with { Mods = 27, Packs = 418 }));
        Assert.IsFalse(measured.Comparable(other with { Mods = 28, Packs = 419 }));
        Assert.IsFalse(measured.Comparable(other));
        Assert.IsTrue(measured.Comparable(other with { Mods = 27, Packs = 419 }));
        Assert.IsNull(StartupBreakdown.Describe([]));
    }

    [TestMethod]
    public void AndroidReportEmitsOnlyOnceAndMatchesTheFirstDraw()
    {
        var metrics = new global::SVL.Android.PcSessionMetrics();
        int notifications = 0;
        StartupSample? report = null;
        metrics.OnStartupMeasured = (m, bytes) =>
        {
            notifications++;
            report = m.CreateStartupSample(true, StartupMode.Profile, bytes);
        };
        metrics.Observe("SMAPI", "Loaded 27 mods:", 2);
        metrics.Observe("SMAPI", "Loaded 419 content packs:", 2);
        metrics.Mark(global::SVL.Android.PcSessionMetrics.Stage.FirstUpdate);
        string line = metrics.DrawSample(10, 8192);
        metrics.DrawSample(18, 16384);
        Assert.AreEqual(1, notifications);
        Assert.IsNotNull(report);
        Assert.IsTrue(report.Valid && report.Android);
        Assert.AreEqual(StartupMode.Profile, report.Mode);
        Assert.AreEqual(27, report.Mods);
        Assert.AreEqual(419, report.Packs);
        Assert.AreEqual(8192L, report.ManagedBytes);
        Assert.IsTrue(report.Offsets.ContainsKey(StartupPoint.FirstUpdate));
        StringAssert.Contains(line, $"firstDrawMs={report.Total};");
    }
}
