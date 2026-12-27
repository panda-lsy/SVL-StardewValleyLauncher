using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class LauncherTestStorage
{
    private static DirectoryInfo _root;

    [AssemblyInitialize]
    public static void Initialize(TestContext context)
    {
        _root = Directory.CreateTempSubdirectory("svl-migration-storage-");
        LauncherDataRoot.Local = _root.FullName;
    }

    [AssemblyCleanup]
    public static void Cleanup() => _root?.Delete(recursive: true);

    [TestMethod]
    public void TestImportsAndCacheCleanupAreIsolated()
    {
        foreach (var path in new[] { new InstanceRegistryStore().GetRegistryPath(),
                     new AppUserSettingsStore().GetSettingsPath(), NexusDownloadCache.Root,
                     NexusDownloadCache.LegacyRoot, NexusCollectionDownloadCache.Root,
                     CurseforgeDownloadCache.Root, DownloadFileCache.CacheDirectory,
                     CommunityLocalizationService.GetCacheFilePath("GitHub", "sample.json") })
            StringAssert.StartsWith(path, _root.FullName + Path.DirectorySeparatorChar);
    }
}
