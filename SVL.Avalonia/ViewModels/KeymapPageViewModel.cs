using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SVL.Avalonia.Services;
using SVL.Core.Platform.Services;

namespace SVL.Avalonia.ViewModels;

public sealed partial class KeymapPageViewModel : ObservableObject
{
    private readonly string _path;
    private readonly IPlatformDialogBridge _dialogs;
    private readonly Func<string[]> _findGames;
    private readonly Action<string> _launch;
    private PcTouchProfiles _data;
    private bool _refreshing;
    private bool _loadFailed;
    [ObservableProperty] private string _status = "拖动按键调整位置，改动自动保存";
    [ObservableProperty] private string[] _games = [];
    [ObservableProperty] private string? _game;
    [ObservableProperty] private int _selected;
    [ObservableProperty] private string[] _names = [];

    public bool CanLaunch => Game is not null && !_loadFailed;
    public PcTouchLayout Layout => _data.Current;
    public PcTouchKey SelectedKey => Layout.Keys[Selected];
    public IReadOnlyList<string> Choices { get; } = PcTouchLayout.Choices
        .Select(k => k == PcTouchKey.Stick ? "摇杆" : k).ToArray();
    public string GameLabel => Game is null ? "未检测到 Steam 原版" : "Stardew Valley  ·  Steam 电脑版";
    public bool MultipleGames => Games.Length > 1;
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

    public KeymapPageViewModel(string path, IPlatformDialogBridge dialogs, Func<string[]> findGames, Action<string> launch)
    {
        _path = path;
        _dialogs = dialogs;
        _findGames = findGames;
        _launch = launch;
        try { _data = PcTouchProfiles.Load(path); }
        catch (Exception ex)
        {
            _data = new(0, [PcTouchLayout.Standard()]);
            _loadFailed = true;
            Status = "键位文件读取失败，原文件已保留：" + ex.Message;
        }
        Names = _data.Profiles.Select(x => x.Name).ToArray();
    }

    public void RefreshGames(string preferredPath)
    {
        try
        {
            var previous = Game;
            Games = _findGames();
            Game = Games.FirstOrDefault(g => g == Path.GetFileName(Path.TrimEndingDirectorySeparator(preferredPath)))
                ?? Games.FirstOrDefault(g => g == previous) ?? Games.FirstOrDefault();
            OnPropertyChanged(nameof(MultipleGames));
        }
        catch (Exception ex) { Games = []; Game = null; Status = "无法读取安装目录：" + ex.Message; }
    }

    partial void OnGameChanged(string? value)
    {
        OnPropertyChanged(nameof(CanLaunch));
        OnPropertyChanged(nameof(GameLabel));
    }

    partial void OnSelectedChanged(int value) => OnPropertyChanged(nameof(SelectedKey));

    private void Apply(PcTouchProfiles next, int selected)
    {
        if (_loadFailed) { Status = "原键位文件无法读取，已暂停写入。"; return; }
        _refreshing = true;
        try
        {
            next.Save(_path);
            _data = next;
            Selected = selected;
            var names = next.Profiles.Select(p => p.Name).ToArray();
            if (!Names.SequenceEqual(names)) Names = names;
            Status = $"已保存 · {Layout.Keys.Length} 个按键 · 透明度 {1 - Layout.Opacity:P0}";
        }
        catch (Exception ex) { Status = "保存失败：" + ex.Message; }
        finally
        {
            OnPropertyChanged(nameof(Name));
            OnPropertyChanged(nameof(Layout));
            OnPropertyChanged(nameof(SelectedKey));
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
        if (key == "摇杆") key = PcTouchKey.Stick;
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
            Size = value == PcTouchKey.Stick ? .39 : current.IsStick ? .14 : current.Size
        };
    }

    [RelayCommand]
    private void Resize(string direction) =>
        Replace(SelectedKey.WithSize(SelectedKey.Size + (direction == "+" ? .01 : -.01)));

    [RelayCommand]
    private void AddJoystickProfile() => AddProfile(PcTouchLayout.WithJoystick());

    [RelayCommand]
    private void Fade(string direction) => Edit(Layout with
        { Opacity = Math.Clamp(Layout.Opacity + (direction == "+" ? -.05 : .05), .2, 1) }, Selected);

    [RelayCommand]
    private void AddKey()
    {
        if (Layout.Keys.Length >= PcTouchLayout.MaxKeys) { Status = "每个方案最多 24 个按键"; return; }
        var key = PcTouchLayout.Choices.First(k => k != PcTouchKey.Stick && Layout.Keys.All(existing => existing.Key != k));
        var point = (from y in new[] { .5, .68, .32, .86, .14 }
                     from x in new[] { .5, .4, .6, .3, .7, .2, .8, .1, .9 }
                     where Layout.HitTest(x * 2, y, 2, 1) < 0
                     select new PcTouchKey(key, x, y, .14)).FirstOrDefault() ?? new PcTouchKey(key, .5, .5, .14);
        Edit(Layout with { Keys = [.. Layout.Keys, point] }, Layout.Keys.Length);
    }

    [RelayCommand]
    private void RemoveKey()
    {
        if (Layout.Keys.Length == 1) { Status = "请至少保留一个按键"; return; }
        Edit(Layout with { Keys = Layout.Keys.Where((_, i) => i != Selected).ToArray() }, 0);
    }

    public void AddProfile(PcTouchLayout profile)
    {
        if (Names.Length >= PcTouchProfiles.Limit) { Status = "最多保存 32 个方案"; return; }
        var name = profile.Name.Trim();
        for (var i = 2; Names.Contains(name); i++)
            name = $"{profile.Name[..Math.Min(26, profile.Name.Length)]} ({i})";
        Apply(new(Names.Length, [.. _data.Profiles, profile with { Name = name }]), 0);
    }

    [RelayCommand]
    private async Task ProfileAsync(string action)
    {
        try
        {
            if (action == "删除")
            {
                if (Names.Length == 1) { Status = "至少保留一个方案"; return; }
                if (await _dialogs.ShowConfirmAsync("删除方案", $"删除「{Name}」？未导出的配置将无法恢复。"))
                    Apply(new(0, _data.Profiles.Where((_, i) => i != _data.Active).ToArray()), 0);
                return;
            }
            var name = (await _dialogs.ShowInputAsync(action + "方案", "请输入方案名称（最多 32 字）",
                action switch { "新建" => "新方案", "复制" => Name + " 副本", _ => Name }))?.Trim();
            if (string.IsNullOrEmpty(name)) return;
            if (action == "重命名") Edit(Layout with { Name = name }, Selected);
            else AddProfile(action == "新建" ? PcTouchLayout.Standard(name) : Layout with { Name = name });
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    [RelayCommand]
    private async Task LaunchAsync()
    {
        if (Game is not { } id || !CanLaunch) return;
        try
        {
            if (!await _dialogs.ShowConfirmAsync("调试启动 · Steam PC 原版",
                $"版本：{id}\n键位：{Name}\n显示启动日志，仅运行原版，不加载 SMAPI 或 Mod。首次加载可能需要几十秒。")) return;
            _launch(id);
            Status = "已请求启动，返回后可继续调整键位";
        }
        catch (Exception ex) { Status = "启动失败：" + ex.Message; }
    }
}
