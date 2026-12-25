using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SVL.Avalonia.Services;
using SVL.Core.Platform.Services;

namespace SVL.Avalonia.ViewModels;

public sealed record KeymapProfileItem(
    int Index,
    string Name,
    string KindLabel,
    string Summary,
    bool IsSelected,
    bool HasJoystick);

public sealed partial class KeymapPageViewModel : ObservableObject
{
    private readonly string _path;
    private readonly IPlatformDialogBridge _dialogs;
    private PcTouchProfiles _data;
    private bool _refreshing;
    private bool _loadFailed;

    [ObservableProperty] private string _status = "选择布局后点击「全屏编辑」即可拖动按键";
    [ObservableProperty] private int _selected;
    [ObservableProperty] private string[] _names = [];
    [ObservableProperty] private IReadOnlyList<KeymapProfileItem> _profileItems = [];
    [ObservableProperty] private bool _isFullScreenEditing;
    [ObservableProperty] private bool _isEditorToolbarExpanded = true;
    [ObservableProperty] private bool _showHudGuides = true;
    [ObservableProperty] private bool _isKeyPickerOpen;
    [ObservableProperty] private bool _isKeyPickerAddMode;

    public PcTouchLayout Layout => _data.Current;
    public int ActiveIndex => _data.Active;
    public int ProfileCount => _data.Profiles.Length;
    public string ProfileCountText => $"{_data.Profiles.Length} 套";
    public string ActiveKindLabel => Layout.Keys.Any(k => k.IsStick) ? "摇杆" : "方向键";
    public string ActiveOpacityText => $"{Layout.Opacity:P0}";
    public string SelectedKeyLabel => SelectedKey.Label;
    public string KeyPickerTitle => IsKeyPickerAddMode ? "添加按键（点击键位直接添加）" : $"更换键位 · 当前：{SelectedKey.Label}";
    public string FullScreenStatus => $"{Layout.Name} · {SelectedKey.Label} · 不透明度 {Layout.Opacity:P0}";
    public bool CanDeleteProfile => _data.Profiles.Length > 1 && !_loadFailed;
    public bool CanRemoveSelectedKey => Layout.Keys.Length > 1 && !SelectedKey.IsSvlMenu;
    public bool CanRebindSelectedKey => !SelectedKey.IsSvlMenu;
    public PcTouchKey SelectedKey => Layout.Keys[Math.Clamp(Selected, 0, Layout.Keys.Length - 1)];
    public IReadOnlyList<string> Choices { get; } = PcTouchLayout.Choices
        .Select(k => k == PcTouchKey.Stick ? "摇杆" : k == PcTouchKey.SvlMenu ? "SVL菜单" : k).ToArray();
    public bool IsKeyUsed(string keyCode) => Layout.Keys.Any(k => k.Key == keyCode);

    public string Name
    {
        get => Layout.Name;
        set
        {
            if (_refreshing || value == Name || string.IsNullOrEmpty(value)) return;
            var index = Array.IndexOf(Names, value);
            if (index >= 0) Apply(_data with { Active = index }, 0);
        }
    }

    public KeymapPageViewModel(string path, IPlatformDialogBridge dialogs)
    {
        _path = path;
        _dialogs = dialogs;
        try { _data = PcTouchProfiles.Load(path); }
        catch (Exception ex)
        {
            _data = new(0, [PcTouchLayout.WithJoystick(), PcTouchLayout.Standard()]);
            _loadFailed = true;
            Status = "键位文件读取失败，原文件已保留：" + ex.Message;
        }
        RebuildProfileMetadata();
    }

