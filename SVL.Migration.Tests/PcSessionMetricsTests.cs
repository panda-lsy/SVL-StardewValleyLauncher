using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Android;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class PcSessionMetricsTests
{
    [TestMethod]
    public void PreviewCountsOnlyGameSteamApiFailuresAndKeepsLaterErrorsVisible()
    {
        var run = new PcSessionMetrics();
        Assert.IsFalse(run.HasPreviewSummary);
        run.EnableErrorGroups();
        Assert.IsTrue(run.HasPreviewSummary);
        const string failure = "Error connecting to Steam.\r\nFailed loading type '': DllNotFoundException: steam_api64";
        StringAssert.Contains(run.Observe("game", failure + "\r\n   at Steamworks.SteamAPI.Init()", 4), "单机");
        run.DrawSample(12, 2048, 8, 77);
        var first = run.LastDrawSample!;
        StringAssert.Contains(first, "errorsBeyondSteamInit=0");
        StringAssert.Contains(first, "xnbDetached=8; openDescriptors=77");
        StringAssert.Contains(first, "steamApiMissing=1");
        run.Observe("unknown", failure, 4);
        run.Observe("game", failure + "_helper", 4);
        run.Observe("game", "Other error: DllNotFoundException: steam_api64", 4);
        Assert.IsNull(run.Observe("game", failure, 4));
        Assert.AreEqual(first, run.LastDrawSample);
        var log = run.DrawSample(1, 0);
        StringAssert.Contains(log, "observedErrors=5;");
        Assert.IsFalse(log.Contains("steamApiMissing"));
        StringAssert.Contains(run.LastDrawSample!, "steamApiMissing=2");
        StringAssert.Contains(run.LastDrawSample!, "errorsBeyondSteamInit=4");
        StringAssert.Contains(run.LastDrawSample!, "game/connecting to Steam/DllNotFoundException:3");
        Assert.IsFalse(run.LastDrawSample!.Contains("_helper"));
    }

    [TestMethod]
    public void PreviewGroupsErrorsWithoutForwardingMessagesOrFloodingTheOverlay()
    {
        var run = new PcSessionMetrics();
        run.EnableErrorGroups();
        run.Observe("game", "Error connecting to Steam. DllNotFoundException: secret", 4);
        run.Observe("SMAPI", "warning", 3);
        run.DrawSample(85, 100);
        var first = run.LastDrawSample!;
        var notifications = 0;
        Parallel.For(0, 1616, i =>
        {
            if (run.Observe("SMAPI", "Error in the update loop: MissingMethodException: secret", 4) != null)
                Interlocked.Increment(ref notifications);
        });
        Assert.AreEqual(1, notifications);
        Assert.AreEqual(first, run.LastDrawSample);
        var log = run.DrawSample(85, 200);
        StringAssert.Contains(log, "observedErrors=1617;");
        Assert.IsFalse(log.Contains("errorGroups"));
        var snapshot = run.LastDrawSample!;
        StringAssert.Contains(snapshot, "game/connecting to Steam/DllNotFoundException:1");
        StringAssert.Contains(snapshot, "SMAPI/update loop/MissingMethodException:1616");
        Assert.IsFalse(snapshot.Contains("secret"));
        Assert.IsNotNull(new PcSessionMetrics().Observe("SMAPI", null, 4));
    }

    [TestMethod]
    public void DistinguishesDeferredAssetLoadFailureFromEventHandler()
    {
        var run = new PcSessionMetrics();
        run.EnableErrorGroups();
        const string source = "Generic Mod Config Menu";
        const string stack = "\nTypeLoadException: private details\n   at StardewModdingAPI.Events.AssetRequestedEventArgs";
        run.Observe(source, "Mod crashed when loading asset 'private asset'. SMAPI will use the default asset instead." + stack, 4);
        run.Observe(source, "This mod failed in the Content.AssetRequested event. Technical details:" + stack, 4);
        run.DrawSample(0, 0);
        var sample = run.LastDrawSample!;
        StringAssert.Contains(sample, "GMCM/loading asset/TypeLoadException:1");
        StringAssert.Contains(sample, "GMCM/AssetRequested/TypeLoadException:1");
        Assert.IsFalse(sample.Contains("private"));
    }

    [TestMethod]
    public void PreviewLimitsGroupsAndDoesNotCopyUnknownSourceOrMessage()
    {
        var run = new PcSessionMetrics();
        run.EnableErrorGroups();
        foreach (var source in new[] { "secret name", "Content Patcher", "Generic Mod Config Menu" })
            foreach (var phase in new[] { "Rendering", "GameLaunched", "ButtonPressed", "UpdateTicked", "CursorMoved" })
                run.Observe(source, $"This mod failed in the {phase} event. secret text", 4);
        run.Observe("secret name", "Rendering", 4);
        run.DrawSample(0, 0);
        var sample = run.LastDrawSample!;
        StringAssert.Contains(sample, "observedErrors=16;");
        StringAssert.Contains(sample, "other/Rendering/other:2");
        StringAssert.Contains(sample, "overflow=3");
        Assert.IsFalse(sample.Contains("secret"));
    }

    [TestMethod]
    public void PreviewReadsOnlyCompletedSamplesFromItsOwnRun()
    {
        var run = new PcSessionMetrics();
        run.SetHarmony(new Version(2, 4, 3, 0), true);
        Assert.IsNull(run.LastDrawSample);
        var first = run.DrawSample(1, 100);
        run.Observe("SMAPI", "Loaded 3 mods:", 2);
        run.Observe("private name", "private text", 4);
        Assert.AreEqual(first, run.LastDrawSample);
        var next = run.DrawSample(9, 123);
        Assert.AreEqual(next, run.LastDrawSample);
        StringAssert.Contains(next, "compiled=True; mods=3; packs=-1; observedErrors=1; xnbOpens=9;");
        Assert.IsFalse(next.Contains("private"));
        Assert.IsNull(new PcSessionMetrics().LastDrawSample);
    }

    [TestMethod]
    public void DoesNotInferLoadedCountFromOtherMessages()
    {
        var run = new PcSessionMetrics();
        Assert.IsNull(run.Observe("Content Patcher", "Loaded 42 mods:", 2));
        Assert.IsNull(run.Observe("SMAPI", "Loaded 5 mod translations", 2));
        Assert.IsNull(run.Observe("SMAPI", "Loaded -1 mods:", 2));
        Assert.IsNull(run.Observe("SMAPI", "Loaded 8888888888888888888888 mods", 2));
        StringAssert.Contains(run.DrawSample(3, 123), "mods=-1; packs=-1");
        Assert.AreEqual("SMAPI 已加载 0 个 Mod", run.Observe("SMAPI", "Loaded 0 mods:", 2));
        Assert.AreEqual("SMAPI 已加载 1 个内容包", run.Observe("SMAPI", "Loaded 1 content pack:", 2));
        StringAssert.Contains(run.DrawSample(6, 90), "mods=0; packs=1");
    }

    [TestMethod]
    public void SamplesStayWithinOneRunAndContainOnlyCounters()
    {
        var run = new PcSessionMetrics { ConstructorMs = 875 };
        run.SetHarmony(new Version(2, 4, 3, 0), true);
        run.Observe("SMAPI", "Loaded 3 mods:", 2);
        run.Observe("SMAPI", "Loaded 32 content packs:", 2);
        var first = run.DrawSample(12, 400);
        Parallel.For(0, 1000, i => run.Observe("private name", "private text", 4));
        var next = run.DrawSample(98, 350);
        StringAssert.Contains(next, "runnerMs=875");
        StringAssert.Contains(next, "harmony=2.4.3.0; compiled=True; mods=3; packs=32");
        StringAssert.Contains(next, "observedErrors=1000; xnbOpens=98; managedBytes=350; sampledPeakBytes=400");
        Assert.IsFalse(next.Contains("private"));
        Assert.AreEqual(first.Split(';')[0], next.Split(';')[0]);
        var clean = new PcSessionMetrics().DrawSample(0, 1);
        Assert.AreNotEqual(first.Split(';')[0], clean.Split(';')[0]);
        StringAssert.Contains(clean, "harmony=not-observed; mods=-1; packs=-1; observedErrors=0");
    }
}
