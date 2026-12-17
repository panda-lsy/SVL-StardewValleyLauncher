using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace SVL.Avalonia.Views;

public partial class DownloadPageView : UserControl
{
    public DownloadPageView()
    {
        InitializeComponent();
        if (OperatingSystem.IsAndroid())
        {
            SizeChanged += (_, _) => ApplyMobileSizing();
            ApplyMobileSizing();
        }
    }

    private IInputPane? _mobileInputPane;
    private TextBox? _focusedSteamInput;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (OperatingSystem.IsAndroid() && TopLevel.GetTopLevel(this)?.InputPane is { } pane)
        {
            _mobileInputPane = pane;
            pane.StateChanged += OnMobileInputPaneStateChanged;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_mobileInputPane is { } pane) pane.StateChanged -= OnMobileInputPaneStateChanged;
        _mobileInputPane = null;
        _focusedSteamInput = null;
        DownloadBodyScroll.Margin = default;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnSteamMobileInputFocused(object? sender, GotFocusEventArgs e)
    {
        if (_mobileInputPane is not { } pane || sender is not TextBox input) return;
        _focusedSteamInput = input;
        ApplySteamInputPane(pane.State == InputPaneState.Open ? pane.OccludedRect : default);
    }

    private void OnSteamMobileInputUnfocused(object? sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(_focusedSteamInput, sender)) return;
        _focusedSteamInput = null;
        DownloadBodyScroll.Margin = default;
    }

    private void OnMobileInputPaneStateChanged(object? sender, InputPaneStateEventArgs e) =>
        ApplySteamInputPane(e.NewState == InputPaneState.Open ? e.EndRect : default);

    private void ApplySteamInputPane(Rect occluded)
    {
        var input = _focusedSteamInput;
        var topLevel = TopLevel.GetTopLevel(this);
        var bottom = topLevel is null ? null : this.TranslatePoint(new Point(0, Bounds.Height), topLevel);
        var covered = input is not null && bottom.HasValue && occluded.Height > 0
            ? Math.Max(0, bottom.Value.Y - occluded.Top) : 0;
        DownloadBodyScroll.Margin = new Thickness(0, 0, 0, covered);
        if (covered > 0)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_focusedSteamInput, input)) input?.BringIntoView();
            }, DispatcherPriority.Loaded);
        }
    }

    private bool? _lastCompact;

    private void ApplyMobileSizing()
    {
        var compact = Bounds.Height > 0 && Bounds.Height < 300;
        if (_lastCompact == compact) return;
        _lastCompact = compact;
        DownloadSidebarItems.Spacing = compact ? 2 : 6;
        foreach (var category in new[] { GameCategoryAction, SmapiCategoryAction, ModsCategoryAction, ModpacksCategoryAction })
        {
            category.MinHeight = 0;
            category.Height = compact ? 32 : 44;
        }
        foreach (var subtitle in new[] { GameCategorySubtitle, SmapiCategorySubtitle, ModsCategorySubtitle, ModpacksCategorySubtitle })
            subtitle.IsVisible = !compact;
    }

    /// <summary>SteamCMD 日志实时滚动到底部，保证日志始终保持在底部显示。</summary>
    private void SteamCmdLogBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (sender is not TextBox box || string.IsNullOrEmpty(box.Text))
        {
            return;
        }

        try
        {
            // 把插入符移到末尾，TextBox 会把插入符（即末行）滚动到可视区。
            // 不能用 ScrollToLine(int.MaxValue)：会抛 ArgumentOutOfRangeException 导致 UI 崩溃。
            box.CaretIndex = box.Text.Length;
        }
        catch
        {
            // 兜底：滚动失败不影响使用
        }
    }
}
