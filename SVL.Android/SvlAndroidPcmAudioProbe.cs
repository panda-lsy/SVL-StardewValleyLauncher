using Microsoft.Xna.Framework.Audio;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>
/// 安卓原生 MonoGame PCM 音频后端诊断。仅在用户主动 opt-in 的测试模式
/// 播放 180ms 原创正弦波，不依赖版权游戏内容、PC 音频库或 Cinderbox。
/// 验证 AudioDevice/SoundEffect 能否创建和提交缓冲区，不代表 XACT/Cue/Ogg 已兼容。
/// </summary>
internal sealed class SvlAndroidPcmAudioProbe : IDisposable
{
    private SoundEffect? _sound;
    private SoundEffectInstance? _instance;
    private bool _disposed;

    public void Play()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _instance?.Dispose();
        _instance = null;
        _sound?.Dispose();
        _sound = null;

        var buffer = SvlPcmDiagnosticTone.Generate();
        _sound = new SoundEffect(buffer, SvlPcmDiagnosticTone.SampleRate, AudioChannels.Mono);
        _instance = _sound.CreateInstance();
        _instance.Volume = 0.35f;
        _instance.Play();
        global::Android.Util.Log.Info("SVL.PcAudio",
            "SVL Android 原生 SoundEffect PCM 探针已提交音频缓冲；440Hz/180ms/mono。");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _instance?.Stop();
        _instance?.Dispose();
        _sound?.Dispose();
        _instance = null;
        _sound = null;
    }
}
