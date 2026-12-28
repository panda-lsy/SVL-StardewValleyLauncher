using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SVL.Avalonia.Services;

namespace SVL.Avalonia.ViewModels;

public partial class DebugConsoleViewModel
{
    private readonly List<string> _history = [];
    private int _cursor;
    private string _draft = "";
    private Process? _session;
    [ObservableProperty] private bool _canSend;
    [ObservableProperty] private string _input = "";
    [ObservableProperty] private string _terminalStatus = "";

    private void SessionChanged()
    {
        var current = SmapiTerminal.Instance.Current;
        if (_session != current)
        {
            _history.Clear();
            _cursor = 0;
            PanelReset();
            _session = current;
        }
        CanSend = current != null;
        TerminalStatus = CanSend ? "SMAPI 已连接 · Enter 发送 · ↑ ↓ 历史" : "等待 SVL 启动 SMAPI";
    }

    private void PanelReset() => Input = _draft = "";

    internal void Recall(int delta)
    {
        if (_cursor == _history.Count) _draft = Input;
        _cursor = Math.Clamp(_cursor + delta, 0, _history.Count);
        Input = _cursor == _history.Count ? _draft : _history[_cursor];
    }

    [RelayCommand]
    private async Task SendSmapiAsync(string? shortcut)
    {
        var target = _session;
        if (!CanSend || target == null) return;
        var line = shortcut ?? Input;
        try
        {
            await SmapiTerminal.Instance.SendAsync(target, line);
            if (target != _session) return;
            var command = line.Trim();
            if (_history.LastOrDefault() != command) _history.Add(command);
            if (_history.Count > 40) _history.RemoveAt(0);
            _cursor = _history.Count;
            if (shortcut == null && Input == line) PanelReset();
            TerminalStatus = "已发送到 SMAPI · 请查看日志响应";
        }
        catch (Exception e) { if (target == _session) TerminalStatus = e.Message; }
    }
}