using System.Buffers;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Audio;
using MonoGame.Framework.Content;
using SVL.Core.Platform.Services;
using Log = Android.Util.Log;

namespace SVL.Android;

/// <summary>Factories for the game's XACT constructors. Only mounted, allowlisted resources are valid.</summary>
public static class SvlPcXact
{
    private const string Tag = "SVL.PcAudio";
    private const string Alias = "svl-xact";
    private static readonly object Gate = new();
    private static string? _root;
    private static PcWaveBankWarmup? _warmup;
    private static int _opened;
#if SVL_PC_PREVIEW
    private static int _preset, _written, _chunks, _warmHits;
    internal static void ObserveParameter(int index) => Interlocked.Or(ref _written, 1 << index);

    // Called on the game thread during sparse Draw samples. A nonzero OpenAL
    // effect ID means creation, not proof that a particular cue is audible.
    internal static string Sample()
    {
        var effect = typeof(SoundEffect).GetField("ReverbEffect", System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
        var created = _preset > 0 && effect?.GetValue(null) is uint id && id != 0;
        return $"; xactPreset={_preset}; reverbWrites={Volatile.Read(ref _written):X}; efxCreated={created}" +
            $"; warmBanks={_warmHits}; tracks={Volatile.Read(ref _opened)}; audioChunks={Volatile.Read(ref _chunks)}";
    }
#endif

    internal static void Mount(string content, PcWaveBankWarmup? warmup = null)
    {
        lock (Gate)
        {
            _root = Path.Combine(content, "XACT");
            _warmup = warmup;
            _opened = 0;
#if SVL_PC_PREVIEW
            _preset = -1;
            _written = _chunks = _warmHits = 0;
#endif
        }
    }

    internal static void Unmount()
    {
        lock (Gate)
        {
            _root = null;
            _warmup = null;
            SvlPcVorbis.Reset();
        }
    }

    // MonoGame Android copies TitleContainer streams into memory. Pass only the
    // small XGS/XSB or XWB directory, and leave unrelated content requests alone.
    private sealed class Provider(byte[] bytes, IContentProvider? previous) : IContentProvider
    {
        public Task<bool> FetchContent(string name) =>
            name == Alias || previous is null ? Task.FromResult(true) : previous.FetchContent(name);
        public Stream OpenReadStream(string name) => name == Alias
            ? new MemoryStream(bytes, writable: false) : previous?.OpenReadStream(name)!;
    }

    private static FileStream Open(string path, string file)
    {
        var root = _root ?? throw new InvalidOperationException("没有挂载 PC 音频资源。");
        return PcWaveBankWarmup.Open(root, path, file);
    }

    private static T Create<T>(string path, string file, Func<PcWaveBank?, T> factory)
    {
        lock (Gate)
        {
            var previous = TitleContainer.ContentProvider;
            try
            {
                using var input = Open(path, file);
                PcWaveBank? bank = null;
                byte[] bytes;
                if (file.EndsWith(".xwb", StringComparison.Ordinal))
                {
                    bank = _warmup?.Take(input);
#if SVL_PC_PREVIEW
                    if (bank != null) _warmHits++;
#endif
                    bank ??= new PcWaveBank(input);
                    bytes = bank.DirectoryBytes;
                }
                else
                {
                    if (input.Length is < 4 or > 4 * 1024 * 1024)
                        throw new InvalidDataException("XACT 元数据长度异常。");
                    bytes = new byte[input.Length];
                    input.ReadExactly(bytes);
                    if (!bytes.AsSpan(0, 4).SequenceEqual(file == "FarmerSounds.xgs" ? "XGSF"u8 : "SDBK"u8))
                        throw new InvalidDataException("XACT 元数据签名异常。");
                }
                TitleContainer.ContentProvider = new Provider(bytes, previous);
                var instance = factory(bank);
                Log.Info(Tag, $"已挂载 {file}，元数据 {bytes.Length} 字节，音轨 {bank?.Tracks.Count ?? 0}");
                return instance;
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, $"{file} 初始化失败：{ex}");
                throw; // The game's own initialization catch falls back to DummySoundBank.
            }
            finally { TitleContainer.ContentProvider = previous; }
        }
    }

    public static AudioEngine Engine(string path) => Create(path, "FarmerSounds.xgs", _ =>
    {
        SoundEffect.Initialize();
        var engine = new AudioEngine(Alias);
#if SVL_PC_PREVIEW
        _preset = engine._reverbSettings != null ? 1 : 0;
#endif
        Log.Info(Tag, engine._reverbSettings is null ? "XACT 未提供混响预设，使用干声" : "XACT 混响参数已接入引擎");
        return engine;
    });

    public static SoundBank Sounds(AudioEngine engine, string path) =>
        Create(path, "Sound Bank.xsb", _ => new SoundBank(engine, Alias));

