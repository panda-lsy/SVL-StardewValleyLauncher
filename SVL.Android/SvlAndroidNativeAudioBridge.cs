using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework.Audio;

namespace SVL.Android;

/// <summary>
/// Bridges MonoGame Android SoundBank.AddCue and GetCueDefinition extensions
/// to an active SvlAndroidNativeDynamicCueBank. Unattached SoundBanks throw
/// NotSupportedException rather than silently succeeding.
/// </summary>
internal static class SvlAndroidNativeAudioBridge
{
    private sealed class Entry(SvlAndroidNativeDynamicCueBank dynamicBank)
    {
        public SvlAndroidNativeDynamicCueBank DynamicBank { get; } = dynamicBank;
        public Dictionary<string, CueDefinition> Definitions { get; } = new(StringComparer.Ordinal);
    }

    private sealed class Registration : IDisposable
    {
        private SoundBank? _bank;

        public Registration(SoundBank bank, SvlAndroidNativeDynamicCueBank dynamicBank)
        {
            _bank = bank;
            lock (Gate)
            {
                Entries.AddOrUpdate(bank, new Entry(dynamicBank));
                if (_activeCount++ == 0)
                {
                    _previousAddCue = SoundBank.SvlAddCueHandler;
                    _previousGetCue = SoundBank.SvlGetCueDefinitionHandler;
                    SoundBank.SvlAddCueHandler = AddCue;
                    SoundBank.SvlGetCueDefinitionHandler = GetCueDefinition;
                }
            }
        }

        public void Dispose()
        {
            var bank = Interlocked.Exchange(ref _bank, null);
            if (bank is null) return;
            lock (Gate)
            {
                Entries.Remove(bank);
                if (--_activeCount == 0)
                {
                    SoundBank.SvlAddCueHandler = _previousAddCue;
                    SoundBank.SvlGetCueDefinitionHandler = _previousGetCue;
                    _previousAddCue = null;
                    _previousGetCue = null;
                }
            }
        }
    }

    private static readonly object Gate = new();
    private static readonly ConditionalWeakTable<SoundBank, Entry> Entries = new();
    private static Action<SoundBank, CueDefinition>? _previousAddCue;
    private static Func<SoundBank, string, CueDefinition>? _previousGetCue;
    private static int _activeCount;

    internal static IDisposable Attach(SoundBank bank, SvlAndroidNativeDynamicCueBank dynamicBank)
    {
        ArgumentNullException.ThrowIfNull(bank);
        ArgumentNullException.ThrowIfNull(dynamicBank);
        return new Registration(bank, dynamicBank);
    }

    private static void AddCue(SoundBank bank, CueDefinition definition)
    {
        Entry? entry;
        Action<SoundBank, CueDefinition>? fallback;
        lock (Gate)
        {
            Entries.TryGetValue(bank, out entry);
            fallback = _previousAddCue;
        }
        if (entry is null)
        {
            if (fallback is not null)
            {
                fallback(bank, definition);
                return;
            }
            throw new NotSupportedException("SoundBank.AddCue requires an attached native audio bridge.");
        }

        ArgumentNullException.ThrowIfNull(definition);
        if (string.IsNullOrWhiteSpace(definition.name))
            throw new ArgumentException("CueDefinition.name cannot be empty.", nameof(definition));
        if (definition.sounds is null || definition.sounds.Count == 0)
            throw new ArgumentException("CueDefinition.sounds must contain at least one sound.", nameof(definition));

        var first = definition.sounds[0];
        if (first?.SvlSoundEffects is not { Length: > 0 } effects)
            throw new NotSupportedException("Dynamic CueDefinition requires SoundEffect variants.");

        entry.DynamicBank.Register(definition.name, effects, first.SvlCategoryId, first.SvlLoop, first.SvlUseReverb);
        lock (entry.Definitions)
        {
            entry.Definitions[definition.name] = definition;
        }
    }

    private static CueDefinition GetCueDefinition(SoundBank bank, string name)
    {
        Entry? entry;
        Func<SoundBank, string, CueDefinition>? fallback;
        lock (Gate)
        {
            Entries.TryGetValue(bank, out entry);
            fallback = _previousGetCue;
        }
        if (entry is null)
        {
            if (fallback is not null)
                return fallback(bank, name);
            throw new NotSupportedException("SoundBank.GetCueDefinition requires an attached native audio bridge.");
        }

        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Cue name cannot be empty.", nameof(name));
        lock (entry.Definitions)
        {
            if (entry.Definitions.TryGetValue(name, out var existing))
                return existing;
        }
        if (!bank.Exists(name))
            throw new KeyNotFoundException($"Cue '{name}' was not found.");
        return entry.DynamicBank.DescribeStockCue(name);
    }
}
