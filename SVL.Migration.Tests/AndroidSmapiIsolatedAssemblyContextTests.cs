#nullable enable
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class AndroidSmapiIsolatedAssemblyContextTests
{
    [TestMethod]
    public void ExactIdentity_RequiresVersionCultureAndToken()
    {
        var identity = new AssemblyName("Example, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");
        Assert.IsTrue(AndroidSmapiIsolatedAssemblyContext.ExactIdentity(identity, new AssemblyName(identity.FullName)));
        Assert.IsFalse(AndroidSmapiIsolatedAssemblyContext.ExactIdentity(identity, new AssemblyName("Example, Version=2.0.0.0")));
        Assert.IsFalse(AndroidSmapiIsolatedAssemblyContext.ExactIdentity(identity, new AssemblyName("Example, Version=1.0.0.0, Culture=fr")));
        Assert.IsFalse(AndroidSmapiIsolatedAssemblyContext.ExactIdentity(identity, new AssemblyName("Example, Version=1.0.0.0, PublicKeyToken=0011223344556677")));
    }

    [TestMethod]
    public void LoadsSyntheticAssemblyInSeparateContextAndRejectsUnapprovedIdentity()
    {
        var root = Directory.CreateTempSubdirectory("svl-native-alc-");
        AndroidSmapiIsolatedAssemblyContext? context = null;
        try
        {
            var path = Path.Combine(root.FullName, "Fixture.dll");
            File.WriteAllBytes(path, AndroidSmapiBundleTests.CreateAssembly(false, "Fixture"));
            var identity = AssemblyName.GetAssemblyName(path);
            context = new([path], [typeof(object).Assembly]);
            Assert.ThrowsException<FileLoadException>(() => context.LoadFromAssemblyName(new AssemblyName("Fixture, Version=9.0.0.0")));
            var loaded = context.LoadFromAssemblyName(identity);
            Assert.AreSame(context, AssemblyLoadContext.GetLoadContext(loaded));
            Assert.AreNotSame(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(loaded));
            Assert.IsFalse(AssemblyLoadContext.Default.Assemblies.Any(item => item.GetName().Name == "Fixture"));
            Assert.IsTrue(AndroidSmapiIsolatedAssemblyContext.IsProtected("monogame.framework"));
            var framework = Path.Combine(root.FullName, "System.Runtime.dll");
            File.WriteAllBytes(framework, AndroidSmapiBundleTests.CreateAssembly(false, "System.Runtime"));
            Assert.ThrowsException<InvalidDataException>(() => new AndroidSmapiIsolatedAssemblyContext([framework], []));
        }
        finally { context?.Unload(); root.Delete(true); }
    }
}