    public static WaveBank Waves(AudioEngine engine, string path)
    {
        var file = Path.GetFileName(path);
        if (file is not ("Wave Bank.xwb" or "Wave Bank(1.4).xwb")) throw new InvalidDataException();
        return Create(path, file, bank => new StreamingBank(engine, path, bank!));
    }

    private sealed class StreamingBank(AudioEngine engine, string path, PcWaveBank bank)
        : WaveBank(engine, Alias, 0, 16)
    {
        protected override SoundEffectInstance GetSoundEffectInstance(int trackIndex, out bool streaming)
        {
            streaming = true; // XACT owns the instance and disposes it after stop/completion.
            try
            {
                if (trackIndex < 0) return SvlPcVorbis.Open(trackIndex);
                var track = bank.Tracks[trackIndex];
                var file = Path.GetFileName(path);
                var instance = new TrackStream(track, path, file, trackIndex);
                if (Interlocked.Increment(ref _opened) <= 16)
                    Log.Info(Tag, $"{file} #{trackIndex} {(track.IsAdpcm ? "ADPCM" : "PCM")} " +
                        $"{track.SampleRate}Hz {track.Channels}ch {track.Length} bytes");
                return instance;
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, $"无法打开音轨 #{trackIndex}：{ex}");
                return null!; // MonoGame also returns null when the source limit is reached.
            }
        }
    }

    private sealed class TrackStream : DynamicSoundEffectInstance
    {
        private readonly PcWaveBank.Track _track;
        private readonly int _index;
        private readonly byte[] _buffer;
        private readonly int _chunkSize;
        private int _closed;
        private readonly FileStream _file;
        private int _submitted;
        private bool _ended;
        public override bool IsLooped { get; set; }

        internal TrackStream(PcWaveBank.Track track, string path, string file, int index)
            : base(track.SampleRate, (AudioChannels)track.Channels)
        {
            // PlayWaveEvent sets gain before Play; XACT gains can exceed 1.0.
            _isXAct = true;
            _track = track;
            _index = index;
            _chunkSize = Math.Min(track.Length, track.BytesPerChunk);
            _file = Open(path, file);
            try
            {
                _file.Position = track.Offset;
                _buffer = ArrayPool<byte>.Shared.Rent(_chunkSize);
            }
            catch
            {
                _file.Dispose();
                throw;
            }
            BufferNeeded += Refill;
        }

        public override void Play()
        {
            if (State != SoundState.Stopped) { base.Play(); return; }
            try
            {
                if (_submitted > 0 && PendingBufferCount == 0)
                {
                    _file.Position = _track.Offset;
                    _ended = false;
                }
                // Prime before starting the OpenAL source. XACT sets IsLooped just before Play.
                while (PendingBufferCount < 3 && !_ended) SubmitNext();
                if (PendingBufferCount > 0) base.Play();
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, $"音轨 #{_index} 启动失败：{ex}");
                Stop();
            }
        }

        private void Refill(object? sender, EventArgs args)
        {
            if (State != SoundState.Playing) return;
            try
            {
                if (!_ended) SubmitNext();
                if (_ended && PendingBufferCount == 0) Stop();
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, $"音轨 #{_index} 读取中断：{ex}");
                Stop();
            }
        }

        private void SubmitNext()
        {
            // Pool capacity may exceed one chunk; never feed stale bytes to OpenAL.
            int n = PcWaveBank.ReadChunk(_file, _track, _buffer.AsSpan(0, _chunkSize), IsLooped);
            if (n == 0) { _ended = true; return; }
            var pcm = _track.IsAdpcm
                ? AudioLoader.ConvertMsAdpcmToPcm(_buffer, 0, n, _track.Channels, _track.BlockBytes)
                : _buffer;
            var size = _track.IsAdpcm ? pcm.Length : n;
            SubmitBuffer(pcm, 0, size);
#if SVL_PC_PREVIEW
            Interlocked.Increment(ref _chunks);
#endif
            if (++_submitted is 6 or 60 && Volatile.Read(ref _opened) <= 16)
                Log.Info(Tag, $"音轨 #{_index} 已提交 {_submitted} 块，待播放 {PendingBufferCount}，" +
                    $"非静音={pcm.AsSpan(0, size).ContainsAnyExcept((byte)0)}，音量={Volume:F2}");
        }

        protected override void Dispose(bool disposing)
        {
            if (IsDisposed || Interlocked.Exchange(ref _closed, 1) != 0) return;
            if (disposing)
            {
                BufferNeeded -= Refill;
                _file?.Dispose();
                if (_buffer is not null) ArrayPool<byte>.Shared.Return(_buffer);
            }
            base.Dispose(disposing);
        }
    }
}