    public void ReloadFromDisk()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            var loaded = PcTouchProfiles.Load(_path);
            _data = loaded;
            _loadFailed = false;
            Selected = Math.Clamp(Selected, 0, loaded.Current.Keys.Length - 1);
            RebuildProfileMetadata();
            Status = $"已同步 · {Layout.Name}（{Layout.Keys.Length} 个按键）";
        }
        catch (Exception ex)
        {
            Status = "键位文件读取失败，原文件已保留：" + ex.Message;
        }
        finally
        {
            OnPropertyChanged(nameof(Name));
            OnPropertyChanged(nameof(Layout));
            OnPropertyChanged(nameof(SelectedKey));
            OnPropertyChanged(nameof(SelectedKeyLabel));
            OnPropertyChanged(nameof(KeyPickerTitle));
            OnPropertyChanged(nameof(CanRemoveSelectedKey));
            OnPropertyChanged(nameof(CanRebindSelectedKey));
            OnPropertyChanged(nameof(ActiveOpacityText));
            OnPropertyChanged(nameof(FullScreenStatus));
            _refreshing = false;
        }
    }

    partial void OnSelectedChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedKey));
        OnPropertyChanged(nameof(SelectedKeyLabel));
        OnPropertyChanged(nameof(KeyPickerTitle));
        OnPropertyChanged(nameof(CanRemoveSelectedKey));
        OnPropertyChanged(nameof(CanRebindSelectedKey));
        OnPropertyChanged(nameof(FullScreenStatus));
    }

    partial void OnIsKeyPickerAddModeChanged(bool value) => OnPropertyChanged(nameof(KeyPickerTitle));

    partial void OnIsFullScreenEditingChanged(bool value)
    {
        if (value)
        {
            IsEditorToolbarExpanded = true;
            Status = "拖动按键调整位置，改动自动保存";
        }
        else
        {
            IsKeyPickerOpen = false;
            Status = $"已保存 · {Layout.Name}（{Layout.Keys.Length} 个按键）";
        }
    }

    private void RebuildProfileMetadata()
    {
        Names = _data.Profiles.Select(x => x.Name).ToArray();
        ProfileItems = _data.Profiles.Select((profile, index) =>
        {
            var hasStick = profile.Keys.Any(k => k.IsStick);
            return new KeymapProfileItem(
                index,
                profile.Name,
                hasStick ? "摇杆" : "方向键",
                $"{profile.Keys.Length} 个按键 · 不透明度 {profile.Opacity:P0}",
                index == _data.Active,
                hasStick);
        }).ToArray();
        OnPropertyChanged(nameof(ActiveIndex));
        OnPropertyChanged(nameof(ProfileCount));
        OnPropertyChanged(nameof(ProfileCountText));
        OnPropertyChanged(nameof(ActiveKindLabel));
        OnPropertyChanged(nameof(ActiveOpacityText));
        OnPropertyChanged(nameof(CanDeleteProfile));
        OnPropertyChanged(nameof(SelectedKeyLabel));
        OnPropertyChanged(nameof(KeyPickerTitle));
        OnPropertyChanged(nameof(CanRemoveSelectedKey));
        OnPropertyChanged(nameof(CanRebindSelectedKey));
        OnPropertyChanged(nameof(FullScreenStatus));
    }

    private void Apply(PcTouchProfiles next, int selected)
    {
        if (_loadFailed) { Status = "原键位文件无法读取，已暂停写入。"; return; }
        _refreshing = true;
        try
        {
            next.Save(_path);
            _data = next;
            Selected = Math.Clamp(selected, 0, next.Current.Keys.Length - 1);
            RebuildProfileMetadata();
            Status = $"已保存 · {Layout.Keys.Length} 个按键 · 不透明度 {Layout.Opacity:P0}";
        }
        catch (Exception ex) { Status = "保存失败：" + ex.Message; }
        finally
        {
            OnPropertyChanged(nameof(Name));
            OnPropertyChanged(nameof(Layout));
            OnPropertyChanged(nameof(SelectedKey));
            OnPropertyChanged(nameof(SelectedKeyLabel));
            OnPropertyChanged(nameof(KeyPickerTitle));
            OnPropertyChanged(nameof(CanRemoveSelectedKey));
            OnPropertyChanged(nameof(CanRebindSelectedKey));
            OnPropertyChanged(nameof(ActiveOpacityText));
            OnPropertyChanged(nameof(FullScreenStatus));
            _refreshing = false;
        }
    }

    private void Edit(PcTouchLayout layout, int selected)
    {
        var profiles = _data.Profiles.ToArray();
        profiles[_data.Active] = layout;
        Apply(_data with { Profiles = profiles }, selected);
    }

    private void Replace(PcTouchKey key)
    {
        var keys = Layout.Keys.ToArray();
        keys[Selected] = key;
        Edit(Layout with { Keys = keys }, Selected);
    }

    public void Move(double x, double y) => Replace(SelectedKey with
    {
        X = Math.Clamp(x, 0, 1), Y = Math.Clamp(y, 0, 1)
    });

    public void Rebind(string key)
    {
        if (SelectedKey.IsSvlMenu)
        {
            Status = "SVL 图标为悬浮菜单入口，不可替换";
            return;
        }
        if (key == "摇杆") key = PcTouchKey.Stick;
        else if (key == "SVL菜单") key = PcTouchKey.SvlMenu;
        if (_refreshing || key == SelectedKey.Key || !PcTouchLayout.Choices.Contains(key)) return;
        var keys = Layout.Keys.ToArray();
        var other = Array.FindIndex(keys, k => k.Key == key);
        if (other >= 0) keys[other] = Bind(keys[other], SelectedKey.Key);
        keys[Selected] = Bind(SelectedKey, key);
        Edit(Layout with { Keys = keys }, Selected);
        if (other >= 0) Status = "已交换两个按键的位置";

        static PcTouchKey Bind(PcTouchKey current, string value) => current with
        {
            Key = value,
            Size = value == PcTouchKey.Stick ? .39 : value == PcTouchKey.SvlMenu ? .10 : current.IsStick ? .14 : current.Size
        };
    }

    [RelayCommand]
    private void SelectProfile(int index)
    {
        if (index < 0 || index >= _data.Profiles.Length || index == _data.Active) return;
        Apply(_data with { Active = index }, 0);
    }

    [RelayCommand]
    private void EnterFullScreenEdit() => IsFullScreenEditing = true;

    [RelayCommand]
    private void ExitFullScreenEdit() => IsFullScreenEditing = false;

    [RelayCommand]
    private void ToggleEditorToolbar() => IsEditorToolbarExpanded = !IsEditorToolbarExpanded;

    [RelayCommand]
    private void ToggleHudGuides() => ShowHudGuides = !ShowHudGuides;

    [RelayCommand]
    private void OpenAddKeyPicker()
    {
        if (Layout.Keys.Length >= PcTouchLayout.MaxKeys)
        {
            Status = "每个方案最多 24 个按键";
            return;
        }
        IsKeyPickerAddMode = true;
        IsKeyPickerOpen = true;
    }

    [RelayCommand]
    private void OpenRebindPicker()
    {
        if (SelectedKey.IsSvlMenu)
        {
            Status = "SVL 图标为悬浮菜单入口，不可替换，可直接拖动调整位置";
            return;
        }
        IsKeyPickerAddMode = false;
        IsKeyPickerOpen = true;
    }

    [RelayCommand]
    private void CloseKeyPicker() => IsKeyPickerOpen = false;

    [RelayCommand]
    private void PickVirtualKey(string? keyCode)
    {
        if (string.IsNullOrWhiteSpace(keyCode)) return;
        if (IsKeyPickerAddMode) AddSpecificKey(keyCode);
        else Rebind(keyCode);
        IsKeyPickerOpen = false;
    }

    public void AddSpecificKey(string keyCode)
    {
        if (keyCode == "摇杆") keyCode = PcTouchKey.Stick;
        else if (keyCode == "SVL菜单") keyCode = PcTouchKey.SvlMenu;
        if (_refreshing || !PcTouchLayout.Choices.Contains(keyCode)) return;
        var existing = Array.FindIndex(Layout.Keys, k => k.Key == keyCode);
        if (existing >= 0)
        {
            Selected = existing;
            Status = $"「{SelectedKey.Label}」已在布局中，已选中";
            return;
        }
        if (Layout.Keys.Length >= PcTouchLayout.MaxKeys)
        {
            Status = "每个方案最多 24 个按键";
            return;
        }
        var point = FindOpenSlot(keyCode);
        Edit(Layout with { Keys = [.. Layout.Keys, point] }, Layout.Keys.Length);
        Status = $"已添加「{point.Label}」";
    }

    private PcTouchKey FindOpenSlot(string key)
    {
        var size = key == PcTouchKey.Stick ? .39 : key == PcTouchKey.SvlMenu ? .10 : .14;
        return (from y in new[] { .5, .68, .32, .86, .14 }
                from x in new[] { .5, .4, .6, .3, .7, .2, .8, .1, .9 }
                where Layout.HitTest(x * 2, y, 2, 1) < 0
                select new PcTouchKey(key, x, y, size)).FirstOrDefault()
            ?? new PcTouchKey(key, .5, .5, size);
    }

    [RelayCommand]
    private void Resize(string direction) =>
        Replace(SelectedKey.WithSize(SelectedKey.Size + (direction == "+" ? .01 : -.01)));

    [RelayCommand]
    private void Fade(string direction) => Edit(Layout with
        { Opacity = Math.Clamp(Layout.Opacity + (direction == "+" ? .05 : -.05), .2, 1) }, Selected);

    [RelayCommand]
    private void AddKey()
    {
        if (Layout.Keys.Length >= PcTouchLayout.MaxKeys) { Status = "每个方案最多 24 个按键"; return; }
        var key = PcTouchLayout.Choices.First(k => k != PcTouchKey.Stick && Layout.Keys.All(existing => existing.Key != k));
        var point = FindOpenSlot(key);
        Edit(Layout with { Keys = [.. Layout.Keys, point] }, Layout.Keys.Length);
    }

    [RelayCommand]
    private void RemoveKey()
    {
        if (SelectedKey.IsSvlMenu) { Status = "SVL 图标为悬浮菜单入口，不可移除"; return; }
        if (Layout.Keys.Length == 1) { Status = "请至少保留一个按键"; return; }
        Edit(Layout with { Keys = Layout.Keys.Where((_, i) => i != Selected).ToArray() }, 0);
    }

    [RelayCommand]
    private void AddJoystickProfile() => AddProfile(PcTouchLayout.WithJoystick());

    [RelayCommand]
    private void AddStandardProfile() => AddProfile(PcTouchLayout.Standard());

    public void AddProfile(PcTouchLayout profile)
    {
        if (Names.Length >= PcTouchProfiles.Limit) { Status = "最多保存 32 个方案"; return; }
        var baseName = profile.Name.Trim();
        var name = baseName;
        for (var i = 2; Names.Contains(name); i++)
            name = $"{baseName[..Math.Min(26, baseName.Length)]} ({i})";
        Apply(new(Names.Length, [.. _data.Profiles, profile with { Name = name }]), 0);
    }

    [RelayCommand]
    private async Task DuplicateProfileAsync()
    {
        try
        {
            var suggested = Name + " 副本";
            var name = (await _dialogs.ShowInputAsync("复制布局", "请输入新布局名称（最多 32 字）", suggested))?.Trim();
            if (string.IsNullOrEmpty(name)) return;
            AddProfile(Layout with { Name = name });
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    [RelayCommand]
    private async Task RenameProfileAsync()
    {
        try
        {
            var name = (await _dialogs.ShowInputAsync("重命名布局", "请输入新的布局名称（最多 32 字）", Name))?.Trim();
            if (string.IsNullOrEmpty(name) || name == Name) return;
            Edit(Layout with { Name = name }, Selected);
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    [RelayCommand]
    private async Task DeleteProfileAsync()
    {
        try
        {
            if (Names.Length <= 1) { Status = "至少保留一个布局"; return; }
            if (!await _dialogs.ShowConfirmAsync("删除布局", $"确定删除「{Name}」？未备份的配置将无法恢复。")) return;
            var remaining = _data.Profiles.Where((_, i) => i != _data.Active).ToArray();
            var nextActive = Math.Clamp(_data.Active, 0, remaining.Length - 1);
            Apply(new(nextActive, remaining), 0);
        }
        catch (Exception ex) { Status = ex.Message; }
    }
}
