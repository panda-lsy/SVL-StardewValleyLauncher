using System.Diagnostics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Audio;
using MonoGame.Framework.Content;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>Named XACT cue diagnostic using actual native APK metadata.
/// Short effects and a bounded named music preview; not the game's dynamic Cue registry.
/// All calls take place on the isolated diagnostic game thread.</summary>
internal sealed class SvlAndroidNativeCueProbe : IDisposable
{
    internal const string MetadataAlias = "svl-native-xact";
    private const string Alias = MetadataAlias;
    private readonly AndroidGameContentSource _source;
    private readonly Action<string> _record;
    private readonly List<NativeBank> _banks = [];
    private readonly List<DynamicSoundEffectInstance> _streams = [];
    private MusicStream? _musicStream;
    private SvlAndroidNativeDynamicCueBank? _dynamicBank;
    private IDisposable? _audioBridge;
    private readonly List<SoundEffect> _dynamicEffects = [];
    private int _dynamicStage, _dynamicCategory;
    private const string DynamicName = "svl.probe.dynamic";
    private AudioEngine? _engine;
    private SoundBank? _sounds;
    private Cue? _cue;
    private readonly Stopwatch _clock = new();
    private bool _disposed, _observedPlaying;
    private int _opened, _submitted;
    private string _name = "";

    private sealed class Provider(byte[] data, IContentProvider? previous) : IContentProvider
    {
        public Task<bool> FetchContent(string name) => name == Alias ? Task.FromResult(true) :
            previous?.FetchContent(name) ?? Task.FromResult(false);
        public Stream OpenReadStream(string name) => name == Alias
            ? new MemoryStream(data, writable: false)
            : previous?.OpenReadStream(name) ?? throw new FileNotFoundException(name);
    }

    internal static T WithMetadata<T>(byte[] data, Func<T> factory)
    {
        var previous = TitleContainer.ContentProvider;
        try
        {
            TitleContainer.ContentProvider = new Provider(data, previous);
            return factory();
        }
        finally { TitleContainer.ContentProvider = previous; }
    }

    private byte[] Metadata(string name, ReadOnlySpan<byte> magic)
    {
        var (prefix, length) = _source.ReadAssetRange(name, 0, 4);
        if (!prefix.AsSpan().SequenceEqual(magic) || length > 1024 * 1024)
            throw new InvalidDataException("Invalid XACT metadata.");
        return _source.ReadAssetRange(name, 0, (int)length).Bytes;
    }

    internal SvlAndroidNativeCueProbe(AndroidGameContentSource source, Action<string> record)
    {
        _source = source;
        _record = record;
        try
        {
            SoundEffect.Initialize();
            _ = Metadata("XACT/FarmerSounds.xgs", "XGSF"u8);
            _engine = new AudioEngine("Content/XACT/FarmerSounds.xgs");
            foreach (var name in new[] { "XACT/wavebank.xwb", "XACT/wavebank_14.xwb", "XACT/music.xwb" })
            {
                var bank = AndroidNativeWaveBank.ReadIndex(source, name);
                var (directory, length) = source.ReadAssetRange(name, 0, bank.DirectorySize);
                if (length != bank.AssetLength) throw new InvalidDataException("Wave bank changed.");
                _banks.Add(WithMetadata(directory, () => new NativeBank(_engine, this, name, bank)));
            }
            _ = Metadata("XACT/Sound Bank.xsb", "SDBK"u8);
            _sounds = new SoundBank(_engine, "Content/XACT/Sound Bank.xsb");
            _record("APK XACT initialized: AudioEngine + 3 streaming WaveBanks + SoundBank");
        }
        catch { Dispose(); throw; }
    }

