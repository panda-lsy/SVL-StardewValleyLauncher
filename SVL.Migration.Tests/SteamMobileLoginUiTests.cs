#nullable enable
using System.Runtime.CompilerServices;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Headless;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Controls;
using SVL.Avalonia.Services;
using SVL.Avalonia.ViewModels;
using SVL.Avalonia.Models;
using SVL.Core.Platform.Abstractions;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class SteamMobileLoginUiTests
{
    [TestMethod]
    public async Task AccountLoginSubmitsInlineSecretsAndClearsThem()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(AvaloniaUiSmokeTests).Assembly);
        await session.Dispatch(async () =>
        {
            var oldBridge = SteamMobileDepotBridge.Current;
            var bridge = new FakeBridge();
            SteamMobileDepotBridge.Current = bridge;
            try
            {
                // 只测认证交互，避免下载页构造函数访问真实配置和网络。
                var vm = (DownloadPageViewModel)RuntimeHelpers.GetUninitializedObject(typeof(DownloadPageViewModel));
                vm.SteamMobileUsername = "synthetic-user";
                vm.SteamMobilePassword = "synthetic-password";
                var login = vm.LoginSteamMobileCredentialsCommand.ExecuteAsync("code");
                await WaitForPromptAsync(vm);
                Assert.IsTrue(bridge.CredentialsMatched);
                Assert.IsTrue(bridge.PreferCode);
                Assert.AreEqual(string.Empty, vm.SteamMobilePassword);
                vm.SteamMobileGuardCode = " synthetic-code ";
                Assert.IsFalse(vm.CanSubmitSteamMobileGuardCode);
                vm.SteamMobileGuardCode = "TST12";
                vm.SubmitSteamMobileGuardCodeCommand.Execute(null);
                await login;
                Assert.IsTrue(bridge.CodeMatched);
                Assert.IsTrue(vm.SteamMobileLoggedIn);
                Assert.AreEqual(1, bridge.VersionLoads);
                Assert.AreEqual(123UL, vm.SelectedSteamMobileVersion?.ManifestId);
                Assert.AreEqual("test-games/game-steam-123", vm.SteamMobileInstallPath);
                Assert.IsTrue(vm.CanInstallSteamMobileGame);
                Assert.IsFalse(vm.SteamMobileGuardCodePending);
                Assert.AreEqual(string.Empty, vm.SteamMobilePassword);
                Assert.AreEqual(string.Empty, vm.SteamMobileGuardCode);
            }
            finally { SteamMobileDepotBridge.Current = oldBridge; }
            return true;
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task CancellingGuardPromptClearsInputsAndStopsLogin()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(AvaloniaUiSmokeTests).Assembly);
        await session.Dispatch(async () =>
        {
            var oldBridge = SteamMobileDepotBridge.Current;
            SteamMobileDepotBridge.Current = new FakeBridge();
            try
            {
                var vm = (DownloadPageViewModel)RuntimeHelpers.GetUninitializedObject(typeof(DownloadPageViewModel));
                vm.SteamMobileUsername = "synthetic-user";
                vm.SteamMobilePassword = "synthetic-password";
                var login = vm.LoginSteamMobileCredentialsCommand.ExecuteAsync("code");
                await WaitForPromptAsync(vm);
                vm.SteamMobileGuardCode = "TST12";
                vm.CancelSteamMobileOperationCommand.Execute(null);
                await login;
                Assert.IsFalse(vm.SteamMobileBusy);
                Assert.IsFalse(vm.SteamMobileGuardCodePending);
                Assert.IsFalse(vm.SteamMobileLoggedIn);
                Assert.AreEqual(string.Empty, vm.SteamMobileGuardCode);
            }
            finally { SteamMobileDepotBridge.Current = oldBridge; }
            return true;
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task RestoreLoginLoadsVersionsWithoutPromptingForSecrets()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(AvaloniaUiSmokeTests).Assembly);
        await session.Dispatch(async () =>
        {
            var oldBridge = SteamMobileDepotBridge.Current;
            var bridge = new FakeBridge { CanRestore = true };
            SteamMobileDepotBridge.Current = bridge;
            try
            {
                var vm = (DownloadPageViewModel)RuntimeHelpers.GetUninitializedObject(typeof(DownloadPageViewModel));
                await vm.ReconnectSteamMobileCommand.ExecuteAsync(null);
                Assert.IsTrue(vm.SteamMobileLoggedIn);
                Assert.AreEqual(1, bridge.VersionLoads);
                Assert.IsTrue(vm.CanInstallSteamMobileGame);
                Assert.IsFalse(bridge.CredentialsMatched);
            }
            finally { SteamMobileDepotBridge.Current = oldBridge; }
            return true;
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task GameTransfer_ContinuesAcrossCategoryChangeAndTaskPauseResumesSameRecord()
    {
        var root = Directory.CreateTempSubdirectory("svl-steam-game-task-").FullName;
        try
        {
            var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(AvaloniaUiSmokeTests).Assembly);
            await session.Dispatch(async () =>
            {
                var oldBridge = SteamMobileDepotBridge.Current;
                var oldPreparation = PlatformAndroidSmapi.Current;
                var bridge = new FakeBridge { CanRestore = true, InstallRoot = root };
                SteamMobileDepotBridge.Current = bridge;
                PlatformAndroidSmapi.Current = new FakePreparation();
                try
                {
                    var store = new AppUserSettingsStore(Path.Combine(root, "settings"));
                    var localization = new LocalizationService(store);
                    var locator = new TestGameLocator();
                    var parser = new NxmLinkParser();
                    var http = new HttpDownloadService(store);
                    var nexus = new NexusModDownloadResolverService();
                    var installer = new SVL.Avalonia.Services.SmapiInstallService();
                    var downloadInstaller = new DownloadInstallService(locator);
                    var browser = new BrowserDownloadFallbackService(parser, new ExternalProcessService());
                    var catalog = new RemoteCatalogService(store);
                    var modpack = new ModpackInstallService(locator, installer, http, catalog, store, nexus, parser, browser);
                    var collection = new CollectionInstallService(locator, installer, http, catalog, store, nexus, parser, browser, modpack, downloadInstaller);
                    var registry = new InstanceRegistryStore(Path.Combine(root, "registry"));
                    var vm = new DownloadPageViewModel(localization, new ImageResourceService(localization), parser,
                        locator, store, new DialogService(), http, nexus, downloadInstaller, installer, browser, catalog,
                        new DownloadTaskStateStore(), new RetryDiffReportService(), modpack, collection, registry,
                        Path.Combine(root, "app-data"));
                    vm.SelectedCategory = DownloadCategory.Game;
                    await vm.ReconnectSteamMobileCommand.ExecuteAsync(null);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));

                    var first = vm.DownloadSteamMobileCommand.ExecuteAsync(null);
                    while (vm.DownloadTasks.Count == 0 || vm.DownloadTasks[0].Progress < 25)
                        await Task.Delay(10, timeout.Token);
                    var task = vm.DownloadTasks.Single();
                    Assert.AreEqual(DownloadTaskKind.SteamGame, task.TaskKind);
                    Assert.AreEqual(DownloadTaskState.Downloading, task.TaskState);

                    vm.SelectedCategory = DownloadCategory.Smapi;
                    bridge.AdvanceDownload();
                    while (task.Progress < 50) await Task.Delay(10, timeout.Token);
                    Assert.IsFalse(first.IsCompleted);
                    Assert.IsTrue(vm.SteamMobileDownloading);
                    Assert.AreEqual(1, bridge.DownloadCalls);
                    var tasksPage = new TaskStatusPageViewModel();
                    tasksPage.SyncTasks(vm.DownloadTasks);
                    tasksPage.SetCurrentTask(task);
                    tasksPage.CancelTaskRequested += item => vm.CancelTaskCommand.Execute(item);
                    tasksPage.CancelTaskCommand.Execute(task);
                    await first.WaitAsync(timeout.Token);
                    Assert.AreEqual(DownloadTaskState.Cancelled, task.TaskState);
                    Assert.IsFalse(vm.SteamMobileDownloading);
                    Assert.IsNull(task.CancelRequested);

                    vm.SelectedCategory = DownloadCategory.Game;
                    bridge.CompleteOnNextDownload = true;
                    await vm.DownloadSteamMobileCommand.ExecuteAsync(null).WaitAsync(timeout.Token);
                    Assert.AreSame(task, vm.DownloadTasks.Single());
                    Assert.AreEqual(DownloadTaskState.Completed, task.TaskState);
                    Assert.AreEqual(100, task.Progress);
                    Assert.AreEqual(2, bridge.DownloadCalls);
                    Assert.AreEqual(1, registry.LoadManualInstances().Count);
                }
                finally
                {
                    SteamMobileDepotBridge.Current = oldBridge;
                    PlatformAndroidSmapi.Current = oldPreparation;
                }
                return true;
            }, CancellationToken.None);
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class TestGameLocator : IGameInstallPathLocator
    {
        public string? TryLocateSteamStardewPath() => null;
        public string? TryLocateGogStardewPath() => null;
    }

    private sealed class FakePreparation : IAndroidSmapiPreparation
    {
        public Task<string> InspectAsync(CancellationToken token) => Task.FromResult("");
        public Task<string?> PrepareAsync(CancellationToken token) => Task.FromResult<string?>(null);
    }

    [TestMethod]
    public void SecretInputKeepsAutomationNameAndHidesTypedValue()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(AvaloniaUiSmokeTests).Assembly);
        session.Dispatch(() =>
        {
            var input = new SteamSecretTextBox { Text = "synthetic-password" };
            global::Avalonia.Automation.AutomationProperties.SetName(input, "Steam 密码");
            var peer = ControlAutomationPeer.CreatePeerForElement(input);
            Assert.AreEqual("Steam 密码", peer.GetName());
            Assert.IsNull(peer.GetProvider<IValueProvider>());
            Assert.AreEqual(0, peer.GetChildren().Count);
            Assert.AreEqual('•', input.PasswordChar);
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static async Task WaitForPromptAsync(DownloadPageViewModel vm)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!vm.SteamMobileGuardCodePending)
            await Task.Delay(20, timeout.Token);
    }

    private sealed class FakeBridge : ISteamMobileDepotBridge
    {
        public bool CredentialsMatched { get; private set; }
        public bool PreferCode { get; private set; }
        public bool CodeMatched { get; private set; }
        public bool CanRestore { get; set; }
        public bool IsLoggedIn { get; private set; }
        public int VersionLoads { get; private set; }
        public bool TryOpenSteamApp() => false;
        public void SignOut() => IsLoggedIn = false;
        public Task<bool> RestoreSessionAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(IsLoggedIn = CanRestore);
        }
        public Task<IReadOnlyList<SteamMobileGameVersion>> GetWindowsGameVersionsAsync(CancellationToken token)
        {
            VersionLoads++;
            return Task.FromResult<IReadOnlyList<SteamMobileGameVersion>>(
                [new(123UL, "公开版本"), new(456UL, "旧版分支")]);
        }
        public string? InstallRoot { get; set; }
        public bool CompleteOnNextDownload { get; set; }
        public int DownloadCalls { get; private set; }
        private readonly TaskCompletionSource _advance = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void AdvanceDownload() => _advance.TrySetResult();
        public string GetWindowsGameInstallPath(SteamMobileGameVersion version) =>
            InstallRoot is null ? $"test-games/game-steam-{version.ManifestId}" :
                Path.Combine(InstallRoot, $"game-steam-{version.ManifestId}");

        public async Task<SteamMobileDepotDownloadResult> DownloadWindowsGameAsync(
            SteamMobileGameVersion version, Action<SteamMobileDownloadProgress> progress, CancellationToken token)
        {
            DownloadCalls++;
            if (!CompleteOnNextDownload)
            {
                progress(new(25, 100, "test") { ActiveTransfers = 1, NetworkBytesPerSecond = 25 });
                await _advance.Task.WaitAsync(token);
                progress(new(50, 100, "test") { ActiveTransfers = 1, NetworkBytesPerSecond = 25 });
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            var destination = GetWindowsGameInstallPath(version);
            Directory.CreateDirectory(destination);
            return new(destination, version.ManifestId, 1);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<SteamMobileNetworkCheckResult> CheckNetworkAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<SteamMobileDepotDownloadResult> DownloadWindowsGameAsync(Action<SteamMobileDownloadProgress> progress, CancellationToken token) => throw new NotSupportedException();
        public Task<string> LoginWithQrAsync(Action<string> challenge, Action<string> status, CancellationToken token) => throw new NotSupportedException();
        public async Task<string> LoginWithCredentialsAsync(string username, string password, bool preferGuardCode,
            Func<SteamMobileGuardPrompt, CancellationToken, Task<string>> requestGuardCode,
            Action<string> statusChanged, CancellationToken token)
        {
            CredentialsMatched = username == "synthetic-user" && password == "synthetic-password";
            PreferCode = preferGuardCode;
            var code = await requestGuardCode(new SteamMobileGuardPrompt(false, false), token);
            CodeMatched = code == "TST12";
            IsLoggedIn = true;
            return "synthetic-user";
        }
    }
}
