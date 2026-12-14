using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework.Audio;

namespace SVL.Android;

// The desktop game keeps a class reference and uses callvirt SetVolume.
// Android's AudioCategory is a struct; retain its actual shared mixer state
// while exposing the reference-type ABI expected by AudioCategoryWrapper.
public sealed class SvlPcAudioCategory
{
    private AudioCategory _category;

    internal SvlPcAudioCategory(AudioCategory category) => _category = category;

    public void SetVolume(float volume) => _category.SetVolume(volume);
}

/// <summary>
/// Android MonoGame 3.8.5.1 没有 PC 3.8.0 的部分 AudioEngine/Cue 访问器。
/// 保存调用者视角的属性状态，并使用原生 XACT GetCategory 校验类别名称。
/// 注意：Pitch/Volume 的属性值保持不代表 Android 的 DSP 已真正改变播放音频。
/// </summary>
public static class SvlPcAudioApiCompat
{
    private sealed class CategoryRegistry
    {
        public Dictionary<string, int> Ids { get; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class CueState
    {
        public float Pitch;
        public float Volume = 1f;
    }

    private static readonly ConditionalWeakTable<AudioEngine, CategoryRegistry> Categories = new();
    private static readonly ConditionalWeakTable<Cue, CueState> CueStates = new();

    public static SvlPcAudioCategory GetCategory(AudioEngine engine, string name) =>
        new(engine.GetCategory(name));

    public static int GetCategoryIndex(AudioEngine engine, string name)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _ = engine.GetCategory(name);
        var ids = Categories.GetOrCreateValue(engine).Ids;
        lock (ids)
        {
            if (!ids.TryGetValue(name, out var id))
            {
                id = ids.Count;
                ids.Add(name, id);
            }
            return id;
        }
    }

    public static float GetPitch(Cue cue)
    {
        ArgumentNullException.ThrowIfNull(cue);
        return CueStates.GetOrCreateValue(cue).Pitch;
    }

    public static void SetPitch(Cue cue, float pitch)
    {
        ArgumentNullException.ThrowIfNull(cue);
        if (!float.IsFinite(pitch)) throw new ArgumentOutOfRangeException(nameof(pitch));
        CueStates.GetOrCreateValue(cue).Pitch = pitch;
    }

    public static float GetVolume(Cue cue)
    {
        ArgumentNullException.ThrowIfNull(cue);
        return CueStates.GetOrCreateValue(cue).Volume;
    }

    public static void SetVolume(Cue cue, float volume)
    {
        ArgumentNullException.ThrowIfNull(cue);
        if (!float.IsFinite(volume)) throw new ArgumentOutOfRangeException(nameof(volume));
        CueStates.GetOrCreateValue(cue).Volume = volume;
    }

    public static bool IsPitchBeingControlledByRpc(Cue cue)
    {
        ArgumentNullException.ThrowIfNull(cue);
        return false;
    }
}
