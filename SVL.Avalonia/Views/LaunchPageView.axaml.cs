using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SVL.Avalonia.Services;
using SVL.Avalonia.ViewModels;

namespace SVL.Avalonia.Views;

public partial class LaunchPageView : UserControl
{
    private LaunchPageViewModel? _boundVm;
    private (string Name, string Icon) _lastPopKey;
    private bool _hasEnteredOnce;

    public LaunchPageView()
    {
        InitializeComponent();
        if (OperatingSystem.IsAndroid())
        {
            SizeChanged += (_, _) => ApplyMobileSizing();
            ApplyMobileSizing();
        }

        Loaded += (_, _) =>
        {
            BindVm();
            if (!_hasEnteredOnce)
            {
                _hasEnteredOnce = true;
                ScheduleContentStagger();
            }
        };
        AttachedToVisualTree += (_, _) => BindVm();
        DetachedFromVisualTree += (_, _) => UnbindVm();
        DataContextChanged += (_, _) =>
        {
            if (this.IsAttachedToVisualTree()) BindVm();
        };
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && IsVisible && _hasEnteredOnce)
                ScheduleContentStagger();
        };
    }

    private (bool Short, bool Compact)? _lastSizing;

    private void ApplyMobileSizing()
    {
        var shortScreen = Bounds.Height > 0 && Bounds.Height < 300;
        var compact = Bounds.Height <= 440;
        if (_lastSizing == (shortScreen, compact)) return;
        _lastSizing = (shortScreen, compact);
        LaunchContentStack.Spacing = shortScreen ? 4 : 8;
        var size = shortScreen ? 30d : compact ? 58d : 76d;
        InstanceIconBox.Width = InstanceIconBox.Height = size;
        InstanceIcon.Width = InstanceIcon.Height = size * 0.72;
        InstanceSummary.Margin = shortScreen ? new Thickness(3, 3, 3, 2) : new Thickness(6, 6, 6, 4);
        InstanceSummary.Spacing = shortScreen ? 2 : compact ? 3 : 5;
        InstanceActions.Margin = shortScreen ? new Thickness(3, 0, 3, 3) : new Thickness(6, 0, 6, 6);
        InstanceActions.Spacing = shortScreen ? 3 : compact ? 4 : 6;
        InstanceNameText.FontSize = shortScreen ? 12 : 16;
        InstanceNameText.MaxLines = shortScreen ? 1 : 2;
        InstanceNameText.TextTrimming = shortScreen ? global::Avalonia.Media.TextTrimming.CharacterEllipsis : global::Avalonia.Media.TextTrimming.None;
        InstanceVersionText.FontSize = shortScreen ? 11 : 13;
        InstanceVersionText.MaxLines = 1;
        InstanceVersionText.TextTrimming = global::Avalonia.Media.TextTrimming.CharacterEllipsis;
        InstanceStatusText.FontSize = shortScreen ? 10 : 12;
        InstanceStatusPill.Padding = shortScreen ? new Thickness(6, 2) : new Thickness(10, 3);
        foreach (var button in new[] { LaunchAction, VersionSelectAction, ModManageAction, VersionSettingsAction })
        {
            button.Height = shortScreen ? 28 : compact ? 32 : 36;
            button.MinHeight = 0;
            button.FontSize = shortScreen ? 12 : 13;
            button.Padding = new Thickness(6, 2);
        }
    }

    private void BindVm()
    {
        var vm = DataContext as LaunchPageViewModel;
        if (ReferenceEquals(vm, _boundVm)) return;
        UnbindVm();
        _boundVm = vm;
        if (_boundVm is not null)
        {
            _lastPopKey = (_boundVm.InstanceName ?? string.Empty, _boundVm.InstanceIconSource ?? string.Empty);
            _boundVm.PropertyChanged += OnVmPropertyChanged;
        }
    }

    private void UnbindVm()
    {
        if (_boundVm is not null)
            _boundVm.PropertyChanged -= OnVmPropertyChanged;
        _boundVm = null;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_boundVm is null) return;
        if (e.PropertyName is not (nameof(LaunchPageViewModel.InstanceName) or nameof(LaunchPageViewModel.InstanceIconSource)))
            return;

        var key = (_boundVm.InstanceName ?? string.Empty, _boundVm.InstanceIconSource ?? string.Empty);
        if (string.IsNullOrWhiteSpace(key.Item1) || key == _lastPopKey)
            return;

        _lastPopKey = key;
        Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible && this.IsAttachedToVisualTree())
                MotionHelper.AnimatePop(InstanceIconBox, 0.88d, 1.04d, 260);
        }, DispatcherPriority.Loaded);
    }

    private void ScheduleContentStagger()
    {
        if (!ThemeService.AnimationsEnabled) return;
        if (OperatingSystem.IsAndroid() && Bounds.Height > 0 && Bounds.Height < 300) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!IsVisible || !this.IsAttachedToVisualTree() || !ThemeService.AnimationsEnabled)
                return;

            var index = 0;
            foreach (var child in LaunchContentStack.Children)
            {
                if (!child.IsVisible || index >= 5) continue;
                MotionHelper.AnimateEnter(child, offsetX: 0d, offsetY: 10d, startOpacity: 0.35d, durationMs: 200, delayMs: index * 40);
                index++;
            }
        }, DispatcherPriority.Loaded);
    }

    private void InstanceIconBox_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        MotionHelper.AnimateSquishBounce(InstanceIconBox);
    }
}
