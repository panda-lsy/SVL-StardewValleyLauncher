using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class AndroidSmapiDependencyCandidateAuditTests
{
    [TestMethod]
    public void Inspect_RequiresExactPinAndRejectsUnexpectedFiles()
    {
        var root = Directory.CreateTempSubdirectory("svl-candidate-");
        try
        {
            var bytes = AndroidSmapiBundleTests.CreateAssembly(false, "0Harmony", "MonoMod.Utils");
            var path = Path.Combine(root.FullName, "0Harmony.dll");
            File.WriteAllBytes(path, bytes);
            var identity = AndroidSmapiAssemblyReference.FromAssemblyName(System.Reflection.AssemblyName.GetAssemblyName(path));
            var pin = new AndroidSmapiDependencyCandidatePin("0Harmony.dll", identity, Convert.ToHexString(SHA256.HashData(bytes)));
            var result = AndroidSmapiDependencyCandidateAudit.Inspect(root.FullName, [pin]);
            Assert.IsTrue(result.Assemblies.Single().Identity.MatchesIdentity(identity));
            CollectionAssert.Contains(result.ExternalAssemblyNames.ToArray(), "MonoMod.Utils");
            Assert.ThrowsException<InvalidDataException>(() => AndroidSmapiDependencyCandidateAudit.Inspect(root.FullName,
                [pin with { Identity = identity with { Version = new Version(99, 0) } }]));
            Assert.ThrowsException<InvalidDataException>(() => AndroidSmapiDependencyCandidateAudit.Inspect(root.FullName,
                [pin with { Sha256 = new string('0', 64) }]));
            Assert.ThrowsException<InvalidDataException>(() => AndroidSmapiDependencyCandidateAudit.Inspect(root.FullName, [pin, pin]));
            File.WriteAllText(Path.Combine(root.FullName, "extra.dll"), "unexpected");
            Assert.ThrowsException<InvalidDataException>(() => AndroidSmapiDependencyCandidateAudit.Inspect(root.FullName, [pin]));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void OptionalPinnedUpstreamCandidates_AuditWithoutLoading()
    {
        var root = Environment.GetEnvironmentVariable("SVL_A7_SOURCE_AUDIT");
        if (string.IsNullOrEmpty(root)) { Assert.Inconclusive("Set SVL_A7_SOURCE_AUDIT to the offline upstream candidate directory."); return; }
        // Research only: NRTnarathip/SMAPILoader commit 092c6864.
        // These identities intentionally do not match SMAPI 4.3.2.1's two direct references.
        AndroidSmapiDependencyCandidatePin Pin(string name, string version, string hash) =>
            new(name + ".dll", new(name, Version.Parse(version), "", ""), hash);
        var pins = new[]
        {
            Pin("0Harmony", "2.4.2.0", "8006f58a38ba1797de51fe263d4008b719e834e88ae5e2d5ae43f972ec83b69c"),
            Pin("MonoMod.Backports", "1.1.2.0", "ac3f32bfd44aab83abf71abdff6dde548d57b7c0f8a1fe6d8964e348b4eeafb1"),
            Pin("MonoMod.Core", "1.3.1.0", "322761a5959685e9d65e634193a8074c161fe65d36569df50708ba73e0c0896e"),
            Pin("MonoMod.ILHelpers", "1.1.0.0", "fdd0e3538340fd78b8f521e62b8cac1ebb7683ac1f27f6aaedfc1044b14bf4bb"),
            Pin("MonoMod.Iced", "1.21.0.0", "c87ec9ff0f02ead474a3d058b9789846c98d7473cb489d9973497dd4ed9e0fe9"),
            Pin("MonoMod.Utils", "25.0.9.0", "e085299936748e22cb8575c5522780fc22e8253d5e483d270473b0a69538b593")
        };
        var audit = AndroidSmapiDependencyCandidateAudit.Inspect(root, pins);
        Assert.AreEqual(6, audit.Assemblies.Count);
        Assert.IsTrue(audit.ExternalAssemblyNames.Contains("Mono.Cecil"));
        Assert.IsTrue(audit.LocalVersionDifferences.Any(edge => edge.Contains("MonoMod.ILHelpers") && edge.Contains("MonoMod.Backports")));
        var v = new Version(4, 3, 2, 1);
        var smapi = new AndroidSmapiAssemblyInventory("StardewModdingAPI.dll", "StardewModdingAPI", v,
            [new("0Harmony", new Version(2, 3, 3, 0), "", ""),
             new("MonoMod.Utils", new Version(25, 0, 6, 0), "", "")], []);
        var rootAudit = AndroidSmapiHostDependencyAudit.Summarize([smapi], []);
        var plan = AndroidSmapiHostResolutionPlan.Create(rootAudit, [], [], audit).ToDictionary(item => item.Name);
        Assert.IsFalse(plan["0Harmony"].ExactIdentityObserved);
        Assert.IsFalse(plan["MonoMod.Utils"].ExactIdentityObserved);
    }

    [TestMethod]
    public void OptionalOfficialNugetCandidates_ExactRootsButVersionEdgesRemain()
    {
        var root = Environment.GetEnvironmentVariable("SVL_A7_NUGET_AUDIT");
        if (string.IsNullOrEmpty(root)) { Assert.Inconclusive("Set SVL_A7_NUGET_AUDIT to the verified official package audit directory."); return; }
        AndroidSmapiDependencyCandidatePin Pin(string name, string version, string hash, string token = "") =>
            new(name + ".dll", new(name, Version.Parse(version), "", token), hash);
        var pins = new[]
        {
            Pin("0Harmony", "2.3.3.0", "4b5f44764316c833a3b1d184ba6f1df275c86a181cc595ec403a01049d1d6fb5"),
            Pin("MonoMod.Utils", "25.0.6.0", "4841c69b837e98d7055634abb643222be0fd6d7e62a21aa81853328b23736209"),
            Pin("MonoMod.Backports", "1.1.2.0", "ac3f32bfd44aab83abf71abdff6dde548d57b7c0f8a1fe6d8964e348b4eeafb1"),
            Pin("MonoMod.ILHelpers", "1.1.0.0", "fdd0e3538340fd78b8f521e62b8cac1ebb7683ac1f27f6aaedfc1044b14bf4bb"),
            Pin("Newtonsoft.Json", "13.0.0.0", "22c649f75fce5be7c7ccda8880473b634ef69ecf33f5d1ab8ad892caf47d5a07", "30ad4fe6b2a6aeed"),
            Pin("Newtonsoft.Json.Bson", "1.0.0.0", "f3c56166d7f90296bbe6b03f64335623c3165ed25948288f1f316fa74dd8327f", "30ad4fe6b2a6aeed")
        };
        var audit = AndroidSmapiDependencyCandidateAudit.Inspect(Path.Combine(root, "candidates"), pins);
        Assert.AreEqual(6, audit.Assemblies.Count);
        var di = Pin("Microsoft.Extensions.DependencyInjection.Abstractions", "7.0.0.0",
            "8eb026fb7d26716a08e7886c5133abf9130ecc722afb33bc66e44156b06f0a8a", "adb9793829ddae60");
        // Microsoft.* must never enter the private loader candidate set.
        Assert.ThrowsException<InvalidDataException>(() => AndroidSmapiDependencyCandidateAudit.Inspect(
            Path.Combine(root, "host-candidates"), [di]));
        var bytes = File.ReadAllBytes(Path.Combine(root, "host-candidates", di.FileName));
        Assert.AreEqual(di.Sha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        using var stream = new MemoryStream(bytes, writable: false);
        var host = AndroidSmapiHostDependencyAudit.ReadInventory(stream, di.FileName, default);
        Assert.IsTrue(host.Identity.MatchesIdentity(di.Identity));

        var smapi = new AndroidSmapiAssemblyInventory("StardewModdingAPI.dll", "StardewModdingAPI",
            new Version(4, 3, 2, 1), [pins[0].Identity, pins[1].Identity, pins[4].Identity], []);
        var formatting = new AndroidSmapiAssemblyInventory("System.Net.Http.Formatting.dll", "System.Net.Http.Formatting",
            new Version(5, 2, 0, 0), [pins[4].Identity, pins[5].Identity], []);
        var textCopy = new AndroidSmapiAssemblyInventory("TextCopy.dll", "TextCopy", new Version(6, 0),
            [di.Identity], []);
        var rootAudit = AndroidSmapiHostDependencyAudit.Summarize([smapi, formatting, textCopy], []);
        var plan = AndroidSmapiHostResolutionPlan.Create(rootAudit, [], [], audit).ToDictionary(item => item.Name);
        Assert.IsTrue(plan["0Harmony"].ExactIdentityObserved);
        Assert.IsTrue(plan["MonoMod.Utils"].ExactIdentityObserved);
        Assert.IsTrue(plan["Newtonsoft.Json.Bson"].ExactIdentityObserved);
        // Matching root versions alone cannot approve the complete closure.
        Assert.IsFalse(plan["Newtonsoft.Json"].ExactIdentityObserved);
        Assert.IsFalse(plan["MonoMod.Backports"].ExactIdentityObserved);
        Assert.AreEqual(AndroidSmapiReferenceSource.Missing, plan["Microsoft.Extensions.DependencyInjection.Abstractions"].Source);
        Assert.IsTrue(audit.LocalVersionDifferences.Any(edge => edge.Contains("MonoMod.ILHelpers") && edge.Contains("MonoMod.Backports")));
        Assert.IsTrue(audit.LocalVersionDifferences.Any(edge => edge.Contains("Newtonsoft.Json.Bson") && edge.Contains("Newtonsoft.Json")));
        Assert.IsTrue(audit.ExternalAssemblyNames.Contains("Mono.Cecil"));
        Console.WriteLine(audit.ToDiagnosticText());
        Console.WriteLine(AndroidSmapiHostResolutionPlan.ToDiagnosticText(plan.Values.ToArray()));
    }

    [TestMethod]
    public void OptionalOfficialNugetV243Candidates_AuditAndHashMatch()
    {
        var root = Environment.GetEnvironmentVariable("SVL_A7_NUGET_AUDIT");
        if (string.IsNullOrEmpty(root)) { Assert.Inconclusive("Set SVL_A7_NUGET_AUDIT to the verified official package audit directory."); return; }
        var v243Dir = Path.Combine(root, "candidates-v243");
        AndroidSmapiDependencyCandidatePin Pin(string name, string version, string hash) =>
            new(name + ".dll", new(name, Version.Parse(version), "", ""), hash);
        var pins = new[]
        {
            Pin("0Harmony", "2.4.3.0", "6a006c8ff125b44fe02ba1a57a7e4225ca5115e3e7a893275a795932c178f8dd"),
            Pin("MonoMod.Core", "1.3.6.0", "e8825f6974d496f4e158d2b02d79e49b04261705b806829c604b1dd867c55d15"),
            Pin("MonoMod.Utils", "25.0.14.0", "987adecb948ee6d6d0d82ba588f8ba41e7c3d38a0efcc46a5a14a4343333ef29"),
            Pin("MonoMod.Backports", "1.1.2.0", "ac3f32bfd44aab83abf71abdff6dde548d57b7c0f8a1fe6d8964e348b4eeafb1"),
            Pin("MonoMod.ILHelpers", "1.1.0.0", "fdd0e3538340fd78b8f521e62b8cac1ebb7683ac1f27f6aaedfc1044b14bf4bb"),
            Pin("MonoMod.Iced", "1.21.0.0", "6f6355bcf21159073c777f36b51f3edae7177502b530b8eba97daf32f00c239e")
        };

        var staging = Directory.CreateTempSubdirectory("svl-v243-audit-");
        try
        {
            foreach (var pin in pins)
                File.Copy(Path.Combine(v243Dir, pin.FileName), Path.Combine(staging.FullName, pin.FileName), overwrite: false);

            var audit = AndroidSmapiDependencyCandidateAudit.Inspect(staging.FullName, pins);
            Assert.AreEqual(6, audit.Assemblies.Count);
            Assert.IsTrue(audit.LocalVersionDifferences.Any(edge => edge.Contains("MonoMod.ILHelpers") && edge.Contains("MonoMod.Backports")));

            var smapi = new AndroidSmapiAssemblyInventory("StardewModdingAPI.dll", "StardewModdingAPI",
                new Version(4, 3, 2, 1),
                [new("0Harmony", new Version(2, 3, 3, 0), "", ""),
                 new("MonoMod.Utils", new Version(25, 0, 6, 0), "", "")],
                []);
            var rootAudit = AndroidSmapiHostDependencyAudit.Summarize([smapi], []);
            var plan = AndroidSmapiHostResolutionPlan.Create(rootAudit, [], [], audit).ToDictionary(item => item.Name);
            Assert.IsFalse(plan["0Harmony"].ExactIdentityObserved);
            Assert.IsFalse(plan["MonoMod.Utils"].ExactIdentityObserved);

            var icachePath = Path.Combine(v243Dir, "libsvl_icache.so");
            if (File.Exists(icachePath))
            {
                Assert.AreEqual(
                    "e2625f5df46ca126ddc8b0540051aaf1d436bc59a70c63f5fc86e33da9f5ab2e",
                    Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(icachePath))));
            }
        }
        finally { staging.Delete(true); }
    }

    [TestMethod]
    public void Inspect_RejectsProtectedFrameworkAndCancellation()
    {
        var root = Directory.CreateTempSubdirectory("svl-candidate-");
        try
        {
            var pin = new AndroidSmapiDependencyCandidatePin("System.Runtime.dll",
                new("System.Runtime", new Version(9, 0), "", ""), new string('0', 64));
            Assert.ThrowsException<InvalidDataException>(() => AndroidSmapiDependencyCandidateAudit.Inspect(root.FullName, [pin]));
            Assert.ThrowsException<OperationCanceledException>(() => AndroidSmapiDependencyCandidateAudit.Inspect(root.FullName, [pin], new CancellationToken(true)));
        }
        finally { root.Delete(true); }
    }
}
