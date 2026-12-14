using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamKit2;
using SVL.Android;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class SteamMobileDepotCatalogTests
{
    private const uint WindowsDepot = 413151;

    [TestMethod]
    public void ParsesOnlyRequestedDepotAndPrefersPublicOnDuplicateManifest()
    {
        var entries = Parse("""
            "413153" { "manifests" { "public" { "gid" "871" } } }
            "413151"
            {
                "manifests"
                {
                    "z_branch" { "gid" "22" }
                    "compatibility" "33"
                    "PUBLIC" { "gid" "18446744073709551615" }
                    "previous_version" { "gid" "18446744073709551615" }
                }
            }
            "branches"
            {
                "public" { "buildid" "1" }
                "z_branch" { "buildid" "2" }
                "compatibility" { "description" "  Legacy   XNA build  " "pwdrequired" "0" }
                "previous_version" { "buildid" "1" }
            }
            """);

        CollectionAssert.AreEqual(new[] { "public", "compatibility", "z_branch" }, entries.Select(x => x.Branch).ToArray());
        CollectionAssert.AreEqual(new[] { ulong.MaxValue, 33UL, 22UL }, entries.Select(x => x.Version.ManifestId).ToArray());
        Assert.AreEqual("最新版（当前分支）", entries[0].Version.DisplayName);
        Assert.AreEqual("compatibility · Legacy XNA build", entries[1].Version.ToString());
    }

    [TestMethod]
    public void OmitsProtectedEncryptedUndeclaredAndMalformedManifests()
    {
        var entries = Parse("""
            "413151"
            {
                "manifests"
                {
                    "public" { "gid" "101" }
                    "visible" { "gid" "102" }
                    "locked" { "gid" "103" }
                    "encrypted" { "gid" "104" }
                    "undeclared" { "gid" "105" }
                    "malformedFlag" { "gid" "106" }
                    "duplicate" { "gid" "107" }
                    "DuPlicate" { "gid" "108" }
                    "bad/name" { "gid" "109" }
                    "zero" { "gid" "0" }
                    "negative" "-100"
                    "overflow" { "gid" "18446744073709551616" }
                    "missingGid" { "size" "1011" }
                }
                "encryptedmanifests" { "ENCRYPTED" { "encrypted_gid" "fixture" } }
            }
            "branches"
            {
                "Visible" { "pwdrequired" "false" }
                "locked" { "pwdrequired" "1" }
                "encrypted" { "buildid" "1" }
                "malformedFlag" { "pwdrequired" "unknown" }
                "duplicate" { "buildid" "1" }
                "bad/name" { "buildid" "1" }
                "zero" { "buildid" "1" }
                "negative" { "buildid" "1" }
                "overflow" { "buildid" "1" }
                "missingGid" { "buildid" "1" }
            }
            """);

        CollectionAssert.AreEqual(new[] { 101UL, 102UL }, entries.Select(x => x.Version.ManifestId).ToArray());
    }

    [TestMethod]
    public void RejectsProtectedPublicAndConflictingBranchDefinitions()
    {
        var entries = Parse("""
            "413151" { "manifests" { "public" "12" "test" "13" "other" "14" } }
            "branches"
            {
                "public" { "pwdrequired" "1" }
                "test" { "pwdrequired" "0" }
                "test" { "pwdrequired" "1" }
                "other" { "pwdrequired" "0" "pwdrequired" "1" }
            }
            """);

        Assert.AreEqual(0, entries.Count);
    }

    [TestMethod]
    public void EmptyWindowsDepotReturnsEmptyList()
    {
        Assert.AreEqual(0, Parse("""
            "413153" { "manifests" { "public" "11" } }
            """).Count);
    }

    private static IReadOnlyList<SteamMobileDepotCatalog.Entry> Parse(string depotsBody)
    {
        var appInfo = KeyValue.LoadFromString("\"appinfo\" { \"depots\" { " + depotsBody + " } }");
        Assert.IsNotNull(appInfo);
        return SteamMobileDepotCatalog.Parse(appInfo, WindowsDepot);
    }
}
