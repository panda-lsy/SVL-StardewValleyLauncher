using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework.Audio;

namespace SVL.Android;

/// <summary>
/// 用户 PC 1.6 自定义音效使用的 CueDefinition 容器，与 Android MonoGame
/// 的内部 XACT 类型分离。保存原样音效资源以及自定义修改回调。
/// 原生 SoundBank 不具备 PC 桌面扩展的动态 AddCue，需通过宿主桥实现注册。
/// </summary>
public sealed class SvlPcCueDefinition
{
    public string name = string.Empty;
    public Action? OnModified;

    public SoundEffect[] Sounds { get; private set; } = [];
    public int InstanceLimit { get; private set; }
    public bool StopPrevious { get; private set; }
    public bool IsLooped { get; private set; }

    public void SetSound(SoundEffect effect, int instanceLimit, bool stopPrevious, bool isLooped)
    {
        ArgumentNullException.ThrowIfNull(effect);
        SetSound([effect], instanceLimit, stopPrevious, isLooped);
    }

    public void SetSound(SoundEffect[] effects, int instanceLimit, bool stopPrevious, bool isLooped)
    {
        ArgumentNullException.ThrowIfNull(effects);
        if (effects.Any(x => x is null))
            throw new ArgumentException("音效列表包含空对象。", nameof(effects));
        Sounds = effects.ToArray();
        InstanceLimit = instanceLimit;
        StopPrevious = stopPrevious;
        IsLooped = isLooped;
        OnModified?.Invoke();
    }
}

/// <summary>
/// PC Stardew 对 SoundBank.AddCue/Exists/GetCueDefinition 的扩展兼容。
/// 对已有原生 Cue 使用 Android MonoGame 官方 SoundBank，用户动态 Cue 的注册
/// 会暂存在私有表中；完整动态 Cue 播放需要后续连到 ISoundBank.GetCue/PlayCue。
/// </summary>
public static class SvlPcSoundBankCompat
{
    private sealed class CueRegistry
    {
        public Dictionary<string, SvlPcCueDefinition> Entries { get; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly ConditionalWeakTable<SoundBank, CueRegistry> Registries = new();

    public static void AddCue(SoundBank soundBank, SvlPcCueDefinition definition)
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

    public static SvlPcCueDefinition GetCueDefinition(SoundBank soundBank, string name)
    {
        ArgumentNullException.ThrowIfNull(soundBank);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var cues = Registries.GetOrCreateValue(soundBank).Entries;
        lock (cues)
        {
            if (!cues.TryGetValue(name, out var definition))
            {
                definition = new SvlPcCueDefinition { name = name };
                cues[name] = definition;
            }
            return definition;
        }
    }
}
