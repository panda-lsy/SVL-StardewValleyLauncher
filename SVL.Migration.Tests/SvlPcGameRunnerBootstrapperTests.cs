#nullable enable
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class SvlPcGameRunnerBootstrapperTests
{
    private sealed class FakeGameRunner
    {
        internal static FakeGameRunner? instance;
    }

    private sealed class InvalidRunner
    {
        internal static readonly InvalidRunner? instance = null;
    }

    [TestCleanup]
    public void Cleanup() => FakeGameRunner.instance = null;

    [TestMethod]
    public void BindsRunnerStaticInstanceBeforeGameInstanceInitialization()
    {
        var runner = new FakeGameRunner();
        SvlPcGameRunnerBootstrapper.Bind(typeof(FakeGameRunner), runner);
        Assert.AreSame(runner, FakeGameRunner.instance);
        SvlPcGameRunnerBootstrapper.Unbind(typeof(FakeGameRunner), runner);
        Assert.IsNull(FakeGameRunner.instance);
    }

    [TestMethod]
    public void RejectsReplacingActiveRunnerAndKeepsOriginal()
    {
        var a = new FakeGameRunner();
        var b = new FakeGameRunner();
        SvlPcGameRunnerBootstrapper.Bind(typeof(FakeGameRunner), a);
        Assert.ThrowsException<InvalidOperationException>(() =>
            SvlPcGameRunnerBootstrapper.Bind(typeof(FakeGameRunner), b));
        Assert.AreSame(a, FakeGameRunner.instance);
        SvlPcGameRunnerBootstrapper.Unbind(typeof(FakeGameRunner), b);
        Assert.AreSame(a, FakeGameRunner.instance);
    }

    [TestMethod]
    public void RejectsWrongTypeAndReadonlyStaticField()
    {
        Assert.ThrowsException<ArgumentException>(() =>
            SvlPcGameRunnerBootstrapper.Bind(typeof(FakeGameRunner), new object()));
        Assert.ThrowsException<InvalidOperationException>(() =>
            SvlPcGameRunnerBootstrapper.Bind(typeof(InvalidRunner), new InvalidRunner()));
    }
}
