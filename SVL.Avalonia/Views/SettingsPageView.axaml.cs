using Avalonia.Controls;
using Avalonia.VisualTree;
using SVL.Avalonia.ViewModels;
using System.Diagnostics;

namespace SVL.Avalonia.Views;

public partial class SettingsPageView : UserControl
{
    public SettingsPageView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => EnsureSettingsDataContext();
        if (OperatingSystem.IsAndroid())
        {
            SizeChanged += (_, _) => ApplyMobileSizing();
            ApplyMobileSizing();
        }
    }

    private void ApplyMobileSizing()
    {
        var compact = Bounds.Height > 0 && Bounds.Height < 300;
        SettingsSidebarStack.Spacing = compact ? 2 : 6;
        SettingsSidebarSubtitle.IsVisible = !compact;
        SettingsNavFrame.Padding = new global::Avalonia.Thickness(compact ? 3 : 8);
        SettingsNavStack.Spacing = compact ? 0 : 4;
        foreach (var button in new[] { BasicTabAction, DownloadTabAction, PersonalizationTabAction, OtherTabAction, AboutTabAction })
        {
            button.Height = compact ? 28 : 36;
            button.MinHeight = 0;
            button.FontSize = compact ? 12 : 14;
            button.Padding = new global::Avalonia.Thickness(compact ? 4 : 8, 1);
            button.Margin = new global::Avalonia.Thickness(0, 0, 0, compact ? 1 : 4);
        }
        SettingsContentStack.Spacing = compact ? 5 : 8;
        SettingsPathCard.IsVisible = !compact;
        SettingsToolbarStatus.IsVisible = !compact;
        foreach (var button in new[] { SaveSettingsAction, OpenSettingsAction, ResetSettingsAction })
        {
            button.MinWidth = compact ? 0 : button == SaveSettingsAction ? 100 : button == OpenSettingsAction ? 90 : 112;
            button.FontSize = compact ? 12 : 14;
            button.Padding = new global::Avalonia.Thickness(compact ? 6 : 12, 0);
        }
    }

    private void EnsureSettingsDataContext()
    {
        if (DataContext is SettingsPageViewModel)
        {
            return;
        }

        // First try direct visual parent.
        var parentDataContext = this.GetVisualParent()?.DataContext;
        if (TryResolveSettingsDataContext(parentDataContext, out var directResolved))
        {
            DataContext = directResolved;
            global::SVL.Core.Platform.Diagnostics.RuntimeDebugLog.WriteLine("[SettingsPageView] DataContext resolved from direct parent.");
            return;
        }

        // Fallback: walk up visual ancestors to locate SettingsPageViewModel or MainWindowViewModel.
        foreach (var ancestor in this.GetSelfAndVisualAncestors())
        {
            if (TryResolveSettingsDataContext(ancestor.DataContext, out var resolved))
            {
                DataContext = resolved;
                global::SVL.Core.Platform.Diagnostics.RuntimeDebugLog.WriteLine("[SettingsPageView] DataContext resolved from visual ancestors.");
                return;
            }
        }

        global::SVL.Core.Platform.Diagnostics.RuntimeDebugLog.WriteLine("[SettingsPageView] Unable to resolve SettingsPageViewModel DataContext.");
    }

    private static bool TryResolveSettingsDataContext(object? candidate, out SettingsPageViewModel? resolved)
    {
        if (candidate is SettingsPageViewModel settingsVm)
        {
            resolved = settingsVm;
            return true;
        }

        if (candidate is MainWindowViewModel mainVm && mainVm.SettingsPage != null)
        {
            resolved = mainVm.SettingsPage;
            return true;
        }

        resolved = null;
        return false;
    }
}
