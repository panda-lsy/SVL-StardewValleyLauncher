using System.Text.Json;
using Avalonia.Headless;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Models;
using SVL.Avalonia.Services;
using SVL.Avalonia.ViewModels;
using SVL.Core.Platform.Abstractions;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class InstanceLaunchSettingsTests
{
    [TestMethod]
    public async Task ModRescuePanel_UsesScannedContentPacksAndClearsStaleActions()
    {
        var root = Directory.CreateTempSubdirectory("svl-rescue-ui-");
        try
        {
            var game = root.CreateSubdirectory("game");
            var folder = game.CreateSubdirectory("Mods/Pack");
            File.WriteAllText(Path.Combine(folder.FullName, "manifest.json"),
                """{"Name":"Pack","UniqueID":"test.pack","Version":"1.0","ContentPackFor":{"UniqueID":"Test.Framework"},"Dependencies":[{"UniqueID":"Optional.Lib","IsRequired":false}]}""");
            var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(AvaloniaUiSmokeTests).Assembly);
            await session.Dispatch<bool>(async () =>
            {
                var store = new AppUserSettingsStore(root.CreateSubdirectory("config").FullName);
                store.Save(new AppUserSettings { PreferredInstancePath = game.FullName });
                var vm = CreateViewModel(store, root.CreateSubdirectory("data").FullName);
                vm.IsSmapiInstance = true;
                var view = new SVL.Avalonia.Views.VersionSettingsPageView { DataContext = vm };
                var window = new Window { Width = 900, Height = 390, Content = view };
                try
                {
                    window.Show();
                    vm.SwitchToModManage();
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    while (vm.IsScanningMods) await Task.Delay(10, timeout.Token);
                    window.UpdateLayout();
                    var button = view.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "故障自救"));
                    Assert.IsTrue(button.IsEffectivelyVisible);
                    Assert.AreSame(vm.InspectModsCommand, button.Command);
                    await vm.InspectModsCommand.ExecuteAsync(null);
                    window.UpdateLayout();
                    Assert.AreEqual(1, vm.RescueRows.Count, vm.RescueSummary);
                    var row = vm.RescueRows.Single();
                    Assert.AreEqual("搜索前置", row.ActionLabel);
                    var action = view.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, row.ActionLabel));
                    Assert.AreSame(row.Action, action.Command);
                    var query = "";
                    vm.RescueSearchRequested += s => query = s;
                    await row.Action.ExecuteAsync(null);
                    Assert.AreEqual("Framework", query);
                    query = "";
                    File.WriteAllText(Path.Combine(game.CreateSubdirectory("Mods/Broken").FullName, "manifest.json"), "{broken");
                    File.WriteAllText(Path.Combine(game.CreateSubdirectory("Mods/Modpack").FullName, "manifest.json"),
                        """{"name":"Some Pack","manifestType":"minecraftModpack","files":[]}""");
                    await vm.ReloadModsCommand.ExecuteAsync(null);
                    Assert.IsFalse(vm.RescueOpen);
                    await row.Action.ExecuteAsync(null);
                    Assert.AreEqual("", query);
                    await vm.InspectModsCommand.ExecuteAsync(null);
                    Assert.AreEqual(2, vm.RescueRows.Count, vm.RescueSummary);
                    Assert.IsTrue(vm.RescueRows.Any(r => r.Title.Contains("Broken") && !r.HasAction));
                    vm.RescueFilter = 2;
                    Assert.AreEqual(1, vm.RescueRows.Count);
                    StringAssert.Contains(vm.RescueRows[0].Title, "Broken");
                    vm.RescueFilter = 3;
                    Assert.IsTrue(vm.EmptyRescueFilter);
                    vm.RescueFilter = 0;
                    Assert.AreEqual(2, vm.RescueRows.Count);
                    window.Content = null;
                    window.UpdateLayout();
                    Assert.IsFalse(vm.RescueOpen);
                    Assert.IsFalse(vm.TrialsAvailable);
                }
                finally { window.Close(); }
                return true;
            }, CancellationToken.None);
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task FarmPanel_BindsPrivateTestFarmAndNewBackupWithoutGame()
    {
        var root = Directory.CreateTempSubdirectory("svl-farm-ui-");
        try
        {
            var data = root.CreateSubdirectory("pc-data").FullName;
            string slot = Directory.CreateDirectory(Path.Combine(data, "Saves", "Demo_987")).FullName;
            File.WriteAllText(Path.Combine(slot, "SaveGameInfo"), "<Farmer><name>Demo</name></Farmer>");
            File.WriteAllText(Path.Combine(slot, "Demo_987"), "<SaveGame><player><name>Demo</name></player></SaveGame>");
            var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(AvaloniaUiSmokeTests).Assembly);
            await session.Dispatch(async () =>
            {
                var store = new AppUserSettingsStore(root.CreateSubdirectory("config").FullName);
                var vm = CreateViewModel(store, data);
                var view = new SVL.Avalonia.Views.VersionSettingsPageView { DataContext = vm };
                var window = new Window { Width = 900, Height = 390, Content = view };
                try
                {
                    window.Show();
                    var nav = view.FindControl<Button>("VersionFarmsAction");
                    await vm.OpenFarmsCommand.ExecuteAsync(null);
                    window.UpdateLayout();
                    Assert.IsTrue(nav.IsVisible);
                    var create = view.GetVisualDescendants().OfType<Button>()
                        .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "立即备份"));
                    Assert.IsTrue(create.IsEffectivelyEnabled);
                    Assert.AreSame(vm.BackupFarmCommand, create.Command);
                    await vm.BackupFarmCommand.ExecuteAsync(null);
                    window.UpdateLayout();
                    var restore = view.GetVisualDescendants().OfType<Button>()
                        .Single(b => b.IsEffectivelyVisible && b.DataContext is FarmBackupRow && Equals(b.Content, "恢复"));
                    Assert.IsNotNull(restore.Command);
                    Assert.AreEqual("手动", ((FarmBackupRow)restore.DataContext).Label);
                }
                finally { window.Close(); }
                return true;
            }, CancellationToken.None);
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task RealChildKeepsSaveLeaseUntilExit()
    {
        var root = Directory.CreateTempSubdirectory("svl-farm-child-");
        var data = root.CreateSubdirectory("data").FullName;
        var process = new FakeProcessWithHandle();
        try
        {
            string game = root.CreateSubdirectory("game").FullName;
            var win = OperatingSystem.IsWindows();
            var host = Path.Combine(game, win ? "StardewModdingAPI.exe" : "StardewModdingAPI");
            File.Copy(win ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh", host);
            var store = new AppUserSettingsStore(root.CreateSubdirectory("config").FullName);
            store.Save(new AppUserSettings { PreferredInstancePath = game, PreferredLaunchMode = "smapi" });
            var locale = new LocalizationService(store);
            var vm = new LaunchPageViewModel(new FakeLocator(), process, store, locale, new ImageResourceService(locale))
                { FarmDataPath = data, IsFarmInUse = () => false };
            var reminder = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.GameExitedRequested += _ =>
            {
                try
                {
                    using var saves = new PcSaveLibrary(data);
                    reminder.TrySetResult(saves.TakeChangedFarms().ToArray());
                }
                catch (Exception ex) { reminder.TrySetException(ex); }
            };
            var launching = vm.LaunchGameCommand.ExecuteAsync(null);
            var child = await process.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                var farm = Directory.CreateDirectory(Path.Combine(data, "Saves", "Demo_100")).FullName;
                File.WriteAllText(Path.Combine(farm, "SaveGameInfo"), "<Farmer><name>Demo</name></Farmer>");
                File.WriteAllText(Path.Combine(farm, "Demo_100"), "<SaveGame><player><name>Demo</name></player></SaveGame>");
                if (win) Assert.IsTrue(DesktopFarmSession.IsGameRunning());
                Assert.ThrowsException<IOException>(() => new PcSaveLibrary(data));
            }
            finally
            {
                await child.StandardInput.WriteLineAsync("exit 0");
                child.StandardInput.Close();
            }
            await launching.WaitAsync(TimeSpan.FromSeconds(10));
            CollectionAssert.AreEqual(new[] { "Demo_100" }, await reminder.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.IsTrue(SpinWait.SpinUntil(() =>
            {
                try { using var unlocked = new PcSaveLibrary(data); return true; }
                catch (IOException) { return false; }
            }, 5000));
        }
        finally { root.Delete(true); }
    }

    private sealed class FakeProcessWithHandle : FakeProcess, IProcessStartService
    {
        internal readonly TaskCompletionSource<System.Diagnostics.Process> Started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public System.Diagnostics.Process TryStartProcess(string fileName, string arguments, string workingDirectory = null)
        {
            // The fixture owns stdin, independent of how SVL configures SMAPI logging.
            var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = fileName,
                Arguments = OperatingSystem.IsWindows() ? "/d /q" : "-s",
                WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true
            }) ?? throw new InvalidOperationException("未能启动存档锁测试进程。");
            Started.TrySetResult(child);
            return child;
        }
    }

    [TestMethod]
    public async Task Launch_ShouldUseTheSelectedInstancesArguments()
    {
        var root = Path.Combine(Path.GetTempPath(), "svl-instance-launch-" + Guid.NewGuid().ToString("N"));
        var first = Path.Combine(root, "first");
        var second = Path.Combine(root, "second");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        try
        {
            File.WriteAllText(Path.Combine(first, "Stardew Valley.exe"), string.Empty);
            File.WriteAllText(Path.Combine(second, "Stardew Valley.exe"), string.Empty);
            var settings = new AppUserSettingsStore(Path.Combine(root, "config"));
            settings.Save(new AppUserSettings { PreferredInstancePath = first, InstanceCustomLaunchArguments = "--global" });
            var instances = new InstanceLaunchSettingsStore(settings);
            instances.Save(first, new InstanceLaunchSettings { CustomArguments = "--first" });
            instances.Save(second, new InstanceLaunchSettings { CustomArguments = "--second" });
            var process = new FakeProcess();
            var localization = new LocalizationService(settings);
            var data = Path.Combine(root, "isolated-farms");
            var farm = Directory.CreateDirectory(Path.Combine(data, "Saves", "Demo_987")).FullName;
            File.WriteAllText(Path.Combine(farm, "SaveGameInfo"), "<Farmer><name>Demo</name></Farmer>");
            File.WriteAllText(Path.Combine(farm, "Demo_987"), "<SaveGame><player><name>Demo</name></player></SaveGame>");
            bool running = true;
            var vm = new LaunchPageViewModel(new FakeLocator(), process, settings, localization, new ImageResourceService(localization))
                { FarmDataPath = data, IsFarmInUse = () => running };
            await vm.LaunchGameCommand.ExecuteAsync(null);
            Assert.AreEqual("", process.LastArguments);
            StringAssert.Contains(vm.ActionStatus, "正在运行");
            running = false;
            using (var manager = new PcSaveLibrary(data))
            {
                await vm.LaunchGameCommand.ExecuteAsync(null);
                Assert.AreEqual("", process.LastArguments);
            }
            await vm.LaunchGameCommand.ExecuteAsync(null);
            Assert.AreEqual("--first", process.LastArguments);
            using (var manager = new PcSaveLibrary(data))
                Assert.AreEqual("auto", manager.Backups("Demo_987").Single().Kind);
            var app = settings.Load();
            app.PreferredInstancePath = second;
            settings.Save(app);
            vm.RefreshFromSettingsAndEnvironment();
            await vm.LaunchGameCommand.ExecuteAsync(null);
            Assert.AreEqual("--second", process.LastArguments);
            instances.Save(second, new InstanceLaunchSettings
            {
                CustomArguments = "--second", AutoConnectServer = true, SteamInviteCode = "109775241234567890"
            });
            await vm.LaunchGameCommand.ExecuteAsync(null);
            Assert.AreEqual("--second +connect_lobby 109775241234567890", process.LastArguments);
            instances.Save(second, new InstanceLaunchSettings
            {
                CustomArguments = "--second", AutoConnectServer = true, SteamInviteCode = "ABC-INVALID"
            });
            await vm.LaunchGameCommand.ExecuteAsync(null);
            Assert.AreEqual("--second", process.LastArguments);
            StringAssert.Contains(vm.ActionStatus, "手动加入", "不支持的邀请码不能被当成已经连接");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task Settings_ShouldAutosaveSeparatelyAndFlushBeforeSwitchingInstances()
    {
        var root = Path.Combine(Path.GetTempPath(), "svl-instance-settings-" + Guid.NewGuid().ToString("N"));
        var first = Path.Combine(root, "first");
        var second = Path.Combine(root, "second");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        try
        {
            var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(AvaloniaUiSmokeTests).Assembly);
            await session.Dispatch(async () =>
            {
                var store = new AppUserSettingsStore(Path.Combine(root, "config"));
                store.Save(new AppUserSettings { PreferredInstancePath = first, GameWindowTitle = "global" });
                var vm = CreateViewModel(store);
                vm.SwitchToSettings();
                vm.GameWindowTitle = "first title";
                vm.InstanceCustomLaunchArguments = "--first";

                var app = store.Load();
                app.PreferredInstancePath = second;
                store.Save(app);
                vm.ReloadFromSettings();
                var instanceStore = new InstanceLaunchSettingsStore(store);
                Assert.AreEqual("--first", instanceStore.GetEffective(first, store.Load()).CustomArguments);
                Assert.AreEqual("global", vm.GameWindowTitle, "无独立设置的实例应保留旧全局设置作为回退");
                vm.GameWindowTitle = "second title";
                vm.InstanceCustomLaunchArguments = "--second";
                vm.OverrideSteamLaunchOptions = true;
                vm.SteamLaunchOptions = "second steam";
                vm.InstanceAutoConnectServer = true;
                vm.InstanceSteamInviteCode = "109775241234567890";
                await Task.Delay(1400);

                Assert.AreEqual("first title", instanceStore.GetEffective(first, store.Load()).WindowTitle);
                Assert.AreEqual("--second", instanceStore.GetEffective(second, store.Load()).CustomArguments);
                Assert.AreEqual("second steam", instanceStore.GetEffective(second, store.Load()).SteamLaunchOptions);
                Assert.AreEqual("global", store.Load().GameWindowTitle, "实例设置不能覆盖全局设置");
                Assert.IsTrue(instanceStore.GetEffective(second, store.Load()).OverrideSteamLaunchOptions);
                Assert.IsTrue(instanceStore.GetEffective(second, store.Load()).AutoConnectServer);
                Assert.AreEqual("109775241234567890", instanceStore.GetEffective(second, store.Load()).SteamInviteCode);
                return true;
            }, CancellationToken.None);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task SavingOverview_ShouldKeepInheritingGlobalLaunchSettings()
    {
        var root = Path.Combine(Path.GetTempPath(), "svl-instance-overview-" + Guid.NewGuid().ToString("N"));
        var instance = Path.Combine(root, "game");
        Directory.CreateDirectory(instance);
        try
        {
            var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(AvaloniaUiSmokeTests).Assembly);
            await session.Dispatch(() =>
            {
                var store = new AppUserSettingsStore(Path.Combine(root, "config"));
                store.Save(new AppUserSettings { PreferredInstancePath = instance, GameWindowTitle = "first global title" });
                var vm = CreateViewModel(store);
                vm.InstanceName = "Renamed";
                vm.SaveInstanceSettingsCommand.Execute(null);

                var instances = new InstanceLaunchSettingsStore(store);
                Assert.IsFalse(File.Exists(instances.GetSettingsPath()), "保存个性化信息不应固定继承的启动设置");
                var global = store.Load();
                global.GameWindowTitle = "updated global title";
                store.Save(global);
                Assert.AreEqual("updated global title", instances.GetEffective(instance, store.Load()).WindowTitle);
                return Task.FromResult(true);
            }, CancellationToken.None);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void LegacyMigration_ShouldImportEveryInstanceWithoutOverwritingCurrentOrNewerSettings()
    {
        var root = Path.Combine(Path.GetTempPath(), "svl-instance-migrate-" + Guid.NewGuid().ToString("N"));
        var legacy = Path.Combine(root, "legacy");
        var current = Path.Combine(root, "current");
        var first = Path.Combine(root, "first");
        var second = Path.Combine(root, "second");
        Directory.CreateDirectory(legacy);
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        try
        {
            var legacyFile = Path.Combine(legacy, "instances.json");
            File.WriteAllText(legacyFile, JsonSerializer.Serialize(new object[]
            {
                new { Name = "First", GamePath = first, IsDefault = true, CustomArguments = "--old-first", WindowTitle = "old" },
                new { Name = "Second", GamePath = second, CustomArguments = "--old-second", SteamLaunchOptions = "old steam", OverrideSteamLaunchOptions = true }
            }));
            var store = new AppUserSettingsStore(current);
            store.Save(new AppUserSettings { PreferredInstancePath = first, GameWindowTitle = "current", InstanceCustomLaunchArguments = "--current" });
            File.WriteAllText(Path.Combine(current, ".legacy-migration-v1.json"),
                JsonSerializer.Serialize(new { CompletedAt = DateTimeOffset.UtcNow, Sources = new[] { legacyFile } }));
            var migration = new LegacyConfigurationMigrationService(store, new InstanceRegistryStore(current), legacy, legacyFile);
            Assert.IsTrue(migration.Migrate().Completed);
            var instances = new InstanceLaunchSettingsStore(store);
            Assert.AreEqual("--current", instances.GetEffective(first, store.Load()).CustomArguments);
            Assert.AreEqual("current", instances.GetEffective(first, store.Load()).WindowTitle);
            Assert.AreEqual("--old-second", instances.GetEffective(second, store.Load()).CustomArguments);
            Assert.IsTrue(instances.GetEffective(second, store.Load()).OverrideSteamLaunchOptions);

            instances.Save(second, new InstanceLaunchSettings { CustomArguments = "--edited" });
            File.SetLastWriteTimeUtc(legacyFile, DateTime.UtcNow.AddSeconds(5));
            Assert.IsTrue(migration.Migrate().Completed);
            Assert.AreEqual("--edited", instances.GetEffective(second, store.Load()).CustomArguments);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void CorruptInstanceSettings_ShouldNotBeOverwritten()
    {
        var root = Path.Combine(Path.GetTempPath(), "svl-instance-corrupt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var instances = new InstanceLaunchSettingsStore(new AppUserSettingsStore(root));
            File.WriteAllText(instances.GetSettingsPath(), "{invalid");
            Assert.ThrowsException<JsonException>(() => instances.Save(root, new InstanceLaunchSettings()));
            Assert.AreEqual("{invalid", File.ReadAllText(instances.GetSettingsPath()));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static VersionSettingsPageViewModel CreateViewModel(AppUserSettingsStore store, string farmData = null)
    {
        var locator = new FakeLocator();
        var localization = new LocalizationService(store);
        var download = new HttpDownloadService(store);
        var parser = new NxmLinkParser();
        return new VersionSettingsPageViewModel(store, locator, localization, new ImageResourceService(localization),
            new DialogService(), new RemoteCatalogService(store), new SVL.Avalonia.Services.SmapiInstallService(),
            new SmapiDownloadService(download, parser), new CommunityLocalizationService(store))
            { FarmDataPath = farmData ?? PcSaveLibrary.GameDataPath, IsFarmInUse = () => false };
    }

    private sealed class FakeLocator : IGameInstallPathLocator
    {
        public string TryLocateSteamStardewPath() => null;
        public string TryLocateGogStardewPath() => null;
    }

    private class FakeProcess : IExternalProcessService
    {
        public string LastArguments { get; private set; } = string.Empty;
        public bool TryOpenUrl(string url) => true;
        public bool TryOpenPath(string path) => true;
        public bool TryLaunchProcess(string fileName, string arguments, string workingDirectory = null)
        {
            LastArguments = arguments;
            return true;
        }
        public int RunCommand(string fileName, string arguments, string workingDirectory = null) => 0;
    }
}
