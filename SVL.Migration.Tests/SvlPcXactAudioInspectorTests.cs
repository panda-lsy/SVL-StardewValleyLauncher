using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class SvlPcXactAudioInspectorTests
{
    private string _dir = null!;
    private string _xact = null!;

    [TestInitialize]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), "svl-xact-" + Guid.NewGuid().ToString("N"));
        _xact = Path.Combine(_dir, "Content", "XACT");
        Directory.CreateDirectory(_xact);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private void Write(string name, string signature)
    {
        File.WriteAllBytes(Path.Combine(_xact, name),
            System.Text.Encoding.ASCII.GetBytes(signature + "test sample"));
    }

    [TestMethod]
    public void MissingXactSettingsAndBanks_AreReported()
    {
        var manifest = SvlPcXactAudioInspector.Inspect(_dir);
        Assert.IsFalse(manifest.CanInitialize);
        Assert.IsTrue(manifest.Problems.Count >= 3);
    }

    [TestMethod]
    public void ValidXactHeaders_AreAcceptedWithoutDecodingAudio()
    {
        Write("FarmerSounds.xgs", "XGSF");
        Write("Sound Bank.xsb", "SDBK");
        Write("Wave Bank.xwb", "WBND");
        Write("Wave Bank(1.4).xwb", "WBND");
        var manifest = SvlPcXactAudioInspector.Inspect(_dir);
        Assert.IsTrue(manifest.CanInitialize, string.Join("; ", manifest.Problems));
        Assert.AreEqual(2, manifest.WaveBankFiles.Count);
        Assert.IsTrue(manifest.TotalWaveBankBytes > 8);
    }

    [TestMethod]
    public void InvalidMagic_PreventsAudioInitialization()
    {
        Write("FarmerSounds.xgs", "BAD!");
        Write("Sound Bank.xsb", "SDBK");
        Write("Wave Bank.xwb", "WBND");
        var manifest = SvlPcXactAudioInspector.Inspect(_dir);
        Assert.IsFalse(manifest.CanInitialize);
        StringAssert.Contains(string.Join("; ", manifest.Problems), "FarmerSounds.xgs");
    }

    [TestMethod]
    public void OptionalOwnedPcGame_HasXactBanksWithoutLoadingThemIntoMemory()
    {
        var dir = Environment.GetEnvironmentVariable("SVL_REAL_GAME_DIRECTORY");
        if (string.IsNullOrWhiteSpace(dir)) return;
        var manifest = SvlPcXactAudioInspector.Inspect(dir);
        Console.WriteLine($"XACT banks: {manifest.WaveBankFiles.Count}; bytes: {manifest.TotalWaveBankBytes}");
        Assert.IsTrue(manifest.CanInitialize, string.Join("; ", manifest.Problems));
        Assert.IsTrue(manifest.RequiresStreaming);
        Assert.IsTrue(manifest.TotalWaveBankBytes > 100_000_000);
    }
}
