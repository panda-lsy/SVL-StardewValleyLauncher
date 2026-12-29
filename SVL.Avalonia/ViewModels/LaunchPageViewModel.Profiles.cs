using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SVL.Avalonia.Services;

namespace SVL.Avalonia.ViewModels;

public partial class LaunchPageViewModel
{
    private string? _profileRoot;
    private ModProfile[] _availableProfiles = [];
    private long _profileRevision;
    private CancellationTokenSource? _profilePreparation;
    private bool _applyingProfiles;
    private bool _catalogUnavailable;
    private bool _temporaryChoice;
    internal string? HomeProfileStorage { get; set; }
    internal Task HomeProfilesReady { get; private set; } = Task.CompletedTask;

    [ObservableProperty] private string[] _homeProfileLabels = [];
    [ObservableProperty] private int _homeProfileIndex;
    [ObservableProperty] private string _homeProfileMessage = "";
    [ObservableProperty] private bool _showHomeProfiles;
    [ObservableProperty] private bool _homeProfilesBusy;
    [ObservableProperty] private bool _preparingProfile;

    private ModProfile? SelectedProfile => _availableProfiles.ElementAtOrDefault(HomeProfileIndex - 1);
    public bool HomeProfileEditable => !IsLaunching && !HomeProfilesBusy && !_catalogUnavailable;
    public bool CanSetProfileDefault => HomeProfileEditable && ProfileChoiceReady && _temporaryChoice;
    public string ProfileDefaultText => _temporaryChoice ? "设为默认" : "已默认";
    public bool HasProfileMessage => !string.IsNullOrWhiteSpace(HomeProfileMessage);

    partial void OnHomeProfileMessageChanged(string value) => OnPropertyChanged(nameof(HasProfileMessage));
    partial void OnHomeProfilesBusyChanged(bool value) => NotifyProfileControls();

    private void NotifyProfileControls()
    {
        OnPropertyChanged(nameof(HomeProfileEditable));
        OnPropertyChanged(nameof(CanSetProfileDefault));
        OnPropertyChanged(nameof(ProfileDefaultText));
        OnPropertyChanged(nameof(CanLaunchGame));
    }

    partial void OnHomeProfileIndexChanged(int value)
    {
        if (_applyingProfiles) return;
        if (value != 0 && SelectedProfile == null)
        {
            NotifyProfileControls();
            return;
        }
        _temporaryChoice = SelectedProfile?.Key != _availableProfiles.FirstOrDefault(p => p.IsDefault)?.Key;
        HomeProfileMessage = SelectionHint();
        NotifyProfileControls();
    }

    private string SelectionHint() => SelectedProfile != null
        ? "使用独立 Mod 副本，存档仍与本实例共用。"
        : "使用实例原有的 Mods 目录。";

    private void ApplyProfiles(ModProfile[] rows, Guid? previous, bool keepChoice)
    {
        _applyingProfiles = true;
        try
        {
            _availableProfiles = rows.Where(p => !p.Archived).ToArray();
            var preferred = _availableProfiles.FirstOrDefault(p => p.IsDefault)?.Key;
            var missing = keepChoice && previous.HasValue && !_availableProfiles.Any(p => p.Key == previous);
            var selected = keepChoice && !missing ? previous : preferred;
            _temporaryChoice = selected != preferred;
            HomeProfileLabels = new[] { preferred == null ? "当前启用的 Mod · 默认" : "当前启用的 Mod" }
                .Concat(_availableProfiles.Select(p => $"{p.Name} · {p.Ids.Length} 个 Mod" + (p.IsDefault ? " · 默认" : "")))
                .ToArray();
            HomeProfileIndex = Array.FindIndex(_availableProfiles, p => p.Key == selected) + 1;
            _catalogUnavailable = false;
            ShowHomeProfiles = _availableProfiles.Length > 0 || missing;
            HomeProfileMessage = missing ? "上次选择的方案已不可用，请核对当前选择。" : SelectionHint();
        }
        finally { _applyingProfiles = false; NotifyProfileControls(); }
    }

    internal async Task ChooseBoundProfileAsync(string root, Guid key, string slot)
    {
        var revision = _profileRevision;
        await HomeProfilesReady;
        if (revision != _profileRevision || !HomeProfileEditable) return;
        int index = Array.FindIndex(_availableProfiles, p => p.Key == key && p.BoundSlots.Contains(slot));
        if (root != _profileRoot || index < 0)
        {
            ShowHomeProfiles = true;
            HomeProfileMessage = "实例或绑定已变化，未切换方案。请返回存档管理核对。";
            return;
        }
        HomeProfileIndex = index + 1;
        HomeProfileMessage = $"已选用存档绑定的「{_availableProfiles[index].Name}」。启动后请在游戏中手动选择该存档。";
    }

