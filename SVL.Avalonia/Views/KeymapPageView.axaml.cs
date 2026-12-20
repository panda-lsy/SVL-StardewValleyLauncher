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
    private bool _syncingChoice;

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
            or nameof(KeymapPageViewModel.ShowHudGuides))
        {
            if (e.PropertyName == nameof(KeymapPageViewModel.IsFullScreenEditing))
            {
                _drag = null;
                _preview = null;
                FitPreviewScreen();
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
        _syncingChoice = true;
        try
        {
            KeyChoice.SelectedItem = _model.SelectedKey.IsStick
                ? "摇杆"
                : _model.SelectedKey.IsSvlMenu
                    ? "SVL菜单"
                    : _model.SelectedKey.Key;
        }
        finally
        {
            _syncingChoice = false;
        }

        DrawKeys(PreviewKeysCanvas, showSelection: false);
        DrawKeys(FullScreenKeysCanvas, showSelection: true);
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
                label.FontSize = Math.Clamp(box.Size * 1.25 / Math.Max(2, key.Label.Length), 7, 16);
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

    private void ChooseKey(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingChoice) return;
        if (sender is ComboBox { SelectedItem: string key }) _model?.Rebind(key);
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
