using Microsoft.Xna.Framework.Audio;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>Plays one bounded, user-requested native game ADPCM track.
/// Not a SoundBank/Cue replacement, and not a music streaming implementation.</summary>
internal sealed class SvlAndroidNativeWaveProbe(AndroidGameContentSource source) : IDisposable
{
    private SoundEffect? _sound;
    private SoundEffectInstance? _instance;

    public string Play()
    {
        Dispose();
        const string name = "XACT/wavebank.xwb";
        var bank = AndroidNativeWaveBank.ReadIndex(source, name);
        var track = bank.Tracks[0];
        if (track.Length > 128 * 1024 || track.Length / track.BlockBytes * (long)track.FramesPerBlock > track.Rate * 3L)
            throw new InvalidDataException("First effect exceeds the diagnostic duration limit.");
        var (data, length) = source.ReadAssetRange(name, track.Offset, track.Length);
        if (length != bank.AssetLength) throw new InvalidDataException("Wave bank changed.");
        // MS ADPCM mono blocks: predictor, little-endian delta, two initial samples.
        // Reject unsupported predictor indexes before the host decoder sees the buffer.
        for (var i = 0; i < data.Length; i += track.BlockBytes)
            if (data[i] > 6)
                throw new InvalidDataException("Invalid MS ADPCM predictor.");
        var pcm = AudioLoader.ConvertMsAdpcmToPcm(data, 0, data.Length, track.Channels, track.BlockBytes);
        var expected = track.Length / track.BlockBytes * track.FramesPerBlock * track.Channels * 2;
        if (pcm.Length != expected || !pcm.AsSpan().ContainsAnyExcept((byte)0))
            throw new InvalidDataException("ADPCM output length or content mismatch.");
        try
        {
            _sound = new SoundEffect(pcm, track.Rate, AudioChannels.Mono);
            _instance = _sound.CreateInstance();
            _instance.Volume = 0.25f;
            _instance.Play();
            return $"APK ADPCM track 0 submitted: {track.Length} compressed, {pcm.Length} PCM bytes, {track.Rate}Hz (audibility unverified)";
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        _instance?.Stop();
        _instance?.Dispose();
        _sound?.Dispose();
        _instance = null;
        _sound = null;
    }
}
