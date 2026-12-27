using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QRCoder;
using SVL.Core.Platform.Services;

namespace SVL.Avalonia.ViewModels;

public sealed partial class VersionSettingsPageViewModel
{
    public static Func<CancellationToken, Task<string?>>? ScanFarmQr { get; set; }
    public bool PhoneSync => OperatingSystem.IsAndroid();
    private CancellationTokenSource? _farmSession;
    private FarmPairing? _sessionPeer;
    [ObservableProperty] private bool _pendingFarmDownload;
    [ObservableProperty] private bool _canPauseDownload;

    private void CheckPendingDownload()
    {
        try { PendingFarmDownload = Peer.HasPendingDownload; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            PendingFarmDownload = false;
            SyncMessage = "无法检查接收进度，请检查配对目录权限或其他正在进行的同步。";
        }
    }

    [RelayCommand]
    private void DiscardFarmDownload()
    {
        if (SyncActive) return;
        try
        {
            Peer.DiscardDownload();
            PendingFarmDownload = false;
            SyncMessage = "已清除未完成的接收进度，现有存档未变动。";
        }
        catch (Exception ex) { SyncMessage = ex.Message; }
    }
    private FarmPairing Peer => new(FarmPairing.PrivateDirectory);
    [ObservableProperty] private bool _syncTrusted;
    [ObservableProperty] private bool _syncRemember;
    [ObservableProperty] private bool _syncExternal;
    [ObservableProperty] private string _syncRemote = "";
    [ObservableProperty] private string _reminderAction = "";

    internal string[]? TryTakeChangedFarms()
    {
        try
        {
            using var library = OpenFarmLibrary();
            return library.TakeChangedFarms().ToArray();
        }
        catch (IOException) { return null; }
    }

    [RelayCommand]
    private Task ToggleSyncReminderAsync() => FarmOperationAsync(lib => Task.Run(() =>
    {
        lib.RemindAfterGame = !lib.RemindAfterGame;
        return lib.RemindAfterGame ? "退出游戏时有存档变化会提醒同步。" : "已关闭退出同步提醒。";
    }));

    private Task<bool> ConfirmConflictAsync(PcSavePreview preview, CancellationToken token = default) =>
        _dialogService.ShowConfirmAsync("发现存档冲突",
            $"{preview.Comparison}\n本机  {preview.CurrentDescription}\n收到  {preview.Description}\n\n取消可保留本机进度。仍要继续检查覆盖选项吗？", token);

    [RelayCommand]
    private async Task ForgetPeerAsync()
    {
        if (SyncActive || !await _dialogService.ShowConfirmAsync("解除配对",
            "将清除本机的信任记录和未完成的接收进度，已导入的农场不受影响。请在另一端也解除配对。") || SyncActive) return;
        try
        {
            Peer.Forget();
            PendingFarmDownload = false;
            SyncTrusted = SyncRemember = false;
            SyncRemote = SyncCode = "";
            SyncMessage = "本机已解除配对。";
        }
        catch (Exception e) { SyncMessage = e.Message; }
    }

    partial void OnSyncExternalChanged(bool value)
    {
        if (PhoneSync || !SyncOpen || SyncActive) return;
        try { RefreshSyncInterfaces(); }
        catch (Exception e) { SyncMessage = e.Message; }
    }

