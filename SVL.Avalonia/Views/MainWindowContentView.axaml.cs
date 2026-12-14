using Avalonia.Controls;
using AvaloniaPath = Avalonia.Controls.Shapes.Path;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using System.Linq;

namespace SVL.Avalonia.Views;

/// <summary>
/// 桌面/Android 共用原 MainWindow 的导航、DataTemplates、页面容器、通知与浮动任务按钮。
/// Window 本身只承担操作系统窗口能力；Android 不会创建桌面 Window。
/// </summary>
public sealed partial class MainWindowContentView : UserControl
{
    public MainWindowContentView() => AvaloniaXamlLoader.Load(this);

    public ItemsControl NotificationContainerControl => this.FindControl<ItemsControl>("NotificationContainer")!;
    public Border WindowBackdropControl => this.FindControl<Border>("WindowBackdrop")!;
    public AvaloniaPath? MaximizeButtonIconControl => this.FindControl<AvaloniaPath>("MaximizeButtonIcon");
    public AvaloniaPath? RestoreButtonIconControl => this.FindControl<AvaloniaPath>("RestoreButtonIcon");

    public void ConfigureForMobile()
    {
        // 主界面按用户设置铺满屏幕，包括摄像头和系统栏区域。
        TopLevel.SetAutoSafeAreaPadding(this, false);
        Padding = new global::Avalonia.Thickness(0);
        this.FindControl<Grid>("ShellContent")!.Margin = new global::Avalonia.Thickness(6);
        this.FindControl<Grid>("ShellRoot")!.RowDefinitions[0].Height = new GridLength(40);
    }

    private Window? DesktopWindow => TopLevel.GetTopLevel(this) as Window;

    private void MinimizeButton_Click(object? sender, RoutedEventArgs e)
    {
        if (DesktopWindow is { } window) window.WindowState = WindowState.Minimized;
    }

    private void MaximizeButton_Click(object? sender, RoutedEventArgs e)
    {
        if (DesktopWindow is not { } window) return;
        window.WindowState = window.WindowState == WindowState.Maximized
            ? WindowState.Normal : WindowState.Maximized;
    }

    private void CloseButton_Click(object? sender, RoutedEventArgs e) => DesktopWindow?.Close();

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DesktopWindow is not { } window) return;
        if (e.Source is Control source &&
            (source is Button || source.GetVisualAncestors().Any(v => v is Button))) return;
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            window.BeginMoveDrag(e);
    }
}
