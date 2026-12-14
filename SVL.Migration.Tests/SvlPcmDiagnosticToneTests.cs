using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class SvlPcmDiagnosticToneTests
{
    [TestMethod]
    public void GeneratesExpectedMonoPcmLengthAndBoundedAmplitude()
    {
        var samples = SvlPcmDiagnosticTone.Generate();
        Assert.AreEqual(SvlPcmDiagnosticTone.SampleRate *
            SvlPcmDiagnosticTone.DurationMilliseconds / 1000 * 2, samples.Length);
        var max = 0;
        for (var i = 0; i < samples.Length; i += 2)
        {
            var sample = (short)(samples[i] | (samples[i + 1] << 8));
            max = Math.Max(max, Math.Abs((int)sample));
        }
        Assert.IsTrue(max > 1000, "诊断音必须非静音");
        Assert.IsTrue(max <= short.MaxValue * 0.121, "诊断音幅度必须低于 12.1%");
        Assert.AreEqual(0, samples[0]);
        Assert.AreEqual(0, samples[1]);
    }

    [DataTestMethod]
    [DataRow(0)]
    [DataRow(10)]
    [DataRow(11025)]
    [DataRow(25000)]
    public void RejectsNonAudibleOrAliasingFrequencies(int frequency)
    {
        Assert.ThrowsException<ArgumentOutOfRangeException>(
            () => SvlPcmDiagnosticTone.Generate(frequency));
    }
}
