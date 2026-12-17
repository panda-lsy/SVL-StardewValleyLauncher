using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Media.Transformation;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace SVL.Avalonia.Services;

/// <summary>
/// 跨桌面与 Android 的轻量动效辅助器（兼容 Avalonia 11.2.8+）。
/// 所有动画均受 <see cref="ThemeService.AnimationsEnabled"/> 控制；
/// 通过 ConditionalWeakTable 管理每控件的单活 CancellationTokenSource，避免快速连点撕裂。
/// </summary>
public static class MotionHelper
{
    private static readonly ConditionalWeakTable<Visual, CancellationTokenSource> s_activeAnimations = new();

    public static void Reset(Visual visual, double opacity = 1d)
    {
        if (s_activeAnimations.TryGetValue(visual, out var previous))
        {
            s_activeAnimations.Remove(visual);
            try { previous.Cancel(); } catch { }
            previous.Dispose();
        }

        visual.RenderTransformOrigin = RelativePoint.Center;
        visual.Opacity = opacity;
        visual.RenderTransform = TransformOperations.Identity;
    }

    public static void AnimateEnter(
        Visual visual,
        double offsetX = 0d,
        double offsetY = 12d,
        double startOpacity = 0.25d,
        int durationMs = 200,
        int delayMs = 0)
    {
        var fade = startOpacity < 1d;
        if (!TryPrepare(visual, out var source, finalOpacity: 1d))
            return;

        var startTransform = ParseTransform(
            $"translate({F(offsetX)}px, {F(offsetY)}px)");
        visual.RenderTransform = startTransform;
        if (fade)
            visual.Opacity = Math.Clamp(startOpacity, 0d, 1d);

        var animation = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(Math.Max(16, durationMs)),
            Delay = delayMs > 0 ? TimeSpan.FromMilliseconds(delayMs) : TimeSpan.Zero,
            Easing = new CubicEaseOut(),
            Children =
            {
                CreateTransformFrame(0d, startTransform, fade ? Math.Clamp(startOpacity, 0d, 1d) : null),
                CreateTransformFrame(1d, TransformOperations.Identity, fade ? 1d : null)
            }
        };

        RunTracked(visual, animation, source, finalOpacity: 1d, applyFinalOpacity: fade);
    }

    public static void AnimatePop(
        Visual visual,
        double startScale = 0.88d,
        double overshootScale = 1.03d,
        int durationMs = 280)
    {
        if (!TryPrepare(visual, out var source, finalOpacity: 1d))
            return;

        var s0 = ParseTransform($"scale({F(startScale)}, {F(startScale)})");
        var s1 = ParseTransform($"scale({F(overshootScale)}, {F(overshootScale)})");
        visual.RenderTransform = s0;

        var animation = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(Math.Max(16, durationMs)),
            Easing = new CubicEaseOut(),
            Children =
            {
                CreateTransformFrame(0d, s0, null),
                CreateTransformFrame(0.68d, s1, null),
                CreateTransformFrame(1d, TransformOperations.Identity, null)
            }
        };

        RunTracked(visual, animation, source, finalOpacity: 1d, applyFinalOpacity: false);
    }

    public static void AnimateSquishBounce(Visual visual, int durationMs = 340)
    {
        if (!TryPrepare(visual, out var source, finalOpacity: 1d))
            return;

        var f1 = ParseTransform("scale(1.12, 0.90)");
        var f2 = ParseTransform("scale(0.95, 1.06)");

        var animation = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(Math.Max(16, durationMs)),
            Easing = new CubicEaseOut(),
            Children =
            {
                CreateTransformFrame(0d, TransformOperations.Identity, null),
                CreateTransformFrame(0.32d, f1, null),
                CreateTransformFrame(0.68d, f2, null),
                CreateTransformFrame(1d, TransformOperations.Identity, null)
            }
        };

        RunTracked(visual, animation, source, finalOpacity: 1d, applyFinalOpacity: false);
    }

    public static void AnimateHop(Visual visual, double height = 4.5d, int durationMs = 320)
    {
        if (!TryPrepare(visual, out var source, finalOpacity: 1d))
            return;

        var peak = ParseTransform($"translate(0px, {F(-Math.Abs(height))}px)");

        var animation = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(Math.Max(16, durationMs)),
            Easing = new CubicEaseOut(),
            Children =
            {
                CreateTransformFrame(0d, TransformOperations.Identity, null),
                CreateTransformFrame(0.45d, peak, null),
                CreateTransformFrame(1d, TransformOperations.Identity, null)
            }
        };

        RunTracked(visual, animation, source, finalOpacity: 1d, applyFinalOpacity: false);
    }

    public static void AnimateFadeSlideOut(
        Visual visual,
        double offsetY = -16d,
        double endScale = 0.96d,
        int durationMs = 190)
    {
        if (!TryPrepare(visual, out var source, finalOpacity: 0d))
            return;

        var endTransform = ParseTransform($"translate(0px, {F(offsetY)}px) scale({F(endScale)}, {F(endScale)})");
        var startOpacity = visual.Opacity;

        var animation = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(Math.Max(16, durationMs)),
            Easing = new CubicEaseOut(),
            Children =
            {
                CreateTransformFrame(0d, TransformOperations.Identity, startOpacity),
                CreateTransformFrame(1d, endTransform, 0d)
            }
        };

        RunTracked(visual, animation, source, finalOpacity: 0d, applyFinalOpacity: true, finalTransform: endTransform);
    }

    private static bool TryPrepare(Visual visual, out CancellationTokenSource source, double finalOpacity)
    {
        if (s_activeAnimations.TryGetValue(visual, out var previous))
        {
            s_activeAnimations.Remove(visual);
            try { previous.Cancel(); } catch { }
            previous.Dispose();
        }

        visual.RenderTransformOrigin = RelativePoint.Center;
        if (!ThemeService.AnimationsEnabled || !visual.IsAttachedToVisualTree())
        {
            visual.Opacity = finalOpacity;
            visual.RenderTransform = TransformOperations.Identity;
            source = null!;
            return false;
        }

        source = new CancellationTokenSource();
        s_activeAnimations.Add(visual, source);
        return true;
    }

    private static void RunTracked(
        Visual visual,
        Animation animation,
        CancellationTokenSource source,
        double finalOpacity,
        bool applyFinalOpacity,
        TransformOperations? finalTransform = null)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                if (source.IsCancellationRequested || !ThemeService.AnimationsEnabled || !visual.IsAttachedToVisualTree())
                    return;

                await animation.RunAsync(visual, source.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
            finally
            {
                if (s_activeAnimations.TryGetValue(visual, out var current) && ReferenceEquals(current, source))
                {
                    s_activeAnimations.Remove(visual);
                    if (applyFinalOpacity)
                        visual.Opacity = finalOpacity;
                    visual.RenderTransform = finalTransform ?? TransformOperations.Identity;
                }

                source.Dispose();
            }
        }, DispatcherPriority.Render);
    }

    private static KeyFrame CreateTransformFrame(double cue, TransformOperations transform, double? opacity)
    {
        var frame = new KeyFrame
        {
            Cue = new Cue(cue),
            Setters =
            {
                new Setter(Visual.RenderTransformProperty, transform)
            }
        };

        if (opacity.HasValue)
            frame.Setters.Add(new Setter(Visual.OpacityProperty, opacity.Value));

        return frame;
    }

    private static TransformOperations ParseTransform(string value) =>
        global::Avalonia.Media.Transformation.TransformOperations.Parse(value);

    private static string F(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
