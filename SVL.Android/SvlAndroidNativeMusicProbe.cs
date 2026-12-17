using System.Diagnostics;
using Microsoft.Xna.Framework.Audio;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>Bounded sequential decode/queue diagnostic on the game thread.
/// It never reads an entire music bank or entire track into RAM.</summary>
internal sealed class SvlAndroidNativeMusicProbe : IDisposable
{
    private readonly AndroidAssetSequence _reader;
    private readonly AndroidNativeWaveTrack _track;
    private readonly DynamicSoundEffectInstance _instance;
    private readonly byte[] _compressed;
    private readonly Stopwatch _clock = new();
    private readonly Action<string> _record;
    private int _blocks, _pcmBytes, _maxPending, _repeatsRemaining;
    private readonly int _trackIndex, _sampleBytes;
    private readonly double _expectedSeconds;
    private readonly bool _fullLoop;
    private int _rewinds;
    private bool _finished, _disposed;

    internal SvlAndroidNativeMusicProbe(AndroidGameContentSource source, Action<string> record, bool fullLoop = false)
    {
        _record = record;
        const string name = "XACT/music.xwb";
        var bank = AndroidNativeWaveBank.ReadIndex(source, name);
        _fullLoop = fullLoop;
        _trackIndex = fullLoop
            ? bank.Tracks.Select((track, index) => (track, index))
                .Where(item => Duration(item.track) is >= 1 and <= 12)
                .OrderBy(item => Duration(item.track)).First().index
            : 0;
        _track = bank.Tracks[_trackIndex];
        int sampleBlocks = fullLoop ? _track.Length / _track.BlockBytes :
            Math.Min(_track.Length / _track.BlockBytes, 6 * _track.Rate / _track.FramesPerBlock);
        _sampleBytes = sampleBlocks * _track.BlockBytes;
        _repeatsRemaining = fullLoop ? 1 : 0;
        _expectedSeconds = sampleBlocks * (double)_track.FramesPerBlock / _track.Rate * (_repeatsRemaining + 1);
        if (sampleBlocks < 1) throw new InvalidDataException("Empty music sample.");
        _compressed = new byte[Math.Max(1, _track.Rate / _track.FramesPerBlock / 10) * _track.BlockBytes];
        _reader = source.OpenAssetSequence(name, _track.Offset, _sampleBytes, bank.AssetLength);
        try
        {
            if (fullLoop && !_reader.IsDirectStored)
                throw new NotSupportedException("Full loop probe requires stored ZIP data.");
            _instance = new DynamicSoundEffectInstance(_track.Rate, AudioChannels.Mono);
        }
        catch { _reader.Dispose(); throw; }
    }

    private static double Duration(AndroidNativeWaveTrack track) =>
        track.Length / track.BlockBytes * (double)track.FramesPerBlock / track.Rate;

    internal void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _instance.Volume = 0.20f;
        Fill();
        if (_instance.PendingBufferCount == 0) throw new InvalidDataException("Empty music queue.");
        _clock.Start();
        _instance.Play();
        _record($"APK music stream started: track #{_trackIndex}, offset {_track.Offset}, {_track.Rate}Hz, direct stored={_reader.IsDirectStored}, full loop={_fullLoop}, compressed chunk <= {_compressed.Length} bytes, queue <= 3");
    }

    // Poll on the MonoGame thread rather than race a worker against OpenAL.
    // Refill at most three buffers per update; an early stop is a failure, not a success.
    internal bool Update()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_finished) return false;
        if (_reader.Remaining == 0 && _repeatsRemaining == 0 && _instance.PendingBufferCount == 0)
        {
            _finished = true;
            _instance.Stop();
            int expected = _sampleBytes / _track.BlockBytes * _track.FramesPerBlock * 2 * (_fullLoop ? 2 : 1);
            if (_pcmBytes != expected || _rewinds != (_fullLoop ? 1 : 0))
                throw new InvalidDataException("Incomplete music stream.");
            _record($"APK music stream drained: {_blocks} chunks, {_pcmBytes} PCM bytes, rewinds {_rewinds}, max pending {_maxPending}, elapsed {_clock.Elapsed.TotalSeconds:F2}s (audibility unverified)");
            return false;
        }
        if (_instance.State == SoundState.Stopped)
            throw new InvalidOperationException("Music stopped before the queue drained.");
        if (_clock.Elapsed > TimeSpan.FromSeconds(_expectedSeconds + 8))
            throw new TimeoutException("Music diagnostic did not drain.");
        Fill();
        return true;
    }

    private void Fill()
    {
        while (_instance.PendingBufferCount < 3)
        {
            if (_reader.Remaining == 0)
            {
                if (_repeatsRemaining == 0) break;
                _reader.Rewind();
                _repeatsRemaining--;
                _rewinds++;
                _record("APK music full track rewind");
            }
            int count = _reader.ReadNext(_compressed);
            if (count <= 0 || count % _track.BlockBytes != 0) throw new InvalidDataException("Partial ADPCM block.");
            for (int i = 0; i < count; i += _track.BlockBytes)
                if (_compressed[i] > 6) throw new InvalidDataException("Invalid ADPCM predictor.");
            var pcm = AudioLoader.ConvertMsAdpcmToPcm(_compressed, 0, count, _track.Channels, _track.BlockBytes);
            if (pcm.Length != count / _track.BlockBytes * _track.FramesPerBlock * 2)
                throw new InvalidDataException("ADPCM output length mismatch.");
            _instance.SubmitBuffer(pcm);
            _blocks++;
            _pcmBytes += pcm.Length;
            _maxPending = Math.Max(_maxPending, _instance.PendingBufferCount);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _instance.Stop(); }
        finally { try { _instance.Dispose(); } finally { _reader.Dispose(); } }
    }
}
