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
        Assert.IsFalse(zoom.Capture(15, 50));
        Assert.IsTrue(zoom.Flush());
        Assert.IsFalse(zoom.Flush());
        Assert.IsFalse(zoom.Capture(70, 50));
    }

    [TestMethod]
    public void PinchSuppressesMouseAndQueuesWholeStepsOnce()
    {
        var zoom = new PcPinchZoom();
        zoom.Poll(true);
        zoom.Defer(100, 400, 1000);
        Assert.IsTrue(zoom.Capture(100, 50));
        Assert.IsFalse(zoom.Flush());
        zoom.Move(103);
        Assert.AreEqual(0, zoom.Poll(true));
        zoom.Move(111);
        Assert.AreEqual(2, zoom.Poll(true));
        Assert.AreEqual(0, zoom.Poll(true));
        zoom.Move(98);
        zoom.End();
        Assert.AreEqual(-2, zoom.Poll(true));
        Assert.AreEqual(1.1f, PcPinchZoom.Apply(1, 2));
        Assert.AreEqual(.75f, PcPinchZoom.Apply(1, -25));
        Assert.AreEqual(2f, PcPinchZoom.Apply(1, 25));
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
}
