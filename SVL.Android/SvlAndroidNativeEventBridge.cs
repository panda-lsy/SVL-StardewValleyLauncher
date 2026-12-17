using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;

namespace SVL.Android;

/// <summary>Native-game event ABI adapter. The actual game exit is raised by
/// MonoGame; text input must be dispatched on the native game thread.</summary>
public static class SvlAndroidNativeEventBridge
{
    private sealed class TextSubscriptions
    {
        public EventHandler<TextInputEventArgs>? Handlers;
    }

    private static readonly ConditionalWeakTable<GameWindow, TextSubscriptions> TextEvents = new();

    public static void RegisterExiting(Game game, EventHandler<EventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(handler);
        // Keep the host's cancellable exit event and pass its real event args.
        game.Exiting += (sender, args) => handler(sender, args);
    }

    public static void RegisterTextInput(GameWindow window, EventHandler<TextInputEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(handler);
        var subscriptions = TextEvents.GetOrCreateValue(window);
        lock (subscriptions) subscriptions.Handlers += handler;
    }

    public static void UnregisterTextInput(GameWindow window, EventHandler<TextInputEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(handler);
        if (!TextEvents.TryGetValue(window, out var subscriptions)) return;
        lock (subscriptions) subscriptions.Handlers -= handler;
    }

    internal static void DispatchTextInput(GameWindow window, char character, Keys key = Keys.None)
    {
        if (char.IsControl(character) || char.IsSurrogate(character) ||
            !TextEvents.TryGetValue(window, out var subscriptions)) return;
        EventHandler<TextInputEventArgs>? handlers;
        lock (subscriptions) handlers = subscriptions.Handlers;
        handlers?.Invoke(window, new TextInputEventArgs(character, key));
    }
}
