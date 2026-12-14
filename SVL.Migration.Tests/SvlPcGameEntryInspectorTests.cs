using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class SvlPcGameEntryInspectorTests
{
    [TestMethod]
    public void MissingPcGameDll_IsRejected()
    {
        var path = Path.Combine(Path.GetTempPath(), "svl-entry-missing-" + Guid.NewGuid().ToString("N"));
        var report = SvlPcGameEntryInspector.Inspect(path);
        Assert.IsFalse(report.HasAndroidHostEntryCandidate);
        Assert.IsFalse(report.HasProgramMain);
        Assert.IsTrue(report.Problems.Count > 0);
    }

    [TestMethod]
    public void ManagedNonGameLibrary_IsNotAcceptedAsGame()
    {
        var dir = Path.Combine(Path.GetTempPath(), "svl-entry-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.Copy(typeof(SvlPcGameEntryInspector).Assembly.Location,
                Path.Combine(dir, "Stardew Valley.dll"));
            var report = SvlPcGameEntryInspector.Inspect(dir);
            Assert.IsFalse(report.HasAndroidHostEntryCandidate);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public void OptionalOwnedPcGame_ReportsActualProgramMainAndGameType()
    {
        var dir = Environment.GetEnvironmentVariable("SVL_REAL_GAME_DIRECTORY");
        if (string.IsNullOrWhiteSpace(dir)) return;
        var report = SvlPcGameEntryInspector.Inspect(dir);
        Console.WriteLine($"Main={report.HasProgramMain} / AndroidCandidate={report.HasAndroidHostEntryCandidate}");
        Console.WriteLine("Types=" + string.Join(", ", report.DetectedGameTypes));
        Console.WriteLine("Candidate=" + report.GameTypeName + " / Base=" + report.GameTypeBaseName);
        Console.WriteLine("Problems=" + string.Join("; ", report.Problems));
        Assert.IsTrue(report.HasProgramMain);
        Assert.IsTrue(report.DetectedGameTypes.Count > 0);
    }
}
