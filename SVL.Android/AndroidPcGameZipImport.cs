using Avalonia.Platform.Storage;
using SVL.Avalonia.Services;
using SVL.Avalonia.ViewModels;
using SVL.Core.Platform.IO;

namespace SVL.Android;

/// <summary>版本选择页与下载页共用的 ZIP 选择、校验和实例登记流程。</summary>
internal sealed class AndroidPcGameZipImport(
    MainWindowViewModel shell,
    AppUserSettingsStore settingsStore,
    InstanceRegistryStore registry,
    Func<IStorageProvider?> getStorageProvider,
    string gamesRoot)
{
    private bool _busy;

    public async Task RunAsync(Action<string> reportStatus)
    {
        if (_busy)
        {
            reportStatus("已有 PC 游戏 ZIP 正在导入。");
            return;
        }

        _busy = true;
        var reportProgress = true;
        string result;
        try
        {
            using var file = await PickZipAsync();
            if (file is null) return;
            reportStatus("正在校验并导入 PC 游戏 ZIP…");
            await using var source = await file.OpenReadAsync();
            var progress = new Progress<string>(message =>
            {
                if (reportProgress) reportStatus(message);
            });
            var path = await Task.Run(() => GameArchiveImporter.ImportZipAsync(source, gamesRoot, progress));
            reportProgress = false;
            if (!registry.TryAddManualInstance("Stardew Valley", path))
                throw new IOException("游戏已解压，实例登记失败。请在版本选择页刷新后检查。");

            var settings = settingsStore.Load();
            settings.PreferredInstancePath = path;
            settings.InstanceName = "Stardew Valley";
            settings.PreferredLaunchMode = "Vanilla";
            settings.AndroidSelectedPackageName = string.Empty;
            settings.AndroidRuntimeMode = "PcVanilla";
            settingsStore.Save(settings);
            shell.InstancesPage.RefreshFromSettingsChange();
            var entry = shell.InstancesPage.PathEntries.FirstOrDefault(item =>
                item.Instances.Any(instance => string.Equals(instance.Path, path, StringComparison.Ordinal)));
            if (entry is not null)
            {
                shell.InstancesPage.SelectedPathEntry = entry;
                shell.InstancesPage.SelectedInstance = shell.InstancesPage.SelectedPathInstances.FirstOrDefault(instance =>
                    string.Equals(instance.Path, path, StringComparison.Ordinal));
            }

            shell.LaunchPage.RefreshFromSettingsAndEnvironment();
            result = "PC 游戏已导入，可在版本选择页查看。运行取决于 Android PC 宿主的支持。";
        }
        catch (Exception ex)
        {
            result = "PC 游戏导入失败。" + ex.Message;
        }
        finally
        {
            reportProgress = false;
            _busy = false;
        }

        reportStatus(result);
        if (DialogService.PlatformDialogBridge is { } bridge)
            await bridge.ShowMessageAsync("导入 PC 游戏 ZIP", result);
    }

    private async Task<IStorageFile?> PickZipAsync()
    {
        var storage = getStorageProvider();
        if (storage is null || !storage.CanOpen)
            throw new IOException("当前设备未提供系统文件选择器。");

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择正版 PC 游戏 ZIP",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("ZIP 压缩包")
            {
                Patterns = ["*.zip"],
                MimeTypes = ["application/zip", "application/x-zip-compressed", "application/octet-stream"]
            }]
        });
        return files.FirstOrDefault();
    }
}
