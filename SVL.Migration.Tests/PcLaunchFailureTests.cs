using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class PcLaunchFailureTests
{
    [TestMethod]
    public void WrappedDetourFailure_ReportsCompatibilityWithoutFallback()
    {
        var failure = new AggregateException(new System.Reflection.TargetInvocationException(
            new TypeInitializationException("HarmonyLib.HarmonySharedState",
                new Exception("This method should've been detoured!"))));
        var description = PcLaunchFailure.Describe(failure);
        StringAssert.Contains(description, "Harmony/MonoMod");
        StringAssert.Contains(description, "没有回退原版");
    }

    [TestMethod]
    public void TimeoutAndOtherFailures_PreserveMeaning()
    {
        StringAssert.Contains(PcLaunchFailure.Describe(new TimeoutException()), "未收到首帧");
        Assert.AreEqual("Steam Base 缺失", PcLaunchFailure.Describe(new IOException("Steam Base 缺失")));
    }
}
