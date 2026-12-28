using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.Input;
using Avalonia.Interactivity;
using SVL.Avalonia.ViewModels;
using SVL.Avalonia.Services;

namespace SVL.Avalonia.Views;

public partial class DebugConsoleWindow : Window
{
    private static readonly string[] SyncedResourceKeys =
    [
        "AccentBrush",
        "CardBrush",
        "BorderBrush",
        "SurfaceBrush",
        "WindowBackgroundBrush",
        "TextPrimaryBrush",
        "TextSecondaryBrush",
        "TextOnAccentBrush",
        "PillBg",
        "CategorySelectedBg",
        "CategoryIndicator"
    ];

    public DebugConsoleWindow()
    {
        InitializeComponent();
        CommandInput.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (DataContext is not DebugConsoleViewModel vm || !vm.CanSend || e.KeyModifiers != KeyModifiers.None) return;
            if (e.Key == Key.Enter)
            {
                if (vm.SendSmapiCommand.CanExecute(null)) vm.SendSmapiCommand.Execute(null);
            }
            else if (e.Key is Key.Up or Key.Down)
            {
                vm.Recall(e.Key == Key.Up ? -1 : 1);
                CommandInput.CaretIndex = vm.Input.Length;
            }
            else return;
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        RefreshThemeResources();
        LogScrollViewer.ScrollChanged += (_, e) =>
        {
            if (e.ExtentDelta.Y > 0 && LogScrollViewer.Extent.Height - LogScrollViewer.Viewport.Height - LogScrollViewer.Offset.Y <= e.ExtentDelta.Y + 8)
                LogScrollViewer.ScrollToEnd();
        };
        ThemeService.ThemeChanged += OnThemeChanged;
        Closed += OnClosed;
    }

    private void OnThemeChanged()
    {
        Dispatcher.UIThread.Post(RefreshThemeResources);
    }

    private void RefreshThemeResources()
    {
        var appResources = Application.Current?.Resources;
        if (appResources == null)
        {
            return;
        }

        foreach (var key in SyncedResourceKeys)
        {
            if (appResources.TryGetValue(key, out var value))
            {
                Resources[key] = value;
            }
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        ThemeService.ThemeChanged -= OnThemeChanged;
        Closed -= OnClosed;
    }
}
