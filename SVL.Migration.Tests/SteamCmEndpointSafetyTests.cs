using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class SteamCmEndpointSafetyTests
{
    [DataTestMethod]
    [DataRow("cmp1-hkg1.steamserver.net:27025", 27025)]
    [DataRow("cmp1-hkg1.steamserver.net:443", 443)]
    [DataRow("cmp1-hkg1.steamserver.net", 443)]
    public void PreservesOfficialEndpointPort(string endpoint, int expectedPort)
    {
        Assert.IsTrue(SteamCmEndpointSafety.TryGetWebSocketUri(endpoint, out var uri));
        Assert.AreEqual("wss", uri.Scheme);
        Assert.AreEqual(expectedPort, uri.Port);
        Assert.AreEqual("/cmsocket/", uri.AbsolutePath);
    }

    [DataTestMethod]
    [DataRow("example.com:443")]
    [DataRow("steamserver.net:443")]
    [DataRow("cmp1.steamserver.net.evil.example:443")]
    [DataRow("evil.example@cmp1.steamserver.net:443")]
    [DataRow("cmp1.steamserver.net:443/other")]
    [DataRow("cmp1.steamserver.net:443?x=1")]
    [DataRow("cmp1.steamserver.net:0")]
    [DataRow("cmp1.steamserver.net:65536")]
    [DataRow("")]
    public void RejectsNonOfficialOrMalformedEndpoints(string endpoint)
    {
        Assert.IsFalse(SteamCmEndpointSafety.TryGetWebSocketUri(endpoint, out _));
    }

    [TestMethod]
    public void PrioritizesVerified443AndKeepsOtherPortsAndFallback()
    {
        var candidates = SteamCmEndpointSafety.SelectCandidates(
            ["a.steamserver.net:27025", "b.steamserver.net:443", "B.steamserver.net:443",
             "evil.example:443", "c.steamserver.net:27024"],
            "fallback.steamserver.net:443");

        CollectionAssert.AreEqual(new[] { 443, 443, 27025, 27024 },
            candidates.Select(uri => uri.Port).ToArray());
        Assert.AreEqual("b.steamserver.net", candidates[0].Host);
        Assert.AreEqual("fallback.steamserver.net", candidates[1].Host);
        Assert.AreEqual(4, candidates.Select(uri => uri.AbsoluteUri).Distinct().Count());
    }

    [TestMethod]
    public void UsesFallbackIfDirectoryIsUnavailable()
    {
        var candidates = SteamCmEndpointSafety.SelectCandidates([], "fallback.steamserver.net:443");
        Assert.AreEqual(1, candidates.Count);
        Assert.AreEqual(443, candidates[0].Port);
        Assert.AreEqual(0, SteamCmEndpointSafety.SelectCandidates([], "evil.example:443").Count);
    }
}
