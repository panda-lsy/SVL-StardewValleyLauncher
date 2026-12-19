using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SVL.Avalonia.Services;
using SVL.Avalonia.ViewModels;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using AvaloniaPath = Avalonia.Controls.Shapes.Path;

namespace SVL.Avalonia.Views;

/// <summary>
/// 桌面/Android 共用原 MainWindow 的导航、DataTemplates、页面容器、通知与浮动任务按钮。
/// Window 本身只承担操作系统窗口能力；Android 不会创建桌面 Window。
/// </summary>
public sealed partial class MainWindowContentView : UserControl
{
    private bool _isMobileShell;
    private bool _navIndicatorInitialized;
    private bool _lastIndicatorVisible;
    private bool _hasShownFirstPage;
    private int _lastNavIndex = -1;
    private MainWindowViewModel? _shellVm;

    public MainWindowContentView()
    {
        AvaloniaXamlLoader.Load(this);
        var host = this.FindControl<ContentControl>("PageHost");
        if (host is not null)
        {
            host.PropertyChanged += (_, e) =>
            {
                if (!_isMobileShell && e.Property == ContentControl.ContentProperty)
                    QueueDesktopPageTransition(host);
            };
        }

        AttachedToVisualTree += (_, _) =>
        {
            AttachShellVm();
            ThemeService.ThemeChanged += OnShellThemeChanged;
            SyncNavTaskPulse();
            ScheduleNavIndicatorUpdate(allowAnimate: false);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            ThemeService.ThemeChanged -= OnShellThemeChanged;
            DetachShellVm();
            if (host is not null) MotionHelper.Reset(host);
        };
        DataContextChanged += (_, _) =>
        {
            if (this.IsAttachedToVisualTree())
            {
                AttachShellVm();
                SyncNavTaskPulse();
                ScheduleNavIndicatorUpdate(allowAnimate: false);
            }
        };

        var navPanel = this.FindControl<StackPanel>("NavButtonsPanel");
        if (navPanel is not null)
            navPanel.SizeChanged += (_, _) => UpdateNavIndicator(allowAnimate: _navIndicatorInitialized);
    }

    public ItemsControl NotificationContainerControl => this.FindControl<ItemsControl>("NotificationContainer")!;
    public Border WindowBackdropControl => this.FindControl<Border>("WindowBackdrop")!;
    public AvaloniaPath? MaximizeButtonIconControl => this.FindControl<AvaloniaPath>("MaximizeButtonIcon");
    public AvaloniaPath? RestoreButtonIconControl => this.FindControl<AvaloniaPath>("RestoreButtonIcon");

    public void ConfigureForMobile()
    {
        _isMobileShell = true;
        // 主界面按用户设置铺满屏幕，包括摄像头和系统栏区域。
        TopLevel.SetAutoSafeAreaPadding(this, false);
        Padding = new global::Avalonia.Thickness(0);
        this.FindControl<Grid>("ShellContent")!.Margin = new global::Avalonia.Thickness(6);
        this.FindControl<Grid>("ShellRoot")!.RowDefinitions[0].Height = new GridLength(40);
        if (this.FindControl<Border>("NavActivePill") is { } pill) pill.Height = 30;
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
            MotionHelper.Reset(host);
            foreach (var page in _mobilePages.Values)
                MotionHelper.Reset(page);

            if (content is Control stable && model is not null && _mobilePages.ContainsKey(model))
            {
                host.IsVisible = false;
                host.Content = null;
                foreach (var page in _mobilePages.Values)
                    page.IsVisible = ReferenceEquals(page, stable);
                if (!stack.Children.Contains(stable)) stack.Children.Add(stable);
                TriggerDirectionalPageEnter(stable, model);
            }
            else
            {
                foreach (var page in _mobilePages.Values) page.IsVisible = false;
                host.IsVisible = true;
                if (!ReferenceEquals(host.Content, content)) host.Content = content;
                if (content is not null) TriggerDirectionalPageEnter(host, model);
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
        DetachedFromVisualTree += (_, _) =>
        {
            MotionHelper.Reset(host);
            if (bound is not null) bound.PropertyChanged -= OnPageChanged;
            bound = null;
            host.Content = null;
            foreach (var page in _mobilePages.Values)
            {
                MotionHelper.Reset(page);
                stack.Children.Remove(page);
            }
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

    private void QueueDesktopPageTransition(ContentControl host)
    {
        if (!host.IsVisible || host.Content is null)
        {
            MotionHelper.Reset(host);
            return;
        }

        TriggerDirectionalPageEnter(host, host.Content);
    }

    private void TriggerDirectionalPageEnter(Visual target, object? model)
    {
        var navIndex = GetNavIndex(model);
        if (!_hasShownFirstPage)
        {
            _hasShownFirstPage = true;
            _lastNavIndex = navIndex;
            MotionHelper.Reset(target);
            return;
        }

        double offsetX;
        if (navIndex >= 0 && _lastNavIndex >= 0)
            offsetX = navIndex == _lastNavIndex ? 0d : (navIndex > _lastNavIndex ? 18d : -18d);
        else if (navIndex < 0)
            offsetX = 22d;
        else
            offsetX = -22d;

        _lastNavIndex = navIndex;

        var isTaskList = model is TaskStatusPageViewModel;
        MotionHelper.AnimateEnter(
            target,
            offsetX: offsetX,
            offsetY: 0d,
            startOpacity: isTaskList ? 1.0d : 0.28d,
            durationMs: isTaskList ? 160 : 200);
    }

    private static int GetNavIndex(object? model) => model switch
    {
        LaunchPageViewModel => 0,
        DownloadPageViewModel => 1,
        TaskStatusPageViewModel => 2,
        KeymapPageViewModel => 3,
        SettingsPageViewModel => 4,
        _ => -1
    };

    private void AttachShellVm()
    {
        var vm = DataContext as MainWindowViewModel;
        if (ReferenceEquals(vm, _shellVm)) return;
        DetachShellVm();
        _shellVm = vm;
        if (_shellVm is not null)
            _shellVm.PropertyChanged += OnShellVmPropertyChanged;
        SyncFullScreenShell();
    }

    private void DetachShellVm()
    {
        if (_shellVm is not null)
            _shellVm.PropertyChanged -= OnShellVmPropertyChanged;
        _shellVm = null;
    }

    private void OnShellThemeChanged()
    {
        if (Dispatcher.UIThread.CheckAccess())
            SyncNavTaskPulse();
        else
            Dispatcher.UIThread.Post(SyncNavTaskPulse);
    }

    private void OnShellVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.IsLaunchPage)
            or nameof(MainWindowViewModel.IsDownloadPage)
            or nameof(MainWindowViewModel.IsTasksPage)
            or nameof(MainWindowViewModel.IsKeymapPage)
            or nameof(MainWindowViewModel.IsSettingsPage)
            or nameof(MainWindowViewModel.HasKeymapPage))
        {
            ScheduleNavIndicatorUpdate(allowAnimate: true);
        }

        if (e.PropertyName == nameof(MainWindowViewModel.ShowTaskNavSoftHint))
            SyncNavTaskPulse();

        if (e.PropertyName == nameof(MainWindowViewModel.IsKeymapFullScreen))
            SyncFullScreenShell();
    }

