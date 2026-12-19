#nullable enable
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class PcToolbarTouchPolicyTests
{
    [TestMethod]
    public void FirstTapSwitchesToUseModeSecondTapShowsDescriptionThirdCloses()
    {
        var policy = new PcToolbarTouchPolicy();

        // 空闲帧：当前选中槽位 0
        Assert.AreEqual(PcToolbarTapAction.None, policy.Process(false, -1, 0, true));

        // 第一次点击槽位 2（游戏在同帧已把 CurrentToolIndex 改为 2）：应进入使用态
        Assert.AreEqual(PcToolbarTapAction.None, policy.Process(true, 2, 2, true));
        Assert.AreEqual(PcToolbarTapAction.EnterUseMode, policy.Process(false, 2, 2, true));
        Assert.IsFalse(policy.IsShowingDescription);

        // 空闲帧同步稳定槽位为 2
        Assert.AreEqual(PcToolbarTapAction.None, policy.Process(false, -1, 2, true));

        // 第二次点击当前已选中的槽位 2：进入描述态
        Assert.AreEqual(PcToolbarTapAction.None, policy.Process(true, 2, 2, true));
        Assert.AreEqual(PcToolbarTapAction.EnterDescriptionMode, policy.Process(false, 2, 2, true));
        Assert.IsTrue(policy.IsShowingDescription);

        // 第三次点击同一槽位 2：切回使用态
        Assert.AreEqual(PcToolbarTapAction.None, policy.Process(true, 2, 2, true));
        Assert.AreEqual(PcToolbarTapAction.EnterUseMode, policy.Process(false, 2, 2, true));
        Assert.IsFalse(policy.IsShowingDescription);
    }

    [TestMethod]
    public void ClickingWorldClearsDescriptionMemoryWithoutHijackingClick()
    {
        var policy = new PcToolbarTouchPolicy();

        policy.Process(false, -1, 1, true);
        policy.Process(true, 1, 1, true);
        Assert.AreEqual(PcToolbarTapAction.EnterDescriptionMode, policy.Process(false, 1, 1, true));
        Assert.IsTrue(policy.IsShowingDescription);

        // 点击游戏世界（hitSlot = -1）：不干预点击，仅清空描述记忆
        policy.Process(true, -1, 1, true);
        Assert.AreEqual(PcToolbarTapAction.None, policy.Process(false, -1, 1, true));
        Assert.IsFalse(policy.IsShowingDescription);

        // 再次点击槽位 1 会重新显示描述
        policy.Process(true, 1, 1, true);
        Assert.AreEqual(PcToolbarTapAction.EnterDescriptionMode, policy.Process(false, 1, 1, true));
        Assert.IsTrue(policy.IsShowingDescription);
    }

    [TestMethod]
    public void FastTapSingleFramePressThenNextFrameReleaseUsesPriorStableSlot()
    {
        var policy = new PcToolbarTouchPolicy();

        // 上一帧空闲，当前工具为 0
        policy.Process(false, -1, 0, true);

        // 快速点击槽位 4：本帧补发 Pressed 且 Stardew 已改到 4；下一帧释放
        Assert.AreEqual(PcToolbarTapAction.None, policy.Process(true, 4, 4, true));
        Assert.AreEqual(PcToolbarTapAction.EnterUseMode, policy.Process(false, 4, 4, true));
        Assert.IsFalse(policy.IsShowingDescription);
    }

    [TestMethod]
    public void LeavingHudResetsPolicyState()
    {
        var policy = new PcToolbarTouchPolicy();

        policy.Process(false, -1, 3, true);
        policy.Process(true, 3, 3, true);
        Assert.AreEqual(PcToolbarTapAction.EnterDescriptionMode, policy.Process(false, 3, 3, true));
        Assert.IsTrue(policy.IsShowingDescription);

        // 打开菜单 / 切出 HUD
        Assert.AreEqual(PcToolbarTapAction.None, policy.Process(false, -1, 3, false));
        Assert.IsFalse(policy.IsShowingDescription);
    }

    [TestMethod]
    public void DraggingOffSlotCancelsTapAction()
    {
        var policy = new PcToolbarTouchPolicy();

        policy.Process(false, -1, 0, true);
        policy.Process(true, 2, 2, true);
        Assert.AreEqual(PcToolbarTapAction.None, policy.Process(false, 3, 2, true));
        Assert.IsFalse(policy.IsShowingDescription);
    }
}
