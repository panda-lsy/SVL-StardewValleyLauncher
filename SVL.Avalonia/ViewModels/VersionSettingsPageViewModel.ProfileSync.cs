using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Net;
using System.Net.Sockets;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QRCoder;
using SVL.Avalonia.Services;
using SVL.Core.Platform.Services;

namespace SVL.Avalonia.ViewModels;

public sealed partial class VersionSettingsPageViewModel
{
    [ObservableProperty] private bool _profileSyncOpen;
    [ObservableProperty] private bool _profileSharing;
    [ObservableProperty] private string[] _profileInterfaces = [];
    [ObservableProperty] private string? _profileAddress;
    [ObservableProperty] private string _profileCode = "";
    [ObservableProperty] private string _profileInvitation = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasProfileQr))] private Bitmap? _profileQr;
    public bool HasProfileQr => ProfileQr != null;

    [RelayCommand]
    private void ToggleProfileSync()
    {
        if (ProfileBusy || !ProfilesOpen) return;
        ClearProfileInvitation();
        ProfileSyncOpen = !ProfileSyncOpen;
        if (!ProfileSyncOpen || PhoneSync) return;
        try
        {
            ProfileInterfaces = FarmLan.Addresses();
            ProfileAddress = ProfileInterfaces.FirstOrDefault();
            if (ProfileAddress == null) ProfileStatus = "未找到局域网 IPv4 地址，请连接网络再打开。";
        }
        catch (Exception ex) { ProfileStatus = "无法获取网卡信息，" + ex.Message; }
    }

    private void ClearProfileInvitation()
    {
        var image = ProfileQr;
        ProfileQr = null;
        image?.Dispose();
        ProfileCode = ProfileInvitation = "";
    }

    [RelayCommand]
    private void CancelProfileSync()
    {
        if (_profileOperation == null) return;
        _profileOperation.Cancel();
        ClearProfileInvitation();
        ProfileStatus = "已取消本次同步。";
    }

    private async Task<ModProfileFile?> TransferProfileAsync(string action, ModProfiles store, ModProfile? selected,
        RescueMod[] mods, Func<bool> current, CancellationToken token)
    {
        if (!ProfileSyncOpen || !current()) return null;
        var include = IncludeProfileConfigs;
        string address = ProfileAddress?.Trim() ?? "";
        using var scope = new ProfileScratch();
        var path = scope.Path;
        async Task<bool> PrepareAsync(CancellationToken ct)
        {
            if (selected == null) throw new IOException("请先选中要发送的方案。");
            string message = include
                ? "将附带可用的 config.json，可能包含账号、密钥或本机路径。请仅发送给可信设备。"
                : "仅发送 Mod 清单，不含配置、Mod 文件或存档。";
            if (!current() || !await _dialogService.ShowConfirmAsync("发送 Mod 方案",
                $"「{selected.Name}」 · {selected.Ids.Length} 个 Mod\n{message}", ct) || !current()) return false;
            ProfileStatus = "正在准备方案…";
            await Task.Run(() =>
            {
                using var lease = OpenFarmLibrary();
                store.Export(selected.Key, path, mods, include, ct);
            }, ct);
            return current();
        }

        bool transferring = true;
        IProgress<int> progress = new Progress<int>(value =>
        {
            if (transferring && current()) ProfileStatus = value < 0 ? "连接中断，正在重连…" : $"方案传输 {value}%";
        });
        ProfileStatus = "正在准备局域网同步…";
        try
        {
            bool sending;
            if (!PhoneSync)
            {
                sending = action == "hostSend";
                if (!IPAddress.TryParse(address, out var ip) || !ProfileInterfaces.Contains(address))
                    throw new IOException("请选择电脑当前使用的局域网 IPv4 地址。");
                if (sending && !await PrepareAsync(token)) throw new OperationCanceledException();
                using var host = await Task.Run(() => new FarmLan.Host(ip, null, null, modProfile: true), token);
                if (!current()) return null;
                using var generator = new QRCodeGenerator();
                using var data = generator.CreateQrCode(host.Qr, QRCodeGenerator.ECCLevel.M);
                using var qr = new PngByteQRCode(data);
                using var png = new MemoryStream(qr.GetGraphic(6));
                ProfileQr = new Bitmap(png);
                ProfileInvitation = $"{address}\n配对码  {host.Code}\n校验值  {host.Check}";
                ProfileStatus = sending ? "请在手机扫码接收，配对码两分钟有效。" : "请在手机选中方案后扫码发送，两分钟内有效。";
                await host.RunAsync(sending, path, progress, token);
            }
            else
            {
                var code = ProfileCode.Trim();
                byte[]? pin = null;
                if (action == "scanProfile")
                {
                    var scan = ScanFarmQr ?? throw new IOException("本机无法扫码，请输入地址和配对码。");
                    var text = await scan(token);
                    if (text == null) throw new OperationCanceledException();
                    (address, code, pin) = FarmLan.ReadModProfileQr(text);
                }
                if (!current()) return null;
                if (!IPAddress.TryParse(address, out var ip) || !FarmLan.IsLanAddress(ip))
                    throw new IOException("请输入电脑在本局域网的 IPv4 地址。");
                ProfileStatus = "正在连接电脑…";
                sending = await FarmLan.ConnectAsync(address, code, pin, path,
                    (check, ct) => _dialogService.ShowConfirmAsync("核对校验值",
                        $"仅当电脑 {address} 的 Mod 方案同步页面显示相同校验值时确认。\n{check}", ct),
                    PrepareAsync, progress, token, modProfile: true);
            }
            if (!current()) return null;
            // Failed scans and timeouts leave the opt-in on this selection only.
            IncludeProfileConfigs = false;
            if (sending)
            {
                ProfileStatus = "方案传输完成，请在接收端确认导入。";
                return null;
            }
            return await Task.Run(() => ModProfiles.ReadExchange(path), token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (current()) ProfileStatus = "同步已取消或配对已超时。";
            return null;
        }
        catch (System.Security.Authentication.AuthenticationException ex)
        {
            throw new IOException("无法验证电脑身份或同步类型。请确认两端均已打开 Mod 方案同步，并重新配对。", ex);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            throw new IOException("同步端口被占用，请先结束其他同步。", ex);
        }
        finally
        {
            transferring = false;
            if (current()) ClearProfileInvitation();
        }
    }

    private sealed class ProfileScratch : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("svl-profile-share-");
        internal string Path => System.IO.Path.Combine(_folder.FullName, "transfer.svlprofile.json");
        public void Dispose()
        {
            File.Delete(Path);
            _folder.Delete();
        }
    }
}
