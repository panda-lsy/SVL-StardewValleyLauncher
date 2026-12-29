using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework.Audio;
using NVorbis;

namespace SVL.Android;

/// <summary>Route single streamed Mod cues through the mounted PC XACT bank and mixer.</summary>
internal static class SvlPcVorbis
{
    private sealed record Source(string Path);
    private sealed record Slot(string Name, string Path, bool Loop, SoundBank Bank, XactSound Sound);
    private static readonly ConditionalWeakTable<SoundEffect, Source> Sources = new();
    private static readonly List<Slot> Slots = [];

    internal static void Bind(SoundEffect handle, string filePath)
    {
        string path = Path.GetFullPath(filePath.Replace('\\', '/'));
        using var reader = new VorbisReader(path);
        if (reader.Channels is < 1 or > 2 || reader.SampleRate is < 8000 or > 96000 ||
            reader.ReadSamples(new float[256], 0, 256) == 0)
            throw new InvalidDataException("Unsupported or empty Vorbis stream.");
        Sources.Add(handle, new Source(path));
    }

    internal static void Register(SoundBank bank, CueDefinition definition)
    {
        if (definition.sounds is not { Count: 1 } sounds ||
            sounds[0]?.SvlSoundEffects is not { Length: 1 } effects ||
            effects[0] is null || !Sources.TryGetValue(effects[0], out var source)) return;

        var first = sounds[0];
        var categories = bank._audioengine.Categories;
        if ((uint)first.SvlCategoryId >= (uint)categories.Length) return;
        lock (Slots)
        {
            int index = Slots.FindIndex(item => ReferenceEquals(item.Bank, bank) &&
                item.Name == definition.name && item.Sound._categoryID == first.SvlCategoryId &&
                item.Sound._useReverb == first.SvlUseReverb);
            XactSound sound;
            // Real wave-bank entries are nonnegative. Existing Cue instances can
            // continue to play while subsequent requests pick up the new stream.
            if (index < 0)
            {
                sound = new XactSound(bank, 0, ~Slots.Count)
                {
                    _categoryID = (uint)first.SvlCategoryId,
                    _volume = 1f,
                    _useReverb = first.SvlUseReverb
                };
                // The short XactSound constructor skips the registration done by
                // the XSB loader. Without it, a track started muted never fades in.
                categories[first.SvlCategoryId].AddSound(sound);
                Slots.Add(new Slot(definition.name, source.Path, first.SvlLoop, bank, sound));
            }
            else
            {
                var slot = Slots[index];
                sound = slot.Sound;
                Slots[index] = slot with { Path = source.Path, Loop = first.SvlLoop };
            }
            bank._sounds[definition.name] = [sound];
            bank._probabilities[definition.name] = [1f];
        }
        PcSmapiLogBuffer.Session?.Write("SVL", $"SVL.Vorbis registered cue={definition.name} loop={first.SvlLoop}");
    }

    internal static void Reset()
    {
        lock (Slots) Slots.Clear();
    }

    internal static SoundEffectInstance Open(int track)
    {
        Slot slot;
        lock (Slots) slot = Slots[~track];
        var reader = new VorbisReader(slot.Path);
        try { return new Streamed(slot, reader); }
        catch { reader.Dispose(); throw; }
    }

    private sealed class Streamed : DynamicSoundEffectInstance
    {
        private readonly Slot _slot;
        private readonly VorbisReader _reader;
        private readonly float[] _samples = new float[8192];
        private readonly byte[] _pcm = new byte[8192 * sizeof(short)];
        private bool _ended, _nonSilent, _hasGain;
        private int _submitted, _closed;
        public override bool IsLooped { get; set; }

        internal Streamed(Slot slot, VorbisReader reader)
            : base(reader.SampleRate, (AudioChannels)reader.Channels)
        {
            _isXAct = true;
            _slot = slot;
            _reader = reader;
            IsLooped = slot.Loop;
            BufferNeeded += Refill;
        }

        public override void Play()
        {
            if (State != SoundState.Stopped) { base.Play(); return; }
            try
            {
                if (_submitted != 0 && PendingBufferCount == 0)
                {
                    _reader.SamplePosition = 0;
                    _ended = false;
                }
                while (PendingBufferCount < 3 && !_ended) SubmitNext();
                if (PendingBufferCount > 0) base.Play();
            }
            catch (Exception ex) { Fail(ex); }
        }

        private void Fail(Exception ex)
        {
            PcSmapiLogBuffer.Append("SVL.Audio", $"读取自定义音轨失败（{ex.GetType().Name}）。", 2);
            Stop();
        }

        private void Refill(object? sender, EventArgs args)
        {
            if (State != SoundState.Playing) return;
            try
            {
                if (!_ended) SubmitNext();
                if (_ended && PendingBufferCount == 0) Stop();
            }
            catch (Exception ex) { Fail(ex); }
        }

        private void SubmitNext()
        {
            int count = _reader.ReadSamples(_samples, 0, _samples.Length);
            if (count == 0 && (_slot.Loop || IsLooped))
            {
                _reader.SamplePosition = 0;
                count = _reader.ReadSamples(_samples, 0, _samples.Length);
            }
            if (count == 0) { _ended = true; return; }
            var pcm = MemoryMarshal.Cast<byte, short>(_pcm.AsSpan())[..count];
            for (int i = 0; i < count; i++)
                pcm[i] = (short)Math.Clamp(_samples[i] * 32768f, short.MinValue, short.MaxValue);
            SubmitBuffer(_pcm, 0, count * sizeof(short));
            _nonSilent |= pcm.ContainsAnyExcept((short)0);
            ++_submitted;
            var gained = !_hasGain && _nonSilent && Volume > 0.005f && State == SoundState.Playing;
            _hasGain |= gained;
            if (gained || _submitted is 10 or 60 or 240)
                PcSmapiLogBuffer.Session?.Write("SVL", $"SVL.Vorbis cue={_slot.Name} buffers={_submitted} nonSilent={_nonSilent} volume={Volume:F3} state={State}");
        }

        protected override void Dispose(bool disposing)
        {
            if (IsDisposed || Interlocked.Exchange(ref _closed, 1) != 0) return;
            if (disposing)
            {
                BufferNeeded -= Refill;
                _reader?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
