#nullable enable
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Avalonia.Platform.Storage;
using SVL.Avalonia.Models;
using SVL.Avalonia.Services;
using SVL.Avalonia.ViewModels;

namespace SVL.Migration.Tests;

[TestClass]
[DoNotParallelize]
public sealed class PlatformDialogBridgeTests
{
    [TestMethod]
    public async Task SharedDialogService_UsesSingleViewBridgeWithoutConstructingDesktopWindows()
    {
        var previous = DialogService.PlatformDialogBridge;
        var bridge = new FakeBridge();
        DialogService.PlatformDialogBridge = bridge;
        try
        {
            var dialog = new DialogService();
            await Assert.ThrowsExceptionAsync<OperationCanceledException>(() =>
                dialog.ShowConfirmAsync("已离开页面", "不应再打开确认框", new CancellationToken(true)));
            Assert.AreEqual(0, bridge.Calls.Count);
            Assert.IsTrue(await dialog.ShowConfirmAsync("删除前确认", "是否删除？"));
            Assert.AreEqual("版本A", await dialog.ShowInputAsync("重命名", "新名称", "版本A"));
            await dialog.ShowMessageAsync("完成", "已更新");
            var login = await dialog.ShowNexusLoginAsync("", "", "", "", "", 0,
                new NexusAuthService(), new NexusOAuthService());
            Assert.AreEqual("test-user", login?.UserName);
            var target = await dialog.ShowModInstallTargetDialogAsync([("实例", "/game")]);
            Assert.AreEqual("/game", target.SelectedPath);
            Assert.AreEqual("/selected/mod.zip", await dialog.PickModpackFileAsync());
            var staging = await dialog.SaveFilePathAsync("另存为", "mod.zip");
            Assert.AreEqual("/staging/mod.zip", staging);
            Assert.AreEqual("content://fixture", await dialog.CompleteSaveFilePathAsync(staging!));
            CollectionAssert.AreEqual(new[] { "confirm", "input", "message", "nexus", "target", "file", "save", "finish" },
                bridge.Calls.ToArray());
        }
        finally
        {
            DialogService.PlatformDialogBridge = previous;
        }
    }

    private sealed class FakeBridge : IPlatformDialogBridge
    {
        public List<string> Calls { get; } = [];
        public Task<bool> ShowConfirmAsync(string title, string message)
        {
            Calls.Add("confirm");
            return Task.FromResult(true);
        }
        public Task<string?> ShowInputAsync(string title, string message, string defaultValue)
        {
            Calls.Add("input");
            return Task.FromResult<string?>(defaultValue);
        }
        public Task ShowMessageAsync(string title, string message)
        {
            Calls.Add("message");
            return Task.CompletedTask;
        }
        public Task<NexusLoginResult?> ShowNexusLoginAsync(NexusLoginDialogViewModel model)
        {
            Calls.Add("nexus");
            return Task.FromResult<NexusLoginResult?>(new NexusLoginResult { UserName = "test-user" });
        }
        public Task<ModInstallTargetDialogResult> ShowModInstallTargetDialogAsync(
            IReadOnlyList<(string DisplayName, string TargetPath)> targets,
            string title, string? selectedPath, string? message)
        {
            Calls.Add("target");
            return Task.FromResult(new ModInstallTargetDialogResult(
                ModInstallTargetDialogAction.Confirm, targets[0].TargetPath));
        }
        public Task<string?> PickFilePathAsync(string title, IReadOnlyList<FilePickerFileType>? types = null)
        {
            Calls.Add("file");
            return Task.FromResult<string?>("/selected/mod.zip");
        }
        public Task<string?> PickSaveFilePathAsync(string title, string suggestedFileName,
            IReadOnlyList<FilePickerFileType>? types = null)
        {
            Calls.Add("save");
            return Task.FromResult<string?>("/staging/mod.zip");
        }
        public Task<string> CompleteSaveFilePathAsync(string localPath)
        {
            Calls.Add("finish");
            return Task.FromResult("content://fixture");
        }
    }
}
