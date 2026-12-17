using System.Collections;
using System.Reflection;
using System.Text;
using Microsoft.Xna.Framework.Audio;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>
/// Native-only adapter for the pinned host XACT model. Registers real XactSound
/// entries backed by a virtual WaveBank, so ordinary SoundBank.GetCue/PlayCue
/// resolves them. No game/framework IL is modified. Borrowed SoundEffects must
/// outlive all returned cues; this is not yet the full native CueDefinition ABI.
/// </summary>
internal sealed class SvlAndroidNativeDynamicCueBank : IDisposable
{
    private const string BankName = "SVL.Native.Dynamic";
    private const int MaxSlots = 256;
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private readonly SoundBank _sounds;
    private readonly AudioEngine _engine;
    private readonly FieldInfo _waveBanksField, _namesField, _categoryField, _volumeField, _reverbField;
    private readonly ConstructorInfo _soundCtor;
    private readonly Type _soundType;
    private readonly IDictionary _entries, _probabilities;
    private readonly Dictionary<string, int> _categories;
    private readonly WaveBank[] _oldBanks;
    private readonly string[] _oldNames;
    private readonly VirtualBank _virtual;
    private readonly List<Slot> _slots = [];
    private readonly HashSet<string> _owned = new(StringComparer.Ordinal);
    private readonly List<SoundEffectInstance> _instances = [];
    private readonly Action<int> _opened;
    private bool _disposed;

    private sealed record Slot(SoundEffect Effect, bool Loop);
    private static FieldInfo Field(Type type, string name, Type expected)
    {
        var field = type.GetField(name, Instance);
        return field?.FieldType == expected ? field :
            throw new NotSupportedException("Unexpected XACT host field: " + name);
    }

    internal SvlAndroidNativeDynamicCueBank(AudioEngine engine, SoundBank sounds,
        AndroidGameContentSource source, Action<int> opened)
    {
        _engine = engine;
        _sounds = sounds;
        _opened = opened;
        var assembly = typeof(SoundBank).Assembly;
        if (assembly.GetName().Name != "MonoGame.Framework" ||
            assembly.GetName().Version != new Version(3, 8, 5, 1))
            throw new NotSupportedException("Unverified XACT host version.");
        _soundType = assembly.GetType("Microsoft.Xna.Framework.Audio.XactSound", throwOnError: true)!;
        _soundCtor = _soundType.GetConstructor(Instance, null, [typeof(SoundBank), typeof(int), typeof(int)], null)
            ?? throw new NotSupportedException("Unverified XACT constructor.");
        _categoryField = Field(_soundType, "_categoryID", typeof(uint));
        _volumeField = Field(_soundType, "_volume", typeof(float));
        _reverbField = Field(_soundType, "_useReverb", typeof(bool));
        _waveBanksField = Field(typeof(SoundBank), "_waveBanks", typeof(WaveBank[]));
        _namesField = Field(typeof(SoundBank), "_waveBankNames", typeof(string[]));
        _oldBanks = (WaveBank[])_waveBanksField.GetValue(sounds)!;
        _oldNames = (string[])_namesField.GetValue(sounds)!;
        _categories = (Dictionary<string, int>)Field(typeof(AudioEngine), "_categoryLookup",
            typeof(Dictionary<string, int>)).GetValue(engine)!;
        _entries = (IDictionary)Field(typeof(SoundBank), "_sounds",
            typeof(Dictionary<,>).MakeGenericType(typeof(string), _soundType.MakeArrayType())).GetValue(sounds)!;
        _probabilities = (IDictionary)Field(typeof(SoundBank), "_probabilities",
            typeof(Dictionary<string, float[]>)).GetValue(sounds)!;
        if (_oldNames.Length != _oldBanks.Length || _oldNames.Contains(BankName, StringComparer.Ordinal) ||
            _oldNames.Length > 32 || _oldNames.Length == 0 ||
            !ReferenceEquals(Field(typeof(SoundBank), "_audioengine", typeof(AudioEngine)).GetValue(sounds), engine))
            throw new InvalidDataException("Unexpected XACT host bank layout.");

        // A private metadata-only bank. Its override NEVER opens the original
        // wave data; every virtual index must correspond to a registered slot.
        var bank = AndroidNativeWaveBank.ReadIndex(source, "XACT/wavebank.xwb");
        if (bank.Tracks.Count < MaxSlots) throw new NotSupportedException("Insufficient virtual bank slots.");
        var (directory, length) = source.ReadAssetRange("XACT/wavebank.xwb", 0, bank.DirectorySize);
        if (length != bank.AssetLength) throw new InvalidDataException("Wave bank changed.");
        directory.AsSpan(60, 64).Clear();
        Encoding.ASCII.GetBytes(BankName).CopyTo(directory, 60);
        _virtual = SvlAndroidNativeCueProbe.WithMetadata(directory, () => new VirtualBank(engine, this));
        try
        {
            _waveBanksField.SetValue(sounds, _oldBanks.Append(_virtual).ToArray());
            _namesField.SetValue(sounds, _oldNames.Append(BankName).ToArray());
        }
        catch
        {
            _waveBanksField.SetValue(sounds, _oldBanks);
            _namesField.SetValue(sounds, _oldNames);
            _virtual.Dispose();
            throw;
        }
    }

