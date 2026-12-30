using System.Text.Json;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SVL.Avalonia.Services;

namespace SVL.Avalonia.ViewModels;

public sealed partial class ModConfigRow : ObservableObject
{
    private readonly ModConfigDocument.Field _field;
    private readonly Action _changed;

    internal ModConfigRow(ModConfigDocument.Field field, Action changed)
    {
        _field = field;
        _changed = changed;
        _text = field.Value;
    }

    public string Label => _field.Label;
    public bool IsSwitch => _field.Boolean;
    public bool IsChoice => _field.Choices.Length > 0;
    public bool IsInput => !IsChoice && !IsSwitch;
    public bool IsInteger => _field.Integer;
    public bool NativeInput => OperatingSystem.IsAndroid() && DialogService.PlatformDialogBridge != null;
    public string[] Choices => _field.Choices;
    public string? Choice
    {
        get => IsChoice ? Text : null;
        set { if (value != null && Choices.Contains(value)) Text = value; }
    }
    public bool IsColor => _field.Color;
    public string Kind => IsSwitch ? "开关" : IsChoice ? "选项" : IsColor ? "颜色" :
        _field.Kind == JsonTokenType.Number ? _field.Integer ? "整数" : "数字" : "文本";
    public bool Modified => Text != _field.Value;
    public bool Enabled
    {
        get => Text == "true";
        set => Text = IsSwitch ? (value ? "true" : "false") : Text;
    }
    public IBrush Swatch => IsColor && Text is { Length: >= 7 } && Color.TryParse(Text[..7], out var color)
        ? new SolidColorBrush(color) : Brushes.Transparent;

    [ObservableProperty] private string _text;
    [ObservableProperty] private string _error = "";
    public bool Invalid => Error.Length != 0;

    partial void OnTextChanged(string value)
    {
        try
        {
            if (Modified) _field.Encode(value ?? "");
            Error = "";
        }
        catch (InvalidDataException ex) { Error = ex.Message; }
        OnPropertyChanged(nameof(Enabled));
        OnPropertyChanged(nameof(Choice));
        OnPropertyChanged(nameof(Modified));
        OnPropertyChanged(nameof(Swatch));
        OnPropertyChanged(nameof(Invalid));
        _changed();
    }

    [RelayCommand]
    private void Reset() => Text = _field.Value;
}

public sealed partial class VersionSettingsPageViewModel
{
    private CancellationTokenSource? _configLifetime;
    private ModConfigSession? _configSession;
    private ModConfigRow[] _allConfigRows = [];
    private string _configRoot = "";
    [ObservableProperty] private bool _configOpen;
    [ObservableProperty] private bool _configBusy;
    [ObservableProperty] private string _configTitle = "";
    [ObservableProperty] private string _configMessage = "";
    [ObservableProperty] private string _configSearch = "";
    [ObservableProperty] private ModConfigRow[] _configRows = [];
    [ObservableProperty] private bool _configCanRestore;
    [ObservableProperty] private bool _configCanSave;
    [ObservableProperty] private string _configSummary = "";
    public bool ConfigNoResults => ConfigRows.Length == 0;
    partial void OnConfigRowsChanged(ModConfigRow[] value) => OnPropertyChanged(nameof(ConfigNoResults));
    partial void OnConfigSearchChanged(string value) => FilterConfigRows();

