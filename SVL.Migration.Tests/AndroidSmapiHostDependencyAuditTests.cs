using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class AndroidSmapiHostDependencyAuditTests
{
    [TestMethod]
    public void Inspect_UsesMetadataAndReportsDuplicateAndInvalidFiles()
    {
        var root = Directory.CreateTempSubdirectory("svl-native-audit-");
        try
        {
            var assembly = typeof(AndroidSmapiHostDependencyAuditTests).Assembly;
            File.Copy(assembly.Location, Path.Combine(root.FullName, "first.dll"));
            File.Copy(assembly.Location, Path.Combine(root.FullName, "second.dll"));
            File.WriteAllText(Path.Combine(root.FullName, "invalid.dll"), "not a managed assembly");
            var result = AndroidSmapiHostDependencyAudit.Inspect(root.FullName);
            Assert.AreEqual(2, result.Assemblies.Count);
            CollectionAssert.AreEqual(new[] { assembly.GetName().Name! }, result.DuplicateAssemblyNames.ToArray());
            CollectionAssert.AreEqual(new[] { "invalid.dll" }, result.UnreadableAssemblies.ToArray());
            Assert.IsTrue(result.ExternalAssemblyNames.Contains("System.Runtime"));
            var expected = AndroidSmapiAssemblyReference.FromAssemblyName(assembly.GetName());
            Assert.IsTrue(result.Assemblies.All(item => item.Identity.MatchesIdentity(expected)));
            var systemRuntime = result.Assemblies[0].References.Single(item => item.Name == "System.Runtime");
            Assert.IsTrue(systemRuntime.HasIdentity);
            Assert.AreEqual("b03f5f7f11d50a3a", systemRuntime.PublicKeyToken);
            StringAssert.Contains(result.ToDiagnosticText(), "不证明");
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void ResolutionPlan_DistinguishesCandidatesAndDoesNotAcceptVersionMismatch()
    {
        var v1 = new Version(1, 0);
        var v2 = new Version(2, 0);
        var names = new[] { "Private", "Duplicate", "Host", "Apk", "Both", "Missing", "Satellite" };
        var root = new AndroidSmapiAssemblyInventory("root.dll", "Root", v1,
            names.Select(name => new AndroidSmapiAssemblyReference(name, v1)).ToArray(), []);
        var report = new AndroidSmapiHostDependencyReport(
            [root, new("private.dll", "Private", v2, [], []),
             new("a.dll", "Duplicate", v1, [], []), new("b.dll", "Duplicate", v1, [], [])],
            [], [], [], [], []);
        var plan = AndroidSmapiHostResolutionPlan.Create(report, ["Apk.dll", "Both.dll", "fr/Satellite.dll"],
            [new("Host", v1), new("Both", v2)]).ToDictionary(item => item.Name);
        Assert.AreEqual(AndroidSmapiReferenceSource.PrivateRuntime, plan["Private"].Source);
        Assert.IsFalse(plan["Private"].ExactVersionObserved);
        Assert.AreEqual(AndroidSmapiReferenceSource.AmbiguousPrivateRuntime, plan["Duplicate"].Source);
        Assert.IsFalse(plan["Duplicate"].ExactVersionObserved);
        Assert.AreEqual(AndroidSmapiReferenceSource.HostLoadedCandidate, plan["Host"].Source);
        Assert.IsTrue(plan["Host"].ExactVersionObserved);
        Assert.AreEqual(AndroidSmapiReferenceSource.ApkStoreCandidate, plan["Apk"].Source);
        Assert.IsFalse(plan["Apk"].ExactVersionObserved);
        Assert.AreEqual(AndroidSmapiReferenceSource.HostOrApkCandidate, plan["Both"].Source);
        Assert.IsFalse(plan["Both"].ExactVersionObserved);
        Assert.AreEqual(AndroidSmapiReferenceSource.Missing, plan["Missing"].Source);
        Assert.AreEqual(AndroidSmapiReferenceSource.Missing, plan["Satellite"].Source);
    }

    [TestMethod]
    public void ResolutionPlan_RequiresUniqueFullIdentityEvidence()
    {
        var v = new Version(1, 0, 0, 0);
        var root = new AndroidSmapiAssemblyInventory("root.dll", "Root", v,
            [new("Exact", v, "", ""), new("WrongToken", v, "", "0011223344556677"),
             new("WrongCulture", v, "fr", ""), new("Unknown", v),
             new("Ambiguous", v, "", ""), new("Apk", v, "", ""),
             new("Private", v, "", "")], []);
        var report = new AndroidSmapiHostDependencyReport(
            [root, new("private.dll", "Private", v, [], [], "", "")], [], [], [], [], []);
        var plan = AndroidSmapiHostResolutionPlan.Create(report, ["Apk.dll"],
            [new("Exact", v, "", ""), new("WrongToken", v, "", "8899aabbccddeeff"),
             new("WrongCulture", v, "en", ""), new("Unknown", v),
             new("Ambiguous", v, "", ""), new("Ambiguous", v, "", "0011223344556677")])
            .ToDictionary(item => item.Name);
        Assert.IsTrue(plan["Exact"].ExactIdentityObserved);
        Assert.IsTrue(plan["Private"].ExactIdentityObserved);
        foreach (var name in new[] { "WrongToken", "WrongCulture", "Unknown", "Ambiguous", "Apk" })
            Assert.IsFalse(plan[name].ExactIdentityObserved, name);
        Assert.IsTrue(plan["WrongToken"].ExactVersionObserved);
        Assert.IsTrue(plan["WrongCulture"].ExactVersionObserved);
    }

    [TestMethod]
    public void ResolutionPlan_IncludesTransitiveExtractedReferencesAndSourceConflicts()
    {
        var v = new Version(1, 0, 0, 0);
        var root = new AndroidSmapiAssemblyInventory("root.dll", "Root", v,
            [new("Extracted", v, "", ""), new("Conflict", v, "", "")], []);
        var report = new AndroidSmapiHostDependencyReport([root], [], [], [], [], []);
        var scratch = new AndroidSmapiHostDependencyReport(
            [new("Extracted.dll", "Extracted", v, [new("Transitive", v, "", "")], [], "", ""),
             new("Conflict.dll", "Conflict", v, [], [], "", "")], [], [], [], [], []);
        var plan = AndroidSmapiHostResolutionPlan.Create(report, ["Extracted.dll", "Conflict.dll", "Transitive.dll"],
            [new("Conflict", v, "", "")], scratch).ToDictionary(item => item.Name);
        Assert.AreEqual(AndroidSmapiReferenceSource.ApkExtractedCandidate, plan["Extracted"].Source);
        Assert.IsTrue(plan["Extracted"].ExactIdentityObserved);
        Assert.AreEqual(AndroidSmapiReferenceSource.AmbiguousObservedSources, plan["Conflict"].Source);
        Assert.IsFalse(plan["Conflict"].ExactIdentityObserved);
        Assert.AreEqual(AndroidSmapiReferenceSource.ApkStoreCandidate, plan["Transitive"].Source);
        Assert.IsFalse(plan["Transitive"].ExactIdentityObserved);
        StringAssert.Contains(AndroidSmapiHostResolutionPlan.ToDiagnosticText(plan.Values.ToArray()), "待核对身份");
    }

    [TestMethod]
    public void ResolutionPlan_HostPackageNamesAreEvidenceNotIdentity()
    {
        var v = new Version(1, 0, 0, 0);
        var root = new AndroidSmapiAssemblyInventory("root.dll", "Root", v,
            [new("Packaged", v, "", ""), new("Shared", v, "", ""), new("Satellite", v, "", ""),
             new("GameOnly", v, "", ""), new("Both", v, "", "")], []);
        var report = new AndroidSmapiHostDependencyReport([root], [], [], [], [], []);
        var plan = AndroidSmapiHostResolutionPlan.Create(report, ["GameOnly.dll", "Both.dll"],
            [new("Shared", v, "", "")], hostPackageNames:
            ["Packaged.dll", "Shared.dll", "fr/Satellite.dll", "Both.dll"]).ToDictionary(item => item.Name);
        Assert.AreEqual(AndroidSmapiReferenceSource.HostPackagedCandidate, plan["Packaged"].Source);
        Assert.IsTrue(plan["Packaged"].HostPackageNameObserved);
        Assert.IsFalse(plan["Packaged"].ExactIdentityObserved);
        Assert.IsFalse(plan["Packaged"].ExactVersionObserved);
        Assert.AreEqual(AndroidSmapiReferenceSource.HostLoadedCandidate, plan["Shared"].Source);
        Assert.IsTrue(plan["Shared"].ExactIdentityObserved);
        Assert.AreEqual(AndroidSmapiReferenceSource.Missing, plan["Satellite"].Source);
        Assert.IsFalse(plan["Satellite"].HostPackageNameObserved);
        Assert.AreEqual(AndroidSmapiReferenceSource.ApkStoreCandidate, plan["GameOnly"].Source);
        Assert.AreEqual(AndroidSmapiReferenceSource.ApkStoreCandidate, plan["Both"].Source);
        Assert.IsTrue(plan["Both"].HostPackageNameObserved);
        Assert.IsFalse(plan["Both"].ExactIdentityObserved);
    }

    [TestMethod]
    public void ResolutionPlan_MissingDependencyRetainsRequestersAndIdentities()
    {
        var v = new Version(1, 0, 0, 0);
        var root = new AndroidSmapiAssemblyInventory("root.dll", "Root", v,
            [new("Missing", v, "", "0011223344556677")], []);
        var extra = new AndroidSmapiAssemblyInventory("extra.dll", "Extra", v,
            [new("Missing", new Version(2, 0, 0, 0), "", "")], []);
        var report = new AndroidSmapiHostDependencyReport([root], [], [], [], [], []);
        var scratch = new AndroidSmapiHostDependencyReport([extra], [], [], [], [], []);
        var plan = AndroidSmapiHostResolutionPlan.Create(report, [], [], scratch);
        var missing = plan.Single();
        CollectionAssert.AreEqual(new[] { "Extra", "Root" }, missing.RequestedBy!.ToArray());
        Assert.AreEqual(2, missing.RequestedIdentities!.Count);
        Assert.IsFalse(missing.ExactIdentityObserved);
        StringAssert.Contains(AndroidSmapiHostResolutionPlan.ToDiagnosticText(plan), "PublicKeyToken=0011223344556677");
        StringAssert.Contains(AndroidSmapiHostResolutionPlan.ToDiagnosticText(plan), "PublicKeyToken=null");
    }

    [TestMethod]
    public void Inspect_HonorsCancellation()
    {
        var root = Directory.CreateTempSubdirectory("svl-native-audit-");
        try
        {
            Assert.ThrowsException<OperationCanceledException>(() =>
                AndroidSmapiHostDependencyAudit.Inspect(root.FullName, new CancellationToken(true)));
        }
        finally { root.Delete(true); }
    }
}