    private void SyncFullScreenShell()
    {
        var fullScreen = _shellVm?.IsKeymapFullScreen == true;
        if (this.FindControl<Grid>("ShellRoot") is { } root && root.RowDefinitions.Count > 0)
            root.RowDefinitions[0].Height = new GridLength(fullScreen ? 0 : (_isMobileShell ? 40 : 48));
        if (this.FindControl<Grid>("ShellContent") is { } content)
            content.Margin = fullScreen ? new Thickness(0) : new Thickness(_isMobileShell ? 6 : 16);
        if (this.FindControl<Border>("ShellPagePanel") is { } panel)
        {
            if (fullScreen)
            {
                panel.CornerRadius = new CornerRadius(0);
                panel.BorderThickness = new Thickness(0);
                panel.Padding = new Thickness(0);
            }
            else
            {
                panel.ClearValue(Border.CornerRadiusProperty);
                panel.ClearValue(Border.BorderThicknessProperty);
                panel.ClearValue(Border.PaddingProperty);
            }
        }
    }

    private void SyncNavTaskPulse()
    {
        var dot = this.FindControl<Ellipse>("TaskNavSoftHintDot");
        if (dot is null) return;
        dot.Classes.Set("active", _shellVm?.ShowTaskNavSoftHint == true && ThemeService.AnimationsEnabled);
    }

    private void ScheduleNavIndicatorUpdate(bool allowAnimate)
    {
        Dispatcher.UIThread.Post(() => UpdateNavIndicator(allowAnimate), DispatcherPriority.Loaded);
    }

    private void UpdateNavIndicator(bool allowAnimate)
    {
        var pill = this.FindControl<Border>("NavActivePill");
        var bar = this.FindControl<Border>("NavActiveIndicator");
        if (pill is null || bar is null || _shellVm is null)
            return;

        Button? activeBtn =
            _shellVm.IsLaunchPage ? this.FindControl<Button>("NavLaunchBtn") :
            _shellVm.IsDownloadPage ? this.FindControl<Button>("NavDownloadBtn") :
            _shellVm.IsTasksPage ? this.FindControl<Button>("NavTasksBtn") :
            _shellVm.IsKeymapPage ? this.FindControl<Button>("NavKeymapBtn") :
            _shellVm.IsSettingsPage ? this.FindControl<Button>("NavSettingsBtn") :
            null;

        if (activeBtn is not { IsVisible: true } || activeBtn.Bounds.Width <= 1d)
        {
            _lastIndicatorVisible = false;
            pill.Opacity = 0d;
            bar.Opacity = 0d;
            return;
        }

        var instant = !_navIndicatorInitialized || !allowAnimate || !ThemeService.AnimationsEnabled || !_lastIndicatorVisible;
        pill.Classes.Set("instant", instant);
        bar.Classes.Set("instant", instant);

        var pillWidth = Math.Max(0d, activeBtn.Bounds.Width - 4d);
        var pillX = activeBtn.Bounds.X + 2d;
        var barWidth = Math.Max(16d, activeBtn.Bounds.Width - 18d);
        var barX = activeBtn.Bounds.X + (activeBtn.Bounds.Width - barWidth) / 2d;

        pill.Width = pillWidth;
        pill.RenderTransform = global::Avalonia.Media.Transformation.TransformOperations.Parse(
            string.Create(CultureInfo.InvariantCulture, $"translateX({pillX:0.##}px)"));
        pill.Opacity = 1d;

        bar.Width = barWidth;
        bar.RenderTransform = global::Avalonia.Media.Transformation.TransformOperations.Parse(
            string.Create(CultureInfo.InvariantCulture, $"translateX({barX:0.##}px)"));
        bar.Opacity = 1d;

        _navIndicatorInitialized = true;
        _lastIndicatorVisible = true;

        if (instant)
        {
            Dispatcher.UIThread.Post(() =>
            {
                pill.Classes.Set("instant", false);
                bar.Classes.Set("instant", false);
            }, DispatcherPriority.Loaded);
        }
    }

    private void BrandJunimo_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (this.FindControl<Image>("BrandJunimo") is { } brand)
            MotionHelper.AnimateHop(brand);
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
