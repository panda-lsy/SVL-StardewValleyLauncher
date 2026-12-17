using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SVL.Avalonia.Services;

namespace SVL.Avalonia.ViewModels;

public sealed partial class AndroidSmapiDetailsViewModel(DownloadPageViewModel owner, bool nexus) : ObservableObject
{
    public string Title => nexus ? "SMAPI Android · NexusMods" : "SMAPI Android · GitHub";
    public string SourceUrl => nexus ? PlatformAndroidSmapi.NexusUrl : PlatformAndroidSmapi.ReleaseUrl;
    public bool IsNexus => nexus;
    public ObservableCollection<AndroidSmapiRelease> Releases { get; } = [];
    [ObservableProperty] private AndroidSmapiRelease? _selectedRelease;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isInstalling;
    [ObservableProperty] private string _status = "正在获取安卓版发布文件…";
    [ObservableProperty] private int _progress;
    public bool CanInstall => !IsInstalling && !IsLoading && SelectedRelease is not null;
    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(CanInstall));
    partial void OnIsInstallingChanged(bool value) => OnPropertyChanged(nameof(CanInstall));
    partial void OnSelectedReleaseChanged(AndroidSmapiRelease? value) => OnPropertyChanged(nameof(CanInstall));

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsLoading || IsInstalling) return;
        IsLoading = true;
        Status = "正在读取上游文件列表…";
        try
        {
            var releases = await owner.LoadAndroidSmapiReleasesAsync(nexus);
            Releases.Clear();
            foreach (var release in releases) Releases.Add(release);
            SelectedRelease = Releases.FirstOrDefault();
            Status = Releases.Count == 0
                ? (nexus ? "暂无可用文件，请在设置中登录 Nexus 后刷新，或查看来源。" : "上游没有可下载的 ZIP，请查看来源。")
                : nexus ? $"找到 {Releases.Count} 个文件。非会员可能需要浏览器确认下载。" :
                  $"找到 {Releases.Count} 个 ZIP 资产。仅列出真正上传的安装包，无资产的发布不提供直链。";
        }
        catch (Exception) { Status = "获取文件失败，请检查网络或 Nexus 登录后刷新。"; }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    private async Task DownloadAndInstallAsync()
    {
        if (!CanInstall || SelectedRelease is not { } release) return;
        IsInstalling = true;
        Progress = 0;
        try { Status = await owner.DownloadAndroidSmapiAsync(release, (p, s) => { Progress = p; Status = s; }); }
        finally { IsInstalling = false; }
    }

    [RelayCommand]
    private void OpenSource()
    {
        try { DialogService.PlatformDialogBridge?.OpenBrowser(SourceUrl); }
        catch { Status = "无法打开来源，请手动访问上游发布页。"; }
    }
}
