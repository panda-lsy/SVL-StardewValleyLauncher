using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class SteamDepotChunkLayoutTests
{
    [TestMethod]
    public void ValidatesContiguousChunksRegardlessOfManifestOrder()
    {
        SteamDepotFileSafety.ValidateChunkLayout(10,
        [
            (4L, 6L),
            (0L, 4L)
        ]);
    }

    [TestMethod]
    public void AllowsEmptyFileOnlyWithNoChunks()
    {
        SteamDepotFileSafety.ValidateChunkLayout(0, []);
        Assert.ThrowsException<InvalidDataException>(() =>
            SteamDepotFileSafety.ValidateChunkLayout(0, [(0L, 1L)]));
    }

    [DataTestMethod]
    [DataRow(10L, 0L, 5L, 6L, 4L)]
    [DataRow(10L, 0L, 5L, 4L, 6L)]
    [DataRow(10L, 0L, 5L, 5L, 4L)]
    [DataRow(10L, -1L, 6L, 5L, 5L)]
    [DataRow(10L, 0L, 0L, 0L, 10L)]
    [DataRow(10L, 0L, 11L, 11L, 1L)]
    public void RejectsOverlapsHolesAndInvalidLengths(
        long total, long offsetA, long lengthA, long offsetB, long lengthB)
    {
        Assert.ThrowsException<InvalidDataException>(() =>
            SteamDepotFileSafety.ValidateChunkLayout(total,
            [
                (offsetA, lengthA),
                (offsetB, lengthB)
            ]));
    }

    [TestMethod]
    public void RejectsIncompleteFileAndExcessiveChunkSize()
    {
        Assert.ThrowsException<InvalidDataException>(() =>
            SteamDepotFileSafety.ValidateChunkLayout(100, [(0L, 75L)]));
        Assert.ThrowsException<InvalidDataException>(() =>
            SteamDepotFileSafety.ValidateChunkLayout(33L * 1024 * 1024,
                [(0L, 33L * 1024 * 1024)]));
    }
}
