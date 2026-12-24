using System.Linq.Expressions;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class PcPerformanceTests
{
    private const long Freq = 10_000_000L; // 100ns tick

    private static long Ms(double ms) => (long)Math.Round(ms * Freq / 1000.0);

    [TestMethod]
    public void ShaderBudget_GcStallsDoNotReduceQualityButRealOverloadStillDoes()
    {
        var budget = new PcShaderFrameBudget();
        for (var i = 0; i < 480; i++)
        {
            var gc = i % 50 == 0;
            Assert.IsFalse(budget.Record(Ms(gc ? 220 : 17), gc));
        }
        Assert.AreEqual(0, budget.Level);
        for (var i = 0; i < 110; i++)
            budget.Record(Ms(55), collected: i % 30 == 0);
        Assert.AreEqual(1, budget.Level);
    }

    [TestMethod]
    public void FpsTracker_Steady60Fps_ReportsAccurateMetrics()
    {
        var tracker = new PcFpsTracker();
        long ts = 1_000_000;
        tracker.RecordFrame(ts, Freq);
        for (var i = 0; i < 60; i++)
        {
            ts += Ms(1000.0 / 60.0);
            tracker.RecordFrame(ts, Freq);
        }

        var snap = tracker.GetSnapshot(ts + Ms(16), Freq);
        Assert.IsFalse(snap.IsStale);
        Assert.AreEqual(60, snap.SampleCount);
        Assert.AreEqual(60.0, snap.CurrentFps, 0.5);
        Assert.AreEqual(60.0, snap.AvgFps, 0.5);
        Assert.AreEqual(60.0, snap.MinFps, 0.5);
        Assert.AreEqual(16.67, snap.FrameTimeMs, 0.2);
        Assert.AreEqual(PcFpsTier.Good, PcFpsTracker.ClassifyTier(snap.CurrentFps));
        var line = PcFpsTracker.FormatSodiumCompact(snap);
        Assert.IsTrue(line.Contains("60 FPS", StringComparison.Ordinal), line);
        Assert.IsTrue(line.Contains("最低 60", StringComparison.Ordinal), line);
        Assert.IsTrue(line.Contains("均 60", StringComparison.Ordinal), line);
    }

    [TestMethod]
    public void FpsTracker_FrameDipAndLongPause_FiltersPauseAndCapturesDip()
    {
        var tracker = new PcFpsTracker();
        long ts = 1_000_000;
        tracker.RecordFrame(ts, Freq);
        for (var i = 0; i < 10; i++)
        {
            ts += Ms(16.666);
            tracker.RecordFrame(ts, Freq);
        }

        // 100ms hitch (10 FPS dip) — must be recorded in MinFps.
        ts += Ms(100.0);
        tracker.RecordFrame(ts, Freq);

        // 1200ms load/pause gap — must be ignored so MinFps isn't poisoned.
        ts += Ms(1200.0);
        tracker.RecordFrame(ts, Freq);

        ts += Ms(20.0);
        tracker.RecordFrame(ts, Freq);

        var snap = tracker.GetSnapshot(ts + Ms(10), Freq);
        Assert.IsFalse(snap.IsStale);
        Assert.AreEqual(12, snap.SampleCount);
        Assert.AreEqual(10.0, snap.MinFps, 0.3);
        Assert.IsTrue(snap.AvgFps > snap.MinFps);
    }

    [TestMethod]
    public void FpsTracker_RingBufferWraparoundAndStaleState()
    {
        var tracker = new PcFpsTracker();
        long ts = 1_000_000;
        tracker.RecordFrame(ts, Freq);
        // First 50 frames are slow (25 FPS / 40ms), then 130 fast frames (50 FPS / 20ms) push them out.
        for (var i = 0; i < 50; i++)
        {
            ts += Ms(40.0);
            tracker.RecordFrame(ts, Freq);
        }
        for (var i = 0; i < 130; i++)
        {
            ts += Ms(20.0);
            tracker.RecordFrame(ts, Freq);
        }

        var fresh = tracker.GetSnapshot(ts + Ms(15), Freq);
        Assert.IsFalse(fresh.IsStale);
        Assert.AreEqual(120, fresh.SampleCount);
        Assert.AreEqual(50.0, fresh.MinFps, 0.5);
        Assert.AreEqual(PcFpsTier.Fair, PcFpsTracker.ClassifyTier(fresh.CurrentFps));
        Assert.AreEqual(PcFpsTier.Low, PcFpsTracker.ClassifyTier(30.0));

        var stale = tracker.GetSnapshot(ts + Ms(2000), Freq);
        Assert.IsTrue(stale.IsStale);
        Assert.AreEqual("-- FPS", PcFpsTracker.FormatSodiumCompact(stale));

        var detail = PcFpsTracker.FormatDetailLine(2100, 944, 75, 118L * 1024 * 1024);
        Assert.AreEqual("2100×944 (75%) · 118 MB", detail);
    }

    [TestMethod]
    public void DisplayOptions_AutoScaleAndComputeScaledSize_BehavesAsExpected()
    {
        var auto = new PcDisplayOptions();
        Assert.AreEqual(75, auto.ResolveRenderScalePercent(2800, 1260));
        Assert.AreEqual(100, auto.ResolveRenderScalePercent(1920, 1080));

        var (w75, h75) = PcDisplayOptions.ComputeScaledSize(2800, 1260, 75);
        Assert.AreEqual(2100, w75);
        Assert.AreEqual(944, h75); // 945 rounded down to even integer
        Assert.AreEqual(0, w75 % 2);
        Assert.AreEqual(0, h75 % 2);

        var (w100, h100) = PcDisplayOptions.ComputeScaledSize(1080, 1920, 100);
        Assert.AreEqual(1920, w100);
        Assert.AreEqual(1080, h100);

        Assert.AreEqual(85, PcDisplayOptions.NextRenderScalePercent(100));
        Assert.AreEqual(75, PcDisplayOptions.NextRenderScalePercent(85));
        Assert.AreEqual(65, PcDisplayOptions.NextRenderScalePercent(75));
        Assert.AreEqual(50, PcDisplayOptions.NextRenderScalePercent(65));
        Assert.AreEqual(100, PcDisplayOptions.NextRenderScalePercent(50));

        Assert.AreEqual(PcFpsHudPosition.BottomCenter, PcDisplayOptions.NextPosition(PcFpsHudPosition.TopLeft));
        Assert.AreEqual(PcFpsHudPosition.TopRight, PcDisplayOptions.NextPosition(PcFpsHudPosition.BottomCenter));
        Assert.AreEqual(PcFpsHudPosition.BottomRight, PcDisplayOptions.NextPosition(PcFpsHudPosition.TopRight));
        Assert.AreEqual(PcFpsHudPosition.TopLeft, PcDisplayOptions.NextPosition(PcFpsHudPosition.BottomRight));
    }

    [TestMethod]
    public void DisplayOptions_SaveLoadAndCorruptFallback()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "svl-display-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(tempDir, "pc-display.json");
            var def = PcDisplayOptions.Load(path);
            Assert.AreEqual(0, def.RenderScalePercent);
            Assert.IsFalse(def.ShowFpsHud);
            Assert.IsTrue(def.DetailedFpsHud);
            Assert.AreEqual(PcFpsHudPosition.TopLeft, def.FpsHudPosition);

            var custom = new PcDisplayOptions(
                RenderScalePercent: 65,
                ShowFpsHud: true,
                DetailedFpsHud: false,
                FpsHudPosition: PcFpsHudPosition.BottomRight,
                MaxFps: 120,
                VSyncEnabled: false,
                AdaptiveShader: false);
            custom.Save(path);

            var loaded = PcDisplayOptions.Load(path);
            Assert.AreEqual(custom, loaded);

            // 旧版 pc-display.json（无 MaxFps/VSyncEnabled 字段）必须向后兼容默认 60 FPS + VSync 开启。
            File.WriteAllText(path, """{"RenderScalePercent":75,"ShowFpsHud":true,"DetailedFpsHud":true,"FpsHudPosition":2}""");
            var migrated = PcDisplayOptions.Load(path);
            Assert.AreEqual(75, migrated.RenderScalePercent);
            Assert.IsTrue(migrated.ShowFpsHud);
            Assert.AreEqual(PcFpsHudPosition.TopRight, migrated.FpsHudPosition);
            Assert.AreEqual(60, migrated.MaxFps);
            Assert.IsTrue(migrated.VSyncEnabled);
            Assert.IsTrue(migrated.AdaptiveShader);

            File.WriteAllText(path, "{ broken json");
            var fallback = PcDisplayOptions.Load(path);
            Assert.AreEqual(new PcDisplayOptions(), fallback);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void DisplayOptions_MaxFpsCycle_UiScaleCompensation_AndTierClassification()
    {
        Assert.AreEqual(90, PcDisplayOptions.NextMaxFps(60));
        Assert.AreEqual(120, PcDisplayOptions.NextMaxFps(90));
        Assert.AreEqual(0, PcDisplayOptions.NextMaxFps(120));
        Assert.AreEqual(30, PcDisplayOptions.NextMaxFps(0));
        Assert.AreEqual(45, PcDisplayOptions.NextMaxFps(30));
        Assert.AreEqual(60, PcDisplayOptions.NextMaxFps(45));
        Assert.AreEqual(60, PcDisplayOptions.NormalizeMaxFps(77));
        Assert.AreEqual("无上限", PcDisplayOptions.DescribeMaxFps(0));

        // 2800x1260 下缩放到 75% (2100x944) 时，1.0 UI 缩放应精确补偿为 0.75，保持物理 UI 大小不变。
        Assert.AreEqual(0.75f, PcDisplayOptions.ComputeCompensatedUiScale(1.0f, 75, 2100, 944), 0.0001f);
        Assert.AreEqual(0.65f, PcDisplayOptions.ComputeCompensatedUiScale(1.0f, 65, 1820, 818), 0.0001f);
        Assert.AreEqual(0.50f, PcDisplayOptions.ComputeCompensatedUiScale(1.0f, 50, 1400, 630), 0.0001f);
        Assert.AreEqual(1.0f, PcDisplayOptions.ComputeCompensatedUiScale(1.0f, 100, 2800, 1260), 0.0001f);
        // 极端小缩放与大分辨率不得突破 4096 纹理安全上限或 0.35 下限。
        var clamped = PcDisplayOptions.ComputeCompensatedUiScale(0.75f, 50, 1400, 630);
        Assert.IsTrue(clamped >= PcDisplayOptions.MinCompensatedUiScale);
        Assert.IsTrue(1400f / clamped <= PcDisplayOptions.MaxUiRenderTargetDimension + 1f);

        // 30 FPS 限帧达标时应显示绿色（Good），而非误报红色。
        Assert.AreEqual(PcFpsTier.Good, PcFpsTracker.ClassifyTier(29.5, maxFps: 30));
        Assert.AreEqual(PcFpsTier.Fair, PcFpsTracker.ClassifyTier(24.0, maxFps: 30));
        Assert.AreEqual(PcFpsTier.Low, PcFpsTracker.ClassifyTier(18.0, maxFps: 30));
        Assert.AreEqual(PcFpsTier.Good, PcFpsTracker.ClassifyTier(58.0, maxFps: 120));
    }

    [TestMethod]
    public void DisplayOptions_SkipButtonSharesWorldAndUiHitArea()
    {
        Assert.AreEqual((1304, 566, 88, 60), PcDisplayOptions.EventSkipBounds(1400, 630, 2800, 1260, false));
        Assert.AreEqual((2608, 1132, 176, 120), PcDisplayOptions.EventSkipBounds(1400, 630, 2800, 1260, true));
        var b = PcDisplayOptions.EventSkipBounds(2100, 944, 2800, 1258, true);
        Assert.AreEqual(2092 * 2800 / 2100, b.X + b.Width);
        Assert.AreEqual(940 * 1258 / 944, b.Y + b.Height);
    }

    [TestMethod]
    public void ShaderBudget_Respects30FpsAndIgnoresLoadingAndSingleHitches()
    {
        var budget = new PcShaderFrameBudget();
        for (int i = 0; i < 600; i++)
        {
            Assert.IsFalse(budget.Record(i switch
            {
                60 => Ms(300), 120 => Ms(1050), 240 => Ms(410),
                _ => Ms(1000d / 30)
            }));
        }
        Assert.AreEqual(0, budget.Level);
        for (var i = 0; i < 40; i++) budget.Record(Ms(50));
        budget.Record(0); // leave world
        for (var i = 0; i < 40; i++) budget.Record(Ms(50));
        Assert.AreEqual(0, budget.Level);
    }

    [TestMethod]
    public void ShaderBudget_LatchesOnlyAfterSustainedOverloadAndSupportsReset()
    {
        var budget = new PcShaderFrameBudget();
        for (var level = 1; level <= 3; level++)
        {
            for (var i = 0; i < 79; i++) Assert.IsFalse(budget.Record(Ms(50)));
            Assert.IsTrue(budget.Record(Ms(50)));
            Assert.AreEqual(level, budget.Level);
        }
        for (var i = 0; i < 500; i++) Assert.IsFalse(budget.Record(Ms(16)));
        Assert.AreEqual(3, budget.Level);
        budget.Reset();
        Assert.AreEqual(0, budget.Level);
    }

    [TestMethod]
    public void FramePacingController_SpreadsHitchDebtWithoutDroppingSimulationTime()
    {
        const long step = PcFramePacingController.DefaultFixedStepTicks;
        foreach (var cap in new[] { 30, 45, 60, 90, 120, 0 })
        {
            var pacer = new PcFramePacingController();
            long clock = 0, acc = 0;
            int updates = 0, sinceDraw = 0;
            for (var i = 0; i < 61; i++)
            {
                var delta = i == 1 ? 18 * step : step;
                clock += delta;
                acc += delta;
                var d = pacer.Step(clock, ref acc, step, Freq / 2, cap);
                updates += d.UpdateSteps;
                sinceDraw += d.UpdateSteps;
                Assert.IsTrue(sinceDraw <= 4, $"cap={cap} burst={sinceDraw}");
                if (d.ShouldDraw) sinceDraw = 0;
            }
            Assert.AreEqual(78, updates, $"cap={cap}");
            Assert.AreEqual(0L, acc, $"cap={cap}");
        }
    }

    [TestMethod]
    public void FramePacingController_DrawsBetweenUpdatesAt45Fps()
    {
        var pacer = new PcFramePacingController();
        const long step = PcFramePacingController.DefaultFixedStepTicks;
        const long interval = Freq / 45;
        long acc = step;
        Assert.IsTrue(pacer.Step(step, ref acc, step, Freq / 2, 45).ShouldDraw);
        acc += step;
        var update = pacer.Step(2 * step, ref acc, step, Freq / 2, 45);
        Assert.AreEqual(1, update.UpdateSteps);
        Assert.IsFalse(update.ShouldDraw);
        acc += interval - step;
        var draw = pacer.Step(step + interval, ref acc, step, Freq / 2, 45);
        Assert.AreEqual(0, draw.UpdateSteps);
        Assert.IsTrue(draw.ShouldDraw);
        Assert.AreEqual(interval, draw.DrawElapsedTicks);
    }

    [TestMethod]
    public void FramePacingController_AbsorbsJitterWithoutBurstAfterStall()
    {
        var pacer = new PcFramePacingController();
        const long step = PcFramePacingController.DefaultFixedStepTicks;
        const long interval = Freq / 120;
        long acc = 0, clock = 0;
        PcFramePacingDecision Advance(long delta)
        {
            clock += delta;
            acc += delta;
            return pacer.Step(clock, ref acc, step, Freq / 2, 120);
        }
        Assert.IsTrue(Advance(interval).ShouldDraw);
        Assert.IsTrue(Advance(interval + 4000).ShouldDraw);
        Assert.IsTrue(Advance(interval - 4000).ShouldDraw);
        Assert.IsTrue(Advance(Freq / 2).ShouldDraw);
        Assert.IsFalse(Advance(1000).ShouldDraw);
        Assert.IsTrue(Advance(interval - 1000).ShouldDraw);
    }

    [TestMethod]
    public void FramePacingController_KeepsSimulationAt60HzAcrossAllCaps()
    {
        const long step = PcFramePacingController.DefaultFixedStepTicks; // 16.6667ms
        const long maxElapsed = TimeSpan.TicksPerMillisecond * 500;

        // 1) 30 FPS：1 秒内固定 60 次 Update、30 次 Draw
        var pacer30 = new PcFramePacingController();
        long acc30 = 0;
        long clock = 0;
        int updates30 = 0, draws30 = 0;
        for (var i = 0; i < 60; i++)
        {
            clock += step;
            acc30 += step;
            var d = pacer30.Step(clock, ref acc30, step, maxElapsed, maxFps: 30);
            Assert.IsFalse(d.ShouldWait);
            updates30 += d.UpdateSteps;
            if (d.ShouldDraw) draws30++;
        }
        Assert.AreEqual(60, updates30);
        Assert.AreEqual(30, draws30);

        // 2) 45 FPS：1 秒内固定 60 次 Update、45 次 Draw
        var pacer45 = new PcFramePacingController();
        long acc45 = 0;
        clock = 0;
        int updates45 = 0, draws45 = 0;
        for (var i = 0; i < 60; i++)
        {
            clock += step;
            acc45 += step;
            var d = pacer45.Step(clock, ref acc45, step, maxElapsed, maxFps: 45);
            Assert.IsFalse(d.ShouldWait);
            updates45 += d.UpdateSteps;
            if (d.ShouldDraw) draws45++;
        }
        Assert.AreEqual(60, updates45);
        Assert.AreEqual(45, draws45);

        // 3) 90 FPS：在 60 个逻辑步时长内按 90Hz 推进，Update 仍严格保持 60 次，Draw 为 90 次
        var pacer90 = new PcFramePacingController();
        long acc90 = 0;
        clock = 0;
        int updates90 = 0, draws90 = 0;
        for (var i = 0; i < 90; i++)
        {
            var nextClock = (long)Math.Ceiling((i + 1) * (60.0 * step) / 90.0);
            var dt = nextClock - clock;
            clock = nextClock;
            acc90 += dt;
            var d = pacer90.Step(clock, ref acc90, step, maxElapsed, maxFps: 90);
            Assert.IsFalse(d.ShouldWait);
            updates90 += d.UpdateSteps;
            if (d.ShouldDraw)
            {
                draws90++;
                Assert.IsTrue(d.DrawElapsedTicks > 0);
            }
        }
        Assert.AreEqual(60, updates90);
        Assert.AreEqual(90, draws90);

        // 4) 120 FPS：在 60 个逻辑步时长内按 120Hz 推进，Update 仍严格保持 60 次，Draw 为 120 次
        var pacer120 = new PcFramePacingController();
        long acc120 = 0;
        clock = 0;
        int updates120 = 0, draws120 = 0;
        for (var i = 0; i < 120; i++)
        {
            var nextClock = (long)Math.Ceiling((i + 1) * (60.0 * step) / 120.0);
            var dt = nextClock - clock;
            clock = nextClock;
            acc120 += dt;
            var d = pacer120.Step(clock, ref acc120, step, maxElapsed, maxFps: 120);
            Assert.IsFalse(d.ShouldWait);
            updates120 += d.UpdateSteps;
            if (d.ShouldDraw)
            {
                draws120++;
                Assert.IsTrue(d.DrawElapsedTicks > 0);
            }
        }
        Assert.AreEqual(60, updates120);
        Assert.AreEqual(120, draws120);

        // 5) 无上限（0）：永不要求等待，在 60 个逻辑步时长内按 240Hz 推进时 Update 仍严格保持 60 次
        var pacerUnlim = new PcFramePacingController();
        long accUnlim = 0;
        clock = 0;
        int updatesUnlim = 0, drawsUnlim = 0;
        for (var i = 0; i < 240; i++)
        {
            var nextClock = (long)Math.Ceiling((i + 1) * (60.0 * step) / 240.0);
            var dt = nextClock - clock;
            clock = nextClock;
            accUnlim += dt;
            var d = pacerUnlim.Step(clock, ref accUnlim, step, maxElapsed, maxFps: 0);
            Assert.IsFalse(d.ShouldWait);
            updatesUnlim += d.UpdateSteps;
            if (d.ShouldDraw) drawsUnlim++;
        }
        Assert.AreEqual(60, updatesUnlim);
        Assert.AreEqual(240, drawsUnlim);
    }

    [TestMethod]
    public void ShaderStageStats_TracksPerStageMaxAndResetsCleanly()
    {
        var stats = new PcShaderStageStats();
        Assert.IsFalse(stats.HasAnySamples);
        Assert.AreEqual(string.Empty, stats.FormatMaxMs(1000));

        // 忽略 <= 0 的无效耗时
        stats.Record(PcShaderStage.Shadow, 0);
        stats.Record(PcShaderStage.Shadow, -50);
        Assert.IsFalse(stats.HasAnySamples);
        Assert.AreEqual(0, stats.GetCalls(PcShaderStage.Shadow));

        // 记录多阶段样本，验证仅取最大值并按不变区域格式输出 F1
        stats.Record(PcShaderStage.Shadow, 8_240);
        stats.Record(PcShaderStage.Shadow, 5_000);
        stats.Record(PcShaderStage.SceneLight, 14_150);
        stats.Record(PcShaderStage.Present, 35_210);

        Assert.IsTrue(stats.HasAnySamples);
        Assert.AreEqual(2, stats.GetCalls(PcShaderStage.Shadow));
        Assert.AreEqual(8_240L, stats.GetMaxTicks(PcShaderStage.Shadow));
        Assert.AreEqual(1, stats.GetCalls(PcShaderStage.SceneLight));
        Assert.AreEqual(0, stats.GetCalls(PcShaderStage.DofDepth));
        Assert.AreEqual("shadow=8.2 light=14.2 present=35.2", stats.FormatMaxMs(1_000_000));

        stats.Reset();
        Assert.IsFalse(stats.HasAnySamples);
        Assert.AreEqual(0, stats.GetCalls(PcShaderStage.Shadow));
        Assert.AreEqual(0L, stats.GetMaxTicks(PcShaderStage.Present));
        Assert.AreEqual(string.Empty, stats.FormatMaxMs(1_000_000));
    }

    [TestMethod]
    public void DisplayOptions_ComputeMinZoomLevel_CompensatesLowRenderScaleSafely()
    {
        Assert.AreEqual(0.75f, PcDisplayOptions.ComputeMinZoomLevel(100, 2800, 1260), 0.001f);
        Assert.AreEqual(0.65f, PcDisplayOptions.ComputeMinZoomLevel(85, 2380, 1070), 0.001f);
        Assert.AreEqual(0.60f, PcDisplayOptions.ComputeMinZoomLevel(75, 2100, 944), 0.001f);
        Assert.AreEqual(0.50f, PcDisplayOptions.ComputeMinZoomLevel(65, 1820, 818), 0.001f);
        Assert.AreEqual(0.40f, PcDisplayOptions.ComputeMinZoomLevel(50, 1400, 630), 0.001f);

        // 极端高分辨率即使 50% 缩放也要受最大世界 RT（3840）保护
        Assert.AreEqual(0.55f, PcDisplayOptions.ComputeMinZoomLevel(50, 2000, 900), 0.001f);
    }

    [TestMethod]
    public void WaterReflectionPacer_ThrottlesSteadyFramesAndRefreshesOnMovementOrLocationChange()
    {
        var pacer = new PcWaterReflectionPacer();

        // 首帧必刷新，随后静止帧跳过一次，再下一帧刷新（30 Hz 隔帧复用）
        Assert.IsTrue(pacer.ShouldRefresh(1, 100, 200, 1867, 840, hasValidPreparedOutput: true, maxFps: 60, automaticEnabled: true));
        Assert.IsFalse(pacer.ShouldRefresh(1, 100, 200, 1867, 840, hasValidPreparedOutput: true, maxFps: 60, automaticEnabled: true));
        Assert.IsTrue(pacer.ShouldRefresh(1, 100, 200, 1867, 840, hasValidPreparedOutput: true, maxFps: 60, automaticEnabled: true));

        // 位移 >= 24px 立即刷新
        Assert.IsTrue(pacer.ShouldRefresh(1, 124, 200, 1867, 840, hasValidPreparedOutput: true, maxFps: 60, automaticEnabled: true));
        // 切地图立即刷新
        Assert.IsTrue(pacer.ShouldRefresh(2, 124, 200, 1867, 840, hasValidPreparedOutput: true, maxFps: 60, automaticEnabled: true));
        // 视口尺寸变化立即刷新
        Assert.IsTrue(pacer.ShouldRefresh(2, 124, 200, 1556, 701, hasValidPreparedOutput: true, maxFps: 60, automaticEnabled: true));
        // 无有效缓存立即刷新
        Assert.IsTrue(pacer.ShouldRefresh(2, 124, 200, 1556, 701, hasValidPreparedOutput: false, maxFps: 60, automaticEnabled: true));
        // 关闭自动稳帧或 30 FPS 上限时绝不跳过
        Assert.IsTrue(pacer.ShouldRefresh(2, 124, 200, 1556, 701, hasValidPreparedOutput: true, maxFps: 60, automaticEnabled: false));
        Assert.IsTrue(pacer.ShouldRefresh(2, 124, 200, 1556, 701, hasValidPreparedOutput: true, maxFps: 30, automaticEnabled: true));

        pacer.Reset();
        Assert.IsTrue(pacer.ShouldRefresh(2, 124, 200, 1556, 701, hasValidPreparedOutput: true, maxFps: 60, automaticEnabled: true));
    }

    [TestMethod]
    public void FishingPerspectiveMath_InterpolatesBezierAndReelingSegmentsContinuously()
    {
        // 向下抛竿：首段锚定在 farmerGroundY，末段锚定在 bobberGroundY，中段线性插值，越界钳位
        Assert.AreEqual(600f, PcFishingPerspectiveMath.InterpolateLineGroundY(600f, 990f, 0, 40, isReeling: false), 0.001f);
        Assert.AreEqual(990f, PcFishingPerspectiveMath.InterpolateLineGroundY(600f, 990f, 39, 40, isReeling: false), 0.001f);
        Assert.AreEqual(795f, PcFishingPerspectiveMath.InterpolateLineGroundY(600f, 990f, 19, 39, isReeling: false), 0.001f);
        Assert.AreEqual(600f, PcFishingPerspectiveMath.InterpolateLineGroundY(600f, 990f, -5, 40, isReeling: false), 0.001f);
        Assert.AreEqual(990f, PcFishingPerspectiveMath.InterpolateLineGroundY(600f, 990f, 50, 40, isReeling: false), 0.001f);

        // 向上抛竿（bobberGroundY < farmerGroundY）同样正确
        Assert.AreEqual(600f, PcFishingPerspectiveMath.InterpolateLineGroundY(600f, 300f, 0, 40, isReeling: false), 0.001f);
        Assert.AreEqual(300f, PcFishingPerspectiveMath.InterpolateLineGroundY(600f, 300f, 39, 40, isReeling: false), 0.001f);

        // 收线或单段回退返回中点
        Assert.AreEqual(795f, PcFishingPerspectiveMath.InterpolateLineGroundY(600f, 990f, 0, 40, isReeling: true), 0.001f);
        Assert.AreEqual(795f, PcFishingPerspectiveMath.InterpolateLineGroundY(600f, 990f, 0, 1, isReeling: false), 0.001f);

        // 分段数：零长/短线 <= 16px 返回 1，按 16px 递增，超长封顶 16
        Assert.AreEqual(1, PcFishingPerspectiveMath.ComputeReelingSegmentCount(100, 100, 100, 100));
        Assert.AreEqual(1, PcFishingPerspectiveMath.ComputeReelingSegmentCount(100, 100, 116, 100));
        Assert.AreEqual(2, PcFishingPerspectiveMath.ComputeReelingSegmentCount(100, 100, 117, 100));
        Assert.AreEqual(10, PcFishingPerspectiveMath.ComputeReelingSegmentCount(0, 0, 0, 160));
        Assert.AreEqual(16, PcFishingPerspectiveMath.ComputeReelingSegmentCount(0, 0, 0, 600));

        // 细分段首尾连续、起止严格吻合、GroundY 单调变化
        const int x1 = 120, y1 = 200, x2 = 185, y2 = 430;
        var count = PcFishingPerspectiveMath.ComputeReelingSegmentCount(x1, y1, x2, y2);
        Assert.AreEqual(15, count);
        var prev = PcFishingPerspectiveMath.ComputeReelingSegment(x1, y1, x2, y2, 600f, 900f, 0, count);
        Assert.AreEqual(x1, prev.X1);
        Assert.AreEqual(y1, prev.Y1);
        for (var i = 1; i < count; i++)
        {
            var cur = PcFishingPerspectiveMath.ComputeReelingSegment(x1, y1, x2, y2, 600f, 900f, i, count);
            Assert.AreEqual(prev.X2, cur.X1, $"X gap at segment {i}");
            Assert.AreEqual(prev.Y2, cur.Y1, $"Y gap at segment {i}");
            Assert.IsTrue(cur.GroundY > prev.GroundY, $"GroundY not monotonic at segment {i}");
            prev = cur;
        }
        Assert.AreEqual(x2, prev.X2);
        Assert.AreEqual(y2, prev.Y2);
        Assert.IsTrue(prev.GroundY < 900f && prev.GroundY > 880f);
    }

    private class FakeBaseTexture { }
    private sealed class FakeRenderTarget : FakeBaseTexture { }
    private sealed class FakeTargets { public FakeRenderTarget SurfaceOutput { get; set; } }
    private sealed class FakeScreenState
    {
        public FakeTargets Targets { get; set; }
        public object PreparedLocation { get; set; }
        public (int W, int H) PreparedBounds { get; set; }
    }

    [TestMethod]
    public void WaterReflectionExpressionTree_ConvertsDerivedReturnTypeAndHandlesNulls()
    {
        var stateType = typeof(FakeScreenState);
        var targetsProp = stateType.GetProperty(nameof(FakeScreenState.Targets))!.GetMethod!;
        var surfaceProp = typeof(FakeTargets).GetProperty(nameof(FakeTargets.SurfaceOutput))!.GetMethod!;
        var prepLocProp = stateType.GetProperty(nameof(FakeScreenState.PreparedLocation))!.GetMethod!;
        var prepBoundsProp = stateType.GetProperty(nameof(FakeScreenState.PreparedBounds))!.GetMethod!;

        var stateParam = Expression.Parameter(stateType, "state");
        var targetsVar = Expression.Variable(targetsProp.ReturnType, "targets");
        var tupleCtor = typeof(ValueTuple<FakeBaseTexture, object, (int, int)>).GetConstructors().Single();
        var emptyResult = Expression.New(tupleCtor,
            Expression.Constant(null, typeof(FakeBaseTexture)),
            Expression.Constant(null, typeof(object)),
            Expression.Default(typeof((int, int))));
        var surface = Expression.Condition(
            Expression.NotEqual(targetsVar, Expression.Constant(null, targetsProp.ReturnType)),
            Expression.Convert(Expression.Call(targetsVar, surfaceProp), typeof(FakeBaseTexture)),
            Expression.Constant(null, typeof(FakeBaseTexture)));
        var populated = Expression.Block(
            [targetsVar],
            Expression.Assign(targetsVar, Expression.Call(stateParam, targetsProp)),
            Expression.New(tupleCtor, surface, Expression.Call(stateParam, prepLocProp), Expression.Call(stateParam, prepBoundsProp)));
        var body = Expression.Condition(
            Expression.NotEqual(stateParam, Expression.Constant(null, stateType)),
            populated,
            emptyResult);

        var getter = Expression.Lambda<Func<FakeScreenState, (FakeBaseTexture, object, (int, int))>>(body, stateParam).Compile();

        var nullState = getter(null);
        Assert.IsNull(nullState.Item1);
        Assert.IsNull(nullState.Item2);

        var nullTargets = getter(new FakeScreenState { Targets = null, PreparedLocation = "Farm", PreparedBounds = (10, 20) });
        Assert.IsNull(nullTargets.Item1);
        Assert.AreEqual("Farm", nullTargets.Item2);

        var rt = new FakeRenderTarget();
        var full = getter(new FakeScreenState { Targets = new FakeTargets { SurfaceOutput = rt }, PreparedLocation = "Town", PreparedBounds = (64, 32) });
        Assert.AreSame(rt, full.Item1);
        Assert.AreEqual("Town", full.Item2);
        Assert.AreEqual((64, 32), full.Item3);
    }

    [TestMethod]
    public void EngineProfileStats_TracksAvgMaxCallsAndAllocationsPerFrame()
    {
        var stats = new PcEngineProfileStats();
        Assert.IsFalse(stats.HasAnySamples);
        Assert.AreEqual(string.Empty, stats.FormatSummary(1_000_000));

        // 第 1 帧：world=10ms(40KiB), batch=6ms(16KiB, 2次), flush=4ms(8KiB, 3次, 300 quads), rt=1ms(2次), upd=20KiB
        stats.RecordUpdateAlloc(20 * 1024);
        stats.RecordWorld(10_000, 40 * 1024);
        stats.RecordBatch(2_000, 6 * 1024);
        stats.RecordBatch(4_000, 10 * 1024);
        stats.RecordFlush(1_000, 2 * 1024, 100);
        stats.RecordFlush(3_000, 6 * 1024, 200);
        stats.RecordRtSwitch(400);
        stats.RecordRtSwitch(600);
        stats.EndFrame();

        // 第 2 帧：world=20ms(60KiB), hud=2ms, batch=8ms(24KiB, 2次), flush=6ms(12KiB, 1次, 500 quads), rt=3ms(4次), upd=40KiB
        stats.RecordUpdateAlloc(40 * 1024);
        stats.RecordWorld(20_000, 60 * 1024);
        stats.RecordTime(PcEngineBucket.Hud, 2_000);
        stats.RecordTime(PcEngineBucket.DrawUser, 4_000);
        stats.RecordTimeRange(PcEngineBucket.ApplyState, 1_000, 3_000);
        stats.RecordTime(PcEngineBucket.PerspDepth, 6_000);
        stats.RecordTime(PcEngineBucket.SpriteLight, 2_000);
        stats.RecordTime(PcEngineBucket.OnDrawBatch, 10_000);
        stats.RecordBatch(8_000, 24 * 1024);
        stats.RecordFlush(6_000, 12 * 1024, 500);
        stats.RecordRtSwitch(3_000);
        stats.EndFrame();

        Assert.IsTrue(stats.HasAnySamples);
        Assert.AreEqual(2, stats.Frames);
        var summary = stats.FormatSummary(1_000_000);
        // 无光影时不应出现 persp=
        Assert.IsFalse(summary.Contains("persp=", StringComparison.Ordinal), summary);
        Assert.IsTrue(summary.Contains("avgMs(world=15.0 hud=1.0 batch=7.0 flush=5.0 rt=2.0 drawU=2.0 appSt=1.0 pDepth=3.0 sLight=1.0 onBch=5.0)", StringComparison.Ordinal), summary);
        Assert.IsTrue(summary.Contains("maxMs(world=20.0 hud=2.0 batch=8.0 flush=6.0 rt=3.0 drawU=4.0 appSt=2.0 pDepth=6.0 sLight=2.0 onBch=10.0)", StringComparison.Ordinal), summary);
        Assert.IsTrue(summary.Contains("calls/f(batch=2 flush=2 quads=400 rt=2)", StringComparison.Ordinal), summary);
        Assert.IsTrue(summary.Contains("allocKiB/f(upd=30.0 world=50.0 batch=20.0 flush=10.0)", StringComparison.Ordinal), summary);

        stats.Reset();
        Assert.IsFalse(stats.HasAnySamples);
        Assert.AreEqual(0, stats.Frames);
        Assert.AreEqual(string.Empty, stats.FormatSummary(1_000_000));
    }

    [TestMethod]
    public void GlesRingBufferMath_AllocatesOrphansAndBuildsQuadIndicesCorrectly()
    {
        var cursor = 0;
        var s1 = PcGlesRingBufferMath.AllocateSlice(ref cursor, 100, 40);
        Assert.AreEqual(0, s1.BaseVertex);
        Assert.IsFalse(s1.ShouldOrphan);
        Assert.AreEqual(40, cursor);

        var s2 = PcGlesRingBufferMath.AllocateSlice(ref cursor, 100, 60);
        Assert.AreEqual(40, s2.BaseVertex);
        Assert.IsFalse(s2.ShouldOrphan);
        Assert.AreEqual(100, cursor);

        // 溢出回绕时必须重置到 0 并要求 orphan
        var s3 = PcGlesRingBufferMath.AllocateSlice(ref cursor, 100, 16);
        Assert.AreEqual(0, s3.BaseVertex);
        Assert.IsTrue(s3.ShouldOrphan);
        Assert.AreEqual(16, cursor);

        // 负数游标（异常状态恢复）同样触发 orphan
        cursor = -4;
        var s4 = PcGlesRingBufferMath.AllocateSlice(ref cursor, 100, 8);
        Assert.AreEqual(0, s4.BaseVertex);
        Assert.IsTrue(s4.ShouldOrphan);
        Assert.AreEqual(8, cursor);

        // 验证与 MonoGame SpriteBatcher.EnsureArrayCapacity 一致的三角形绕序：0,1,2,1,3,2
        var indices = PcGlesRingBufferMath.BuildStaticQuadIndices(3);
        CollectionAssert.AreEqual(
            new short[]
            {
                0, 1, 2, 1, 3, 2,
                4, 5, 6, 5, 7, 6,
                8, 9, 10, 9, 11, 10
            },
            indices);

        // 验证上限钳制与默认长度
        var clamped = PcGlesRingBufferMath.BuildStaticQuadIndices(0);
        Assert.AreEqual(6, clamped.Length);
        var full = PcGlesRingBufferMath.BuildStaticQuadIndices(PcGlesRingBufferMath.DefaultMaxStaticQuads + 500);
        Assert.AreEqual(PcGlesRingBufferMath.DefaultMaxStaticQuads * 6, full.Length);
    }

    [TestMethod]
    public void GlesRingBufferMath_PersistentRingSegmentsNeverCrossAndSignalFencesCorrectly()
    {
        var cursor = 0;
        const int segVerts = 100;
        const int segCount = 4;

        // 段 0 内连续分配不触发切段
        var s0 = PcGlesRingBufferMath.AllocatePersistentSlice(ref cursor, segVerts, segCount, 40);
        Assert.AreEqual(new PersistentSlice(0, -1, -1), s0);
        Assert.AreEqual(40, cursor);

        var s1 = PcGlesRingBufferMath.AllocatePersistentSlice(ref cursor, segVerts, segCount, 50);
        Assert.AreEqual(new PersistentSlice(40, -1, -1), s1);
        Assert.AreEqual(90, cursor);

        // 剩余 10 不够放 20 -> 切换 0 -> 1，不跨段
        var s2 = PcGlesRingBufferMath.AllocatePersistentSlice(ref cursor, segVerts, segCount, 20);
        Assert.AreEqual(new PersistentSlice(100, CompletedSegment: 0, WaitSegment: 1), s2);
        Assert.AreEqual(120, cursor);

        // 依次跨过 1 -> 2 -> 3 -> 0
        var s3 = PcGlesRingBufferMath.AllocatePersistentSlice(ref cursor, segVerts, segCount, 90);
        Assert.AreEqual(new PersistentSlice(200, CompletedSegment: 1, WaitSegment: 2), s3);
        var s4 = PcGlesRingBufferMath.AllocatePersistentSlice(ref cursor, segVerts, segCount, 90);
        Assert.AreEqual(new PersistentSlice(300, CompletedSegment: 2, WaitSegment: 3), s4);
        var s5 = PcGlesRingBufferMath.AllocatePersistentSlice(ref cursor, segVerts, segCount, 90);
        Assert.AreEqual(new PersistentSlice(0, CompletedSegment: 3, WaitSegment: 0), s5);
        Assert.AreEqual(90, cursor);

        // 负数游标重置到段 0 并等待段 0 fence
        cursor = -5;
        var sNeg = PcGlesRingBufferMath.AllocatePersistentSlice(ref cursor, segVerts, segCount, 12);
        Assert.AreEqual(new PersistentSlice(0, CompletedSegment: -1, WaitSegment: 0), sNeg);
        Assert.AreEqual(12, cursor);

        // 越界参数抛异常
        Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            PcGlesRingBufferMath.AllocatePersistentSlice(ref cursor, 0, 4, 4));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            PcGlesRingBufferMath.AllocatePersistentSlice(ref cursor, 100, 1, 4));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            PcGlesRingBufferMath.AllocatePersistentSlice(ref cursor, 100, 4, 101));
    }
}
