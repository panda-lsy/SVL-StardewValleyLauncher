using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using SVL.Avalonia.ViewModels;
using SVL.Core.Platform.Services;

namespace SVL.Avalonia.Views;

public sealed partial class KeymapPageView : UserControl
{
    private static readonly FilePickerFileType Json = new("SVL 键位方案")
    {
        Patterns = ["*.json"], MimeTypes = ["application/json", "text/plain"]
    };

    private static readonly IBrush KeyFill = new SolidColorBrush(Color.FromRgb(30, 47, 65));
    private static readonly IBrush KeyActiveFill = new SolidColorBrush(Color.FromRgb(27, 157, 139));
    private static readonly IBrush PickerKeyFill = new SolidColorBrush(Color.FromRgb(35, 50, 60));
    private static readonly IBrush PickerKeyBorder = new SolidColorBrush(Color.FromArgb(68, 255, 255, 255));
    private static readonly IBrush PickerKeyUsedFill = new SolidColorBrush(Color.FromArgb(88, 27, 157, 139));
    private static readonly IBrush PickerKeyText = new SolidColorBrush(Color.FromArgb(238, 255, 255, 255));
    private static readonly IBrush PickerSectionLabel = new SolidColorBrush(Color.FromArgb(170, 255, 255, 255));
    private static readonly IBrush HudFill = new SolidColorBrush(Color.FromArgb(42, 232, 198, 128));
    private static readonly IBrush HudStroke = new SolidColorBrush(Color.FromArgb(110, 245, 222, 168));
    private static readonly IBrush HudLabel = new SolidColorBrush(Color.FromArgb(165, 255, 244, 214));
    private static readonly IBrush EnergyFill = new SolidColorBrush(Color.FromArgb(72, 68, 214, 92));
    private static readonly Lazy<Bitmap?> SvlIconBitmap = new(() =>
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://SVL.Avalonia/Assets/Icons/icon.png"));
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    });

    private KeymapPageViewModel? _model;
    private IPointer? _drag;
    private Vector _offset;
    private PcTouchKey? _preview;
    private readonly List<(string KeyCode, Button Button)> _pickerKeyButtons = [];

    private readonly record struct VkSpec(string? KeyCode, string Label, double Width);

    public KeymapPageView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => Bind(DataContext as KeymapPageViewModel);
        DetachedFromVisualTree += (_, _) => Bind(null);
        DataContextChanged += (_, _) => Bind(DataContext as KeymapPageViewModel);

        PreviewArea.SizeChanged += (_, _) => FitPreviewScreen();
        PreviewHudCanvas.SizeChanged += (_, _) => DrawHudGuides(PreviewHudCanvas);
        PreviewKeysCanvas.SizeChanged += (_, _) => DrawKeys(PreviewKeysCanvas, showSelection: false);

        FullScreenHudCanvas.SizeChanged += (_, _) => DrawHudGuides(FullScreenHudCanvas);
        FullScreenKeysCanvas.SizeChanged += (_, _) => DrawKeys(FullScreenKeysCanvas, showSelection: true);
        FullScreenKeysCanvas.PointerPressed += Press;
        FullScreenKeysCanvas.PointerMoved += Move;
        FullScreenKeysCanvas.PointerReleased += Release;
        FullScreenKeysCanvas.PointerCaptureLost += (_, e) =>
        {
            if (_drag != e.Pointer) return;
            _drag = null;
            _preview = null;
            DrawAll();
        };

        BuildVirtualKeyPicker();
    }

    private void Bind(KeymapPageViewModel? model)
    {
        if (_model is not null) _model.PropertyChanged -= Changed;
        _model = model;
        if (_model is null) return;
        _model.PropertyChanged += Changed;
        FitPreviewScreen();
        DrawHudGuides(PreviewHudCanvas);
        DrawHudGuides(FullScreenHudCanvas);
        DrawAll();
    }

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(KeymapPageViewModel.SelectedKey)
            or nameof(KeymapPageViewModel.Layout)
            or nameof(KeymapPageViewModel.IsFullScreenEditing)
            or nameof(KeymapPageViewModel.ShowHudGuides)
            or nameof(KeymapPageViewModel.IsKeyPickerOpen)
            or nameof(KeymapPageViewModel.IsKeyPickerAddMode))
        {
            if (e.PropertyName == nameof(KeymapPageViewModel.IsFullScreenEditing))
            {
                _drag = null;
                _preview = null;
                FitPreviewScreen();
            }
            if (e.PropertyName is nameof(KeymapPageViewModel.IsKeyPickerOpen)
                or nameof(KeymapPageViewModel.IsKeyPickerAddMode))
            {
                RefreshKeyPickerHighlights();
                return;
            }
            DrawHudGuides(PreviewHudCanvas);
            DrawHudGuides(FullScreenHudCanvas);
            DrawAll();
        }
    }

    private void FitPreviewScreen()
    {
        if (PreviewArea.Bounds.Width <= 0 || PreviewArea.Bounds.Height <= 0) return;
        var top = TopLevel.GetTopLevel(this);
        var size = top?.Screens?.ScreenFromVisual(this)?.Bounds.Size;
        var ratio = size is { Width: > 0, Height: > 0 } pixels
            ? (double)Math.Max(pixels.Width, pixels.Height) / Math.Min(pixels.Width, pixels.Height)
            : top is { Bounds: { Width: > 0, Height: > 0 } }
                ? Math.Max(top.Bounds.Width, top.Bounds.Height) / Math.Min(top.Bounds.Width, top.Bounds.Height)
                : 16d / 9d;
        var width = Math.Min(PreviewArea.Bounds.Width, PreviewArea.Bounds.Height * ratio);
        PreviewScreen.Width = Math.Max(1, width);
        PreviewScreen.Height = Math.Max(1, width / ratio);
    }

    private void DrawAll()
    {
        if (_model is null) return;
        RefreshKeyPickerHighlights();
        DrawKeys(PreviewKeysCanvas, showSelection: false);
        DrawKeys(FullScreenKeysCanvas, showSelection: true);
    }

    private void BuildVirtualKeyPicker()
    {
        _pickerKeyButtons.Clear();
        VirtualKeyboardRows.Children.Clear();
        VirtualExtraKeysPanel.Children.Clear();

        VkSpec[][] rows =
        [
            [
                new("Escape", "Esc", 1.15), new(null, "", 0.30),
                new("F1", "F1", 1), new("F2", "F2", 1), new("F3", "F3", 1), new("F4", "F4", 1), new(null, "", 0.22),
                new("F5", "F5", 1), new("F6", "F6", 1), new("F7", "F7", 1), new("F8", "F8", 1), new(null, "", 0.22),
                new("F9", "F9", 1), new("F10", "F10", 1), new("F11", "F11", 1), new("F12", "F12", 1), new(null, "", 0.22),
                new("Insert", "Ins", 1), new("Delete", "Del", 1)
            ],
            [
                new("OemTilde", "`", 1), new("D1", "1", 1), new("D2", "2", 1), new("D3", "3", 1),
                new("D4", "4", 1), new("D5", "5", 1), new("D6", "6", 1), new("D7", "7", 1),
                new("D8", "8", 1), new("D9", "9", 1), new("D0", "0", 1), new("OemMinus", "-", 1),
                new("OemPlus", "=", 1), new("Back", "⌫", 2.2)
            ],
            [
                new("Tab", "Tab", 1.5), new("Q", "Q", 1), new("W", "W", 1), new("E", "E", 1),
                new("R", "R", 1), new("T", "T", 1), new("Y", "Y", 1), new("U", "U", 1),
                new("I", "I", 1), new("O", "O", 1), new("P", "P", 1),
                new("OemOpenBrackets", "[", 1), new("OemCloseBrackets", "]", 1), new("OemPipe", "\\", 1.7)
            ],
            [
                new("CapsLock", "Caps", 1.8), new("A", "A", 1), new("S", "S", 1), new("D", "D", 1),
                new("F", "F", 1), new("G", "G", 1), new("H", "H", 1), new("J", "J", 1),
                new("K", "K", 1), new("L", "L", 1), new("OemSemicolon", ";", 1), new("OemQuotes", "'", 1),
                new("Enter", "↵", 2.4)
            ],
            [
                new("LeftShift", "Shift", 2.2), new("Z", "Z", 1), new("X", "X", 1), new("C", "C", 1),
                new("V", "V", 1), new("B", "B", 1), new("N", "N", 1), new("M", "M", 1),
                new("OemComma", ",", 1), new("OemPeriod", ".", 1), new("OemQuestion", "/", 1),
                new(null, "", 1.0), new("Up", "↑", 1), new(null, "", 1.0)
            ],
            [
                new("LeftControl", "Ctrl", 1.7), new("LeftAlt", "Alt", 1.5),
                new("Space", "空格", 7.5), new(null, "", 1.5),
                new("Left", "←", 1), new("Down", "↓", 1), new("Right", "→", 1)
            ]
        ];

        foreach (var row in rows)
            VirtualKeyboardRows.Children.Add(BuildVkRow(row, height: 34));

        VirtualExtraKeysPanel.Children.Add(MakeSectionHeader("鼠标键"));
        VirtualExtraKeysPanel.Children.Add(BuildVkRow(
        [
            new(PcTouchKey.MouseLeft, "左键", 1),
            new(PcTouchKey.MouseMiddle, "中键", 1),
            new(PcTouchKey.MouseRight, "右键", 1)
        ], height: 38));
        VirtualExtraKeysPanel.Children.Add(BuildVkRow(
        [
            new(PcTouchKey.MouseWheelUp, "滚轮↑", 1),
            new(PcTouchKey.MouseWheelDown, "滚轮↓", 1)
        ], height: 34));

        var specialLabel = MakeSectionHeader("特殊与导航");
        specialLabel.Margin = new Thickness(2, 8, 0, 1);
        VirtualExtraKeysPanel.Children.Add(specialLabel);
        VirtualExtraKeysPanel.Children.Add(BuildVkRow(
        [
            new(PcTouchKey.Stick, "摇杆", 1),
            new(PcTouchKey.SvlMenu, "SVL菜单", 1)
        ], height: 34));
        VirtualExtraKeysPanel.Children.Add(BuildVkRow(
        [
            new("Home", "Home", 1),
            new("End", "End", 1)
        ], height: 32));
        VirtualExtraKeysPanel.Children.Add(BuildVkRow(
        [
            new("PageUp", "PgUp", 1),
            new("PageDown", "PgDn", 1)
        ], height: 32));

        RefreshKeyPickerHighlights();
    }

    private static TextBlock MakeSectionHeader(string text) => new()
    {
        Text = text,
        FontSize = 11,
        Foreground = PickerSectionLabel,
        Margin = new Thickness(2, 0, 0, 1)
    };

    private Grid BuildVkRow(VkSpec[] specs, double height)
    {
        var grid = new Grid { Height = height, MinWidth = 0 };
        for (var i = 0; i < specs.Length; i++)
        {
            var spec = specs[i];
            grid.ColumnDefinitions.Add(new ColumnDefinition(spec.Width, GridUnitType.Star));
            if (spec.KeyCode is null) continue;
            var btn = new Button
            {
                Content = spec.Label,
                Height = Math.Max(26, height - 3),
                Tag = spec.KeyCode
            };
            btn.Classes.Add("vkKey");
            btn.Click += (_, _) => _model?.PickVirtualKeyCommand.Execute(spec.KeyCode);
            Grid.SetColumn(btn, i);
            grid.Children.Add(btn);
            _pickerKeyButtons.Add((spec.KeyCode, btn));
        }
        return grid;
    }

    private void RefreshKeyPickerHighlights()
    {
        if (_model is null) return;
        var selectedKey = _model.SelectedKey.Key;
        foreach (var (keyCode, btn) in _pickerKeyButtons)
        {
            if (keyCode == selectedKey)
            {
                btn.Background = KeyActiveFill;
                btn.BorderBrush = Brushes.Gold;
                btn.BorderThickness = new Thickness(2);
                btn.Foreground = Brushes.White;
            }
            else if (_model.IsKeyUsed(keyCode))
            {
                btn.Background = PickerKeyUsedFill;
                btn.BorderBrush = KeyActiveFill;
                btn.BorderThickness = new Thickness(1);
                btn.Foreground = Brushes.White;
            }
            else
            {
                btn.Background = PickerKeyFill;
                btn.BorderBrush = PickerKeyBorder;
                btn.BorderThickness = new Thickness(1);
                btn.Foreground = PickerKeyText;
            }
        }
    }

    private void DrawHudGuides(Canvas canvas)
    {
        var w = canvas.Bounds.Width;
        var h = canvas.Bounds.Height;
        canvas.Children.Clear();
        if (w <= 10 || h <= 10) return;

        // 顶部居中物品栏（12 格，对应游戏顶部 [~28.5%..71.5%] × [~1.5%..11%]）
        var barW = w * 0.43;
        var barH = h * 0.095;
        var barX = (w - barW) / 2;
        var barY = h * 0.015;
        AddGuide(canvas, barX, barY, barW, barH, HudFill, null);
        var slotW = barW / 12;
        for (var i = 1; i < 12; i++)
        {
            var divider = new Border
            {
                Width = 1,
                Height = barH * 0.72,
                Background = HudStroke,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(divider, barX + i * slotW);
            Canvas.SetTop(divider, barY + barH * 0.14);
            canvas.Children.Add(divider);
        }
        var barBadge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(245, 20, 32, 38)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1),
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = "物品栏",
                FontSize = Math.Clamp(barH * 0.30, 8, 12),
                Foreground = HudLabel
            }
        };
        barBadge.Measure(new Size(barW, barH));
        Canvas.SetLeft(barBadge, barX + (barW - barBadge.DesiredSize.Width) / 2);
        Canvas.SetTop(barBadge, barY + (barH - barBadge.DesiredSize.Height) / 2);
        canvas.Children.Add(barBadge);

        // 右上角时钟与金币栏
        AddGuide(canvas, w * 0.842, h * 0.015, w * 0.153, h * 0.32, HudFill, "状态栏");

        // 右下角体力条
        AddGuide(canvas, w * 0.968, h * 0.71, w * 0.024, h * 0.27, EnergyFill, null);

        static void AddGuide(Canvas host, double x, double y, double width, double height, IBrush fill, string? text)
        {
            var box = new Border
            {
                Width = width,
                Height = height,
                Background = fill,
                BorderBrush = HudStroke,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(Math.Clamp(height * 0.12, 3, 8)),
                IsHitTestVisible = false,
                Child = text is null
                    ? null
                    : new TextBlock
                    {
                        Text = text,
                        FontSize = Math.Clamp(height * 0.32, 8, 13),
                        Foreground = HudLabel,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
            };
            Canvas.SetLeft(box, x);
            Canvas.SetTop(box, y);
            host.Children.Add(box);
        }
    }

    private void DrawKeys(Canvas canvas, bool showSelection)
    {
        if (_model is null) return;
        var w = canvas.Bounds.Width;
        var h = canvas.Bounds.Height;
        if (w <= 0 || h <= 0) return;

        var keys = _model.Layout.Keys;
        while (canvas.Children.Count > keys.Length) canvas.Children.RemoveAt(keys.Length);
        for (var i = 0; i < keys.Length; i++)
        {
            if (i == canvas.Children.Count)
            {
                canvas.Children.Add(new Border
                {
                    IsHitTestVisible = false,
                    BorderThickness = new Thickness(1.5),
                    CornerRadius = new CornerRadius(6),
                    Child = new TextBlock
                    {
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Foreground = Brushes.White
                    }
                });
            }

            var active = showSelection && _model.Selected == i;
            var key = active && _preview is not null ? _preview : keys[i];
            var box = key.Resolve(w, h);
            var tile = (Border)canvas.Children[i];
            tile.Background = active ? KeyActiveFill : KeyFill;
            tile.BorderBrush = active ? Brushes.Gold : key.IsSvlMenu ? KeyActiveFill : Brushes.White;
            tile.Opacity = active ? 1 : _model.Layout.Opacity;
            tile.Width = tile.Height = box.Size;
            tile.CornerRadius = new CornerRadius(key.IsStick || key.IsSvlMenu ? box.Size / 2 : Math.Max(4, box.Size * 0.25));
            if (key.IsSvlMenu && SvlIconBitmap.Value is { } icon)
            {
                if (tile.Child is not Image image)
                {
                    image = new Image
                    {
                        Source = icon,
                        Stretch = Stretch.Uniform,
                        IsHitTestVisible = false
                    };
                    tile.Child = image;
                }
                else
                {
                    image.Source = icon;
                }
                var inset = Math.Max(2, box.Size * 0.14);
                image.Margin = new Thickness(inset);
            }
            else
            {
                if (tile.Child is not TextBlock label)
                {
                    label = new TextBlock
                    {
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Foreground = Brushes.White
                    };
                    tile.Child = label;
                }
                label.Text = key.Label;
                var visualUnits = 0.0;
                foreach (var ch in key.Label)
                    visualUnits += ch > 0x7F ? 1.55 : 1.0;
                label.FontSize = Math.Clamp(box.Size * 1.15 / Math.Max(2.0, visualUnits), 7, 16);
            }
            Canvas.SetLeft(tile, box.Left);
            Canvas.SetTop(tile, box.Top);
        }
    }

    private void SelectProfileCard(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int index })
            _model?.SelectProfileCommand.Execute(index);
    }

    private void PreviewScreen_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_model is null) return;
        _model.EnterFullScreenEditCommand.Execute(null);
        e.Handled = true;
    }

    private void Press(object? sender, PointerPressedEventArgs e)
    {
        if (_model is null || _drag is not null) return;
        var p = e.GetPosition(FullScreenKeysCanvas);
        var area = FullScreenKeysCanvas.Bounds;
        var index = _model.Layout.HitTest(p.X, p.Y, area.Width, area.Height);
        if (index < 0) return;
        _model.Selected = index;
        var box = _model.SelectedKey.Resolve(area.Width, area.Height);
        _offset = p - new Point(box.Left + box.Size / 2, box.Top + box.Size / 2);
        _drag = e.Pointer;
        e.Pointer.Capture(FullScreenKeysCanvas);
        e.Handled = true;
    }

    private void Move(object? sender, PointerEventArgs e)
    {
        if (_model is null || _drag != e.Pointer) return;
        var p = e.GetPosition(FullScreenKeysCanvas) - _offset;
        var area = FullScreenKeysCanvas.Bounds;
        if (area.Width <= 0 || area.Height <= 0) return;
        _preview = _model.SelectedKey with { X = p.X / area.Width, Y = p.Y / area.Height };
        DrawKeys(FullScreenKeysCanvas, showSelection: true);
        e.Handled = true;
    }

    private void Release(object? sender, PointerReleasedEventArgs e)
    {
        if (_drag != e.Pointer) return;
        var key = _preview;
        _preview = null;
        _drag = null;
        e.Pointer.Capture(null);
        if (key is not null) _model?.Move(key.X, key.Y);
        e.Handled = true;
    }

    private void CloseKeyPickerBackdrop(object? sender, PointerPressedEventArgs e)
    {
        _model?.CloseKeyPickerCommand.Execute(null);
        e.Handled = true;
    }

    private void KeyPickerCard_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
    }

    private async void Import(object? sender, RoutedEventArgs e)
    {
        if (_model is not { } vm || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        try
        {
            using var file = (await storage.OpenFilePickerAsync(new FilePickerOpenOptions
                { Title = "导入键位备份", FileTypeFilter = [Json] })).FirstOrDefault();
            if (file is null) return;
            await using var stream = await file.OpenReadAsync();
            vm.AddProfile(await PcTouchLayout.ImportAsync(stream));
        }
        catch (Exception ex) { vm.Status = "导入失败：" + ex.Message; }
    }

    private async void Export(object? sender, RoutedEventArgs e)
    {
        if (_model is not { } vm || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        try
        {
            var layout = vm.Layout;
            using var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
                { Title = "备份键位布局", SuggestedFileName = "svl-keymap.json", FileTypeChoices = [Json] });
            if (file is null) return;
            await using (var stream = await file.OpenWriteAsync())
            {
                if (stream.CanSeek) stream.SetLength(0);
                await stream.WriteAsync(layout.Export());
            }
            vm.Status = $"已备份「{layout.Name}」";
        }
        catch (Exception ex) { vm.Status = "备份失败：" + ex.Message; }
    }
}
