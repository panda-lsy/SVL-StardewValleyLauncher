#nullable enable
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class PcMenuScrollPolicyTests
{
    [TestMethod]
    public void ShortDragDoesNotBecomeAClickWhenMoveWasSkippedOrDelayed()
    {
        var policy = new PcMenuScrollPolicy();
        policy.Begin(550, 340, 0, OptionsMenu());
        CollectionAssert.AreEqual(new[] { PcTouchMouseAction.ScrollWheel(120) }, policy.End(550, 369, 50));
        policy.Begin(550, 340, 200, OptionsMenu());
        Assert.AreEqual(0, policy.Move(551, 326, 352).Length);
        Assert.AreEqual(0, policy.Tick(408).Length);
        CollectionAssert.AreEqual(new[] { PcTouchMouseAction.ScrollWheel(-120) }, policy.Move(554, 303, 442));
        Assert.AreEqual(0, policy.End(554, 303, 490).Length);
        policy.Begin(510, 400, 500, OptionsMenu());
        Assert.AreEqual(0, policy.End(510, 330, 510, canceled: true).Length);
    }

    [TestMethod]
    public void MobileIconUsesLandscapeSpaceAndReservesRoomForActions()
    {
        Assert.AreEqual(32d, global::SVL.Avalonia.Views.LaunchPageView.MobileIconSize(220));
        Assert.IsTrue(global::SVL.Avalonia.Views.LaunchPageView.MobileIconSize(285) >= 64);
        Assert.AreEqual(108d, global::SVL.Avalonia.Views.LaunchPageView.MobileIconSize(700));
    }

    [TestMethod]
    public void ConfigPagesWithoutTracksScrollButFishingAndInventoryStayDirect()
    {
        var p = new PcMenuScrollPolicy();
        var body = PcScrollableMenuBounds.ForWheelPage("GenericModConfigMenu.Framework.ModConfigMenu", 1);
        Assert.AreEqual(0, p.Begin(550, 420, 0, body).Length);
        CollectionAssert.AreEqual(new[] { PcTouchMouseAction.ScrollWheel(-120) }, p.Move(550, 340, 25));
        Assert.AreEqual(0, p.End(550, 340, 40).Length);
        Assert.IsFalse(PcScrollableMenuBounds.ForWheelPage("StardewValley.Menus.BobberBar", 1).Active);
        Assert.IsFalse(PcScrollableMenuBounds.ForWheelPage("StardewValley.Menus.InventoryPage", 1).Active);
        var page = PcScrollableMenuBounds.ForWheelPage("GenericModConfigMenu.Framework.SpecificModConfigMenu", 1);
        Assert.AreEqual(0, p.Begin(340, 200, 100, page).Length);
        CollectionAssert.AreEqual(new[] { PcTouchMouseAction.ScrollWheel(120) }, p.End(340, 230, 125));
    }

    private static PcScrollableMenuBounds OptionsMenu(double uiScale = 1d) => new(
        Active: true,
        TrackLeft: 1870, TrackTop: 400, TrackWidth: 24, TrackHeight: 500,
        UpLeft: 1860, UpTop: 350, UpWidth: 44, UpHeight: 44,
        DownLeft: 1860, DownTop: 910, DownWidth: 44, DownHeight: 44,
        UiScale: uiScale);

    [TestMethod]
    public void InactiveMenuPassesThroughImmediately()
    {
        var policy = new PcMenuScrollPolicy();
        CollectionAssert.AreEqual(
            new[] { PcTouchMouseAction.Press(500, 500) },
            policy.Begin(500, 500, 0, PcScrollableMenuBounds.Inactive));
        CollectionAssert.AreEqual(
            new[] { PcTouchMouseAction.Move(520, 560) },
            policy.Move(520, 560, 16));
        CollectionAssert.AreEqual(
            new[] { PcTouchMouseAction.Release(520, 560) },
            policy.End(520, 560, 32));
    }

    [TestMethod]
    public void ScrollbarTrackDragScrollsRelativelyWithoutPressOrBottomJump()
    {
        var policy = new PcMenuScrollPolicy();
        // 即使点在轨道中部偏左加宽区域内，也不发送 Press，避免触发绝对定位跳底
        var begin = policy.Begin(1845, 500, 0, OptionsMenu());
        Assert.AreEqual(0, begin.Length);
        Assert.IsTrue(policy.IsScrolling);

        var small = policy.Move(1845, 520, 16);
        Assert.AreEqual(0, small.Length);

        var down1 = policy.Move(1845, 535, 32);
        CollectionAssert.AreEqual(new[] { PcTouchMouseAction.ScrollWheel(-120) }, down1);

        var down2 = policy.Move(1845, 595, 48);
        CollectionAssert.AreEqual(new[] { PcTouchMouseAction.ScrollWheel(-240) }, down2);

        var up1 = policy.Move(1845, 550, 64);
        CollectionAssert.AreEqual(new[] { PcTouchMouseAction.ScrollWheel(120) }, up1);

        var end = policy.End(1845, 550, 80);
        Assert.AreEqual(0, end.Length);
    }

    [TestMethod]
    public void MenuBodyVerticalSwipeScrollsNaturallyWithoutPress()
    {
        var policy = new PcMenuScrollPolicy();
        Assert.AreEqual(0, policy.Begin(1200, 600, 0, OptionsMenu()).Length);
        Assert.IsTrue(policy.HasPendingHold);

        // 手指上滑（dy < 0）→ 向下翻页（-120）
        var swipeUp = policy.Move(1200, 530, 50);
        CollectionAssert.AreEqual(new[] { PcTouchMouseAction.ScrollWheel(-120) }, swipeUp);
        Assert.IsFalse(policy.HasPendingHold);
        Assert.IsTrue(policy.IsScrolling);

        // 手指下滑（dy > 0）→ 向上翻页（+120）
        var swipeDown = policy.Move(1200, 600, 80);
        CollectionAssert.AreEqual(new[] { PcTouchMouseAction.ScrollWheel(120) }, swipeDown);

        Assert.AreEqual(0, policy.End(1200, 600, 100).Length);
    }

    [TestMethod]
    public void MenuBodyHorizontalDragFlushesPressForSliders()
    {
        var policy = new PcMenuScrollPolicy();
        Assert.AreEqual(0, policy.Begin(1300, 500, 0, OptionsMenu()).Length);

        var drag = policy.Move(1330, 504, 40);
        CollectionAssert.AreEqual(
            new[] { PcTouchMouseAction.Press(1300, 500), PcTouchMouseAction.Move(1330, 504) },
            drag);

        CollectionAssert.AreEqual(
            new[] { PcTouchMouseAction.Release(1380, 504) },
            policy.End(1380, 504, 80));
    }

    [TestMethod]
    public void MenuBodyShortTapEmitsAtomicTap()
    {
        var policy = new PcMenuScrollPolicy();
        Assert.AreEqual(0, policy.Begin(1100, 480, 0, OptionsMenu()).Length);
        Assert.AreEqual(0, policy.Move(1104, 483, 40).Length);
        CollectionAssert.AreEqual(
            new[] { PcTouchMouseAction.Tap(1100, 480) },
            policy.End(1104, 483, 80));
    }

    [TestMethod]
    public void MenuBodyLongHoldFlushesPress()
    {
        var policy = new PcMenuScrollPolicy();
        Assert.AreEqual(0, policy.Begin(1100, 480, 100, OptionsMenu()).Length);
        Assert.AreEqual(0, policy.Tick(220).Length);
        CollectionAssert.AreEqual(
            new[] { PcTouchMouseAction.Press(1100, 480) },
            policy.Tick(280));
        CollectionAssert.AreEqual(
            new[] { PcTouchMouseAction.Release(1100, 480) },
            policy.End(1100, 480, 320));
    }

    [TestMethod]
    public void ScrollArrowsPassThroughAsClicks()
    {
        var policy = new PcMenuScrollPolicy();
        CollectionAssert.AreEqual(
            new[] { PcTouchMouseAction.Press(1880, 370) },
            policy.Begin(1880, 370, 0, OptionsMenu()));
        CollectionAssert.AreEqual(
            new[] { PcTouchMouseAction.Release(1880, 370) },
            policy.End(1880, 370, 50));

        CollectionAssert.AreEqual(
            new[] { PcTouchMouseAction.Press(1880, 930) },
            policy.Begin(1880, 930, 100, OptionsMenu()));
        CollectionAssert.AreEqual(
            new[] { PcTouchMouseAction.Release(1880, 930) },
            policy.End(1880, 930, 150));
    }
}
