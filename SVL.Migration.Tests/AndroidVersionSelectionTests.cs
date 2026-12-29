#nullable enable
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.IO.Compression;
using Avalonia.Platform.Storage;
using SVL.Avalonia.Models;
using SVL.Avalonia.Services;
using SVL.Avalonia.ViewModels;
using SVL.Core.Platform.Abstractions;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
[DoNotParallelize]
public sealed class AndroidVersionSelectionTests
{
    [TestMethod]
    public async Task HomeProfileUsesTicketAndNeverPassesOriginalModsToMobileHost()
    {
        var root = Directory.CreateTempSubdirectory("svl-mobile-profile-");
        var previous = PlatformInstalledGames.Current;
        try
        {
            var pc = root.CreateSubdirectory("game-steam-12").FullName;
            Directory.CreateDirectory(Path.Combine(pc, "Content"));
            File.WriteAllText(Path.Combine(pc, "Stardew Valley.dll"), "fixture");
            var version = Path.Combine(pc, "versions", "Test");
            var modsPath = Path.Combine(version, "Mods");
            var folder = Directory.CreateDirectory(Path.Combine(modsPath, "Code")).FullName;
            Directory.CreateDirectory(Path.Combine(version, "smapi-internal"));
            File.WriteAllText(Path.Combine(version, ".svl-steam-base"), "4.5.2");
            File.WriteAllText(Path.Combine(version, PcSmapiInstance.Entry), "fixture");
            File.WriteAllText(Path.Combine(folder, "manifest.json"),
                """{"Name":"Code","UniqueID":"Code","EntryDll":"Code.dll","Version":"1.0"}""");
            var mods = VersionSettingsPageViewModel.ScanForHomeProfile(modsPath, default);
            var profiles = new ModProfiles(modsPath, root.FullName);
            var profile = profiles.Create("Solo", mods, ["Code"]);
            var platform = new FakePlatform { Steam = pc };
            PlatformInstalledGames.Current = platform;
            var store = new AppUserSettingsStore(root.CreateSubdirectory("settings").FullName);
            store.Save(new AppUserSettings { PreferredInstancePath = version, PreferredLaunchMode = "SMAPI" });
            var locale = new LocalizationService(store);
            var home = new LaunchPageViewModel(new FakeLocator(), new FakeProcess(), store, locale, new ImageResourceService(locale))
            {
                HomeProfileStorage = root.FullName,
                FarmDataPath = Path.Combine(root.FullName, "data")
            };
            home.RefreshHomeProfiles();
            await home.HomeProfilesReady;
            Assert.IsTrue(home.ShowHomeProfiles);
            home.HomeProfileIndex = 1;
            await home.SetHomeProfileDefaultCommand.ExecuteAsync(null);
            Assert.AreEqual(profile.Key, profiles.Read().Single(x => x.IsDefault).Key);
            await home.LaunchGameCommand.ExecuteAsync(null);
            Assert.AreEqual(version, platform.Trial.Path, home.HomeProfileMessage);
            Assert.AreNotEqual(Guid.Empty, platform.Trial.Run);
            var path = profiles.TryResolve(platform.Trial.Run)!;
            StringAssert.Contains(path, profile.Key.ToString("N"));
            Assert.IsTrue(File.Exists(Path.Combine(path, "Code", "manifest.json")));
            Assert.IsNull(platform.Started.Path);
            home.HomeProfileIndex = 0;
            await home.SetHomeProfileDefaultCommand.ExecuteAsync(null);
            Assert.IsFalse(profiles.Read().Any(p => p.IsDefault));
            await home.LaunchGameCommand.ExecuteAsync(null);
            Assert.AreEqual(version, platform.Started.Path);
            store.Save(new AppUserSettings { PreferredInstancePath = pc, PreferredLaunchMode = "Vanilla" });
            home.RefreshFromSettingsAndEnvironment();
            await home.HomeProfilesReady;
            Assert.IsFalse(home.ShowHomeProfiles);
        }
        finally { PlatformInstalledGames.Current = previous; root.Delete(true); }
    }