    internal int GetCategoryIndex(string name)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _ = _engine.GetCategory(name);
        return _categories.TryGetValue(name, out int index) ? index :
            throw new InvalidDataException("Category index unavailable.");
    }

    // Deliberately only own newly registered names in this milestone. Replacing
    // stock cues requires preserving their native dependencies and active state.
    // Old slots remain immutable until the owning session is disposed.
    internal void Register(string name, SoundEffect[] variants, int categoryIndex, bool loop, bool useReverb)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 ||
            variants is null || variants.Length is < 1 or > 16 ||
            variants.Any(effect => effect is null || effect.IsDisposed) ||
            !_categories.ContainsValue(categoryIndex) || categoryIndex < 0 ||
            _slots.Count + variants.Length > MaxSlots)
            throw new ArgumentException("Invalid dynamic XACT definition.");
        if (!_owned.Contains(name) && (_entries.Contains(name) || _probabilities.Contains(name)))
            throw new InvalidOperationException("Replacing a stock cue is not supported.");
        if (_instances.Any(instance => !instance.IsDisposed && instance.State != SoundState.Stopped))
            throw new InvalidOperationException("Stop active dynamic cues before registering.");

        int first = _slots.Count;
        var entries = Array.CreateInstance(_soundType, variants.Length);
        var probabilities = new float[variants.Length];
        for (int i = 0; i < variants.Length; i++)
        {
            var sound = _soundCtor.Invoke([_sounds, _oldBanks.Length, first + i]);
            _categoryField.SetValue(sound, (uint)categoryIndex);
            _volumeField.SetValue(sound, 1f);
            _reverbField.SetValue(sound, useReverb);
            entries.SetValue(sound, i);
            probabilities[i] = 1f / variants.Length;
        }
        var previous = _entries[name];
        var previousProbabilities = _probabilities[name];
        try
        {
            _slots.AddRange(variants.Select(effect => new Slot(effect, loop)));
            _entries[name] = entries;
            _probabilities[name] = probabilities;
            _owned.Add(name);
        }
        catch
        {
            _slots.RemoveRange(first, _slots.Count - first);
            if (previous is null) _entries.Remove(name); else _entries[name] = previous;
            if (previousProbabilities is null) _probabilities.Remove(name); else _probabilities[name] = previousProbabilities;
            throw;
        }
    }

    private SoundEffectInstance Open(int index)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _instances.RemoveAll(instance => instance.IsDisposed);
        if (index < 0 || index >= _slots.Count || _instances.Count >= 32)
            throw new InvalidOperationException("Invalid dynamic XACT track.");
        var slot = _slots[index];
        var instance = slot.Effect.CreateInstance();
        try
        {
            Field(typeof(SoundEffectInstance), "_isXAct", typeof(bool)).SetValue(instance, true);
            instance.IsLooped = slot.Loop;
            _instances.Add(instance);
            _opened(index);
            return instance;
        }
        catch { instance.Dispose(); throw; }
    }

    internal CueDefinition DescribeStockCue(string name)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_entries[name] is not Array rawSounds || rawSounds.Length == 0)
            throw new KeyNotFoundException($"Cue '{name}' was not found.");

        var trackField = Field(_soundType, "_trackIndex", typeof(int));
        var bankField = Field(_soundType, "_waveBankIndex", typeof(int));
        var clipsField = Field(_soundType, "_soundClips", typeof(XactClip[]));
        var ownerBankField = Field(_soundType, "_soundBank", typeof(SoundBank));

        var definition = new CueDefinition { name = name };
        for (int i = 0; i < rawSounds.Length; i++)
        {
            var raw = rawSounds.GetValue(i)!;
            definition.sounds.Add(new XactSoundBankSound
            {
                soundBank = (SoundBank?)ownerBankField.GetValue(raw),
                soundClips = (XactClip[]?)clipsField.GetValue(raw),
                trackIndex = (int)trackField.GetValue(raw)!,
                waveBankIndex = (int)bankField.GetValue(raw)!
            });
        }
        return definition;
    }

    private sealed class VirtualBank(AudioEngine engine, SvlAndroidNativeDynamicCueBank owner)
        : WaveBank(engine, SvlAndroidNativeCueProbe.MetadataAlias, 0, 16)
    {
        protected override SoundEffectInstance GetSoundEffectInstance(int trackIndex, out bool streaming)
        {
            streaming = true;
            return owner.Open(trackIndex);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // The isolated caller disposes all outstanding Cue objects first.
        try
        {
            foreach (var instance in _instances)
                if (!instance.IsDisposed) { instance.Stop(); instance.Dispose(); }
            foreach (var name in _owned) { _entries.Remove(name); _probabilities.Remove(name); }
            _waveBanksField.SetValue(_sounds, _oldBanks);
            _namesField.SetValue(_sounds, _oldNames);
        }
        finally
        {
            _instances.Clear();
            _slots.Clear();
            _owned.Clear();
            _virtual.Dispose();
        }
    }
}
