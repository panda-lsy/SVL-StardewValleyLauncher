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
    private static int _oggFallbackLogged;

    private static SoundEffect CreateSilentFallbackSoundEffect() =>
        new(new byte[4410 * 2], 44100, AudioChannels.Mono);

    private static void LogOggFallbackOnce(string detail)
    {
        if (Interlocked.Exchange(ref _oggFallbackLogged, 1) != 0) return;
        global::Android.Util.Log.Info("SVL.PcHost", detail);
        PcSmapiLogBuffer.Append("SVL.Audio", detail, 2);
    }

    /// <summary>
    /// PC MonoGame 的 OggStreamSoundEffect 在 Android MonoGame 3.8.5.1 中不存在；
    /// 先以静音占位避免 custom OST 整合包（如 Blissful_OST）启动崩溃。
    /// </summary>
    public static SoundEffect CreateOggStreamSoundEffect(string filePath)
    {
        LogOggFallbackOnce("自定义 OGG 流式音频暂以静音占位加载（Android MonoGame 不含 OggStreamSoundEffect）。");
        return CreateSilentFallbackSoundEffect();
    }

    /// <summary>
    /// 桌面 SoundEffect.FromStream(Stream, bool) 桥接到 Android 1 参数重载；
    /// OGG 流或解码失败时回退静音占位，防止启动崩溃。
    /// </summary>
    public static SoundEffect FromStream(Stream stream, bool isOgg)
    {
        if (!isOgg)
        {
            try
            {
                return SoundEffect.FromStream(stream);
            }
            catch (Exception ex)
            {
                LogOggFallbackOnce($"自定义音频流加载失败，已回退静音占位：{ex.Message}");
                return CreateSilentFallbackSoundEffect();
            }
        }

        LogOggFallbackOnce("自定义 OGG 音频流暂以静音占位加载（Android MonoGame 不含 OGG 解码器）。");
        return CreateSilentFallbackSoundEffect();
    }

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