    [TestMethod]
    public async Task SteamBaseAndSmapi_StartFromHomeWithoutDuplicatingContent()
    {
        var root = Directory.CreateTempSubdirectory("svl-pc-shared-");
        var previous = PlatformInstalledGames.Current;
        try
        {
            var pc = root.CreateSubdirectory("game-steam-12").FullName;
            Directory.CreateDirectory(Path.Combine(pc, "Content"));
            File.WriteAllText(Path.Combine(pc, "Stardew Valley.dll"), "fixture");
            var version = Path.Combine(pc, "versions", "Test");
            Directory.CreateDirectory(Path.Combine(version, "Mods"));
            Directory.CreateDirectory(Path.Combine(version, "smapi-internal"));
            File.WriteAllText(Path.Combine(version, ".svl-steam-base"), "4.5.2");
            File.WriteAllText(Path.Combine(version, PcSmapiInstance.Entry), "fixture");
            var platform = new FakePlatform { Steam = pc };
            PlatformInstalledGames.Current = platform;
            var config = root.CreateSubdirectory("config").FullName;
            var store = new AppUserSettingsStore(config);
            store.Save(new AppUserSettings { PreferredInstancePath = pc, PreferredLaunchMode = "Vanilla", DebugMode = true });
            var registry = new InstanceRegistryStore(config);
            registry.UpsertManualInstance("Base", pc);
            var locale = new LocalizationService(store);
            var images = new ImageResourceService(locale);
            var locator = new FakeLocator();
            var instances = new InstancesPageViewModel(locator, new DialogService(), registry, store, images, locale);
            var process = new FakeProcess();
            var home = new LaunchPageViewModel(locator, process, store, locale, images);
            Assert.IsTrue(home.CanLaunchGame);
            StringAssert.Contains(home.StatusHeadline, "单机");
            StringAssert.Contains(home.StatusSubline, "暂不支持 Steam 联机和成就");
            await home.LaunchGameCommand.ExecuteAsync(null);
            Assert.AreEqual((pc, false, true), platform.Started);
            var card = instances.PathEntries.Single().Instances.Single(i => i.IsSmapiInstance);
            Assert.AreEqual(version, card.Path);
            Assert.IsFalse(card.IsBaseInstance);
            instances.SelectInstanceCommand.Execute(card);
            await home.LaunchGameCommand.ExecuteAsync(null);
            Assert.AreEqual((pc, false, true), platform.Started, "过期的首页不能启动另一个版本");
            home.RefreshFromSettingsAndEnvironment();
            StringAssert.Contains(home.StatusSubline, "本实例的 Mods");
            StringAssert.Contains(home.StatusSubline, "暂不支持 Steam 联机和成就");
            await home.LaunchGameCommand.ExecuteAsync(null);
            Assert.AreEqual((version, true, true), platform.Started);
            Assert.IsFalse(process.Launched);
            Assert.IsFalse(Directory.Exists(Path.Combine(version, "Content")));
            Assert.AreEqual(pc, PcSmapiInstance.BaseOf(version));
            var vm = new VersionSettingsPageViewModel(store, locator, locale, images,
                new DialogService(), new RemoteCatalogService(store), new SVL.Avalonia.Services.SmapiInstallService(),
                new SmapiDownloadService(new HttpDownloadService(store), new NxmLinkParser()), new CommunityLocalizationService(store))
                { FarmDataPath = Path.Combine(root.FullName, "isolated-game-data") };
            instances.SelectInstanceCommand.Execute(instances.PathEntries.Single().Instances.Single(i => i.IsBaseInstance));
            vm.ReloadFromSettings();
            Assert.IsTrue(vm.IsMobilePc);
            StringAssert.Contains(vm.NoSmapiHintText, "PC SMAPI 4.5.2");
            await vm.OpenFarmsCommand.ExecuteAsync(null);
            Assert.IsTrue(vm.IsFarmSection);
            Assert.IsFalse(vm.HasFarm);
            StringAssert.Contains(vm.FarmNotice, "暂无农场");
            var save = Directory.CreateDirectory(Path.Combine(vm.FarmDataPath, "Saves", "Test_120")).FullName;
            File.WriteAllText(Path.Combine(save, "SaveGameInfo"), "<Farmer><name>Test</name></Farmer>");
            File.WriteAllText(Path.Combine(save, "Test_120"), "<SaveGame><player><name>Test</name></player></SaveGame>");
            await vm.OpenFarmsCommand.ExecuteAsync(null);
            Assert.IsNotNull(vm.CurrentFarm);
            Assert.AreEqual("Test_120", vm.CurrentFarm.Slot);
            await vm.BackupFarmCommand.ExecuteAsync(null);
            Assert.AreEqual("手动", vm.CurrentFarm.History.Single().Label);
            vm.SwitchToAutoInstall();
            Assert.IsFalse(vm.IsFarmSection);
            StringAssert.Contains(vm.Status, "导入官方 4.5.2 ZIP");
            instances.SelectInstanceCommand.Execute(card);
            home.RefreshFromSettingsAndEnvironment();
            Assert.ThrowsException<InvalidDataException>(() => PcSmapiInstance.Resolve(pc, "../Test"));
            File.Delete(Path.Combine(version, PcSmapiInstance.Entry));
            home.RefreshFromSettingsAndEnvironment();
            Assert.IsFalse(home.CanLaunchGame, "损坏的 SMAPI 不能回退原版");
        }
        finally
        {
            PlatformInstalledGames.Current = previous;
            root.Delete(true);
        }
    }

