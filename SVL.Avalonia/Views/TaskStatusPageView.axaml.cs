using Avalonia.Controls;

namespace SVL.Avalonia.Views;

public partial class TaskStatusPageView : UserControl
{
    public TaskStatusPageView()
    {
        InitializeComponent();
        if (OperatingSystem.IsAndroid())
        {
            var header = this.FindControl<Grid>("TaskListHeader")!;
            var button = this.FindControl<Button>("ClearCompletedButton")!;
            header.ColumnDefinitions = new ColumnDefinitions("*");
            header.RowDefinitions = new RowDefinitions("Auto,Auto");
            Grid.SetColumn(button, 0);
            Grid.SetRow(button, 1);
            button.HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Left;
            button.Margin = new global::Avalonia.Thickness(0, 6, 0, 0);
            SizeChanged += (_, _) => ApplyMobileSizing();
            ApplyMobileSizing();
        }
    }

    private void ApplyMobileSizing()
    {
        var compact = Bounds.Height > 0 && Bounds.Height < 300;
        TaskListHeader.Margin = new global::Avalonia.Thickness(0, 0, 0, compact ? 3 : 10);
        ClearCompletedButton.Height = compact ? 28 : 34;
        ClearCompletedButton.MinHeight = 0;
        ClearCompletedButton.MinWidth = compact ? 0 : 92;
        ClearCompletedButton.Padding = new global::Avalonia.Thickness(compact ? 6 : 12, 1);
        ClearCompletedButton.FontSize = compact ? 12 : 14;
        ClearCompletedButton.Margin = new global::Avalonia.Thickness(0, compact ? 2 : 6, 0, 0);
        TaskEmptyStack.Spacing = compact ? 3 : 8;
        TaskEmptyIcon.Width = TaskEmptyIcon.Height = compact ? 24 : 40;
        TaskEmptyHint.IsVisible = !compact;
        GoDownloadButton.MinWidth = compact ? 0 : 120;
        GoDownloadButton.Height = compact ? 28 : 34;
        GoDownloadButton.MinHeight = 0;
        GoDownloadButton.FontSize = compact ? 12 : 14;
        GoDownloadButton.Padding = new global::Avalonia.Thickness(compact ? 6 : 12, 1);
        GoDownloadButton.Margin = new global::Avalonia.Thickness(0, compact ? 2 : 8, 0, 0);
    }
}
