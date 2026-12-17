using Avalonia.Controls;
using Avalonia;

namespace SVL.Avalonia.Views;

public partial class LaunchPageView : UserControl
{
    public LaunchPageView()
    {
        InitializeComponent();
        if (OperatingSystem.IsAndroid())
        {
            SizeChanged += (_, _) => ApplyMobileSizing();
            ApplyMobileSizing();
        }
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
        InstanceStatusText.Padding = shortScreen ? new Thickness(5, 2) : new Thickness(10, 4);
        foreach (var button in new[] { LaunchAction, VersionSelectAction, ModManageAction, VersionSettingsAction })
        {
            button.Height = shortScreen ? 28 : compact ? 32 : 36;
            button.MinHeight = 0;
            button.FontSize = shortScreen ? 12 : 13;
            button.Padding = new Thickness(6, 2);
        }
    }
}
