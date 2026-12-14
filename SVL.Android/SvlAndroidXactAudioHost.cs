using Microsoft.Xna.Framework.Audio;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>
/// SVL 的 Android XACT 宿主：使用官方 MonoGame Android 音频 API，而不是 Cinderbox 音频引擎。
/// 只在 Android MonoGame 游戏线程初始化；波形库使用流式 WaveBank 避免预载约 475 MiB 音频。
/// 这不能自动替代 PC 版额外的 CueDefinition/OggStreamSoundEffect API。
/// </summary>
internal sealed class SvlAndroidXactAudioHost : IDisposable
{
    private AudioEngine? _audioEngine;
    private SoundBank? _soundBank;
    private readonly List<WaveBank> _waveBanks = [];
    private bool _disposed;

    public int WaveBankCount => _waveBanks.Count;
    public bool IsInitialized => _audioEngine is not null && _soundBank is not null;

    public void Initialize(string gameDirectory)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsInitialized) throw new InvalidOperationException("XACT 音频宿主已经初始化。");
        var manifest = SvlPcXactAudioInspector.Inspect(gameDirectory);
        if (!manifest.CanInitialize)
            throw new InvalidDataException("XACT 预检失败：" + string.Join("; ", manifest.Problems));

        try
        {
            SvlPcXact.Mount(Path.Combine(gameDirectory, "Content"));
            _audioEngine = SvlPcXact.Engine(manifest.EngineSettingsFile);
            foreach (var file in manifest.WaveBankFiles)
            {
                _waveBanks.Add(SvlPcXact.Waves(_audioEngine, file));
            }
            _soundBank = SvlPcXact.Sounds(_audioEngine, manifest.SoundBankFile);
            global::Android.Util.Log.Info("SVL.PcAudio",
                $"SVL XACT 初始化成功：{_waveBanks.Count} 个流式 WaveBank。");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Update()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _audioEngine?.Update();
    }

    public bool TryPlayCue(string cueName, out string? failure)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        failure = null;
        if (string.IsNullOrWhiteSpace(cueName))
        {
            failure = "音效名称不能为空。";
            return false;
        }
        if (_soundBank is null)
        {
            failure = "XACT 尚未初始化。";
            return false;
        }
        try
        {
            _soundBank.PlayCue(cueName);
            return true;
        }
        catch (Exception ex)
        {
            failure = $"{cueName}: {ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _soundBank?.Dispose();
        _soundBank = null;
        foreach (var waveBank in _waveBanks) waveBank.Dispose();
        _waveBanks.Clear();
        _audioEngine?.Dispose();
        _audioEngine = null;
        SvlPcXact.Unmount();
    }
}
