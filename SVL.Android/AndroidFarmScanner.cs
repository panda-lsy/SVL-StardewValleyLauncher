using global::Android.App;
using global::Android.Content.PM;
using global::Android.Graphics;
using global::Android.Graphics.Drawables;
using global::Android.Views;
using global::Android.Widget;
using Camera = global::Android.Hardware.Camera;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;

namespace SVL.Android;

// The camera is acquired only for an explicit scan. No frames are stored or uploaded.
#pragma warning disable CS0618, CA1422 // Legacy camera preview works on every supported API level (26+).
internal sealed class AndroidFarmScanner(LauncherActivity activity) : Java.Lang.Object,
    ISurfaceHolderCallback, Camera.IPreviewCallback
{
    private const int PermissionId = 4831;
    private const string CameraPermission = "android.permission.CAMERA";
    private static AndroidFarmScanner? active;
    private readonly TaskCompletionSource<string?> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Dialog? dialog;
    private Camera? camera;
    private int width, height;
    private FrameLayout? preview;
    private int rotation;

    internal static async Task<string?> ScanAsync(CancellationToken token)
    {
        var owner = LauncherActivity.Current ?? throw new IOException("请返回 SVL 后重试。");
        var scanner = new AndroidFarmScanner(owner);
        using var cancel = token.Register(() => owner.RunOnUiThread(() => scanner.Finish(null)));
        owner.RunOnUiThread(() =>
        {
            if (token.IsCancellationRequested) { scanner.Finish(null); return; }
            active?.Finish(null);
            active = scanner;
            if (owner.CheckSelfPermission(CameraPermission) == Permission.Granted) scanner.Show();
            else owner.RequestPermissions([CameraPermission], PermissionId);
        });
        return await scanner.result.Task;
    }

    internal static void OnPermission(int id, Permission[] results)
    {
        if (id != PermissionId || active == null) return;
        if (results.Length > 0 && results[0] == Permission.Granted) active.Show();
        else active.Finish(null, "未授权相机，可改用配对码。");
    }

    internal static void Pause(LauncherActivity owner, bool destroyed = false)
    {
        if (active?.Owner == owner && (destroyed || active.dialog != null)) active.Finish(null);
    }

    private LauncherActivity Owner => activity;

    private void Show()
    {
        if (activity.IsFinishing || activity.IsDestroyed) { Finish(null); return; }
        var theme = MobileLaunchTheme.Current(activity);
        var metrics = activity.Resources!.DisplayMetrics!;
        int Dp(int n) => (int)Math.Round(n * metrics.Density);
        var wide = metrics.WidthPixels >= metrics.HeightPixels;
        var card = new LinearLayout(activity)
        {
            Orientation = wide ? Orientation.Horizontal : Orientation.Vertical
        };
        var shape = new GradientDrawable();
        shape.SetColor(theme.Surface);
        shape.SetStroke(Dp(1), new Color(theme.Border));
        shape.SetCornerRadius(Dp(16));
        card.Background = shape;
        card.SetPadding(Dp(14), Dp(14), Dp(14), Dp(14));

        preview = new FrameLayout(activity);
        preview.SetBackgroundColor(Color.Black);
        var surface = new SurfaceView(activity) { ContentDescription = "二维码相机预览" };
        surface.Holder!.AddCallback(this);
        preview.AddView(surface, new FrameLayout.LayoutParams(-1, -1, GravityFlags.Center));
        preview.AddView(new ScanGuide(activity, theme.Accent), new FrameLayout.LayoutParams(-1, -1, GravityFlags.Center));
        preview.LayoutChange += (_, _) => FitPreview();
        card.AddView(preview, wide ? new LinearLayout.LayoutParams(0, -1, 3) : new LinearLayout.LayoutParams(-1, 0, 3));

        var panel = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        panel.SetPadding(wide ? Dp(18) : 0, wide ? 0 : Dp(12), 0, 0);
        var scroll = new ScrollView(activity) { FillViewport = true };
        var text = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        text.SetGravity(GravityFlags.CenterVertical);
        void Label(string value, int size, int color)
        {
            var label = new TextView(activity) { Text = value, TextSize = size };
            label.SetTextColor(new Color(color));
            label.SetPadding(0, 0, 0, Dp(8));
            text.AddView(label, -1, -2);
        }
        Label("扫描配对码", 21, theme.Text);
        Label("将电脑上 SVL 显示的二维码对准方框，保持片刻。", 15, theme.Text);
        Label("无法识别时，可返回输入配对码。", 13, theme.Muted);
        scroll.AddView(text, -1, -2);
        panel.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1));
        var cancel = new Button(activity) { Text = "取消扫码", TextSize = 16 };
        cancel.SetTextColor(new Color(theme.Text));
        cancel.BackgroundTintList = global::Android.Content.Res.ColorStateList.ValueOf(new Color(theme.Background));
        cancel.Click += (_, _) => Finish(null);
        panel.AddView(cancel, -1, Dp(52));
        card.AddView(panel, wide ? new LinearLayout.LayoutParams(0, -1, 2) : new LinearLayout.LayoutParams(-1, 0, 2));
        dialog = new Dialog(activity);
        dialog.RequestWindowFeature((int)WindowFeatures.NoTitle);
        dialog.Window?.SetBackgroundDrawable(new ColorDrawable(Color.Transparent));
        dialog.SetContentView(card);
        dialog.DismissEvent += (_, _) => Finish(null);
        dialog.Show();
        dialog.Window?.SetLayout(Math.Min(Dp(wide ? 740 : 420), metrics.WidthPixels - Dp(28)),
            Math.Min(Dp(wide ? 400 : 660), metrics.HeightPixels - Dp(32)));
    }

    private void FitPreview()
    {
        if (preview is not { Width: > 0, Height: > 0 } box || width == 0 || height == 0) return;
        var (w, h) = rotation % 180 == 0 ? (width, height) : (height, width);
        double scale = Math.Min((double)box.Width / w, (double)box.Height / h);
        int side = (int)(Math.Min(w, h) * scale * 0.86);
        Resize(box.GetChildAt(0)!, (int)Math.Round(w * scale), (int)Math.Round(h * scale));
        Resize(box.GetChildAt(1)!, side, side);
        static void Resize(View view, int w, int h)
        {
            var p = view.LayoutParameters!;
            if (p.Width == w && p.Height == h) return;
            p.Width = w;
            p.Height = h;
            view.LayoutParameters = p;
        }
    }

    private sealed class ScanGuide(LauncherActivity owner, int accent) : View(owner)
    {
        private readonly Paint pen = new(PaintFlags.AntiAlias);
        protected override void OnDraw(Canvas canvas)
        {
            float edge = Math.Min(Width, Height);
            float stroke = Math.Max(2, edge / 65);
            float start = stroke, end = edge * 0.16f;
            for (int i = 0; i < 4; i++)
            {
                pen.Color = Color.White;
                pen.StrokeWidth = stroke * 1.6f;
                canvas.DrawLine(0, start, end, start, pen);
                canvas.DrawLine(start, 0, start, end, pen);
                pen.Color = new Color(accent);
                pen.StrokeWidth = stroke;
                canvas.DrawLine(0, start, end, start, pen);
                canvas.DrawLine(start, 0, start, end, pen);
                canvas.Rotate(90, edge / 2, edge / 2);
            }
        }
    }

    public void SurfaceCreated(ISurfaceHolder holder)
    {
        if (active != this || camera != null) return;
        try
        {
            using var info = new Camera.CameraInfo();
            var id = Enumerable.Range(0, Camera.NumberOfCameras).First(i =>
            {
                Camera.GetCameraInfo(i, info);
                return info.Facing == global::Android.Hardware.CameraFacing.Back;
            });
            camera = Camera.Open(id) ?? throw new IOException();
            using var parameters = camera.GetParameters()!;
            var size = parameters.SupportedPreviewSizes?.Where(x => x.Width <= 1280)
                .OrderByDescending(x => x.Width).FirstOrDefault() ?? parameters.PreviewSize!;
            width = size.Width;
            height = size.Height;
            parameters.SetPreviewSize(width, height);
            if (parameters.SupportedFocusModes?.Contains("continuous-picture") == true)
                parameters.FocusMode = "continuous-picture";
            camera.SetParameters(parameters);
            int display = (int)(activity.WindowManager?.DefaultDisplay?.Rotation ?? SurfaceOrientation.Rotation0) * 90;
            rotation = (info.Orientation - display + 360) % 360;
            camera.SetDisplayOrientation(rotation);
            FitPreview();
            camera.SetPreviewDisplay(holder);
            camera.StartPreview();
            camera.SetOneShotPreviewCallback(this);
        }
        catch { Finish(null, "无法打开相机，请改用配对码。"); }
    }

    public void SurfaceChanged(ISurfaceHolder holder, global::Android.Graphics.Format format, int w, int h) { }
    public void SurfaceDestroyed(ISurfaceHolder holder) => Finish(null);

    public async void OnPreviewFrame(byte[]? data, Camera? source)
    {
        if (active != this || camera == null) return;
        try
        {
            var text = await Task.Run(() =>
            {
                if (data == null || data.Length < width * height) return null;
                // Include a quiet margin around the guide, excluding unrelated codes at the edges.
                int side = Math.Min(width, height);
                var pixels = new PlanarYUVLuminanceSource(data, width, height, (width - side) / 2, (height - side) / 2, side, side, false);
                return new QRCodeReader().decode(new BinaryBitmap(new HybridBinarizer(pixels)))?.Text;
            });
            if (active != this) return;
            if (text != null) { Finish(text); return; }
            await Task.Delay(90);
            if (active == this) camera?.SetOneShotPreviewCallback(this);
        }
        catch { Finish(null, "无法识别二维码，请改用配对码。"); }
    }

    private void Finish(string? value, string? error = null)
    {
        if (result.Task.IsCompleted) return;
        if (active == this) active = null;
        if (error != null) result.TrySetException(new IOException(error));
        else result.TrySetResult(value);
        try { camera?.StopPreview(); } catch (Java.Lang.RuntimeException) { }
        camera?.Release();
        camera?.Dispose();
        camera = null;
        preview = null;
        dialog?.Dismiss();
        dialog = null;
    }
}
#pragma warning restore CS0618, CA1422
