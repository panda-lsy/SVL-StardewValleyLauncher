using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Services;
using SVL.Avalonia.ViewModels;
using SVL.Core.Platform.Services;
using System.Collections.Concurrent;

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
    public void TraceMarkersAreBoundedByLoadPhaseAndIgnoreFastOrUnknownEntries()
    {
        var trace = new SmapiLoadSampler();
        const string prefix = "[12:10:03 TRACE SMAPI] ";
        trace.Observe(prefix + "Loading mods...", 0);
        trace.Observe(prefix + "One (from Mods/one/a.dll, ID: A.One, assembly version: 2.0)...", 2000);
        trace.Observe("[12:10:03 INFO  Test] Two (from folder, ID: X.Two)...", 45000);
        trace.Observe("[12:10:03 TRACE Custom SMAPI] Loaded 4 mods:", 56000);
        trace.Observe(prefix + "Two (from Mods/two, ID: B.Two)...", 162000);
        trace.Observe(prefix + "Unknown (from Mods/other, ID: <unknown>)...", 162110);
        trace.Observe(prefix + "Three (from Mods/three, ID: C.Three)...", 500000);
        trace.Observe(prefix + "Loaded 3 mods:", 990000);
        var row = trace.Result().Single();
        Assert.IsTrue(trace.Finished);
        Assert.AreEqual("A.One", row.Id);
        Assert.AreEqual(160000L, row.LoadUs);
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
            other with { Mode = StartupMode.Safe }, other with { Mode = StartupMode.Trial },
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
    public async Task TracingPreservesConsoleCommandsAndDoesNotParseStderr()
    {
        // Match the existing process tests. Use a private shell fixture, never a game installation.
        var win = OperatingSystem.IsWindows();
        var host = Path.Combine(_storage.FullName, win ? "StardewModdingAPI.exe" : "StardewModdingAPI");
        File.Copy(win ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh", host);
        var lines = new ConcurrentQueue<(string Text, bool Error)>();
        var terminal = new SmapiTerminal();
        var launcher = new ExternalProcessService((text, error) => lines.Enqueue((text, error)), terminal.Attach);
        var trace = new DesktopStartupTrace("", true, StartupMode.Safe);
        using var child = trace.Start(launcher, host, win ? "/d /q" : "-s", _storage.FullName);
        Assert.IsNotNull(child);
        try
        {
            // Only the SMAPI child should receive the Windows IME default.
            var inherited = Environment.GetEnvironmentVariable("SDL_IME_SHOW_UI");
            child.StartInfo.Environment.TryGetValue("SDL_IME_SHOW_UI", out var childIme);
            Assert.AreEqual(inherited ?? (win ? "1" : null), childIme);
            if (win) await terminal.SendAsync(child, "prompt $s"); // No working-directory prefix in simulated SMAPI output.
            await terminal.SendAsync(child, "echo [SMAPI] Mods loaded and ready! 1>&2");
            Assert.IsTrue(SpinWait.SpinUntil(() => lines.Any(l => l.Error && l.Text.Contains("ready!")), 5000));
            Assert.AreEqual(StartupPoint.Process, trace.Snapshot().Endpoint);
            await terminal.SendAsync(child, "echo [SMAPI] Loaded 27 mods:");
            await terminal.SendAsync(child, "echo [SMAPI] Mods loaded and ready!");
            await terminal.SendAsync(child, "echo still-interactive");
        }
        finally
        {
            child.StandardInput.Close();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.AreEqual(StartupPoint.ModsReady, trace.Snapshot().Endpoint, string.Join("|", lines));
        Assert.AreEqual(27, trace.Snapshot().Mods);
        Assert.AreEqual(1, lines.Count(l => !l.Error && l.Text.Trim() == "still-interactive"));
    }

    [TestMethod]
    public void ObserveOnlySmapiStagesAndNoPathsOrConsoleMessages()
    {
        var trace = new DesktopStartupTrace("", true, StartupMode.Normal);
        trace.Mark(StartupPoint.Process);
        trace.Observe("[SomeMod] Mods loaded and ready!");
        trace.Observe("[Custom SMAPI] Mods loaded and ready!");
        trace.Observe("[17:11:12 INFO  Custom SMAPI] Mods loaded and ready!");
        trace.Observe("[17:11:12 Custom SMAPI] Mods loaded and ready!");
        trace.Observe("[SMAPI] Read account-private-value");
        Assert.AreEqual(StartupPoint.Process, trace.Snapshot().Endpoint);
        trace.Observe("[17:11:12 INFO  SMAPI] Loaded 27 mods:");
        trace.Observe("\x1b[32m[SMAPI] Loaded 419 content packs:\x1b[0m");
        trace.Observe("[SMAPI] Launching mods...");
        trace.Observe("[SMAPI] Mods loaded and ready!");
        trace.Observe("[SMAPI] Loaded 1 mod:");
        var sample = trace.Snapshot();
        Assert.AreEqual(27, sample.Mods);
        Assert.AreEqual(419, sample.Packs);
        Assert.AreEqual(StartupPoint.ModsReady, sample.Endpoint);
        Assert.IsFalse(System.Text.Json.JsonSerializer.Serialize(sample).Contains("account-private-value"));
    }
}
