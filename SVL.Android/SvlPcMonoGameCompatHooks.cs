using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using Microsoft.Xna.Framework.Audio;

namespace SVL.Android;

/// <summary>
/// PC MonoGame 使用 EventHandler&lt;EventArgs&gt; 的 Game.Exiting；
/// Android MonoGame 的事件委托类型可能不同。
/// 以当前设备实际 Game.Exiting 委托类型重新绑定回调，保留退出通知语义。
/// </summary>
public static class SvlPcMonoGameCompatHooks
{
    private static readonly ConditionalWeakTable<Game, Dictionary<EventHandler<EventArgs>, Delegate>>
        ExitingBridges = new();

    private sealed class TextInputSubscriptions
    {
        public HashSet<EventHandler<TextInputEventArgs>> Handlers { get; } = [];
    }

    private static readonly ConditionalWeakTable<GameWindow, TextInputSubscriptions>
        TextInputBridges = new();

    private sealed class SvlReverbParameterState
    {
        public Dictionary<int, float> Values { get; } = [];
    }

    private static readonly ConditionalWeakTable<AudioEngine, SvlReverbParameterState>
        ReverbSettingsByEngine = new();

    public static void RegisterExiting(Game game, EventHandler<EventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(handler);
        var exitEvent = GetExitEvent();
        var registered = Delegate.CreateDelegate(exitEvent.EventHandlerType!,
            handler.Target, handler.Method, throwOnBindFailure: true)
            ?? throw new InvalidOperationException("无法将 Game.Exiting 事件绑定到 Android MonoGame。");
        var handlers = ExitingBridges.GetOrCreateValue(game);
        lock (handlers)
        {
            if (handlers.TryGetValue(handler, out var old))
                exitEvent.RemoveEventHandler(game, old);
            exitEvent.AddEventHandler(game, registered);
            handlers[handler] = registered;
        }
    }

    public static void UnregisterExiting(Game game, EventHandler<EventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(handler);
        if (!ExitingBridges.TryGetValue(game, out var handlers)) return;
        lock (handlers)
        {
            if (!handlers.Remove(handler, out var bound)) return;
            GetExitEvent().RemoveEventHandler(game, bound);
        }
    }

    /// <summary>
    /// PC 版 GameWindow.TextInput 的 Android 替代事件入口。
    /// 当前 Android MonoGame 没有此成员，订阅必须重定向，而不是跳过游戏的输入初始化。
    /// </summary>
    public static void RegisterTextInput(GameWindow window, EventHandler<TextInputEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(handler);
        var subscriptions = TextInputBridges.GetOrCreateValue(window);
        lock (subscriptions.Handlers) subscriptions.Handlers.Add(handler);
    }

    public static void UnregisterTextInput(GameWindow window, EventHandler<TextInputEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(handler);
        if (!TextInputBridges.TryGetValue(window, out var subscriptions)) return;
        lock (subscriptions.Handlers) subscriptions.Handlers.Remove(handler);
    }

    /// <summary>
    /// 允许 Android Activity 将真实键盘字符分发给 PC 游戏的 TextInput 订阅者。
    /// 合成字符不包括完整软键盘输入法组合文本，后续仍需 IME 协议适配。
    /// </summary>
    public static void DispatchTextInput(GameWindow? window, char character, Keys key = Keys.None)
    {
        if (window is null || char.IsControl(character) ||
            !TextInputBridges.TryGetValue(window, out var subscriptions))
            return;
        EventHandler<TextInputEventArgs>[] handlers;
        lock (subscriptions.Handlers) handlers = subscriptions.Handlers.ToArray();
        if (handlers.Length == 0) return;

        var args = (TextInputEventArgs?)Activator.CreateInstance(
            typeof(TextInputEventArgs),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [character, key],
            culture: null)
            ?? throw new MissingMethodException("Android MonoGame TextInputEventArgs 无法用 char/Keys 构造。");
        foreach (var handler in handlers) handler(window, args);
    }

    /// <summary>
    /// PC 3.8.0 的 AudioEngine.GetReverbSettings 不存在于当前 Android MonoGame。
    /// 游戏启动读取的是混响配置快照。先提供标准零配置值以避免读取接口缺失，
    /// 并显式保留“没有实现 DSP 混响”的限制。
    /// </summary>
    public static object ReadReverbSettings(AudioEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        // Android MonoGame 内部 ReverbSettings 与 PC 公开可索引版本并非同一 ABI，
        // 不能返回该内部类型强转，改为保持游戏所需参数的 SVL 私有状态。
        return ReverbSettingsByEngine.GetValue(engine, static _ => new SvlReverbParameterState());
    }

    /// <summary>
    /// 替代 PC ReverbSettings.set_Item(int,float)，保证不引用 Android 内部类型。
    /// 记录游戏对混响的请求；此阶段未将参数应用到 Android DSP。
    /// </summary>
    public static void WriteReverbSetting(object settings, int index, float value)
    {
        if (settings is not SvlReverbParameterState state)
            throw new ArgumentException("混响对象并非 SVL 配置桥所创建。", nameof(settings));
        if (index < 0 || index > 255 || !float.IsFinite(value))
            throw new ArgumentOutOfRangeException(nameof(index), "无效混响参数。");
        lock (state.Values) state.Values[index] = value;
    }

    private static EventInfo GetExitEvent() =>
        typeof(Game).GetEvent("Exiting", BindingFlags.Public | BindingFlags.Instance)
        ?? throw new MissingMemberException(
            "Android MonoGame 不支持 Game.Exiting；需要实现 Android Activity 生命周期通知。");
}