    private void FilterConfigRows()
    {
        var term = ConfigSearch?.Trim();
        ConfigRows = string.IsNullOrEmpty(term) ? _allConfigRows :
            _allConfigRows.Where(row => row.Label.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    private void ConfigEdited()
    {
        int modified = _allConfigRows.Count(row => row.Modified);
        int invalid = _allConfigRows.Count(row => row.Invalid);
        int hidden = _configSession?.Document.Hidden ?? 0;
        ConfigSummary = $"{_allConfigRows.Length} 项 · 已改 {modified}" +
            (hidden > 0 ? $" · 保留隐藏项 {hidden}" : "") + (invalid > 0 ? $" · 无效 {invalid}" : "");
        ConfigCanSave = modified > 0 && invalid == 0;
        ConfigMessage = invalid > 0 ? "请修正标记的字段，必要时清空搜索。" : "";
    }

    private void ShowConfig(ModConfigSession session)
    {
        _configSession = session;
        _allConfigRows = session.Document.Fields.Select(field => new ModConfigRow(field, ConfigEdited)).ToArray();
        ConfigCanRestore = session.CanRestore;
        ConfigSearch = "";
        FilterConfigRows();
        ConfigEdited();
        ConfigOpen = true;
    }

    private void EndConfigEditor()
    {
        _configLifetime?.Cancel();
        _configLifetime?.Dispose();
        _configLifetime = null;
        _configSession = null;
        ConfigOpen = ConfigBusy = false;
        ConfigRows = _allConfigRows = [];
        _configRoot = "";
        ConfigSearch = ConfigMessage = "";
    }

    private bool ConfigCurrent(CancellationToken token) =>
        !token.IsCancellationRequested && IsModsTab && IsModManageSection && !IsScanningMods &&
        TryGetCurrentModsPath(out var root) && root == _scannedModsRoot && root == _configRoot;

    [RelayCommand]
    private async Task OpenModConfigAsync(ModManageItem? item)
    {
        if (item == null || item.IsBackupItem || ConfigOpen || IsPackUpdating || !Mods.Contains(item) ||
            !TryGetCurrentModsPath(out var root) || root != _scannedModsRoot) return;
        CloseRescue();
        _configRoot = root;
        _configLifetime = new();
        var token = _configLifetime.Token;
        var path = item.FullPath;
        var id = item.UniqueId;
        try
        {
            var session = await Task.Run(() => new ModConfigSession(root, path, id), token);
            if (!ConfigCurrent(token) || item.FullPath != path || !Mods.Contains(item)) return;
            ConfigTitle = item.DisplayName;
            ShowConfig(session);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ConfigCurrent(token))
                await _dialogService.ShowMessageAsync("无法打开 Mod 配置", ex is JsonException ? "请检查 Mod 清单格式。" : ex.Message);
        }
        finally
        {
            if (!token.IsCancellationRequested && !ConfigOpen) EndConfigEditor();
        }
    }

    [RelayCommand]
    private async Task EditModValueAsync(ModConfigRow? row)
    {
        if (row == null || !row.IsInput || !ConfigOpen || ConfigBusy || _configLifetime == null ||
            !_allConfigRows.Contains(row) || DialogService.PlatformDialogBridge is not { } bridge) return;
        var token = _configLifetime.Token;
        try
        {
            if (!ConfigCurrent(token)) return;
            var text = await bridge.EditModValueAsync(row.Label, row.Text, row.IsInteger, token);
            if (text != null && ConfigCurrent(token) && _allConfigRows.Contains(row)) row.Text = text;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ConfigCurrent(token)) ConfigMessage = "输入未完成，" + ex.Message;
        }
    }

    [RelayCommand]
    private async Task CloseConfigAsync()
    {
        if (ConfigBusy || _configLifetime == null) return;
        var token = _configLifetime.Token;
        try
        {
            if (_allConfigRows.Any(r => r.Modified) &&
                !await _dialogService.ShowConfirmAsync("放弃更改", "未保存的更改将丢失，确定关闭吗？", token)) return;
            if (!token.IsCancellationRequested) EndConfigEditor();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    [RelayCommand]
    private Task SaveConfigAsync() => WriteConfigAsync(false);

    [RelayCommand]
    private Task RestoreConfigAsync() => WriteConfigAsync(true);

    private async Task WriteConfigAsync(bool restore)
    {
        if (ConfigBusy || _configLifetime == null || _configSession is not { } session ||
            (restore ? !ConfigCanRestore : !ConfigCanSave)) return;
        var token = _configLifetime.Token;
        if (!ConfigCurrent(token)) return;
        ConfigBusy = true;
        try
        {
            string prompt = restore
                ? "将恢复本启动器上一次保存前的配置，放弃未保存的编辑。当前文件会成为新的备份。"
                : $"将保存 {_allConfigRows.Count(r => r.Modified)} 项修改，包含搜索隐藏的改动，并在 Mods 外保留一份未加密的本地备份。";
            if (!await _dialogService.ShowConfirmAsync(restore ? "恢复配置" : "保存配置",
                $"{ConfigTitle}\n{prompt}\n仅修改当前实例原 Mod 的 config.json，独立方案副本不变。请先退出游戏。", token) ||
                !ConfigCurrent(token)) return;
            string[]? values = restore ? null : _allConfigRows.Select(row => row.Text ?? "").ToArray();
            bool staging = IsAndroidModStaging;
            var saved = await Task.Run(() =>
            {
                using var lease = staging ? null : global::SVL.Core.Platform.Services.PcSaveLibrary.AcquireGameLock(FarmDataPath);
                return session.Save(values, token);
            }, token);
            if (!ConfigCurrent(token)) return;
            ShowConfig(saved);
            ConfigMessage = restore ? "配置已恢复。" : "配置已保存，重新启动游戏后生效。";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ConfigCurrent(token)) ConfigMessage = "操作未完成，" + ex.Message;
        }
        finally { if (!token.IsCancellationRequested) ConfigBusy = false; }
    }
}
