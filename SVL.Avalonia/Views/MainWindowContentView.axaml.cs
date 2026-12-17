using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Threading;
using SVL.Avalonia.Services;
using SVL.Avalonia.ViewModels;
using System.ComponentModel;
using System.Diagnostics;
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
        var host = this.FindControl<ContentControl>("PageHost")!;
        host.ClipToBounds = true;
        // Stable pages remain attached but hidden (not laid out or hit-tested).
        // Other pages still have the original ContentControl lifetime.
        var stack = new Grid { ClipToBounds = true };
        var parent = (Border)host.Parent!;
        parent.Child = null;
        stack.Children.Add(host);
        parent.Child = stack;
        host.ClearValue(ContentControl.ContentProperty);
        MainWindowViewModel? bound = null;
        void UpdatePage()
        {
            var model = bound?.CurrentPageViewModel;
            var watch = Stopwatch.StartNew();
            var reused = model is not null && _mobilePages.ContainsKey(model);
            var content = ResolveMobilePage(model);
            var builtMs = watch.Elapsed.TotalMilliseconds;
            _pageTransition?.Cancel();
            host.Opacity = 1;
            if (content is Control stable && model is not null && _mobilePages.ContainsKey(model))
            {
                host.IsVisible = false;
                host.Content = null;
                foreach (var page in _mobilePages.Values)
                    page.IsVisible = ReferenceEquals(page, stable);
                if (!stack.Children.Contains(stable)) stack.Children.Add(stable);
            }
            else
            {
                foreach (var page in _mobilePages.Values) page.IsVisible = false;
                host.IsVisible = true;
                if (!ReferenceEquals(host.Content, content)) host.Content = content;
            }
            MobileNavigationTrace.Report(model?.GetType().Name ?? "none", reused, builtMs,
                watch.Elapsed.TotalMilliseconds);
        }
        void OnPageChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainWindowViewModel.CurrentPageViewModel)) UpdatePage();
        }
        void Bind()
        {
            if (bound is not null) bound.PropertyChanged -= OnPageChanged;
            bound = DataContext as MainWindowViewModel;
            if (bound is not null) bound.PropertyChanged += OnPageChanged;
            UpdatePage();
        }
        Bind();
        AttachedToVisualTree += (_, _) => Bind();
        DataContextChanged += (_, _) =>
        {
            foreach (var page in _mobilePages.Values) stack.Children.Remove(page);
            _mobilePages.Clear();
            if (this.IsAttachedToVisualTree()) Bind();
        };
        host.PropertyChanged += (_, e) =>
        {
            if (e.Property == ContentControl.ContentProperty) QueuePageTransition(host);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _pageTransition?.Cancel();
            host.Opacity = 1;
            if (bound is not null) bound.PropertyChanged -= OnPageChanged;
            bound = null;
            host.Content = null;
            foreach (var page in _mobilePages.Values) stack.Children.Remove(page);
            _mobilePages.Clear();
        };
    }

    private readonly Dictionary<object, Control> _mobilePages = new(ReferenceEqualityComparer.Instance);

    private object? ResolveMobilePage(object? model)
    {
        if (model is null) return null;
        if (_mobilePages.TryGetValue(model, out var cached)) return cached;
        Control? view = model switch
        {
            LaunchPageViewModel => new LaunchPageView(),
            SettingsPageViewModel => new SettingsPageView(),
            TaskStatusPageViewModel => new TaskStatusPageView(),
            _ => null
        };
        if (view is null) return model;
        view.DataContext = model;
        _mobilePages[model] = view;
        return view;
    }

    private CancellationTokenSource? _pageTransition;

    // 单页短淡入，不同时保留新旧页面，不改变 Measure/Arrange，不阻断触摸。
    private void QueuePageTransition(ContentControl host)
    {
        _pageTransition?.Cancel();
        // Dense task lists and nested progress controls are expensive to composite as
        // a full-page translucent layer. Keep nav/button feedback instead.
        if (!host.IsVisible || host.Content is null || host.Content is TaskStatusPageView)
        {
            _pageTransition = null;
            host.Opacity = 1;
            return;
        }
        var source = _pageTransition = new CancellationTokenSource();
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                if (source.IsCancellationRequested || !ThemeService.AnimationsEnabled ||
                    !host.IsAttachedToVisualTree()) return;
                var animation = new Animation
                {
                    Duration = TimeSpan.FromMilliseconds(120),
                    Easing = new QuadraticEaseOut(),
                    Children =
                    {
                        new KeyFrame { Cue = new Cue(0), Setters = { new Setter(OpacityProperty, 0.90d) } },
                        new KeyFrame { Cue = new Cue(1), Setters = { new Setter(OpacityProperty, 1d) } }
                    }
                };
                await animation.RunAsync(host, source.Token);
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (ReferenceEquals(_pageTransition, source))
                {
                    _pageTransition = null;
                    host.Opacity = 1;
                }
                source.Dispose();
            }
        }, DispatcherPriority.Background);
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
