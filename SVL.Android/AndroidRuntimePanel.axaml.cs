using Avalonia.Controls;
using Avalonia.Interactivity;
using SVL.Avalonia.Services;
using SVL.Avalonia.ViewModels;
using SVL.Core.Platform.IO;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>版本选择页中的 Android 导入与检测操作。</summary>
public sealed partial class AndroidRuntimePanel : UserControl
{
    private readonly MainWindowViewModel _shell = null!;
    private readonly Func<Action<string>, Task> _importPcGameZip = null!;
    private bool _busy;

    public AndroidRuntimePanel() => InitializeComponent();

    public AndroidRuntimePanel(MainWindowViewModel shell, Func<Action<string>, Task> importPcGameZip) : this()
    {
        _shell = shell;
        _importPcGameZip = importPcGameZip;
        InspectButton.Click += InspectInstalledGame;
        SizeChanged += (_, _) =>
        {
            if (Bounds.Height <= 0) return;
            InspectButton.Height = Bounds.Height;
            InspectButton.FontSize = Bounds.Height <= 27 ? 11 : 12;
            InspectButton.Padding = new global::Avalonia.Thickness(Bounds.Height <= 27 ? 2 : 4, 0);
        };
        AttachedToVisualTree += (_, _) =>
        {
            _shell.InstancesPage.ImportPcGameRequested += ImportGame;
            RefreshState();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _shell.InstancesPage.ImportPcGameRequested -= ImportGame;
        };
    }

    private void RefreshState()
    {
        InspectButton.IsEnabled = !_busy;
    }

    private void SetStatus(string message)
    {
        _shell.InstancesPage.Status = message;
    }

    private async void ImportGame()
    {
        if (_busy) return;
        _busy = true;
        RefreshState();
        try { await _importPcGameZip(SetStatus); }
        finally { _busy = false; RefreshState(); }
    }

    private async void InspectInstalledGame(object? sender, RoutedEventArgs args)
    {
        if (_busy) return;
        _busy = true;
        RefreshState();
        try
        {
            _shell.InstancesPage.RefreshFromSettingsChange();
            SetStatus("正在检查已安装游戏的本体和分包…");
            var preparation = PlatformAndroidSmapi.Current ?? throw new InvalidOperationException("Android 游戏检测服务暂不可用。");
            SetStatus(await preparation.InspectAsync(CancellationToken.None));
            if (DialogService.PlatformDialogBridge is { } bridge)
                await bridge.ShowMessageAsync("检测安卓版", _shell.InstancesPage.Status);
        }
        catch (Exception ex)
        {
            SetStatus("游戏检测失败：" + ex.Message);
            if (DialogService.PlatformDialogBridge is { } bridge)
                await bridge.ShowMessageAsync("检测安卓版", _shell.InstancesPage.Status);
        }
        finally { _busy = false; RefreshState(); }
    }

}
