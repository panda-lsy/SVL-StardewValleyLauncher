using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SVL.Avalonia.Services;

namespace SVL.Avalonia.ViewModels;

public partial class DownloadPageViewModel
{
    public bool ShowAndroidSmapiPreparation => IsSmapiCategory && PlatformAndroidSmapi.Current is not null;
    public bool ShowDesktopSmapiCatalog => IsSmapiCategory && PlatformAndroidSmapi.Current is null;
    public AndroidSmapiPreparationViewModel AndroidSmapi { get; } = new();
}

public sealed partial class AndroidSmapiPreparationViewModel : ObservableObject
{
    [ObservableProperty]
    private bool _androidSmapiBusy;

    [ObservableProperty]
    private string _androidSmapiStatus = string.Empty;

    [RelayCommand]
    private Task InspectAndroidSmapiGameAsync() => CheckOrPrepareAndroidSmapiAsync(prepare: false);

    [RelayCommand]
    private Task PrepareAndroidSmapiAsync() => CheckOrPrepareAndroidSmapiAsync(prepare: true);

    private async Task CheckOrPrepareAndroidSmapiAsync(bool prepare)
    {
        if (AndroidSmapiBusy || PlatformAndroidSmapi.Current is not { } service) return;
        AndroidSmapiBusy = true;
        AndroidSmapiStatus = prepare ? "请选择 Android SMAPI ZIP，随后将校验并准备运行文件…" : "正在检查游戏分包和已准备的文件…";
        try
        {
            AndroidSmapiStatus = (prepare
                ? await service.PrepareAsync(CancellationToken.None)
                : await service.InspectAsync(CancellationToken.None)) ?? "已取消选择 SMAPI ZIP。";
        }
        catch (OperationCanceledException) { AndroidSmapiStatus = "已取消。"; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or
            InvalidOperationException or UnauthorizedAccessException)
        {
            AndroidSmapiStatus = ex.Message;
        }
        finally { AndroidSmapiBusy = false; }
    }

    [RelayCommand]
    private void OpenAndroidSmapiRelease()
    {
        try { DialogService.PlatformDialogBridge?.OpenBrowser(PlatformAndroidSmapi.ReleaseUrl); }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            AndroidSmapiStatus = "打开上游发布页失败。";
        }
    }
}