    internal void RefreshHomeProfiles()
    {
        var root = SupportsHomeProfiles && !string.IsNullOrEmpty(_currentGamePath)
            ? Path.Combine(InstanceRuntimePathResolver.Resolve(_currentGamePath), "Mods") : null;
        if (_profileRoot != root)
        {
            _profilePreparation?.Cancel();
            _profileRoot = root;
            _temporaryChoice = false;
            _availableProfiles = [];
            ShowHomeProfiles = false;
        }
        if (_profilePreparation != null) return;
        HomeProfilesReady = LoadHomeProfilesAsync(root, ++_profileRevision);
    }

    private async Task LoadHomeProfilesAsync(string? root, long revision)
    {
        var previous = SelectedProfile?.Key;
        var keep = _temporaryChoice;
        HomeProfilesBusy = true;
        try
        {
            var store = root == null ? null : new ModProfiles(root, HomeProfileStorage);
            var rows = store == null || !store.HasCatalog ? Array.Empty<ModProfile>() : await Task.Run(store.Read);
            if (revision == _profileRevision) ApplyProfiles(rows, previous, keep);
        }
        catch (Exception e)
        {
            if (revision != _profileRevision) return;
            _catalogUnavailable = true;
            ShowHomeProfiles = true;
            HomeProfileMessage = "无法读取方案，请检查后刷新：" + e.Message;
        }
        finally { if (revision == _profileRevision) HomeProfilesBusy = false; }
    }

    [RelayCommand]
    private async Task SetHomeProfileDefaultAsync()
    {
        if (!CanSetProfileDefault || _profileRoot is not { } root || HomeProfileIndex < 0) return;
        var revision = ++_profileRevision;
        var key = SelectedProfile?.Key;
        var store = new ModProfiles(root, HomeProfileStorage);
        HomeProfilesBusy = true;
        try
        {
            var rows = await Task.Run(() => store.SetDefault(key));
            if (revision != _profileRevision) return;
            ApplyProfiles(rows, null, false);
            HomeProfileMessage = key == null ? "已恢复默认使用实例原有的 Mods 目录。" : "已设为此实例的默认方案，存档仍与本实例共用。";
        }
        catch (Exception e)
        {
            if (revision == _profileRevision) HomeProfileMessage = "默认方案未更改：" + e.Message;
        }
        finally { if (revision == _profileRevision) HomeProfilesBusy = false; }
    }

    [RelayCommand]
    internal void CancelProfilePreparation() => _profilePreparation?.Cancel();

    private async Task<Guid> PrepareHomeProfileAsync(ModProfile profile, string instance, Action? prepareDesktopSession = null)
    {
        var root = _profileRoot ?? throw new IOException("请刷新实例后再启动。");
        using var cancel = _profilePreparation = new CancellationTokenSource();
        var token = cancel.Token;
        PreparingProfile = true;
        HomeProfileMessage = "正在检查所选 Mod 和必需前置…";
        try
        {
            IProgress<(int Done, int Total)> progress = new Progress<(int Done, int Total)>(p =>
            {
                if (ReferenceEquals(_profilePreparation, cancel) && !token.IsCancellationRequested)
                    HomeProfileMessage = $"正在准备独立副本 {p.Done:N0} / {p.Total:N0}";
            });
            var run = await Task.Run(() =>
            {
                // A desktop session retains its save lease until process exit. Begin cancellation
                // before the backup so leaving the page cannot launch the game afterwards.
                using var lease = prepareDesktopSession == null ? new SVL.Core.Platform.Services.PcSaveLibrary(FarmDataPath) : null;
                prepareDesktopSession?.Invoke();
                token.ThrowIfCancellationRequested();
                var mods = VersionSettingsPageViewModel.ScanForHomeProfile(root, token);
                var store = new ModProfiles(root, HomeProfileStorage);
                return store.Prepare(profile.Key, mods, token, (done,total) => progress.Report((done,total)));
            }, token);
            token.ThrowIfCancellationRequested();
            if (_currentGamePath != instance || root != _profileRoot || SelectedProfile?.Key != profile.Key)
                throw new IOException("实例或方案已切换，请重新启动。");
            HomeProfileMessage = SelectionHint();
            return run;
        }
        finally
        {
            _profilePreparation = null;
            PreparingProfile = false;
            if (_profileRoot != root) RefreshHomeProfiles();
        }
    }
}
