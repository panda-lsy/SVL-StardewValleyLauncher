using Avalonia.Controls;
using Avalonia.Controls.Templates;
using System.ComponentModel;
using SVL.Avalonia.Services;
using Avalonia.VisualTree;
using SVL.Avalonia.ViewModels;
using System.Diagnostics;
using Avalonia.Threading;

namespace SVL.Avalonia.Views;

public partial class SettingsPageView : UserControl
{
    public SettingsPageView() : this(OperatingSystem.IsAndroid()) { }

    internal SettingsPageView(bool deferDownloadCards)
    {
        _deferDownloadCards = deferDownloadCards;
        InitializeComponent();
        AttachedToVisualTree += (_, _) =>
        {
            EnsureSettingsDataContext();
            BindSections();
        };
        DetachedFromVisualTree += (_, _) => UnbindSections();
        DataContextChanged += (_, _) =>
        {
            if (this.IsAttachedToVisualTree()) BindSections();
        };
        if (_deferDownloadCards)
        {
            _downloadCardTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(120) };
            _downloadCardTimer.Tick += (_, _) => BuildNextDownloadCard();
            PropertyChanged += (_, e) =>
            {
                if (e.Property == IsVisibleProperty) ScheduleDownloadCards();
            };
        }
        if (OperatingSystem.IsAndroid())
        {
            SizeChanged += (_, _) => ApplyMobileSizing();
            ApplyMobileSizing();
        }
    }

    private SettingsPageViewModel? _sectionModel;
    private readonly Dictionary<int, Control> _sections = new();
    private readonly DispatcherTimer? _downloadCardTimer;
    private readonly bool _deferDownloadCards;
    private int _nextDownloadCard;
    private int _visibleSection = -1;
    private TextBlock? _downloadLoadingHint;

    private void BindSections()
    {
        var model = DataContext as SettingsPageViewModel;
        if (!ReferenceEquals(model, _sectionModel))
        {
            UnbindSections();
            SettingsSections.Children.Clear();
            _sections.Clear();
            _nextDownloadCard = 0;
            _visibleSection = -1;
            _downloadLoadingHint = null;
            _sectionModel = model;
            if (model is not null) model.PropertyChanged += OnSectionChanged;
        }
        ShowSection();
    }

    private void UnbindSections()
    {
        _downloadCardTimer?.Stop();
        if (_sectionModel is not null) _sectionModel.PropertyChanged -= OnSectionChanged;
        _sectionModel = null;
    }

    private void OnSectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsPageViewModel.SelectedTabIndex)) ShowSection();
    }

    private void ShowSection()
    {
        if (_sectionModel is not { } model) return;
        var index = Math.Clamp(model.SelectedTabIndex, 0, 4);
        var watch = Stopwatch.StartNew();
        var reused = _sections.TryGetValue(index, out var section);
        if (!reused)
        {
            if (!Resources.TryGetResource($"SettingsSection{index}", null, out var value) ||
                value is not IDataTemplate template)
                throw new InvalidOperationException($"Settings section {index} template missing.");
            section = template.Build(model) ?? throw new InvalidOperationException("Settings section is empty.");
            section.DataContext = model;
            _sections.Add(index, section);
            SettingsSections.Children.Add(section);
        }
        var previousSection = _visibleSection;
        foreach (var pair in _sections) pair.Value.IsVisible = pair.Key == index;
        if (OperatingSystem.IsAndroid() && previousSection != index)
            SettingsContentScroll.Offset = default;
        _visibleSection = index;
        if (previousSection >= 0 && previousSection != index && section is not null &&
            IsVisible && this.IsAttachedToVisualTree())
        {
            MotionHelper.AnimateEnter(section, offsetX: 0d, offsetY: 8d, startOpacity: 1.0d, durationMs: 160);
        }
        if (index == 1 && section is StackPanel downloadPanel)
        {
            if (_deferDownloadCards && _nextDownloadCard <= 5)
            {
                if (_downloadLoadingHint is null)
                {
                    _downloadLoadingHint = new TextBlock { Text = "正在准备下载设置…", Opacity = 0.7 };
                    downloadPanel.Children.Add(_downloadLoadingHint);
                }
            }
            else if (!_deferDownloadCards)
            {
                while (_nextDownloadCard <= 5) BuildDownloadCard(downloadPanel, model);
            }
        }
        ScheduleDownloadCards();
        if (OperatingSystem.IsAndroid())
            MobileNavigationTrace.Stage($"settings-section-{index}-{(reused ? "reuse" : "build")}", watch.Elapsed.TotalMilliseconds);
    }

    // Publish the lightweight section before creating its expensive controls.
    // Background-priority ticks build one card at a time, only while visible.
    private void ScheduleDownloadCards()
    {
        if (_downloadCardTimer is null) return;
        if (_sectionModel is not null && _visibleSection == 1 && _nextDownloadCard <= 5 &&
            IsVisible && this.IsAttachedToVisualTree())
            _downloadCardTimer.Start();
        else _downloadCardTimer.Stop();
    }

    private void BuildNextDownloadCard()
    {
        if (_sectionModel is not { } model || _visibleSection != 1 ||
            !IsVisible || !this.IsAttachedToVisualTree() ||
            !_sections.TryGetValue(1, out var section) || section is not StackPanel panel)
        {
            _downloadCardTimer?.Stop();
            return;
        }
        if (_nextDownloadCard <= 5) BuildDownloadCard(panel, model);
        if (_downloadLoadingHint is { } loading && _nextDownloadCard is > 0 and <= 5)
            loading.Text = "正在准备其余下载设置…";
        if (_nextDownloadCard > 5)
        {
            _downloadCardTimer?.Stop();
            if (_downloadLoadingHint is { } hint) panel.Children.Remove(hint);
            _downloadLoadingHint = null;
        }
    }

    private void BuildDownloadCard(StackPanel panel, SettingsPageViewModel model)
    {
        var watch = Stopwatch.StartNew();
        var index = _nextDownloadCard;
        if (!Resources.TryGetResource($"SettingsDownloadCard{index}", null, out var value) ||
            value is not IDataTemplate template)
            throw new InvalidOperationException($"Download settings card {index} template missing.");
        var card = template.Build(model) ?? throw new InvalidOperationException("Download settings card is empty.");
        card.DataContext = model;
        var hintIndex = _downloadLoadingHint is null ? -1 : panel.Children.IndexOf(_downloadLoadingHint);
        if (hintIndex >= 0) panel.Children.Insert(hintIndex, card);
        else panel.Children.Add(card);
        _nextDownloadCard++;
        if (OperatingSystem.IsAndroid())
            MobileNavigationTrace.Stage($"settings-download-card-{index}", watch.Elapsed.TotalMilliseconds);
    }

    private bool? _lastCompact;

    private void ApplyMobileSizing()
    {
        var compact = Bounds.Height > 0 && Bounds.Height < 300;
        if (_lastCompact == compact) return;
        _lastCompact = compact;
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