    private void RefreshSyncInterfaces()
    {
        SyncInterfaces = FarmLan.Addresses(SyncExternal);
        SyncAddress = SyncInterfaces.FirstOrDefault();
        SyncMessage = SyncAddress == null ? "未找到本机 IPv4 地址。" : "";
    }
    [ObservableProperty] private bool _syncOpen;
    [ObservableProperty] private bool _syncActive;
    [ObservableProperty] private string _syncMessage = "";
    [ObservableProperty] private string[] _syncInterfaces = [];
    [ObservableProperty] private string? _syncAddress;
    [ObservableProperty] private string _syncCode = "";
    [ObservableProperty] private string _syncCheck = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSyncImage))] private Bitmap? _syncImage;
    public bool HasSyncImage => SyncImage != null;
    [ObservableProperty] private int _syncProgress;

    [RelayCommand]
    private void ToggleFarmSync()
    {
        if (SyncActive) return;
        SyncOpen = !SyncOpen;
        SyncMessage = "";
        if (!SyncOpen) return;
        try
        {
            SyncTrusted = Peer.Exists;
            if (!PhoneSync) RefreshSyncInterfaces();
            else if (SyncTrusted && SyncRemote == "") SyncRemote = Peer.SavedAddress;
            CheckPendingDownload();
        }
        catch (Exception ex) { SyncMessage = ex.Message; }
    }

    [RelayCommand]
    private void StopFarmSync() => _farmSession?.Cancel();

    [RelayCommand]
    private void PauseFarmDownload()
    {
        // Leaving the page must not change an explicit cancellation into a pause.
        if (_farmSession is not { IsCancellationRequested: false }) return;
        if (_sessionPeer != null) _sessionPeer.KeepDownloadOnCancel = true;
        StopFarmSync();
    }

    internal void LeaveFarmSync()
    {
        PauseFarmDownload();
        SyncOpen = false;
        SyncCode = "";
        SyncExternal = false;
    }

    [RelayCommand]
    private Task HostSendFarmAsync() => SyncFarmAsync("send");
    [RelayCommand]
    private Task HostReceiveFarmAsync() => SyncFarmAsync("receive");
    [RelayCommand]
    private Task ScanToSyncAsync() => SyncFarmAsync("scan");
    [RelayCommand]
    private Task PairToSyncAsync() => SyncFarmAsync("pair");

    private Task SnapshotAsync(string slot, string destination, CancellationToken token) => Task.Run(() =>
    {
        using var library = OpenFarmLibrary();
        library.WriteTransfer(slot, destination, token);
        token.ThrowIfCancellationRequested();
    }, token);

    private async Task SyncFarmAsync(string mode)
    {
        if (!IsFarmSection || !SyncOpen || FarmBusy || SyncActive) return;
        using var session = new CancellationTokenSource();
        var token = session.Token;
        _farmSession = session;
        SyncActive = FarmBusy = true;
        SyncMessage = "准备传输…";
        SyncProgress = 0;
        var selected = CurrentFarm;
        var peer = SyncTrusted || SyncRemember ? Peer : null;
        _sessionPeer = peer;
        var remote = SyncExternal ? SyncRemote.Trim() : null;
        DirectoryInfo? scratch = null;
        bool transferring = true;
        var progress = new Progress<int>(value =>
        {
            if (!transferring || _farmSession != session) return;
            if (value == FarmLan.Reconnecting)
            {
                SyncMessage = $"连接中断，正在尝试续传 · {SyncProgress}%";
                return;
            }
            if (value < SyncProgress) return;
            CanPauseDownload = peer?.CanResumeDownload == true && value is > 0 and < 100;
            SyncMessage = value switch
            {
                100 => "存档传输校验完成。",
                99 => "传输存档 · 99%（等待最终校验）",
                _ => $"传输存档 · {value}%"
            };
            SyncProgress = value;
        });
        try
        {
            scratch = Directory.CreateTempSubdirectory("svl-farm-");
            string file = Path.Combine(scratch.FullName, "farm.zip");
            bool send;
            if (!PhoneSync)
            {
                send = mode == "send";
                if (!IPAddress.TryParse(SyncAddress, out var address) || !SyncInterfaces.Contains(SyncAddress))
                    throw new IOException("请先选择电脑的本机地址。");
                if (remote != null) remote = FarmEndpoint.Parse(remote).ToString();
                if (send)
                {
                    if (selected?.Valid != true) throw new IOException("请先在下方选择一个有效的农场。");
                    await SnapshotAsync(selected.Slot, file, token);
                }
                using var host = await Task.Run(() => new FarmLan.Host(address, peer, remote), token);
                token.ThrowIfCancellationRequested();
                if (!SyncTrusted)
                {
                    SyncCode = host.Code;
                    SyncCheck = host.Check;
                    using var generator = new QRCodeGenerator();
                    using var data = generator.CreateQrCode(host.Qr, QRCodeGenerator.ECCLevel.M);
                    using var qr = new PngByteQRCode(data);
                    using var image = new MemoryStream(qr.GetGraphic(6));
                    SyncImage = new Bitmap(image);
                }
                SyncMessage = (send ? $"发送 {selected!.Slot}" : "等待手机发送") +
                    (SyncTrusted ? " · 请在可信手机点「连接」" : " · 请在两分钟内配对") +
                    (remote == null ? "" : $" · 对外地址 {remote}");
                await host.RunAsync(send, file, progress, token);
            }
            else
            {
                string code, address;
                byte[]? pin = null;
                if (mode == "scan")
                {
                    var scan = ScanFarmQr ?? throw new IOException("本机无法扫码，请输入配对码。");
                    var text = await scan(token);
                    if (text == null) throw new OperationCanceledException();
                    (address, code, pin) = FarmLan.ReadQr(text, SyncExternal);
                    if (SyncExternal)
                    {
                        if (!await _dialogService.ShowConfirmAsync("公网连接", $"确认连接到 {address} 吗？", token))
                            throw new OperationCanceledException();
                        SyncRemote = address;
                    }
                }
                else
                {
                    code = SyncCode.Trim();
                    if (!SyncTrusted && !FarmLan.ValidCode(code)) throw new IOException("请输入电脑上的 8 位配对码。");
                    SyncMessage = "正在寻找同一网络中的电脑…";
                    address = remote ?? (string.IsNullOrWhiteSpace(SyncAddress)
                        ? await FarmLan.DiscoverAsync(token) : SyncAddress.Trim());
                }
                SyncMessage = "正在连接电脑…";
                if (!SyncExternal && (!IPAddress.TryParse(address, out var ip) || !FarmLan.IsLanAddress(ip)))
                    throw new IOException("请填写电脑上显示的局域网 IPv4 地址。");
                send = await FarmLan.ConnectAsync(address, code, pin, file,
                    (check, ct) => _dialogService.ShowConfirmAsync("核对电脑校验值",
                        $"请确认电脑 {address} 显示的校验值与下方完全一致。\n\n{check}\n\n一致才可继续配对。", ct),
                    async ct =>
                    {
                        if (selected?.Valid != true) throw new IOException("电脑正在接收，请先在手机上选择有效的农场。");
                        SyncMessage = "等待确认发送…";
                        if (!await _dialogService.ShowConfirmAsync("发送到电脑",
                            $"将 {selected.Slot} 的完整存档和 Mod 附加文件发送到 {address}？", ct)) return false;
                        ct.ThrowIfCancellationRequested();
                        SyncMessage = "正在准备存档…";
                        await SnapshotAsync(selected.Slot, file, ct);
                        return true;
                    }, progress, token, peer, SyncExternal);
            }

            transferring = false;
            CanPauseDownload = false;
            token.ThrowIfCancellationRequested();
            SyncProgress = 100;
            if (send)
                SyncMessage = "对方已收到并校验 ZIP，请在接收设备上确认导入。";
            else
            {
                SyncMessage = "接收完成，正在核对农场…";
                FarmBusy = false;
                await FarmOperationAsync(async library =>
                {
                    var preview = await Task.Run(() => library.PreviewImport(file), token);
                    token.ThrowIfCancellationRequested();
                    if (preview.Identical) return "两端存档内容相同，未做更改。";
                    if (preview.Risk && !await ConfirmConflictAsync(preview, token)) return "已保留本机存档。";
                    token.ThrowIfCancellationRequested();
                    var current = preview.Overwrites ? $"本机  {preview.CurrentDescription}\n" : "";
                    var warning = preview.Overwrites ? "将先备份本机原档，再覆盖同名农场。" : "将在本机添加此农场。";
                    if (!await _dialogService.ShowConfirmAsync("接收农场",
                        $"{preview.Slot}\n{current}收到  {preview.Description}\n{preview.Comparison}\n\n{warning}请确认进度与 Mod 环境。", token))
                        return "已取消，本机存档未变动。";
                    token.ThrowIfCancellationRequested();
                    await Task.Run(() => library.Apply(preview));
                    return preview.Overwrites ? "已同步，可从「覆盖前」备份撤销。" : "已接收新农场。";
                });
                SyncMessage = FarmNotice;
            }
        }
        catch (OperationCanceledException)
        {
            SyncMessage = token.IsCancellationRequested || mode == "scan" && SyncMessage == "准备传输…"
                ? "已取消传输。" : "配对已取消或超时，请重新连接。";
        }
        catch (EndOfStreamException) { SyncMessage = "对方已断开，请在电脑重新开启同步。本机存档未更改。"; }
        catch (IOException e) when (e.GetType() == typeof(IOException) && e.InnerException is SocketException)
        {
            SyncMessage = "网络连接中断，请核对接收端状态后重新开启同步。";
        }
        catch (SocketException)
        {
            SyncMessage = SyncExternal ? "请检查域名、外部端口和 TCP 转发目标（本机 43871）。" :
                "连接失败，请检查同一局域网、电脑地址和防火墙（TCP 43871）。";
        }
        catch (Exception ex) { SyncMessage = ex.Message; }
        finally
        {
            _farmSession = null;
            _sessionPeer = null;
            CanPauseDownload = false;
            SyncTrusted = Peer.Exists;
            CheckPendingDownload();
            if (PendingFarmDownload && peer is { KeepDownloadOnCancel: true, CanResumeDownload: true })
                SyncMessage = "已暂停接收。请在两端重新同步同一农场。";
            if (IsFarmSection && SyncOpen) Status = FarmNotice = SyncMessage;
            SyncActive = FarmBusy = false;
            var image = SyncImage;
            SyncImage = null;
            image?.Dispose();
            SyncCode = SyncCheck = "";
            SyncProgress = 0;
            try { scratch?.Delete(recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
