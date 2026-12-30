using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SVL.Avalonia.Services;
using SVL.Avalonia.ViewModels;

namespace SVL.Avalonia.Views;

public partial class VersionSettingsPageView : UserControl
{
    private VersionSettingsPageViewModel? _boundVm;
    private string? _lastSection;

    public VersionSettingsPageView()
    {
        InitializeComponent();
        if (OperatingSystem.IsAndroid())
        {
            Classes.Add("touchModActions");
            SizeChanged += (_, _) => ApplyMobileSizing();
            ApplyMobileSizing();
        }

        AttachedToVisualTree += (_, _) => BindVm();
        DetachedFromVisualTree += (_, _) => UnbindVm();
        DataContextChanged += (_, _) =>
        {
            if (this.IsAttachedToVisualTree()) BindVm();
        };
    }

    private void BindVm()
    {
        var vm = DataContext as VersionSettingsPageViewModel;
        if (ReferenceEquals(vm, _boundVm)) return;
        UnbindVm();
        _boundVm = vm;
        if (_boundVm is not null)
        {
            _lastSection = _boundVm.SelectedSection;
            _boundVm.PropertyChanged += OnVmPropertyChanged;
        }
    }

    private void UnbindVm()
    {
        _boundVm?.LeaveRescue();
        _boundVm?.LeaveFarmSync();
        if (_boundVm is not null)
            _boundVm.PropertyChanged -= OnVmPropertyChanged;
        _boundVm = null;
        MotionHelper.Reset(VersionBody);
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_boundVm is null || e.PropertyName != nameof(VersionSettingsPageViewModel.SelectedSection))
            return;
        if (string.Equals(_lastSection, _boundVm.SelectedSection, StringComparison.Ordinal))
            return;

        _lastSection = _boundVm.SelectedSection;
        Dispatcher.UIThread.Post(() =>
        {
            if (this.IsAttachedToVisualTree() && VersionBody.IsVisible)
                MotionHelper.AnimateEnter(VersionBody, offsetX: 0d, offsetY: 8d, startOpacity: 1.0d, durationMs: 160);
        }, DispatcherPriority.Loaded);
    }

    private void ApplyMobileSizing()
    {
        var compact = Bounds.Height > 0 && Bounds.Height < 300;
        VersionSidebar.Margin = new global::Avalonia.Thickness(compact ? 1 : 8);
        VersionSidebar.Padding = new global::Avalonia.Thickness(compact ? 4 : 8);
        VersionSidebarHeading.Padding = compact ? new global::Avalonia.Thickness(6, 3) : new global::Avalonia.Thickness(14, 10);
        VersionSidebarHeading.Margin = new global::Avalonia.Thickness(0, 0, 0, compact ? 2 : 10);
        VersionSidebarTitle.FontSize = compact ? 13 : 18;
        VersionNavFrame.Padding = new global::Avalonia.Thickness(compact ? 3 : 8);
        VersionNavFrame.Margin = new global::Avalonia.Thickness(0, 0, 0, compact ? 2 : 10);
        VersionNavStack.Spacing = compact ? 1 : 4;
        foreach (var button in new[] { VersionOverviewAction, VersionInstallAction, VersionModsAction, VersionFarmsAction, VersionSettingsAction, VersionExportAction })
        {
            button.Height = compact ? 28 : 40;
            button.MinHeight = 0;
            button.FontSize = compact ? 12 : 14;
            button.Padding = new global::Avalonia.Thickness(compact ? 4 : 12, 1);
        }
        foreach (var icon in new[] { VersionOverviewIcon, VersionInstallIcon, VersionModsIcon, VersionFarmsIcon, VersionSettingsIcon, VersionExportIcon })
        {
            icon.Width = icon.Height = compact ? 18 : 24;
            icon.Margin = new global::Avalonia.Thickness(0, 0, compact ? 6 : 10, 0);
        }
        VersionSidebarInfo.IsVisible = !compact;
        VersionSidebarStatus.Padding = compact ? new global::Avalonia.Thickness(5, 3) : new global::Avalonia.Thickness(12, 10);
        VersionStatusText.FontSize = compact ? 10 : 12;
        VersionStatusText.MaxLines = compact ? 2 : int.MaxValue;
        VersionBody.Margin = new global::Avalonia.Thickness(compact ? 6 : 12);
    }

    private void OnTagChipPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not ToggleButton { DataContext: ModTagPanelItem item } tagChip)
        {
            return;
        }

        var point = e.GetCurrentPoint(tagChip);
        if (!point.Properties.IsRightButtonPressed)
        {
            return;
        }

        // 仅自定义标签允许弹出右键菜单，避免普通标签出现无效菜单。
        if (!item.IsCustomTag)
        {
            e.Handled = true;
        }
    }

    private static ModTagPanelItem? ResolveTagItemFromMenuSender(object? sender)
    {
        if (sender is not MenuItem menuItem)
        {
            return null;
        }

        if (menuItem.Tag is ModTagPanelItem fromTag)
        {
            return fromTag;
        }

        if (menuItem.DataContext is ModTagPanelItem fromDataContext)
        {
            return fromDataContext;
        }

        if (menuItem.Parent is ContextMenu { PlacementTarget: Control { DataContext: ModTagPanelItem fromPlacement } })
        {
            return fromPlacement;
        }

        return null;
    }

    private void OnCustomTagRenameClicked(object? sender, RoutedEventArgs e)
    {
        var item = ResolveTagItemFromMenuSender(sender);
        if (item == null || !item.IsCustomTag)
        {
            return;
        }

        if (DataContext is not VersionSettingsPageViewModel viewModel)
        {
            return;
        }

        if (viewModel.RenameCustomTagFromChipCommand.CanExecute(item))
        {
            viewModel.RenameCustomTagFromChipCommand.Execute(item);
        }
    }

    private void OnCustomTagDeleteClicked(object? sender, RoutedEventArgs e)
    {
        var item = ResolveTagItemFromMenuSender(sender);
        if (item == null || !item.IsCustomTag)
        {
            return;
        }

        if (DataContext is not VersionSettingsPageViewModel viewModel)
        {
            return;
        }

        if (viewModel.DeleteCustomTagFromChipCommand.CanExecute(item))
        {
            viewModel.DeleteCustomTagFromChipCommand.Execute(item);
        }
    }
}
