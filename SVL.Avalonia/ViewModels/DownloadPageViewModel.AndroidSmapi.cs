using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SVL.Avalonia.Services;
using SVL.Avalonia.Models;
using Avalonia.Threading;
using SVL.Core.Platform.Abstractions;

namespace SVL.Avalonia.ViewModels;

public partial class DownloadPageViewModel
{
    public bool ShowAndroidSmapiPreparation => IsSmapiCategory && PlatformAndroidSmapi.Current is not null;
    public bool ShowDesktopSmapiCatalog => IsSmapiCategory && PlatformAndroidSmapi.Current is null;
    public AndroidSmapiPreparationViewModel AndroidSmapi { get; } = new();
    public event Action<AndroidSmapiDetailsViewModel>? OpenAndroidSmapiDetailsRequested;
    private bool _androidSmapiOnlineBusy;
    private AndroidSmapiDetailsViewModel? _androidNexusDetails, _androidGithubDetails;

    internal async Task<IReadOnlyList<AndroidSmapiRelease>> LoadAndroidSmapiReleasesAsync(bool nexus)
    {
        if (!nexus)
            return await AndroidSmapiReleaseCatalog.LoadGithubAsync(CancellationToken.None);
        var details = await _remoteCatalogService.GetResourceDetailsAsync(new CatalogResourceIdentity(
            PlatformAndroidSmapi.NexusModId, "SMAPI for Android", CatalogSource.NexusMods, false, ""));
        return AndroidSmapiReleaseCatalog.ParseNexus(details.DownloadOptions);
    }

    internal bool IsAndroidSmapiNxm(string? link) => !string.IsNullOrWhiteSpace(link) &&
        PlatformAndroidSmapi.Current is not null && _nxmLinkParser.TryParse(link, out var info, out _) &&
        info.ResourceType == NxmResourceType.ModFile && info.GameDomain == "stardewvalley" &&
        info.ModId == PlatformAndroidSmapi.NexusModId;

