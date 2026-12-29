using global::Android.App;
using global::Android.Content.PM;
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
        var surface = new SurfaceView(activity);
        surface.Holder!.AddCallback(this);
        using var builder = new AlertDialog.Builder(activity);
        builder.SetTitle("扫描电脑 SVL 的存档同步二维码");
        builder.SetView(surface);
        builder.SetNegativeButton("取消", (_, _) => Finish(null));
        dialog = builder.Create();
        dialog!.DismissEvent += (_, _) => Finish(null);
        dialog.Show();
        dialog.Window?.SetLayout((int)(activity.Resources!.DisplayMetrics!.WidthPixels * 0.75),
            (int)(activity.Resources.DisplayMetrics.HeightPixels * 0.92));
    }

    public void SurfaceCreated(ISurfaceHolder holder)
    {
        if (active != this || camera != null) return;
        try
        {
            camera = Camera.Open() ?? throw new IOException();
            using var parameters = camera.GetParameters()!;
            var size = parameters.SupportedPreviewSizes?.Where(x => x.Width <= 1280)
                .OrderByDescending(x => x.Width).FirstOrDefault() ?? parameters.PreviewSize!;
            width = size.Width;
            height = size.Height;
            parameters.SetPreviewSize(width, height);
            if (parameters.SupportedFocusModes?.Contains("continuous-picture") == true)
                parameters.FocusMode = "continuous-picture";
            camera.SetParameters(parameters);
            if (activity.WindowManager?.DefaultDisplay?.Rotation == SurfaceOrientation.Rotation270)
                camera.SetDisplayOrientation(180);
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
                var pixels = new PlanarYUVLuminanceSource(data, width, height, 0, 0, width, height, false);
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
        dialog?.Dismiss();
        dialog = null;
    }
}
#pragma warning restore CS0618, CA1422