    [TestMethod]
    public async Task MobileProbe_DisablesLaunchAndDiscardsOldSelectionWhileWorkerIsBusy()
    {
        var root = Directory.CreateTempSubdirectory("svl-mobile-probe-");
        var previous = PlatformInstalledGames.Current;
        using var release = new ManualResetEventSlim();
        try
        {
            var session = global::Avalonia.Headless.HeadlessUnitTestSession.GetOrStartForAssembly(typeof(AvaloniaUiSmokeTests).Assembly);
            await session.Dispatch(async () =>
            {
                var pc = root.CreateSubdirectory("game-steam-12").FullName;
                File.WriteAllText(Path.Combine(pc, "Stardew Valley.dll"), "fixture");
                var platform = new FakePlatform { Steam = pc };
                const string package = "com.chucklefish.stardewvalley";
                platform.Games.Add(new(package, "旧 Android 选择", "1.6.15"));
                PlatformInstalledGames.Current = platform;
                var store = new AppUserSettingsStore(root.CreateSubdirectory("config").FullName);
                store.Save(new AppUserSettings { AndroidSelectedPackageName = package });
                var locale = new LocalizationService(store);
                var home = new LaunchPageViewModel(new FakeLocator(), new FakeProcess(), store, locale, new ImageResourceService(locale));
                Assert.IsTrue(home.CanLaunchGame);
                var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var uiThread = Environment.CurrentManagedThreadId;
                platform.BeforeGetGames = () =>
                {
                    started.TrySetResult(Environment.CurrentManagedThreadId);
                    if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                };
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var oldProbe = home.RefreshMobileInstanceAsync();
                Assert.AreNotEqual(uiThread, await started.Task.WaitAsync(timeout.Token));
                Assert.IsTrue(home.IsRefreshingMobileInstance);
                Assert.IsFalse(home.CanLaunchGame);
                Assert.IsFalse(home.CanOpenVersionSettings);
                await home.LaunchGameCommand.ExecuteAsync(null);
                Assert.IsNull(platform.LastLaunched);

                store.Save(new AppUserSettings { PreferredInstancePath = pc, PreferredLaunchMode = "Vanilla", InstanceName = "新 PC 选择" });
                var latest = home.RefreshMobileInstanceAsync();
                var publishedOld = false;
                home.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(home.CanLaunchGame) && home.CanLaunchGame &&
                        home.InstanceName == "旧 Android 选择") publishedOld = true;
                };
                release.Set();
                await Task.WhenAll(oldProbe, latest).WaitAsync(timeout.Token);
                Assert.IsFalse(publishedOld);
                Assert.IsFalse(home.IsRefreshingMobileInstance);
                Assert.AreEqual("新 PC 选择", home.InstanceName);
                Assert.IsTrue(home.CanLaunchGame);
                await home.LaunchGameCommand.ExecuteAsync(null);
                Assert.AreEqual(pc, platform.Started.Path);
                Assert.IsNull(platform.LastLaunched);

                // An unsuccessful refresh cannot reuse a previously valid target.
                store.Save(new AppUserSettings { AndroidSelectedPackageName = package });
                platform.BeforeGetGames = () => throw new IOException("synthetic failure");
                await home.RefreshMobileInstanceAsync().WaitAsync(timeout.Token);
                Assert.IsFalse(home.CanLaunchGame);
                Assert.IsFalse(home.HasInstances);
                Assert.IsFalse(home.IsRefreshingMobileInstance);
                StringAssert.Contains(home.StatusSubline, "无法检查本地游戏");
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            release.Set();
            PlatformInstalledGames.Current = previous;
            root.Delete(true);
        }
    }

