using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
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
    private KeymapPageViewModel? _model;
    private IPointer? _drag;
    private Vector _offset;
    private PcTouchKey? _preview;

    public KeymapPageView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => Bind(DataContext as KeymapPageViewModel);
        DetachedFromVisualTree += (_, _) => Bind(null);
        DataContextChanged += (_, _) => Bind(DataContext as KeymapPageViewModel);
        PreviewArea.SizeChanged += (_, _) => FitScreen();
        KeysCanvas.SizeChanged += (_, _) => Draw();
        KeysCanvas.PointerPressed += Press;
        KeysCanvas.PointerMoved += Move;
        KeysCanvas.PointerReleased += Release;
        KeysCanvas.PointerCaptureLost += (_, e) =>
        {
            if (_drag != e.Pointer) return;
            _drag = null;
            _preview = null;
            Draw();
        };
    }

    private void Bind(KeymapPageViewModel? model)
    {
        if (_model is not null) _model.PropertyChanged -= Changed;
        _model = model;
        if (_model is null) return;
        _model.PropertyChanged += Changed;
        FitScreen();
        Draw();
    }

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(KeymapPageViewModel.SelectedKey) or nameof(KeymapPageViewModel.Layout)) Draw();
    }

    private void FitScreen()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is not { Bounds: { Width: > 0, Height: > 0 } }) return;
        var size = top.Screens?.ScreenFromVisual(this)?.Bounds.Size;
        var ratio = size is { Width: > 0, Height: > 0 } pixels
            ? (double)Math.Max(pixels.Width, pixels.Height) / Math.Min(pixels.Width, pixels.Height)
            : top.Bounds.Width / top.Bounds.Height;
        Screen.Width = Math.Min(PreviewArea.Bounds.Width, PreviewArea.Bounds.Height * ratio);
        Screen.Height = Screen.Width / ratio;
    }

    private void Draw()
    {
        if (_model is null) return;
        KeyChoice.SelectedItem = _model.SelectedKey.IsStick ? "摇杆" : _model.SelectedKey.Key;
        var keys = _model.Layout.Keys;
        while (KeysCanvas.Children.Count > keys.Length) KeysCanvas.Children.RemoveAt(keys.Length);
        for (var i = 0; i < keys.Length; i++)
        {
            if (i == KeysCanvas.Children.Count)
                KeysCanvas.Children.Add(new Border
                {
                    IsHitTestVisible = false,
                    BorderThickness = new Thickness(1.5),
                    CornerRadius = new CornerRadius(6),
                    Child = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.White }
                });
            var active = _model.Selected == i;
            var key = active && _preview is not null ? _preview : keys[i];
            var box = key.Resolve(KeysCanvas.Bounds.Width, KeysCanvas.Bounds.Height);
            var tile = (Border)KeysCanvas.Children[i];
            tile.Background = active ? Brushes.Teal : Brushes.SlateGray;
            tile.BorderBrush = active ? Brushes.Gold : Brushes.White;
            tile.Opacity = active ? 1 : _model.Layout.Opacity;
            tile.Width = tile.Height = box.Size;
            tile.CornerRadius = new CornerRadius(key.IsStick ? box.Size / 2 : 6);
            var label = (TextBlock)tile.Child!;
            label.Text = key.Label;
            label.FontSize = Math.Clamp(box.Size * 1.25 / Math.Max(2, key.Label.Length), 7, 16);
            Canvas.SetLeft(tile, box.Left);
            Canvas.SetTop(tile, box.Top);
        }
    }

    private void Press(object? sender, PointerPressedEventArgs e)
    {
        if (_model is null || _drag is not null) return;
        var p = e.GetPosition(KeysCanvas);
        var area = KeysCanvas.Bounds;
        var index = _model.Layout.HitTest(p.X, p.Y, area.Width, area.Height);
        if (index < 0) return;
        _model.Selected = index;
        var box = _model.SelectedKey.Resolve(area.Width, area.Height);
        _offset = p - new Point(box.Left + box.Size / 2, box.Top + box.Size / 2);
        _drag = e.Pointer;
        e.Pointer.Capture(KeysCanvas);
        e.Handled = true;
    }

    private void Move(object? sender, PointerEventArgs e)
    {
        if (_model is null || _drag != e.Pointer) return;
        var p = e.GetPosition(KeysCanvas) - _offset;
        var area = KeysCanvas.Bounds;
        if (area.Width <= 0 || area.Height <= 0) return;
        _preview = _model.SelectedKey with { X = p.X / area.Width, Y = p.Y / area.Height };
        Draw();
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
        if (sender is ComboBox { SelectedItem: string key }) _model?.Rebind(key);
    }

    private async void Import(object? sender, RoutedEventArgs e)
    {
        if (_model is not { } vm || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        try
        {
            using var file = (await storage.OpenFilePickerAsync(new FilePickerOpenOptions
                { Title = "导入键位方案", FileTypeFilter = [Json] })).FirstOrDefault();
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
                { Title = "导出键位方案", SuggestedFileName = "svl-keymap.json", FileTypeChoices = [Json] });
            if (file is null) return;
            await using (var stream = await file.OpenWriteAsync())
            {
                if (stream.CanSeek) stream.SetLength(0);
                await stream.WriteAsync(layout.Export());
            }
            vm.Status = $"已导出「{layout.Name}」";
        }
        catch (Exception ex) { vm.Status = "导出失败：" + ex.Message; }
    }
}
