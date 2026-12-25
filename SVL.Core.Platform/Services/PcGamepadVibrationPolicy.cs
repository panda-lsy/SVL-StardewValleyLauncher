namespace SVL.Core.Platform.Services;

public enum PcGamepadVibrationAction
{
    None = 0,
    Cancel = 1,
    Vibrate = 2
}

public readonly record struct PcGamepadVibrationDecision(
    PcGamepadVibrationAction Action,
    int Amplitude,
    int DurationMs);

/// <summary>
/// 将 XNA GamePad.SetVibration 的 0..1 强度转换为 Android 可控的脉冲/停止指令：
/// - 强度归零时仅发送一次 Cancel，彻底避免上游 MonoGame 忽略 0f 导致一直震动；
/// - 活跃震动按节流窗口与振幅变化阈值刷新，避免每帧高频 JNI 调用。
/// </summary>
public sealed class PcGamepadVibrationPolicy
{
    public const int DefaultPulseMs = 140;
    public const long ThrottleMs = 80;
    public const int AmplitudeDeltaThreshold = 16;
    public const float StopThreshold = 0.01f;

    private bool _vibrating;
    private int _lastAmplitude;
    private long _lastVibrateMs;

    public PcGamepadVibrationDecision Update(
        float leftMotor,
        float rightMotor,
        float leftTrigger,
        float rightTrigger,
        long nowMs)
    {
        var intensity = MathF.Max(
            MathF.Max(Sanitize(leftMotor), Sanitize(rightMotor)),
            MathF.Max(Sanitize(leftTrigger), Sanitize(rightTrigger)));

        if (intensity <= StopThreshold)
        {
            if (!_vibrating)
                return new PcGamepadVibrationDecision(PcGamepadVibrationAction.None, 0, 0);

            _vibrating = false;
            _lastAmplitude = 0;
            return new PcGamepadVibrationDecision(PcGamepadVibrationAction.Cancel, 0, 0);
        }

        var amplitude = Math.Clamp((int)MathF.Round(intensity * 255f), 1, 255);
        if (_vibrating &&
            nowMs - _lastVibrateMs < ThrottleMs &&
            Math.Abs(amplitude - _lastAmplitude) < AmplitudeDeltaThreshold)
        {
            return new PcGamepadVibrationDecision(PcGamepadVibrationAction.None, 0, 0);
        }

        _vibrating = true;
        _lastAmplitude = amplitude;
        _lastVibrateMs = nowMs;
        return new PcGamepadVibrationDecision(PcGamepadVibrationAction.Vibrate, amplitude, DefaultPulseMs);
    }

    public void Reset()
    {
        _vibrating = false;
        _lastAmplitude = 0;
        _lastVibrateMs = 0;
    }

    private static float Sanitize(float value) =>
        float.IsFinite(value) && value > 0f ? MathF.Min(1f, value) : 0f;
}
