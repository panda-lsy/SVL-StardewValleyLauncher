using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class PcLaunchFailureTests
{
    [TestMethod]
    public void MissingSteamRuntimeIsNotAStoreLoginFailure()
    {
        var failure = new TypeInitializationException("Steamworks", new DllNotFoundException("steam_api64"));
        StringAssert.Contains(PcLaunchFailure.Describe(failure), "单机");
        Assert.AreEqual("steam_api64_helper", PcLaunchFailure.Describe(new DllNotFoundException("steam_api64_helper")));
        Assert.AreEqual("steam_api64", PcLaunchFailure.Describe(new IOException("steam_api64")));
    }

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

    [TestMethod]
    public void RuntimeDetourAndWrappedBusinessExceptions_UnwrapRootCause()
    {
        var detourError = new TypeLoadException("MonoMod.RuntimeDetour.Detour failed");
        var detourDescription = PcLaunchFailure.Describe(detourError);
        StringAssert.Contains(detourDescription, "Harmony/MonoMod");
        StringAssert.Contains(detourDescription, "没有回退原版");

        var wrapped = new System.Reflection.TargetInvocationException(
            new InvalidOperationException("Mod 入口初始化失败"));
        Assert.AreEqual("Mod 入口初始化失败", PcLaunchFailure.Describe(wrapped));
    }
}