    [TestMethod]
    public async Task InstalledAndroidGame_ShouldRefreshSelectLaunchAndNotOverwritePcSelection()
    {
        var root = Path.Combine(Path.GetTempPath(), "svl-android-versions-" + Guid.NewGuid().ToString("N"));
        var pc = Path.Combine(root, "pc");
        Directory.CreateDirectory(pc);
        File.WriteAllText(Path.Combine(pc, "Stardew Valley.dll"), "fixture");
        var previous = PlatformInstalledGames.Current;
        var platform = new FakePlatform();
        PlatformInstalledGames.Current = platform;
        try
        {
            var store = new AppUserSettingsStore(Path.Combine(root, "config"));
            store.Save(new AppUserSettings { PreferredInstancePath = pc, InstanceName = "PC test" });
            var registry = new InstanceRegistryStore(Path.Combine(root, "config"));
            registry.UpsertManualInstance("PC test", pc);
            var locale = new LocalizationService(store);
            var images = new ImageResourceService(locale);
            var locator = new FakeLocator();
            var instances = new InstancesPageViewModel(locator, new DialogService(), registry, store, images, locale);

            Assert.IsFalse(instances.PathEntries.Any(entry => entry.IsAndroidGame));
            platform.Games.Add(new PlatformInstalledGame("com.chucklefish.stardewvalley", "安卓版测试", "1.6.15"));
            instances.ReloadCommand.Execute(null);
            var androidEntry = instances.PathEntries.Single(entry => entry.IsAndroidGame);
            var android = androidEntry.Instances.Single();
            Assert.AreEqual("安卓版", android.PlatformLabel);
            Assert.IsTrue(android.CanConfigureInstance);
            Assert.IsTrue(android.CanFavoriteInstance);
            var pcEntry = instances.PathEntries.Single(entry => !entry.IsAndroidGame);
            Assert.AreEqual("电脑版", pcEntry.Instances.First().PlatformLabel);
            instances.SelectedPathEntry = androidEntry;
            Assert.AreSame(android, instances.SelectedInstance, "切换路径后平台操作应立即作用于可见版本");
            instances.SelectInstanceCommand.Execute(android);
            InstanceItem? requestedSettings = null;
            instances.InstanceSettingsRequested += item => requestedSettings = item;
            instances.OpenVersionSettingsCommand.Execute(android);
            Assert.AreSame(android, requestedSettings, "安卓版卡片的版本设置应进入当前实例");

            var selected = store.Load();
            Assert.AreEqual(platform.Games[0].PackageName, selected.AndroidSelectedPackageName);
            Assert.AreEqual(pc, selected.PreferredInstancePath, "选择系统应用不能覆盖 PC 目录");
            Assert.AreEqual("OfficialVanilla", selected.AndroidRuntimeMode);

            var process = new FakeProcess();
            var launch = new LaunchPageViewModel(locator, process, store, locale, images);
            Assert.IsTrue(launch.HasInstances);
            Assert.IsTrue(launch.CanLaunchGame);
            Assert.IsTrue(launch.CanOpenVersionSettings);
            StringAssert.Contains(launch.GameVersion, "1.6.15");
            await launch.LaunchGameCommand.ExecuteAsync(null);
            Assert.AreEqual(selected.AndroidSelectedPackageName, platform.LastLaunched);
            Assert.IsFalse(process.Launched, "Android 版本不能通过桌面进程启动");

            platform.Games.Clear();
            instances.ReloadCommand.Execute(null);
            Assert.IsFalse(instances.PathEntries.Any(entry => entry.IsAndroidGame));
            launch.RefreshFromSettingsAndEnvironment();
            Assert.IsFalse(launch.HasInstances, "游戏卸载后不能静默切换为 PC 版本");

            pcEntry = instances.PathEntries.Single(entry => !entry.IsAndroidGame);
            instances.SelectedPathEntry = pcEntry;
            instances.SelectInstanceCommand.Execute(pcEntry.Instances.First());
            Assert.AreEqual(string.Empty, store.Load().AndroidSelectedPackageName);
            Assert.AreEqual("PcVanilla", store.Load().AndroidRuntimeMode);
            launch.RefreshFromSettingsAndEnvironment();
            Assert.IsTrue(launch.HasInstances);
            Assert.IsFalse(launch.CanLaunchGame, "未完成的 PC 宿主不能被当作可运行");
        }
        finally
        {
            PlatformInstalledGames.Current = previous;
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task AndroidModManagement_ShouldUseStagingAndNeverFallBackToPc()
    {
        var root = Path.Combine(Path.GetTempPath(), "svl-android-mods-" + Guid.NewGuid().ToString("N"));
        var pc = Path.Combine(root, "pc");
        var pcMod = Path.Combine(pc, "Mods", "PcOnly");
        Directory.CreateDirectory(pcMod);
        File.WriteAllText(Path.Combine(pcMod, "manifest.json"), "{\"Name\":\"PC only\",\"UniqueID\":\"test.pc\",\"Version\":\"1.0.0\"}");
        var zip = Path.Combine(root, "staged.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry("Staged/manifest.json").Open()))
            writer.Write("{\"Name\":\"Android staged\",\"UniqueID\":\"test.android\",\"Version\":\"1.0.0\"}");

        var previousPlatform = PlatformInstalledGames.Current;
        var previousBridge = DialogService.PlatformDialogBridge;
        var platform = new FakePlatform { StagingRoot = Path.Combine(root, "staging") };
        platform.Games.Add(new("com.chucklefish.stardewvalley", "安卓版测试", "1.6.15"));
        PlatformInstalledGames.Current = platform;
        var dialogs = new FakeDialogs { FilePath = zip };
        DialogService.PlatformDialogBridge = dialogs;
        try
        {
            var store = new AppUserSettingsStore(Path.Combine(root, "config"));
            store.Save(new AppUserSettings { PreferredInstancePath = pc, AndroidSelectedPackageName = platform.Games[0].PackageName });
            var locale = new LocalizationService(store);
            var vm = new VersionSettingsPageViewModel(store, new FakeLocator(), locale, new ImageResourceService(locale),
                new DialogService(), new RemoteCatalogService(store), new SVL.Avalonia.Services.SmapiInstallService(),
                new SmapiDownloadService(new HttpDownloadService(store), new NxmLinkParser()), new CommunityLocalizationService(store));
            Assert.IsTrue(vm.IsAndroidModStaging);
            StringAssert.Contains(vm.NoSmapiHintText, "尚不能加载 Mod");
            vm.SwitchToAutoInstall();
            StringAssert.Contains(vm.Status, "仅准备运行文件");
            Assert.IsTrue(vm.CanManageMods);
            Assert.IsFalse(vm.CanShowPcVersionSections);
            Assert.IsFalse(vm.CanChangeSmapiVersion);
            Assert.IsFalse(vm.CanDeleteCurrentVersion);
            vm.InstanceName = "安卓专用名称";
            vm.InstanceDescription = "安卓专用描述";
            vm.IsFavoriteInstance = true;
            vm.SaveInstanceSettingsCommand.Execute(null);
            var afterSave = store.Load();
            Assert.AreEqual("安卓专用名称", afterSave.AndroidInstancePreferences[platform.Games[0].PackageName].Name);
            Assert.AreEqual("安卓专用描述", afterSave.AndroidInstancePreferences[platform.Games[0].PackageName].Description);
            Assert.IsTrue(afterSave.AndroidInstancePreferences[platform.Games[0].PackageName].IsFavorite);
            Assert.AreEqual(pc, afterSave.PreferredInstancePath);
            Assert.AreNotEqual("安卓专用名称", afterSave.InstanceName, "安卓版个性化不能覆盖电脑实例名称");
            vm.ReloadFromSettings();
            Assert.AreEqual("安卓专用名称", vm.InstanceDisplayName);
            await vm.ChangeIconCommand.ExecuteAsync(null);
            Assert.AreEqual("avares://SVL.Avalonia/Assets/Icons/Junimo.png",
                store.Load().AndroidInstancePreferences[platform.Games[0].PackageName].IconSource);
            var pngPath = Path.Combine(root, "chosen.png");
            File.WriteAllBytes(pngPath, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/aS0AAAAASUVORK5CYII="));
            dialogs.IconChoice = "__upload__";
            dialogs.FilePath = pngPath;
            await vm.ChangeIconCommand.ExecuteAsync(null);
            var savedIcon = store.Load().AndroidInstancePreferences[platform.Games[0].PackageName].IconSource;
            CollectionAssert.AreEqual(File.ReadAllBytes(pngPath), File.ReadAllBytes(savedIcon));
            dialogs.FilePath = zip;
            var instances = new InstancesPageViewModel(new FakeLocator(), new DialogService(),
                new InstanceRegistryStore(Path.Combine(root, "config")), store, new ImageResourceService(locale), locale);
            var native = instances.PathEntries.Single(entry => entry.IsAndroidGame).Instances.Single();
            Assert.AreEqual("安卓专用名称", native.Name);
            Assert.IsTrue(native.IsFavorite);
            Assert.AreEqual(savedIcon, native.IconSource);
            var launch = new LaunchPageViewModel(new FakeLocator(), new FakeProcess(), store, locale, new ImageResourceService(locale));
            Assert.AreEqual("安卓专用名称", launch.InstanceName);
            await vm.ReloadModsCommand.ExecuteAsync(null);
            Assert.AreEqual(0, vm.Mods.Count, "不能显示先前选择的电脑 Mod");

            await vm.InstallModFromLocalCommand.ExecuteAsync(null);
            Assert.IsTrue(Directory.EnumerateFiles(platform.StagingRoot, "manifest.json", SearchOption.AllDirectories).Any());
            Assert.IsTrue(vm.Mods.Any(item => item.DisplayName == "Android staged"));
            Assert.IsTrue(File.Exists(Path.Combine(pcMod, "manifest.json")));
            Assert.AreEqual(1, Directory.GetDirectories(Path.Combine(pc, "Mods")).Length);

            await vm.InstallModFromLocalCommand.ExecuteAsync(null);
            StringAssert.Contains(vm.Status, "失败");
            platform.Games.Clear();
            await vm.ReloadModsCommand.ExecuteAsync(null);
            Assert.AreEqual(0, vm.Mods.Count, "游戏不可用时不能回退到电脑实例");
            Assert.IsTrue(File.Exists(Path.Combine(pcMod, "manifest.json")));

            File.WriteAllText(Path.Combine(pc, "StardewModdingAPI.dll"), "fixture");
            var pcSettings = store.Load();
            pcSettings.AndroidSelectedPackageName = string.Empty;
            pcSettings.PreferredLaunchMode = "SMAPI";
            store.Save(pcSettings);
            vm.ReloadFromSettings();
            Assert.IsFalse(vm.IsAndroidModStaging);
            Assert.IsTrue(vm.CanManageMods);
            await vm.InstallModFromLocalCommand.ExecuteAsync(null);
            Assert.IsTrue(Directory.EnumerateFiles(Path.Combine(pc, "Mods"), "manifest.json", SearchOption.AllDirectories)
                .Any(path => File.ReadAllText(path).Contains("test.android")), "电脑版应继续通过 Mod 管理导入");
            Assert.IsTrue(File.Exists(Path.Combine(pcMod, "manifest.json")));
        }
        finally
        {
            PlatformInstalledGames.Current = previousPlatform;
            DialogService.PlatformDialogBridge = previousBridge;
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task PcSmapiPicker_CancelAndReadFailure_DoNotChangeSelectionAndAllowRetry()
    {
        var root = Directory.CreateTempSubdirectory("svl-pc-picker-");
        var previousPlatform = PlatformInstalledGames.Current;
        var previousBridge = DialogService.PlatformDialogBridge;
        try
        {
            var pc = root.CreateSubdirectory("game-steam-test").FullName;
            Directory.CreateDirectory(Path.Combine(pc, "Content"));
            File.WriteAllText(Path.Combine(pc, "Stardew Valley.dll"), "fixture");
            var platform = new FakePlatform { Steam = pc };
            PlatformInstalledGames.Current = platform;
            var dialogs = new FakeDialogs();
            DialogService.PlatformDialogBridge = dialogs;
            var store = new AppUserSettingsStore(root.CreateSubdirectory("config").FullName);
            store.Save(new AppUserSettings { PreferredInstancePath = pc, PreferredLaunchMode = "Vanilla" });
            var locale = new LocalizationService(store);
            var vm = new VersionSettingsPageViewModel(store, new FakeLocator(), locale, new ImageResourceService(locale),
                new DialogService(), new RemoteCatalogService(store), new SVL.Avalonia.Services.SmapiInstallService(),
                new SmapiDownloadService(new HttpDownloadService(store), new NxmLinkParser()), new CommunityLocalizationService(store));
            Assert.IsTrue(vm.IsMobilePc);
            await vm.InstallMobilePcSmapiCommand.ExecuteAsync(null);
            StringAssert.Contains(vm.Status, "已取消选择安装包");
            Assert.IsFalse(vm.IsInstallingSmapi);
            dialogs.PickerFailure = new IOException("文件提供器读取失败");
            await vm.InstallMobilePcSmapiCommand.ExecuteAsync(null);
            StringAssert.Contains(vm.Status, "文件提供器读取失败");
            Assert.IsFalse(vm.IsInstallingSmapi);
            Assert.AreEqual(pc, store.Load().PreferredInstancePath);
            Assert.IsFalse(Directory.Exists(Path.Combine(pc, "versions")));
            dialogs.PickerFailure = null;
            await vm.InstallMobilePcSmapiCommand.ExecuteAsync(null);
            StringAssert.Contains(vm.Status, "已取消选择安装包");
            Assert.IsFalse(vm.IsInstallingSmapi);
        }
        finally
        {
            PlatformInstalledGames.Current = previousPlatform;
            DialogService.PlatformDialogBridge = previousBridge;
            root.Delete(true);
        }
    }

    [TestMethod]
    public async Task HomeLaunch_StaleInstance_RefreshesAndSurfacesNotice()
    {
        var root = Directory.CreateTempSubdirectory("svl-stale-notice-");
        var previous = PlatformInstalledGames.Current;
        try
        {
            var pc = root.CreateSubdirectory("game-steam-21").FullName;
            Directory.CreateDirectory(Path.Combine(pc, "Content"));
            File.WriteAllText(Path.Combine(pc, "Stardew Valley.dll"), "fixture");
            var version = Path.Combine(pc, "versions", "Alt");
            Directory.CreateDirectory(Path.Combine(version, "Mods"));
            Directory.CreateDirectory(Path.Combine(version, "smapi-internal"));
            File.WriteAllText(Path.Combine(version, ".svl-steam-base"), "4.5.2");
            File.WriteAllText(Path.Combine(version, PcSmapiInstance.Entry), "fixture");

            var platform = new FakePlatform { Steam = pc };
            PlatformInstalledGames.Current = platform;
            var config = root.CreateSubdirectory("config").FullName;
            var store = new AppUserSettingsStore(config);
            store.Save(new AppUserSettings { PreferredInstancePath = pc, PreferredLaunchMode = "Vanilla" });
            var locale = new LocalizationService(store);
            var home = new LaunchPageViewModel(new FakeLocator(), new FakeProcess(), store, locale, new ImageResourceService(locale));

            // 外部已切换为独立 SMAPI 实例，但首页尚未刷新。
            store.Save(new AppUserSettings { PreferredInstancePath = version, PreferredLaunchMode = "SMAPI" });
            await home.LaunchGameCommand.ExecuteAsync(null);
            Assert.AreEqual(default, platform.Started, "过期首页不能启动旧目标或未确认的新目标");
            StringAssert.Contains(home.StatusSubline, "已自动刷新");
            StringAssert.Contains(home.ActionStatus, "已自动刷新");
        }
        finally
        {
            PlatformInstalledGames.Current = previous;
            root.Delete(true);
        }
    }

    [TestMethod]
    public async Task HomeLaunch_PcFailure_SurfacesExceptionInStatusAndActionStatus()
    {
        var root = Directory.CreateTempSubdirectory("svl-launch-error-");
        var previous = PlatformInstalledGames.Current;
        try
        {
            var pc = root.CreateSubdirectory("game-steam-22").FullName;
            Directory.CreateDirectory(Path.Combine(pc, "Content"));
            File.WriteAllText(Path.Combine(pc, "Stardew Valley.dll"), "fixture");

            var platform = new FakePlatform { Steam = pc, LaunchError = new IOException("模拟启动异常") };
            PlatformInstalledGames.Current = platform;
            var config = root.CreateSubdirectory("config").FullName;
            var store = new AppUserSettingsStore(config);
            store.Save(new AppUserSettings { PreferredInstancePath = pc, PreferredLaunchMode = "Vanilla" });
            var locale = new LocalizationService(store);
            var home = new LaunchPageViewModel(new FakeLocator(), new FakeProcess(), store, locale, new ImageResourceService(locale));

            await home.LaunchGameCommand.ExecuteAsync(null);
            StringAssert.Contains(home.StatusSubline, "模拟启动异常");
            StringAssert.Contains(home.ActionStatus, "模拟启动异常");
        }
        finally
        {
            PlatformInstalledGames.Current = previous;
            root.Delete(true);
        }
    }

    [TestMethod]
    public void SaveVersionSettings_MobilePc_RejectsMismatchedLaunchMode()
    {
        var root = Directory.CreateTempSubdirectory("svl-mode-guard-");
        var previous = PlatformInstalledGames.Current;
        try
        {
            var pc = root.CreateSubdirectory("game-steam-23").FullName;
            Directory.CreateDirectory(Path.Combine(pc, "Content"));
            File.WriteAllText(Path.Combine(pc, "Stardew Valley.dll"), "fixture");
            var version = Path.Combine(pc, "versions", "Iso");
            Directory.CreateDirectory(Path.Combine(version, "Mods"));
            Directory.CreateDirectory(Path.Combine(version, "smapi-internal"));
            File.WriteAllText(Path.Combine(version, ".svl-steam-base"), "4.5.2");
            File.WriteAllText(Path.Combine(version, PcSmapiInstance.Entry), "fixture");

            PlatformInstalledGames.Current = new FakePlatform { Steam = pc };
            var config = root.CreateSubdirectory("config").FullName;
            var store = new AppUserSettingsStore(config);
            store.Save(new AppUserSettings { PreferredInstancePath = pc, PreferredLaunchMode = "Vanilla" });
            var locale = new LocalizationService(store);
            var vm = new VersionSettingsPageViewModel(store, new FakeLocator(), locale, new ImageResourceService(locale),
                new DialogService(), new RemoteCatalogService(store), new SVL.Avalonia.Services.SmapiInstallService(),
                new SmapiDownloadService(new HttpDownloadService(store), new NxmLinkParser()), new CommunityLocalizationService(store));

            vm.SelectedLaunchMode = "SMAPI";
            vm.SaveVersionSettingsCommand.Execute(null);
            Assert.AreEqual("Vanilla", store.Load().PreferredLaunchMode);
            StringAssert.Contains(vm.Status, "新建 SMAPI 实例");

            store.Save(new AppUserSettings { PreferredInstancePath = version, PreferredLaunchMode = "SMAPI" });
            vm.ReloadFromSettings();
            vm.SelectedLaunchMode = "原版";
            vm.SaveVersionSettingsCommand.Execute(null);
            Assert.AreEqual("SMAPI", store.Load().PreferredLaunchMode);
            StringAssert.Contains(vm.Status, "切回 Base");
        }
        finally
        {
            PlatformInstalledGames.Current = previous;
            root.Delete(true);
        }
    }

    [TestMethod]
    public async Task DebugModeSetting_FlowsFromSettingsStoreToPcLaunchCall()
    {
        var root = Directory.CreateTempSubdirectory("svl-debug-flow-");
        var previous = PlatformInstalledGames.Current;
        try
        {
            var pc = root.CreateSubdirectory("game-steam-24").FullName;
            Directory.CreateDirectory(Path.Combine(pc, "Content"));
            File.WriteAllText(Path.Combine(pc, "Stardew Valley.dll"), "fixture");
            var version = Path.Combine(pc, "versions", "SMAPI 4.5.2");
            Directory.CreateDirectory(Path.Combine(version, "Mods"));
            Directory.CreateDirectory(Path.Combine(version, "smapi-internal"));
            File.WriteAllText(Path.Combine(version, ".svl-steam-base"), "4.5.2");
            File.WriteAllText(Path.Combine(version, PcSmapiInstance.Entry), "fixture");

            var platform = new FakePlatform { Steam = pc };
            PlatformInstalledGames.Current = platform;
            var config = root.CreateSubdirectory("config").FullName;
            var store = new AppUserSettingsStore(config);
            var settings = new AppUserSettings
            {
                PreferredInstancePath = version,
                PreferredLaunchMode = "SMAPI",
                DebugMode = false
            };
            store.Save(settings);

            var locale = new LocalizationService(store);
            var home = new LaunchPageViewModel(new FakeLocator(), new FakeProcess(), store, locale, new ImageResourceService(locale));
            await home.LaunchGameCommand.ExecuteAsync(null);
            Assert.AreEqual((version, true, false), platform.Started);

            settings.DebugMode = true;
            store.Save(settings);
            Assert.IsTrue(store.Load().DebugMode);
            await home.LaunchGameCommand.ExecuteAsync(null);
            Assert.AreEqual((version, true, true), platform.Started);
        }
        finally
        {
            PlatformInstalledGames.Current = previous;
            root.Delete(true);
        }
    }

    [TestMethod]
    public void VersionSettingsPageViewModel_MobilePcLaunchPresets_ShouldSaveIsolatePerVersionAndReset()
    {
        var root = Directory.CreateTempSubdirectory("svl-mobile-presets-");
        var previous = PlatformInstalledGames.Current;
        try
        {
            var pc = root.CreateSubdirectory("game-steam-99").FullName;
            Directory.CreateDirectory(Path.Combine(pc, "Content"));
            File.WriteAllText(Path.Combine(pc, "Stardew Valley.dll"), "fixture");

            var v1 = Path.Combine(pc, "versions", "PackA");
            var v2 = Path.Combine(pc, "versions", "PackB");
            foreach (var v in new[] { v1, v2 })
            {
                Directory.CreateDirectory(Path.Combine(v, "Mods"));
                Directory.CreateDirectory(Path.Combine(v, "smapi-internal"));
                File.WriteAllText(Path.Combine(v, ".svl-steam-base"), "4.5.2");
                File.WriteAllText(Path.Combine(v, PcSmapiInstance.Entry), "fixture");
            }

            var globalDisplayPath = Path.Combine(root.FullName, "pc-display.json");
            var touchPath = Path.Combine(root.FullName, "pc-touch.json");
            new PcDisplayOptions(RenderScalePercent: 75, MaxFps: 60, VSyncEnabled: true, AdaptiveShader: true, ShowFpsHud: false)
                .Save(globalDisplayPath);
            new PcTouchProfiles(0, [PcTouchLayout.WithJoystick("摇杆布局"), PcTouchLayout.Standard("双手布局")]).Save(touchPath);

            var platform = new FakePlatform
            {
                Steam = pc,
                DisplayFallbackPath = globalDisplayPath,
                TouchProfilePath = touchPath
            };
            PlatformInstalledGames.Current = platform;

            var config = root.CreateSubdirectory("config").FullName;
            var store = new AppUserSettingsStore(config);
            store.Save(new AppUserSettings { PreferredInstancePath = v1, PreferredLaunchMode = "SMAPI" });
            var locale = new LocalizationService(store);
            var images = new ImageResourceService(locale);
            var vm = new VersionSettingsPageViewModel(store, new FakeLocator(), locale, images,
                new DialogService(), new RemoteCatalogService(store), new SVL.Avalonia.Services.SmapiInstallService(),
                new SmapiDownloadService(new HttpDownloadService(store), new NxmLinkParser()), new CommunityLocalizationService(store));

            vm.ReloadFromSettings();
            Assert.IsTrue(vm.IsMobilePc);
            Assert.AreEqual("启动设置", vm.InstanceSettingsNavText);
            Assert.IsTrue(vm.ShowMobilePcLaunchPresets);
            Assert.IsFalse(vm.ShowDesktopLaunchSettings);
            Assert.IsFalse(vm.HasMobilePcPresetOverride);
            Assert.AreEqual(3, vm.SelectedMobileRenderScaleIndex); // 75%
            Assert.AreEqual(3, vm.MobileTouchProfileOptions.Count);

            // Modify v1 presets (auto-saves to v1/svl-pc-display.json)
            vm.SelectedMobileRenderScaleIndex = 5; // 50%
            vm.SelectedMobileMaxFpsIndex = 4; // 120 FPS
            vm.MobileVSyncEnabled = false;
            vm.MobileAdaptiveShader = false;
            vm.MobileShowFpsHud = true;
            vm.SelectedMobileFpsHudPositionIndex = 2; // TopRight
            vm.SelectedMobileTouchProfileIndex = 2; // 双手布局

            Assert.IsTrue(vm.HasMobilePcPresetOverride);
            var savedV1 = PcDisplayOptions.Load(PcDisplayOptions.GetVersionOptionsPath(v1));
            Assert.AreEqual(50, savedV1.RenderScalePercent);
            Assert.AreEqual(120, savedV1.MaxFps);
            Assert.IsFalse(savedV1.VSyncEnabled);
            Assert.IsFalse(savedV1.AdaptiveShader);
            Assert.IsTrue(savedV1.ShowFpsHud);
            Assert.AreEqual(PcFpsHudPosition.TopRight, savedV1.FpsHudPosition);
            Assert.AreEqual("双手布局", savedV1.PreferredTouchProfileName);

            // Switching to v2 must not inherit v1's override
            var s = store.Load();
            s.PreferredInstancePath = v2;
            store.Save(s);
            vm.ReloadFromSettings();
            Assert.IsFalse(vm.HasMobilePcPresetOverride);
            Assert.AreEqual(3, vm.SelectedMobileRenderScaleIndex); // back to global 75%
            Assert.AreEqual(2, vm.SelectedMobileMaxFpsIndex); // 60 FPS
            Assert.IsTrue(vm.MobileVSyncEnabled);
            Assert.AreEqual(0, vm.SelectedMobileTouchProfileIndex); // follow global

            // Switch back to v1 and reset override
            s.PreferredInstancePath = v1;
            store.Save(s);
            vm.ReloadFromSettings();
            Assert.IsTrue(vm.HasMobilePcPresetOverride);
            vm.ResetMobilePcLaunchPresetsCommand.Execute(null);
            Assert.IsFalse(vm.HasMobilePcPresetOverride);
            Assert.IsFalse(File.Exists(PcDisplayOptions.GetVersionOptionsPath(v1)));
            Assert.AreEqual(3, vm.SelectedMobileRenderScaleIndex);
        }
        finally
        {
            PlatformInstalledGames.Current = previous;
            root.Delete(true);
        }
    }

    private sealed class FakePlatform : IPlatformInstalledGames
    {
        public string? Steam { get; set; }
        public string? DisplayFallbackPath { get; set; }
        public string? TouchProfilePath { get; set; }
        public (string Path, bool Smapi, bool Debug) Started { get; private set; }
        public Exception? LaunchError { get; set; }
        public bool SupportsPcGame(string path) => Steam != null && PcSmapiInstance.BaseOf(path) == Steam;
        public string? GetPcDisplayOptionsFallbackPath() => DisplayFallbackPath;
        public string? GetPcTouchProfilePath() => TouchProfilePath;
        public (string Path, Guid Run) Trial { get; private set; }
        public void LaunchPcTrial(string path, Guid run) => Trial = (path, run);
        public void LaunchPcGame(string path, bool smapi, bool debug)
        {
            if (LaunchError is not null) throw LaunchError;
            Started = (path, smapi, debug);
        }
        public List<PlatformInstalledGame> Games { get; } = [];
        public string? StagingRoot { get; set; }
        public string? LastLaunched { get; private set; }
        public Action? BeforeGetGames { get; set; }
        public IReadOnlyList<PlatformInstalledGame> GetInstalledGames()
        {
            BeforeGetGames?.Invoke();
            return Games;
        }
        public string? GetModStagingRoot(string packageName) =>
            Games.Any(game => game.PackageName == packageName) ? StagingRoot : null;
        public bool TryLaunch(string packageName, out string message)
        {
            LastLaunched = packageName;
            message = "已启动测试应用";
            return true;
        }
    }

    private sealed class FakeDialogs : IPlatformDialogBridge
    {
        public string? FilePath { get; set; }
        public string IconChoice { get; set; } = "avares://SVL.Avalonia/Assets/Icons/Junimo.png";
        public Task<bool> ShowConfirmAsync(string title, string message) => Task.FromResult(true);
        public Task<string?> ShowInputAsync(string title, string message, string defaultValue) => Task.FromResult<string?>(null);
        public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
        public Exception? PickerFailure { get; set; }
        public Task<string?> PickFilePathAsync(string title, IReadOnlyList<FilePickerFileType>? types = null) =>
            PickerFailure is { } error ? Task.FromException<string?>(error) : Task.FromResult(FilePath);
        public Task<ModInstallTargetDialogResult> ShowModInstallTargetDialogAsync(
            IReadOnlyList<(string DisplayName, string TargetPath)> targets, string title, string? selectedPath, string? message) =>
            Task.FromResult(new ModInstallTargetDialogResult(ModInstallTargetDialogAction.Confirm, IconChoice));
    }

    private sealed class FakeLocator : IGameInstallPathLocator
    {
        public string? TryLocateSteamStardewPath() => null;
        public string? TryLocateGogStardewPath() => null;
    }

    private sealed class FakeProcess : IExternalProcessService
    {
        public bool Launched { get; private set; }
        public bool TryOpenUrl(string url) => true;
        public bool TryOpenPath(string path) => true;
        public bool TryLaunchProcess(string fileName, string arguments, string? workingDirectory = null) { Launched = true; return true; }
        public int RunCommand(string fileName, string arguments, string? workingDirectory = null) => 0;
    }
}
