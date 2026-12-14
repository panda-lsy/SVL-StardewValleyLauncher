using Microsoft.Xna.Framework.Input;

namespace SVL.Android;

/// <summary>
/// 为 PC Stardew 的 Keyboard.GetState() 提供 Android 触控方向键与实体键盘的合并状态。
/// 虚拟键只保留在当前进程的单实例 GameHost 中；按键不影响 Android 系统输入法。
/// </summary>
public static class SvlPcAndroidKeyboardBridge
{
    private static readonly object Sync = new();
    private static readonly HashSet<Keys> VirtualKeys = [];
    private static readonly HashSet<Keys> Unsampled = [];

    private static readonly HashSet<Keys> PulseKeys = [];

    public static void SetKeys(HashSet<Keys> pressed, HashSet<Keys> buttons)
    {
        lock (Sync)
        {
            // Only latch discrete taps. Do not replay a stale direction after the stick turns.
            foreach (var key in buttons)
                if (!PulseKeys.Contains(key)) Unsampled.Add(key);
            PulseKeys.Clear();
            PulseKeys.UnionWith(buttons);
            VirtualKeys.Clear();
            VirtualKeys.UnionWith(pressed);
        }
    }

    public static KeyboardState GetState()
    {
        var physical = Keyboard.GetState();
        lock (Sync)
        {
            if (VirtualKeys.Count == 0 && Unsampled.Count == 0) return physical;
            var combined = physical.GetPressedKeys()
                .Concat(VirtualKeys)
                .Concat(Unsampled)
                .Distinct()
                .ToArray();
            Unsampled.Clear();
            return new KeyboardState(combined);
        }
    }

    public static void Reset()
    {
        lock (Sync)
        {
            VirtualKeys.Clear();
            PulseKeys.Clear();
            Unsampled.Clear();
        }
    }
}
