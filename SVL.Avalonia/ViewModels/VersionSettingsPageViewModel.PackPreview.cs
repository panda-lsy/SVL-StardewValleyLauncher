using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.Input;
using SVL.Avalonia.Services;

namespace SVL.Avalonia.ViewModels;

public sealed partial class VersionSettingsPageViewModel
{
    private CancellationTokenSource? _packPreview;
    public bool IsPackUpdating => _packPreview is not null;
    private HttpDownloadService? _packDownloads;

    [RelayCommand]
    private void CancelPackUpdate() => _packPreview?.Cancel();

    [RelayCommand]
    private async Task PreviewPackUpdateAsync()
    {
        if (!TryGetCurrentModsPath(out var root)) return;
        int page = _rescuePageGeneration;
        int scan = _rescueGeneration;
        using var pending = new CancellationTokenSource();
        bool Current() => !pending.IsCancellationRequested && page == _rescuePageGeneration &&
            scan == _rescueGeneration && IsModsTab && IsModManageSection && !IsScanningMods &&
            TryGetCurrentModsPath(out var active) && root == active && root == _scannedModsRoot;
        if (!Current()) return;
        _packPreview = pending;
        OnPropertyChanged(nameof(IsPackUpdating));
        string? picked = null;
        try
        {
            picked = await _dialogService.BrowseFilePathAsync("选择新版本整合包（先预览）",
                [new FilePickerFileType("整合包 ZIP") { Patterns = ["*.zip", "*.cfmodpack"], MimeTypes = ["application/zip", "application/x-zip-compressed"] }]);
            if (string.IsNullOrWhiteSpace(picked) || !Current()) return;
            var installed = Mods.Where(m => m.RescueHasManifest).Select(DescribeRescueMod).ToArray();
            Status = "正在比对整合包清单和已安装的 Mod…";
            var preview = await Task.Run(() => ModpackInstallService.PreviewIncrement(picked, root, installed, pending.Token), pending.Token);
            if (!Current()) return;
            Status = preview.Summary;
            string report = preview.Summary + "\n\n" + preview.Details;
            if (preview.Targets.Length == 0)
            {
                await _dialogService.ShowMessageAsync("整合包增量预览", report);
                return;
            }
            if (!await _dialogService.ShowConfirmAsync("整合包增量预览", report +
                $"\n\n是否从缓存或官方来源准备 {preview.Targets.Length} 个候选文件？准备成功后还需确认才会安装。支持主 Mod 和配套内容包。不应用覆盖区文件或升级 SMAPI。",pending.Token) ||
                !Current()) return;
            Status = "正在核对整合包更新…";
            bool preparing = true;
            var progress = new Progress<string>(message =>
            {
                if (preparing && ReferenceEquals(_packPreview,pending) && Current()) Status = message;
            });
            var downloads = _packDownloads ??= new HttpDownloadService(_settingsStore) { ProtectPackSpace = true };
            using var prepared = await Task.Run(() => ModpackInstallService.PrepareIncrementAsync(
                root, preview, (target, path, token) => FetchPackFileAsync(downloads, target, path, token),
                progress, pending.Token),pending.Token);
            preparing = false;
            if (!Current()) return;
            Status = "增量更新已准备，等待确认。";
            string changes = string.Join("\n",prepared.Changes);
            if (!await _dialogService.ShowConfirmAsync("确认应用增量更新",
                $"将按清单安装以下 {prepared.Changes.Count} 个组件，可能包含旧版本和可执行代码。请仅安装可信来源的 Mod。\n\n{changes}\n\n" +
                "按组件替换目录，保留各层 config.json 和已匹配的本地覆盖文件。其他本地修改将留在回滚副本中。待核对项和未匹配项保持原样。请先退出游戏。",pending.Token) || !Current())
            {
                if (Current()) Status = "已取消增量更新，未修改 Mods。";
                return;
            }
            Status = "正在校验目录并应用更新…";
            bool staging = IsAndroidModStaging;
            await Task.Run(() =>
            {
                using var lease = staging ? null : global::SVL.Core.Platform.Services.PcSaveLibrary.AcquireGameLock(FarmDataPath);
                prepared.Apply();
            },pending.Token);
            if (!Current()) return;
            await ReloadModsAsync();
            if (page == _rescuePageGeneration && TryGetCurrentModsPath(out var current) && root == current)
                Status = $"已完成 {prepared.Changes.Count} 项增量更新，可通过「回滚上次安装」整批恢复。";
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested)
        {
            if (page == _rescuePageGeneration && TryGetCurrentModsPath(out var current) && root == current)
                Status = "已取消增量更新。";
        }
        catch (Exception ex)
        {
            if (!Current()) return;
            Status = $"增量更新未完成：{ex.Message}";
            await _dialogService.ShowMessageAsync("整合包增量预览", Status);
        }
        finally
        {
            _packPreview = null;
            OnPropertyChanged(nameof(IsPackUpdating));
            if (!string.IsNullOrEmpty(picked)) _dialogService.ReleasePickedFile(picked);
        }
    }

    private async Task<string> FetchPackFileAsync(HttpDownloadService http, PackTarget target, string path,
        CancellationToken token, long? profileBudget = null)
    {
        Func<string, bool>? validator = profileBudget.HasValue
            ? cache => ModProfiles.ContainsProfileMod(cache, target.Id, token) : null;
        string url;
        if (target.Platform == "Curseforge")
        {
            if (_settingsStore.Load().EnableDownloadCache && CurseforgeDownloadCache.TryGet(target.Project,target.File,out var hit, validator)) return hit;
            url = await _catalogService.ResolveCurseforgeFileDownloadUrlAsync(target.Project,target.File,
                cancellationToken: token);
            if (ModpackInstallService.TryParseCurseforgeFileIdFromCdnUrl(url,out var file) && file != target.File)
                throw new InvalidDataException($"CurseForge 返回的文件 ID 与清单不符：{target.Project}");
        }
        else
        {
            if (_settingsStore.Load().EnableDownloadCache && NexusDownloadCache.TryGet(target.Project,target.File,out var hit, validator)) return hit;
            var settings = _settingsStore.Load();
            var resolved = await new NexusModDownloadResolverService().ResolveDownloadUrlAsync(
                ModpackInstallService.BuildNexusDownloadInfo(target.Project,target.File,null),
                settings.NexusApiKey, settings.NexusOAuthAccessToken, token);
            if (!resolved.IsSuccess) throw new IOException($"无法获取 Nexus Mods 文件 {target.Project}/{target.File}，请检查登录和下载权限。");
            url = resolved.DownloadUrl;
        }
        token.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(url,UriKind.Absolute,out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new IOException($"来源未提供 HTTPS 下载地址：{target.Platform} #{target.Project}");
        token.ThrowIfCancellationRequested();
        if (profileBudget is long limit)
            await http.DownloadProfileAsync(url, path, limit, token);
        else
            await http.DownloadAsync(url,path,1,null,token);
        System.Diagnostics.Trace.WriteLine($"[PackUpdate] downloaded {target.Platform}/{target.Project}/{target.File} bytes={new FileInfo(path).Length}");
        return path;
    }
}