    internal async Task<string> DownloadAndroidSmapiAsync(AndroidSmapiRelease release, Action<int, string> progress)
    {
        if (_androidSmapiOnlineBusy || PlatformAndroidSmapi.Current is not { } preparation)
            return "已有安卓版安装任务，或当前平台不支持在线准备。";
        if (release.Source == "github" && !AndroidSmapiReleaseCatalog.IsGithubAsset(release.DownloadUrl) ||
            release.Source == "nexus" && release.FileId <= 0 ||
            release.Source is not ("github" or "nexus"))
            return "无效的 Android SMAPI 发布文件。";
        _androidSmapiOnlineBusy = true;
        using var cts = new CancellationTokenSource();
        DownloadTaskItem? task = null;
        string? folder = null;
        var terminal = DownloadTaskState.Failed;
        var status = "准备失败，请重新选择发布文件。";
        var tooLarge = false;
        try
        {
            progress(0, "正在检查 Android 游戏及构建版本…");
            var target = await preparation.GetDownloadTargetAsync(cts.Token);
            if (!await _dialogService.ShowConfirmAsync("下载并准备 Android SMAPI",
                $"{release.Name}\n目标：{target.DisplayName} {target.Version}（构建 {target.BuildCode}）\n只准备私有运行文件，不替换系统游戏 APK，也不启用原生 SMAPI 启动。"))
                return "已取消安装确认。";

            task = new DownloadTaskItem
            {
                Name = "Android SMAPI · " + release.Name,
                TaskKind = DownloadTaskKind.AndroidSmapi,
                TaskAction = DownloadTaskAction.SaveOnly,
                SourcePlatform = release.Source == "github" ? "GitHub" : "NexusMods",
                SourceModId = release.Source == "nexus" ? PlatformAndroidSmapi.NexusModId : null,
                SourceFileId = release.Source == "nexus" ? release.FileId : null,
                CanCancel = true,
                CanRetry = false,
                CancelRequested = () => cts.Cancel()
            };
            task.SetState(DownloadTaskState.Resolving, "正在解析安卓版下载地址");
            RegisterExternalTask(task, task.Status);
            TaskStateChanged?.Invoke(task);
            var url = release.DownloadUrl;
            if (release.Source == "nexus")
            {
                progress(0, "正在获取 Nexus 下载授权；非会员请按浏览器提示确认。");
                var resolved = await ResolveNexusTaskSourceAsync(task, cts.Token);
                if (!resolved.IsSuccess || !resolved.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("未获得有效的 Android SMAPI ZIP 下载地址。");
                url = resolved.DownloadUrl;
            }
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https")
                throw new InvalidDataException("下载地址无效。");
            folder = Path.Combine(Path.GetTempPath(), "SVL", "android-smapi-online", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var zip = Path.Combine(folder, "android-smapi.zip");
            SetSteamGameTaskState(task, DownloadTaskState.Downloading, "正在下载 Android SMAPI ZIP");
            var acceptingProgress = true;
            await _httpDownloadService.DownloadAsync(url!, zip, 1, snapshot =>
            {
                if (snapshot.TotalBytes > AndroidSmapiReleaseCatalog.MaxZipBytes ||
                    snapshot.DownloadedBytes > AndroidSmapiReleaseCatalog.MaxZipBytes)
                {
                    tooLarge = true;
                    cts.Cancel();
                    return;
                }
                Dispatcher.UIThread.Post(() =>
                {
                    if (!acceptingProgress || task.IsFinished) return;
                    task.Progress = Math.Min(95, DownloadProgressCalculator.ToDisplayPercent(snapshot));
                    task.DownloadedSizeText = FormatSize(snapshot.DownloadedBytes);
                    task.TotalSizeText = FormatSize(snapshot.TotalBytes);
                    task.SpeedText = double.IsFinite(snapshot.BytesPerSecond) && snapshot.BytesPerSecond > 0
                        ? FormatSize((long)snapshot.BytesPerSecond) + "/s" : "";
                    progress(task.Progress, $"下载中 · {task.DownloadedSizeText} / {task.TotalSizeText}");
                });
            }, cts.Token);
            acceptingProgress = false;
            if (new FileInfo(zip).Length > AndroidSmapiReleaseCatalog.MaxZipBytes)
                throw new InvalidDataException("Android SMAPI ZIP 超过 24 MiB 限制。");
            cts.Token.ThrowIfCancellationRequested();
            task.Progress = 95;
            SetSteamGameTaskState(task, DownloadTaskState.Installing, "正在校验并准备 Android SMAPI 运行文件");
            progress(95, task.Status);
            status = await preparation.PrepareDownloadedAsync(zip, target, cts.Token);
            terminal = DownloadTaskState.Completed;
            task.Progress = 100;
            progress(100, status);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            terminal = tooLarge ? DownloadTaskState.Failed : DownloadTaskState.Cancelled;
            status = tooLarge ? "Android SMAPI ZIP 超过 24 MiB 限制。" : "已取消 Android SMAPI 下载或准备。";
        }
        catch (Exception ex)
        {
            // Never expose signed CDN/NXM URLs or authentication values in persisted history.
            status = ex is HttpRequestException or OperationCanceledException ? "下载请求失败或超时，请检查网络或登录后重试。" :
                "Android SMAPI 准备失败：" + (ex is InvalidDataException or NotSupportedException ? ex.Message : ex.GetType().Name);
        }
        finally
        {
            if (task is not null)
            {
                FinishSteamGameTask(task, terminal, status);
            }
            if (folder is not null)
                try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            _androidSmapiOnlineBusy = false;
        }
        return status;
    }

    // PC details retain the existing catalog/download pipeline. Native Android
    // releases are separate upstream packages and must never be sent to that installer.
    [RelayCommand]
    private void OpenMobileSmapiSource(string? source)
    {
        switch (source)
        {
            case "curseforge":
                OpenStructuredDetailsRequested?.Invoke(BuildSmapiPlaceholderItem("curseforge").Identity);
                break;
            case "nexusmods":
                OpenStructuredDetailsRequested?.Invoke(BuildSmapiPlaceholderItem("nexusmods").Identity);
                break;
            case "github":
                OpenStructuredDetailsRequested?.Invoke(BuildSmapiPlaceholderItem("github").Identity);
                break;
            case "android-nexus":
            case "android-github":
                var details = source == "android-nexus"
                    ? _androidNexusDetails ??= new AndroidSmapiDetailsViewModel(this, true)
                    : _androidGithubDetails ??= new AndroidSmapiDetailsViewModel(this, false);
                OpenAndroidSmapiDetailsRequested?.Invoke(details);
                if (details.Releases.Count == 0) _ = details.RefreshAsync();
                break;
        }
    }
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
    private async Task ProbeNativeHostAsync()
    {
        if (AndroidSmapiBusy || PlatformAndroidSmapi.Current is not { } service) return;
        AndroidSmapiBusy = true;
        try { AndroidSmapiStatus = await service.ProbeNativeHostAsync(CancellationToken.None); }
        catch (Exception ex) { AndroidSmapiStatus = "宿主诊断未启动：" + ex.GetType().Name; }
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
