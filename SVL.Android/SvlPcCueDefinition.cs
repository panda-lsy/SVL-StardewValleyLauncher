using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework.Audio;

namespace SVL.Android;

/// <summary>
/// PC Stardew 对 SoundBank.AddCue/Exists/GetCueDefinition 的扩展兼容。
/// 对已有原生 Cue 使用 Android MonoGame 官方 SoundBank，用户动态 Cue 的注册
/// 会暂存在私有表中；完整动态 Cue 播放需要后续连到 ISoundBank.GetCue/PlayCue。
/// </summary>
public static class SvlPcSoundBankCompat
{
    private sealed class CueRegistry
    {
        public Dictionary<string, CueDefinition> Entries { get; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly ConditionalWeakTable<SoundBank, CueRegistry> Registries = new();

    public static void AddCue(SoundBank soundBank, CueDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(soundBank);
        ArgumentNullException.ThrowIfNull(definition);
        if (string.IsNullOrWhiteSpace(definition.name))
            throw new ArgumentException("自定义音效的 Cue 名称不得为空。", nameof(definition));
        var cues = Registries.GetOrCreateValue(soundBank).Entries;
        lock (cues) cues[definition.name] = definition;
    }

    public static bool Exists(SoundBank soundBank, string name)
    {
        ArgumentNullException.ThrowIfNull(soundBank);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var cues = Registries.GetOrCreateValue(soundBank).Entries;
        lock (cues) if (cues.ContainsKey(name)) return true;
        try
        {
            // Android MonoGame 的 SoundBank.GetCue 可以确认预存的 XACT Cue。
            using var cue = soundBank.GetCue(name);
            return cue is not null;
        }
        catch (Exception ex) when (ex is KeyNotFoundException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    public static CueDefinition GetCueDefinition(SoundBank soundBank, string name)
    {
        ArgumentNullException.ThrowIfNull(soundBank);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var cues = Registries.GetOrCreateValue(soundBank).Entries;
        lock (cues)
        {
            if (!cues.TryGetValue(name, out var definition))
            {
                definition = new CueDefinition { name = name };
                cues[name] = definition;
            }
            return definition;
        }
    }
}
