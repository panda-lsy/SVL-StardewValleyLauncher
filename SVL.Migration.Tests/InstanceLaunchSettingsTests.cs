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
    public async Task HomeRejectsStaleIndexWithoutResettingDefault()
    {
        var root = Directory.CreateTempSubdirectory("svl-stale-index-");
        try
        {
            var game = root.CreateSubdirectory("game");
            File.WriteAllText(Path.Combine(game.FullName, "StardewModdingAPI.exe"), "test");
            var mods = game.CreateSubdirectory("Mods");
            var code = mods.CreateSubdirectory("Code");
            File.WriteAllText(Path.Combine(code.FullName, "manifest.json"),
                """{"Name":"Code","UniqueID":"Code","EntryDll":"Code.dll","Version":"1.0"}""");
            var profiles = new ModProfiles(mods.FullName, root.FullName);
            var row = profiles.Create("Default", VersionSettingsPageViewModel.ScanForHomeProfile(mods.FullName, default), ["Code"]);
            profiles.SetDefault(row.Key);
            var settings = new AppUserSettingsStore(root.CreateSubdirectory("settings").FullName);
            settings.Save(new AppUserSettings { PreferredInstancePath = game.FullName, PreferredLaunchMode = "SMAPI" });
            var locale = new LocalizationService(settings);
            var vm = new LaunchPageViewModel(new FakeLocator(), new FakeProcess(), settings, locale, new ImageResourceService(locale))
                { HomeProfileStorage = root.FullName };
            vm.RefreshHomeProfiles();
            await vm.HomeProfilesReady;
            Assert.AreEqual(1, vm.HomeProfileIndex);
            vm.HomeProfileIndex = vm.HomeProfileLabels.Length;
            Assert.IsFalse(vm.CanLaunchGame);
            Assert.IsFalse(vm.CanSetProfileDefault);
            await vm.SetHomeProfileDefaultCommand.ExecuteAsync(null);
            Assert.IsTrue(profiles.Read().Single().IsDefault);
            vm.HomeProfileIndex = 0;
            Assert.IsTrue(vm.CanLaunchGame);
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task HomeProfilePickerTracksDefaultsByInstanceAndResetsToOriginalMods()
    {
        var root = Directory.CreateTempSubdirectory("svl-home-picker-");
        try
        {
            string Game(string name)
            {
                var game = root.CreateSubdirectory(name).FullName;
                File.WriteAllText(Path.Combine(game, "StardewModdingAPI.exe"), "test");
                var folder = Directory.CreateDirectory(Path.Combine(game, "Mods", "Code")).FullName;
                File.WriteAllText(Path.Combine(folder, "manifest.json"),
                    """{"Name":"Code","UniqueID":"Code","EntryDll":"Code.dll","Version":"1.0"}""");
                return game;
            }
            var first = Game("first");
            var second = Game("second");
            var mods = Path.Combine(first, "Mods");
            var profiles = new ModProfiles(mods, root.FullName);
            var rows = VersionSettingsPageViewModel.ScanForHomeProfile(mods, default);
            var bound = profiles.Create("other", rows, ["Code"]);
            profiles.BindFarm("Demo_1", bound.Key);
            var saved = profiles.Create("preset", rows, ["Code"]);
            profiles.SetDefault(saved.Key);
            var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(AvaloniaUiSmokeTests).Assembly);
            await session.Dispatch<bool>(async () =>
            {
                var settings = new AppUserSettingsStore(root.CreateSubdirectory("settings").FullName);
                settings.Save(new AppUserSettings { PreferredInstancePath = first, PreferredLaunchMode = "SMAPI" });
                var locale = new LocalizationService(settings);
                var vm = new LaunchPageViewModel(new FakeLocator(), new FakeProcess(), settings, locale, new ImageResourceService(locale))
                    { HomeProfileStorage = root.FullName };
                var view = new SVL.Avalonia.Views.LaunchPageView { DataContext = vm };
                var window = new Window { Width = 850, Height = 390, Content = view };
                try
                {
                    window.Show();
                    vm.RefreshHomeProfiles();
                    await vm.HomeProfilesReady;
                    window.UpdateLayout();
                    var picker = view.GetVisualDescendants().OfType<ComboBox>()
                        .Single(b => ReferenceEquals(b.ItemsSource, vm.HomeProfileLabels));
                    Assert.AreEqual(2, picker.SelectedIndex);
                    Assert.IsTrue(picker.IsEffectivelyVisible);
                    await vm.ChooseBoundProfileAsync(mods, bound.Key, "Other_2");
                    Assert.AreEqual(2, picker.SelectedIndex);
                    await vm.ChooseBoundProfileAsync(Path.Combine(second, "Mods"), bound.Key, "Demo_1");
                    Assert.AreEqual(2, picker.SelectedIndex);
                    await vm.ChooseBoundProfileAsync(mods, bound.Key, "Demo_1");
                    Assert.AreEqual(1, picker.SelectedIndex);
                    Assert.AreEqual(saved.Key, profiles.Read().Single(p => p.IsDefault).Key);
                    picker.SelectedIndex = 2;
                    picker.SelectedIndex = 1;
                    Assert.IsTrue(vm.CanSetProfileDefault);
                    settings.Save(new AppUserSettings { PreferredInstancePath = second, PreferredLaunchMode = "SMAPI" });
                    vm.RefreshFromSettingsAndEnvironment();
                    await vm.HomeProfilesReady;
                    Assert.IsFalse(vm.ShowHomeProfiles);
                    settings.Save(new AppUserSettings { PreferredInstancePath = first, PreferredLaunchMode = "SMAPI" });
                    vm.RefreshFromSettingsAndEnvironment();
                    await vm.HomeProfilesReady;
                    window.UpdateLayout();
                    Assert.AreEqual(2, picker.SelectedIndex);
                    picker.SelectedIndex = 0;
                    var reset = view.GetVisualDescendants().OfType<Button>()
                        .Single(b => ReferenceEquals(b.Command, vm.SetHomeProfileDefaultCommand));
                    Assert.IsTrue(reset.IsEffectivelyEnabled);
                    await vm.SetHomeProfileDefaultCommand.ExecuteAsync(null);
                    Assert.IsFalse(profiles.Read().Any(p => p.IsDefault));
                    Assert.AreEqual(0, picker.SelectedIndex);
                    Assert.IsTrue(vm.CanLaunchGame);
                    return true;
                }
                finally { window.Close(); }
            }, CancellationToken.None);
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task HomeProfilesAreTemporaryUntilSavedAndLaunchInPrivateDirectory()
    {
        var root = Directory.CreateTempSubdirectory("svl-home-profiles-");
        try
        {
            var game = root.CreateSubdirectory("game").FullName;
            var exe = Path.Combine(game, OperatingSystem.IsWindows() ? "StardewModdingAPI.exe" : "StardewModdingAPI");
            File.WriteAllText(exe, "fixture");
            var folder = Directory.CreateDirectory(Path.Combine(game, "Mods", "Code")).FullName;
            File.WriteAllText(Path.Combine(folder, "manifest.json"),
                """{"Name":"Code","UniqueID":"Code","EntryDll":"Code.dll","Version":"1.0"}""");
            var original = Path.Combine(folder, "config.json");
            File.WriteAllText(original, """{"test":true}""");
            var modsPath = Path.Combine(game, "Mods");
            var mods = VersionSettingsPageViewModel.ScanForHomeProfile(modsPath, default);
            var profiles = new ModProfiles(modsPath, root.FullName);
            var p = profiles.Create("Personal", mods, ["Code"]);
            profiles.Create("Temporary", mods, ["Code"]);
            var store = new AppUserSettingsStore(root.CreateSubdirectory("settings").FullName);
            store.Save(new AppUserSettings { PreferredInstancePath = game, PreferredLaunchMode = "SMAPI" });
            var locale = new LocalizationService(store);
            var process = new CaptureLaunch();
            Action duringBackup = () => { };
            LaunchPageViewModel NewPage() => new(new FakeLocator(), process, store, locale, new ImageResourceService(locale))
            {
                FarmDataPath = Path.Combine(root.FullName, "saves"),
                IsFarmInUse = () => { duringBackup(); return false; },
                HomeProfileStorage = root.FullName
            };
            var vm = NewPage();
            vm.RefreshHomeProfiles();
            await vm.HomeProfilesReady;
            Assert.IsTrue(vm.ShowHomeProfiles);
            Assert.AreEqual(0, vm.HomeProfileIndex);
            vm.HomeProfileIndex = 1;
            await vm.SetHomeProfileDefaultCommand.ExecuteAsync(null);
            vm.HomeProfileIndex = 2;
            vm.RefreshHomeProfiles();
            await vm.HomeProfilesReady;
            Assert.AreEqual(2, vm.HomeProfileIndex);
            Assert.AreEqual(p.Key, profiles.Read().Single(x => x.IsDefault).Key);
            vm = NewPage();
            vm.RefreshHomeProfiles();
            await vm.HomeProfilesReady;
            Assert.AreEqual(1, vm.HomeProfileIndex);
            await vm.LaunchGameCommand.ExecuteAsync(null);
            StringAssert.Contains(process.Args, "--mods-path");
            StringAssert.Contains(process.Args, p.Key.ToString("N"));
            Assert.IsFalse(process.Args.Contains(modsPath));
            process.Args = null;
            duringBackup = vm.CancelProfilePreparation;
            await vm.LaunchGameCommand.ExecuteAsync(null);
            Assert.IsNull(process.Args, "Leaving during pre-launch backup must cancel the profile launch.");
            duringBackup = () => { };
            profiles.Edit(p.Key, archive: true);
            process.Args = null;
            await vm.LaunchGameCommand.ExecuteAsync(null);
            Assert.IsNull(process.Args, "A stale profile must never launch the full instance");
            StringAssert.Contains(vm.HomeProfileMessage, "未归档");
            Assert.AreEqual("""{"test":true}""", File.ReadAllText(original));
            store.Save(new AppUserSettings { PreferredInstancePath = game, PreferredLaunchMode = "Vanilla" });
            vm.RefreshFromSettingsAndEnvironment();
            await vm.HomeProfilesReady;
            Assert.IsFalse(vm.ShowHomeProfiles);
        }
        finally { root.Delete(true); }
    }

    private sealed class CaptureLaunch : FakeProcess, IProcessStartService
    {
        public string Args;
        public System.Diagnostics.Process TryStartProcess(string fileName, string arguments, string workingDirectory = null)
        {
            Args = arguments;
            return null;
        }
    }

    [TestMethod]
    public async Task StartupReportShowsIntervalsAndClearsAfterChangingInstance()
    {
        var root = Directory.CreateTempSubdirectory("svl-report-ui-");
        try
        {
            var game = root.CreateSubdirectory("game");
            var other = root.CreateSubdirectory("another");
            var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(AvaloniaUiSmokeTests).Assembly);
            await session.Dispatch<bool>(async () =>
            {
                var store = new AppUserSettingsStore(root.CreateSubdirectory("config").FullName);
                store.Save(new AppUserSettings { PreferredInstancePath = game.FullName });
                var vm = CreateViewModel(store, root.CreateSubdirectory("data").FullName);
                var view = new SVL.Avalonia.Views.VersionSettingsPageView { DataContext = vm };
                var window = new Window { Width = 900, Height = 390, Content = view };
                try
                {
                    window.Show();
                    vm.SwitchToOverview();
                    window.UpdateLayout();
                    var button = view.GetVisualDescendants().OfType<Button>()
                        .Single(b => b.Command == vm.ToggleStartupReportCommand);
                    Assert.IsTrue(button.IsEffectivelyVisible && button.IsEnabled);
                    await vm.ToggleStartupReportCommand.ExecuteAsync(null);
                    Assert.IsTrue(vm.StartupReportOpen);
                    StringAssert.Contains(vm.StartupReportHint, "暂无记录");
                    // Supply a sample directly so the UI test never writes to the user's history.
                    var run = new StartupSample(Guid.NewGuid(), DateTimeOffset.UtcNow, true, true, StartupMode.Profile,
                        new() { [StartupPoint.FirstUpdate] = 750, [StartupPoint.FirstDraw] = 1000 });
                    vm.StartupReport = StartupBreakdown.Describe([run]);
                    window.UpdateLayout();
                    var bars = view.GetVisualDescendants().OfType<ProgressBar>()
                        .Where(b => b.IsEffectivelyVisible && b.DataContext is StartupInterval).ToArray();
                    Assert.AreEqual(2, bars.Length);
                    Assert.AreEqual(75d, bars[0].Value, 0.001);
                    Assert.AreEqual(25d, bars[1].Value, 0.001);
                    Assert.IsTrue(view.GetVisualDescendants().OfType<TextBlock>()
                        .Any(t => t.IsEffectivelyVisible && t.Text == vm.StartupReport.Summary));
                    store.Save(new AppUserSettings { PreferredInstancePath = other.FullName });
                    vm.ReloadFromSettings();
                    Assert.AreEqual(other.FullName, vm.CurrentInstanceFolderPath);
                    Assert.IsFalse(vm.StartupReportOpen);
                    Assert.IsNull(vm.StartupReport);
                    await vm.ToggleStartupReportCommand.ExecuteAsync(null);
                    Assert.IsNull(vm.StartupReport);
                    StringAssert.Contains(vm.StartupReportHint, "暂无记录");
                }
                finally { window.Close(); }
                return true;
            }, CancellationToken.None);
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task ModConfigPanel_BindsFieldsAndKeepsDraftUntilExplicitSave()
    {
        var root = Directory.CreateTempSubdirectory("svl-config-ui-");
        try
        {
            var game = root.CreateSubdirectory("game");
            var folder = game.CreateSubdirectory("Mods/Pack");
            File.WriteAllText(Path.Combine(folder.FullName, "manifest.json"),
                """{"Name":"Example","UniqueID":"test.pack","Version":"1.0","ContentPackFor":{"UniqueID":"Pathoschild.ContentPatcher"}}""");
            const string json = """{"Active":true,"Style":"Blue","Width":4,"Tint":"#00FFFF"}""";
            var path = Path.Combine(folder.FullName, "config.json");
            File.WriteAllText(path, json);
            File.WriteAllText(Path.Combine(folder.FullName, "content.json"),
                """{"ConfigSchema":{"Style":{"AllowValues":"Red, Blue"}}}""");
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
                    var gear = view.GetVisualDescendants().OfType<Button>().Single(b => b.Command == vm.OpenModConfigCommand);
                    Assert.AreSame(vm.Mods.Single(), gear.CommandParameter);
                    Assert.IsTrue(gear.IsEffectivelyVisible && gear.IsHitTestVisible);
                    Assert.IsFalse(gear.GetVisualAncestors().OfType<StackPanel>().Any(p => p.Classes.Contains("rowHoverActions")));
                    var captions = gear.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("modRow"))
                        .GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("actionCaption"))
                        .Select(t => t.Text).ToArray();
                    CollectionAssert.IsSubsetOf(new[] { "详情", "在线详情", "目录", "配置", "查更新", "禁用", "备份", "删除" }, captions);
                    await vm.OpenModConfigCommand.ExecuteAsync(gear.CommandParameter);
                    window.UpdateLayout();
                    Assert.IsTrue(vm.ConfigOpen);
                    Assert.AreEqual(4, vm.ConfigRows.Length);
                    var save = view.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && Equals(b.Content,"保存更改"));
                    Assert.AreSame(vm.SaveConfigCommand, save.Command);
                    Assert.IsFalse(save.IsEnabled);
                    var row = vm.ConfigRows.Single(r => r.IsChoice);
                    var combo = view.GetVisualDescendants().OfType<ComboBox>().Single(c => c.IsEffectivelyVisible && c.DataContext == row);
                    Assert.AreEqual("Blue", combo.SelectedItem);
                    combo.SelectedItem = "Red";
                    Assert.AreEqual("Red", row.Text);
                    Assert.IsTrue(vm.ConfigCanSave);
                    vm.ConfigSearch = "Width";
                    var width = vm.ConfigRows.Single();
                    width.Text = "3.5";
                    Assert.IsTrue(width.Invalid);
                    Assert.IsFalse(vm.ConfigCanSave);
                    width.ResetCommand.Execute(null);
                    Assert.IsTrue(vm.ConfigCanSave);
                    row.ResetCommand.Execute(null);
                    Assert.IsFalse(vm.ConfigCanSave);
                    Assert.AreEqual(json, File.ReadAllText(path));
                    await vm.CloseConfigCommand.ExecuteAsync(null);
                    Assert.IsFalse(vm.ConfigOpen);
                }
                finally { window.Close(); }
                return true;
            }, CancellationToken.None);
        }
        finally { root.Delete(true); }
    }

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
                    var controls = view.GetVisualDescendants().OfType<Button>().ToList();
                    Assert.AreSame(vm.AnalyzeDependenciesCommand, controls.Single(b => Equals(b.Content, "依赖分析")).Command);
                    Assert.AreSame(vm.RollbackLastInstallCommand, controls.Single(b => Equals(b.Content, "回滚上次安装")).Command);
                    await vm.AnalyzeDependenciesCommand.ExecuteAsync(null);
                    Assert.IsTrue(vm.ShowDependencyMap);
                    StringAssert.Contains(vm.DependencyDescription, "Test.Framework");
                    Assert.IsFalse(vm.DependencyDescription.Contains("Optional.Lib"));
                    vm.DependencyFilter = "no such mod";
                    Assert.AreEqual(0, vm.DependencyChoices.Length);
                    vm.DependencyFilter = "TEST.PACK";
                    Assert.AreEqual(1, vm.DependencyChoices.Length);
                    StringAssert.Contains(vm.DependencyDescription, "缺失");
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
