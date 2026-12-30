using Avalonia.Platform.Storage;
using SVL.Avalonia.Models;
using SVL.Avalonia.ViewModels;

namespace SVL.Avalonia.Services;

/// <summary>
/// 仅在缺少桌面 Window 的单视图平台安装；调用方继续使用既有 DialogService，
/// 不需为 Android 复制另一套 ViewModel 或业务逻辑。
/// </summary>
public interface IPlatformDialogBridge
{
    Task<bool> ShowConfirmAsync(string title, string message);
    Task<bool> ShowConfirmAsync(string title, string message, System.Threading.CancellationToken token) =>
        ShowConfirmAsync(title, message).WaitAsync(token);
    Task<string?> ShowInputAsync(string title, string message, string defaultValue);
    Task<string?> EditModValueAsync(string label, string value, bool integer, CancellationToken token) =>
        ShowInputAsync(label, "填写后仍需保存配置。", value).WaitAsync(token);
    Task ShowMessageAsync(string title, string message);
    Task<string?> PickGamePathAsync(string title, string description, string currentPath) =>
        ShowInputAsync(title, description, currentPath);

    void OpenBrowser(string url) => throw new NotSupportedException("当前平台不支持打开浏览器。");
    Task<bool> OpenFolderAsync(string folderPath) => Task.FromResult(false);
    Task<(string PackageName, string Label)?> PickDefaultFileManagerAsync(string? currentPackage) =>
        Task.FromResult<(string PackageName, string Label)?>(null);
    Task<NexusLoginResult?> ShowNexusLoginAsync(NexusLoginDialogViewModel model) =>
        Task.FromResult<NexusLoginResult?>(null);
    Task<ModInstallTargetDialogResult> ShowModInstallTargetDialogAsync(
        IReadOnlyList<(string DisplayName, string TargetPath)> targets,
        string title, string? selectedPath, string? message) =>
        Task.FromResult(new ModInstallTargetDialogResult(ModInstallTargetDialogAction.Cancel));
    Task<string?> PickFilePathAsync(string title, IReadOnlyList<FilePickerFileType>? types = null) =>
        Task.FromResult<string?>(null);
    Task<string?> PickSaveFilePathAsync(string title, string suggestedFileName,
        IReadOnlyList<FilePickerFileType>? types = null) => Task.FromResult<string?>(null);
    Task<string> CompleteSaveFilePathAsync(string localPath) => Task.FromResult(localPath);
    void ReleasePickedFile(string path) { }
}
