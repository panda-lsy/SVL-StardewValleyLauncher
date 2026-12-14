namespace SVL.Core.Platform.Services;

/// <summary>
/// 生成仅用于 Android MonoGame 音频设备自检的原创、低音量 PCM 测试信号。
/// 不涉及任何游戏音频资源，可通过纯 .NET 单元测试验证格式和信号边界。
/// </summary>
public static class SvlPcmDiagnosticTone
{
    public const int SampleRate = 22050;
    public const int DurationMilliseconds = 180;

    public static byte[] Generate(int frequencyHz = 440)
    {
        if (frequencyHz < 20 || frequencyHz >= SampleRate / 2)
            throw new ArgumentOutOfRangeException(nameof(frequencyHz));

        var sampleCount = SampleRate * DurationMilliseconds / 1000;
        var buffer = new byte[sampleCount * sizeof(short)];
        for (var i = 0; i < sampleCount; i++)
        {
            var position = (double)i / sampleCount;
            var envelope = Math.Min(1, Math.Min(position * 40, (1 - position) * 40));
            var sample = (short)Math.Round(
                Math.Sin(2 * Math.PI * frequencyHz * i / SampleRate)
                * short.MaxValue * 0.12 * envelope);
            buffer[i * 2] = (byte)sample;
            buffer[i * 2 + 1] = (byte)(sample >> 8);
        }
        return buffer;
    }
}
