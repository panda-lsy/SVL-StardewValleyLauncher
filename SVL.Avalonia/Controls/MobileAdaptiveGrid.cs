using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;

namespace SVL.Avalonia.Controls;

/// <summary>在 Android 横屏中按可用宽度分配侧栏，桌面布局保持原始列宽。</summary>
public sealed class MobileAdaptiveGrid : Grid
{
    private bool _adapted;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!OperatingSystem.IsAndroid() || _adapted) return;
        _adapted = true;
        ApplyMobileLayout(this);
    }

    public static void ApplyMobileLayout(Grid grid)
    {
        if (grid.ColumnDefinitions.Count < 2) return;
        var sidebar = grid.ColumnDefinitions[0];
        sidebar.Width = new GridLength(28, GridUnitType.Star);
        sidebar.MinWidth = 170;
        sidebar.MaxWidth = 250;
        grid.ColumnDefinitions[^1].Width = new GridLength(72, GridUnitType.Star);

        // 短横屏中侧栏也必须能滚动，否则底部的操作会不可达。
        foreach (var child in grid.Children.OfType<Border>())
        {
            if (!child.Classes.Contains("mobileScrollableSidebar") || child.Child is not { } content || content is ScrollViewer)
                continue;
            child.Child = null;
            child.Child = new ScrollViewer
            {
                Content = content,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
        }
    }
}
