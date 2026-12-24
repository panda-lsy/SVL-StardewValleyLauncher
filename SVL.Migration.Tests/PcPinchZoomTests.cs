using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class PcPinchZoomTests
{
    [TestMethod]
    public void SingleTapIsDeliveredOnceAndCannotTurnIntoALatePinch()
    {
        var zoom = new PcPinchZoom();
        Assert.IsFalse(zoom.Defer(100, 500, 1000));
        zoom.Poll(true);
        Assert.IsFalse(zoom.Defer(100, 50, 1000));
        Assert.IsFalse(zoom.Defer(100, 970, 1000));
        Assert.IsTrue(zoom.Defer(100, 500, 1000));
        Assert.IsFalse(zoom.Capture(double.NaN, 50));
        Assert.IsTrue(zoom.Flush());
        Assert.IsFalse(zoom.Flush());
        Assert.IsFalse(zoom.Capture(70, 50));
    }

    [TestMethod]
    public void PinchPreviewsWithoutResizingAndCommitsOnlyOnce()
    {
        var zoom = new PcPinchZoom();
        zoom.Poll(true);
        zoom.Defer(100, 400, 1000);
        Assert.IsTrue(zoom.Capture(100, 50));
        Assert.IsFalse(zoom.Flush());
        zoom.Move(103);
        Assert.AreEqual(0, zoom.Poll(true));
        zoom.Move(111);
        Assert.AreEqual(1.1f, zoom.PreviewZoom);
        Assert.AreEqual(0, zoom.Poll(true));
        zoom.End();
        Assert.AreEqual(2, zoom.Poll(true));
        Assert.AreEqual(0, zoom.Poll(true));
        Assert.AreEqual(1.1f, PcPinchZoom.Apply(1, 2));
        Assert.AreEqual(.75f, PcPinchZoom.Apply(1, -25));
        Assert.AreEqual(2f, PcPinchZoom.Apply(1, 25));
    }

    [TestMethod]
    public void CloseFingersConsumeTapAndUseFirstMeasurableSpanAsBaseline()
    {
        var zoom = new PcPinchZoom();
        zoom.Poll(true);
        zoom.Defer(100, 400, 1000);
        Assert.IsTrue(zoom.Capture(15, 50));
        Assert.IsFalse(zoom.Flush());
        zoom.Move(32);
        zoom.Move(100);
        Assert.AreEqual(1f, zoom.PreviewZoom);
        zoom.Move(91);
        zoom.End();
        Assert.AreEqual(-1, zoom.Poll(true));
    }

    [TestMethod]
    public void PinchAtLimitCanReverseAndCancelWithoutIntermediateSteps()
    {
        var zoom = new PcPinchZoom();
        zoom.Poll(true, 1.95f);
        zoom.Defer(100, 400, 1000);
        zoom.Capture(100, 50);
        zoom.Move(200);
        Assert.AreEqual(2f, zoom.PreviewZoom);
        Assert.AreEqual(0, zoom.Poll(true, 1.95f));
        zoom.Move(185);
        Assert.AreEqual(1.95f, zoom.PreviewZoom);
        zoom.Move(150);
        zoom.End(cancel: true);
        Assert.AreEqual(0, zoom.Poll(true));
    }

    [TestMethod]
    public void ReopeningGameCannotReviveAbandonedTapOrPinch()
    {
        var zoom = new PcPinchZoom();
        zoom.Poll(true);
        zoom.Defer(100, 400, 1000);
        zoom.Poll(false);
        zoom.Poll(true);
        Assert.IsFalse(zoom.Flush());
        zoom.Defer(100, 400, 1000);
        zoom.Capture(100, 50);
        zoom.Move(150);
        zoom.Poll(false);
        zoom.Poll(true);
        zoom.End();
        Assert.AreEqual(0, zoom.Poll(true));
    }

    [TestMethod]
    public void MenuOrFocusChangeDropsBufferedZoomAndTap()
    {
        var zoom = new PcPinchZoom();
        zoom.Poll(true);
        zoom.Defer(100, 400, 1000);
        zoom.Poll(false);
        Assert.IsFalse(zoom.Flush());
        foreach (var cancel in new[] { false, true })
        {
            zoom.Poll(true);
            zoom.Defer(100, 400, 1000);
            zoom.Capture(100, 50);
            zoom.Move(155);
            zoom.End(cancel);
            Assert.AreEqual(0, zoom.Poll(cancel));
            Assert.AreEqual(0, zoom.Poll(true));
        }
    }

    [TestMethod]
    public void PinchZoomSupportsLowerMinZoomOnScaledBackBuffer()
    {
        var zoom = new PcPinchZoom();
        // 50% 分辨率下允许最小缩放到 0.40
        zoom.Poll(true, currentZoom: 0.75f, minZoom: 0.40f);
        zoom.Defer(100, 400, 1000);
        Assert.IsTrue(zoom.Capture(200, 50));
        zoom.Move(80);
        Assert.AreEqual(0.40f, zoom.PreviewZoom, 0.001f);
        zoom.End();
        var steps = zoom.Poll(true, currentZoom: 0.75f, minZoom: 0.40f);
        Assert.AreEqual(-7, steps);
        Assert.AreEqual(0.40f, PcPinchZoom.Apply(0.75f, steps, 0.40f), 0.001f);
        Assert.AreEqual(0.40f, PcPinchZoom.Apply(0.75f, -30, 0.40f), 0.001f);

        // 默认参数仍维持原版 0.75 下限兼容
        Assert.AreEqual(0.75f, PcPinchZoom.Apply(0.75f, -10), 0.001f);
    }
}