    internal void Start(string name)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (name is not ("coin" or "pickUpItem" or "musicboxsong")) throw new ArgumentException("Unknown diagnostic cue.");
        if (_cue is not null) throw new InvalidOperationException("Cue already started.");
        _name = name;
        _cue = _sounds!.GetCue(name);
        _clock.Start();
        _cue.Play();
        _observedPlaying = _cue.IsPlaying;
        _record($"APK XACT cue {name} Play submitted; playing={_observedPlaying}");
    }

    internal void StartDynamic()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_cue is not null || _dynamicBank is not null)
            throw new InvalidOperationException("Cue already started.");
        _dynamicBank = new SvlAndroidNativeDynamicCueBank(_engine!, _sounds!, _source, index =>
        {
            _opened++;
            _record($"APK dynamic Cue resolved virtual slot {index}");
        });
        _audioBridge = SvlAndroidNativeAudioBridge.Attach(_sounds!, _dynamicBank);
        VerifyNativeAudioAbiContract();
        _dynamicCategory = _dynamicBank.GetCategoryIndex("Default");
        _dynamicEffects.Add(LoadDynamicEffect(4));
        _dynamicEffects.Add(LoadDynamicEffect(14));
        _dynamicStage = 1;
        StartDynamicStage();
    }

    private void VerifyNativeAudioAbiContract()
    {
        if (!_sounds!.Exists("coin") || _sounds.Exists("svl.probe.missing"))
            throw new InvalidOperationException("SoundBank.Exists check failed.");
        var coinDef = _sounds.GetCueDefinition("coin");
        if (coinDef.name != "coin" || coinDef.sounds is null || coinDef.sounds.Count == 0)
            throw new InvalidOperationException("SoundBank.GetCueDefinition(coin) returned empty definition.");

        int verifiedSamples = 0;
        var first = coinDef.sounds[0];
        if (first.soundClips is { Length: > 0 })
        {
            foreach (var clip in first.soundClips)
            {
                if (clip?.clipEvents is null) continue;
                foreach (var evt in clip.clipEvents)
                {
                    if (evt is PlayWaveEvent pwe)
                    {
                        _ = pwe.variationType;
                        var variants = pwe.GetVariants();
                        if (variants.Count > 0)
                        {
                            using var fx = variants[0].GetSoundEffect();
                            if (fx is null) throw new InvalidOperationException("PlayWaveVariant.GetSoundEffect returned null.");
                            verifiedSamples++;
                            break;
                        }
                    }
                }
                if (verifiedSamples > 0) break;
            }
        }
        if (verifiedSamples == 0 && first.trackIndex >= 0)
        {
            using var fx = _sounds.GetSoundEffect(first.waveBankIndex, first.trackIndex);
            if (fx is null) throw new InvalidOperationException("SoundBank.GetSoundEffect returned null.");
            verifiedSamples++;
        }
        if (verifiedSamples == 0)
            throw new InvalidOperationException("Could not resolve SoundEffect from CueDefinition.");

        using (var depEffect = new SoundEffect(new byte[160], 8000, AudioChannels.Mono))
        {
            depEffect.AddDependency();
            depEffect.Dispose();
            if (depEffect.IsDisposed) throw new InvalidOperationException("SoundEffect disposed while dependency active.");
            depEffect.RemoveDependency();
            if (!depEffect.IsDisposed) throw new InvalidOperationException("SoundEffect did not dispose on RemoveDependency.");
        }

        using (var ogg = new OggStreamSoundEffectInstance(22050, AudioChannels.Mono))
        {
            ogg.LoopCount = 2u;
            if (ogg.LoopCount != 2u) throw new InvalidOperationException("SoundEffectInstance.LoopCount mismatch.");
            ogg.FinishedQueueing();
        }

        bool vorbisRejected = false;
        try { _ = SoundEffect.FromStream(Stream.Null, vorbis: true); }
        catch (NotSupportedException) { vorbisRejected = true; }
        if (!vorbisRejected) throw new InvalidOperationException("SoundEffect.FromStream(vorbis: true) succeeded without handler.");

        _record("A7.6a native audio ABI contract verified");
    }

    private SoundEffect? TryLoadShortSoundEffect(int index)
    {
        const string name = "XACT/wavebank.xwb";
        var bank = AndroidNativeWaveBank.ReadIndex(_source, name);
        if (index < 0 || index >= bank.Tracks.Count) return null;
        var track = bank.Tracks[index];
        if (track.Length > 128 * 1024 || track.Length / track.BlockBytes * (long)track.FramesPerBlock > track.Rate * 3L)
            return null;
        return LoadDynamicEffect(index);
    }

    private SoundEffect LoadDynamicEffect(int index)
    {
        const string name = "XACT/wavebank.xwb";
        var bank = AndroidNativeWaveBank.ReadIndex(_source, name);
        var track = bank.Tracks[index];
        if (track.Length > 128 * 1024 || track.Length / track.BlockBytes * (long)track.FramesPerBlock > track.Rate * 3L)
            throw new InvalidDataException("Dynamic probe sample exceeds limit.");
        var (bytes, length) = _source.ReadAssetRange(name, track.Offset, track.Length);
        if (length != bank.AssetLength) throw new InvalidDataException("Wave bank changed.");
        for (int i = 0; i < bytes.Length; i += track.BlockBytes)
            if (bytes[i] > 6) throw new InvalidDataException("Invalid ADPCM predictor.");
        var pcm = AudioLoader.ConvertMsAdpcmToPcm(bytes, 0, bytes.Length, track.Channels, track.BlockBytes);
        if (pcm.Length != bytes.Length / track.BlockBytes * track.FramesPerBlock * 2 ||
            !pcm.AsSpan().ContainsAnyExcept((byte)0))
            throw new InvalidDataException("Invalid PCM.");
        _record($"APK dynamic Cue sample #{index}: {pcm.Length} PCM bytes");
        return new SoundEffect(pcm, track.Rate, AudioChannels.Mono);
    }

    private void StartDynamicStage()
    {
        _opened = 0;
        _observedPlaying = false;
        int modifiedCount = 0;
        var definition = new CueDefinition
        {
            name = DynamicName,
            OnModified = () => modifiedCount++
        };
        definition.SetSound([_dynamicEffects[_dynamicStage - 1]], _dynamicCategory, loop: false, useReverb: false);
        if (modifiedCount != 1) throw new InvalidOperationException("CueDefinition.OnModified did not fire.");
        _sounds!.AddCue(definition);
        if (!_sounds.Exists(DynamicName) || !ReferenceEquals(_sounds.GetCueDefinition(DynamicName), definition))
            throw new InvalidOperationException("Dynamic CueDefinition registration verification failed.");
        _cue = _sounds.GetCue(DynamicName);
        _clock.Restart();
        _cue.Play();
        _observedPlaying = _cue.IsPlaying;
        _record($"APK dynamic Cue stage {_dynamicStage}: category {_dynamicCategory}, Play submitted; playing={_observedPlaying}");
    }

    internal bool Update()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_cue is null) return false;
        if (_musicStream is { } music && music.Pump())
        {
            if (!_observedPlaying || _opened != 1 || _submitted < 2)
                throw new InvalidOperationException("Missing named music playback evidence.");
            _cue.Stop(AudioStopOptions.Immediate);
            _record($"APK XACT music preview drained: {_name}, {_submitted} chunks, {music.PcmBytes} PCM bytes, max pending {music.MaxPending}, elapsed {_clock.Elapsed.TotalSeconds:F2}s; explicit preview stop (audibility unverified)");
            return false;
        }
        _engine!.Update();
        _observedPlaying |= _cue.IsPlaying;
        if (_cue.IsStopped)
        {
            if (_dynamicStage != 0)
            {
                if (!_observedPlaying || _opened != 1)
                    throw new InvalidOperationException("Dynamic cue stopped without track playback evidence.");
                _record($"APK dynamic Cue stage {_dynamicStage} stopped, elapsed {_clock.Elapsed.TotalSeconds:F2}s (audibility unverified)");
                if (_dynamicStage == 1)
                {
                    _cue.Dispose();
                    _cue = null;
                    _dynamicStage = 2;
                    StartDynamicStage();
                    return true;
                }
                _record("APK dynamic Cue register + replace + replay verified");
                return false;
            }
            if (_name == "musicboxsong" || !_observedPlaying || _opened == 0 || _submitted == 0)
                throw new InvalidOperationException("Cue stopped without actual track playback evidence.");
            _record($"APK XACT cue {_name} stopped: {_opened} mapped tracks, {_submitted} PCM chunks, elapsed {_clock.Elapsed.TotalSeconds:F2}s (audibility unverified)");
            return false;
        }
        if (_clock.Elapsed > TimeSpan.FromSeconds(_name == "musicboxsong" ? 15 : 8)) throw new TimeoutException("Cue did not finish.");
        return true;
    }

    private SoundEffectInstance OpenTrack(string name, AndroidNativeWaveBank bank, int index)
    {
        _streams.RemoveAll(item => item.IsDisposed);
        if (_streams.Count >= 8 || _opened >= 16 || index < 0 || index >= bank.Tracks.Count)
            throw new InvalidDataException("Unexpected XACT track request.");
        var track = bank.Tracks[index];
        if (name == "XACT/music.xwb")
        {
            if (_name != "musicboxsong" || _opened != 0)
                throw new InvalidDataException("Unexpected music cue mapping.");
            int blocks = Math.Min(track.Length / track.BlockBytes, 6 * track.Rate / track.FramesPerBlock);
            if (blocks < 1) throw new InvalidDataException("Empty music preview.");
            var sequence = _source.OpenAssetSequence(name, track.Offset, blocks * track.BlockBytes, bank.AssetLength);
            MusicStream stream;
            try { stream = new MusicStream(track, sequence, blocks, () => _submitted++); }
            catch { sequence.Dispose(); throw; }
            _musicStream = stream;
            _streams.Add(stream);
            _opened++;
            _record($"APK XACT mapped {_name} -> {name} #{index}, offset {track.Offset}, direct stored={sequence.IsDirectStored}");
            return stream;
        }
        if (_name == "musicboxsong" || track.Length > 128 * 1024 ||
            track.Length / track.BlockBytes * (long)track.FramesPerBlock > track.Rate * 3L)
            throw new InvalidDataException("Long or music tracks are not enabled in this cue diagnostic.");
        var (bytes, length) = _source.ReadAssetRange(name, track.Offset, track.Length);
        if (length != bank.AssetLength) throw new InvalidDataException("Wave bank changed.");
        for (int i = 0; i < bytes.Length; i += track.BlockBytes)
            if (bytes[i] > 6) throw new InvalidDataException("Invalid ADPCM predictor.");
        var pcm = AudioLoader.ConvertMsAdpcmToPcm(bytes, 0, bytes.Length, track.Channels, track.BlockBytes);
        if (pcm.Length != bytes.Length / track.BlockBytes * track.FramesPerBlock * 2)
            throw new InvalidDataException("ADPCM length mismatch.");
        var instance = new EffectStream(track.Rate, pcm, () => _submitted++);
        _streams.Add(instance);
        _opened++;
        _record($"APK XACT mapped {_name} -> {name} #{index}, {pcm.Length} PCM bytes");
        return instance;
    }

    private sealed class NativeBank(AudioEngine engine, SvlAndroidNativeCueProbe owner, string name, AndroidNativeWaveBank bank)
        : WaveBank(engine, Alias, 0, 16)
    {
        protected override SoundEffectInstance GetSoundEffectInstance(int index, out bool streaming)
        {
            streaming = true;
            return owner.OpenTrack(name, bank, index);
        }

        public override SoundEffect? GetSoundEffect(int index) =>
            name == "XACT/wavebank.xwb" ? owner.TryLoadShortSoundEffect(index) : null;
    }

    private sealed class EffectStream : DynamicSoundEffectInstance
    {
        private readonly byte[] _pcm;
        private readonly Action _submitted;
        private bool _queued;
        public override bool IsLooped { get; set; }

        internal EffectStream(int rate, byte[] pcm, Action submitted) : base(rate, AudioChannels.Mono)
        {
            _isXAct = true;
            _pcm = pcm;
            _submitted = submitted;
            BufferNeeded += Refill;
        }
        public override void Play()
        {
            if (IsLooped) throw new NotSupportedException("Looped diagnostic cue.");
            if (State == SoundState.Stopped && !_queued)
            {
                SubmitBuffer(_pcm);
                _queued = true;
                _submitted();
            }
            base.Play();
        }
        private void Refill(object? sender, EventArgs args)
        {
            if (_queued && PendingBufferCount == 0) Stop();
        }
        protected override void Dispose(bool disposing)
        {
            if (IsDisposed) return;
            if (disposing) BufferNeeded -= Refill;
            base.Dispose(disposing);
        }
    }

    // Preview duration is bounded even if the original XACT cue requests looping.
    // The caller explicitly stops the cue after the preview queue has drained.
    private sealed class MusicStream : DynamicSoundEffectInstance
    {
        private readonly AndroidNativeWaveTrack _track;
        private readonly AndroidAssetSequence _reader;
        private readonly byte[] _compressed;
        private readonly int _expected;
        private readonly Action _submitted;
        private bool _started;
        public override bool IsLooped { get; set; }
        internal int PcmBytes { get; private set; }
        internal int MaxPending { get; private set; }

        internal MusicStream(AndroidNativeWaveTrack track, AndroidAssetSequence reader, int blocks, Action submitted)
            : base(track.Rate, AudioChannels.Mono)
        {
            _track = track;
            _reader = reader;
            _submitted = submitted;
            _expected = checked(blocks * track.FramesPerBlock * 2);
            _compressed = new byte[Math.Max(1, track.Rate / track.FramesPerBlock / 10) * track.BlockBytes];
            _isXAct = true;
        }

        public override void Play()
        {
            if (_started) throw new InvalidOperationException("Unexpected repeated music preview Play.");
            _started = true;
            Fill();
            if (PendingBufferCount == 0) throw new InvalidDataException("Empty music preview queue.");
            base.Play();
        }

        internal bool Pump()
        {
            if (!_started) return false;
            if (IsDisposed) throw new InvalidOperationException("Music stream disposed before drain.");
            if (_reader.Remaining == 0 && PendingBufferCount == 0)
            {
                if (PcmBytes != _expected) throw new InvalidDataException("Incomplete named music preview.");
                return true;
            }
            if (State == SoundState.Stopped) throw new InvalidOperationException("Music stopped before drain.");
            Fill();
            return false;
        }

        private void Fill()
        {
            while (_reader.Remaining > 0 && PendingBufferCount < 3)
            {
                int count = _reader.ReadNext(_compressed);
                if (count <= 0 || count % _track.BlockBytes != 0)
                    throw new InvalidDataException("Partial ADPCM block.");
                for (int i = 0; i < count; i += _track.BlockBytes)
                    if (_compressed[i] > 6) throw new InvalidDataException("Invalid ADPCM predictor.");
                var pcm = AudioLoader.ConvertMsAdpcmToPcm(_compressed, 0, count, _track.Channels, _track.BlockBytes);
                if (pcm.Length != count / _track.BlockBytes * _track.FramesPerBlock * 2)
                    throw new InvalidDataException("ADPCM length mismatch.");
                SubmitBuffer(pcm);
                PcmBytes += pcm.Length;
                MaxPending = Math.Max(MaxPending, PendingBufferCount);
                _submitted();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (IsDisposed) return;
            try { if (disposing) _reader.Dispose(); }
            finally { base.Dispose(disposing); }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cue?.Stop(AudioStopOptions.Immediate); }
        finally
        {
            _cue?.Dispose();
            _audioBridge?.Dispose();
            _audioBridge = null;
            _dynamicBank?.Dispose();
            _dynamicBank = null;
            foreach (var effect in _dynamicEffects) effect.Dispose();
            _dynamicEffects.Clear();
            foreach (var stream in _streams) stream.Dispose();
            _streams.Clear();
            _sounds?.Dispose();
            foreach (var bank in _banks) bank.Dispose();
            _banks.Clear();
            _engine?.Dispose();
        }
    }
}
