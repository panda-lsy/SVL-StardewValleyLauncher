using System.Collections;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>
/// 在每帧游戏更新结束时运行：
/// 1) 处理顶部物品栏的「首次点击使用态 / 再次点击描述态」切换；
/// 2) 推进 SvlPcAndroidMouseBridge 的帧状态，保证同一帧内游戏和 Mod 读到一致的 MouseState。
/// </summary>
internal sealed class PcToolbarTouchController : GameComponent
{
    private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic |
                                         BindingFlags.Instance | BindingFlags.Static;
    private const byte PlayingGameMode = 3;

    private readonly PcToolbarTouchPolicy _policy = new();
    private readonly bool _toolbarReady;
    private readonly Func<object?, object?>? _getGameMode;
    private readonly Func<object?, object?>? _getActiveClickableMenu;
    private readonly Func<object?, object?>? _getDisplayHud;
    private readonly Func<object?, object?>? _getOnScreenMenus;
    private readonly Func<object?, object?>? _getPlayer;
    private readonly Func<object?, object?>? _getCurrentToolIndex;
    private readonly Func<object?, object?>? _getOptions;
    private readonly Func<object?, object?>? _getUiScale;
    private readonly Type? _toolbarType;
    private readonly Func<object?, object?>? _getButtons;
    private readonly Action<object?, object?>? _setHoverItem;
    private readonly Action<object?, object?>? _setHoverTitle;
    private readonly Func<object?, object?>? _getBounds;
    private bool _toolbarDisabled;

    private PcToolbarTouchController(Game game) : base(game)
    {
        UpdateOrder = int.MaxValue;
        try
        {
            var assembly = game.GetType().Assembly;
            var game1 = assembly.GetType("StardewValley.Game1");
            if (game1 is null)
            {
                assembly = game.GetType().BaseType!.Assembly; // SMAPI SGameRunner
                game1 = assembly.GetType("StardewValley.Game1");
            }

            if (game1 is null)
            {
                global::Android.Util.Log.Warn("SVL.PcInput", "未找到 StardewValley.Game1，仅启用鼠标帧同步。");
                return;
            }

            _toolbarType = assembly.GetType("StardewValley.Menus.Toolbar");
            var clickableComponent = assembly.GetType("StardewValley.Menus.ClickableComponent");
            var farmer = assembly.GetType("StardewValley.Farmer");
            var missing = new List<string>();
            if (_toolbarType is null) missing.Add("Toolbar");
            if (clickableComponent is null) missing.Add("ClickableComponent");
            if (farmer is null) missing.Add("Farmer");
            if (missing.Count > 0)
            {
                global::Android.Util.Log.Warn("SVL.PcInput",
                    $"未找到物品栏类型 ({string.Join(", ", missing)})，仅启用鼠标帧同步。");
                return;
            }

            _getGameMode = ResolveGetter(game1, "gameMode");
            _getActiveClickableMenu = ResolveGetter(game1, "activeClickableMenu");
            _getDisplayHud = ResolveGetter(game1, "displayHUD");
            _getOnScreenMenus = ResolveGetter(game1, "onScreenMenus");
            _getPlayer = ResolveGetter(game1, "player");
            _getCurrentToolIndex = ResolveGetter(farmer!, "CurrentToolIndex");
            _getOptions = ResolveGetter(game1, "options");
            var optionsType = assembly.GetType("StardewValley.Options");
            if (optionsType is not null)
                _getUiScale = ResolveGetter(optionsType, "uiScale");
            _getButtons = ResolveGetter(_toolbarType!, "buttons");
            _setHoverItem = ResolveSetter(_toolbarType!, "hoverItem");
            _setHoverTitle = ResolveSetter(_toolbarType!, "hoverTitle");
            _getBounds = ResolveGetter(clickableComponent!, "bounds");

            if (_getGameMode is null) missing.Add("Game1.gameMode");
            if (_getOnScreenMenus is null) missing.Add("Game1.onScreenMenus");
            if (_getPlayer is null) missing.Add("Game1.player");
            if (_getCurrentToolIndex is null) missing.Add("Farmer.CurrentToolIndex");
            if (_getButtons is null) missing.Add("Toolbar.buttons");
            if (_getBounds is null) missing.Add("ClickableComponent.bounds");

            _toolbarReady = missing.Count == 0;
            if (_toolbarReady)
                global::Android.Util.Log.Info("SVL.PcInput", "物品栏触控适配已启用");
            else
                global::Android.Util.Log.Warn("SVL.PcInput",
                    $"未找到完整的物品栏成员 ({string.Join(", ", missing)})，仅启用鼠标帧同步。");
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("SVL.PcInput", "物品栏触控适配初始化失败：" + ex.GetType().Name);
        }
    }

    private static Func<object?, object?>? ResolveGetter(Type type, string name)
    {
        if (type.GetProperty(name, Members) is { CanRead: true } prop)
            return target => prop.GetValue(target);
        if (type.GetField(name, Members) is { } field)
            return target => field.GetValue(target);
        return null;
    }

    private static Action<object?, object?>? ResolveSetter(Type type, string name)
    {
        if (type.GetProperty(name, Members) is { CanWrite: true } prop)
            return (target, value) => prop.SetValue(target, value);
        if (type.GetField(name, Members) is { } field)
            return (target, value) => field.SetValue(target, value);
        return null;
    }

    public static PcToolbarTouchController Attach(Game game)
    {
        var controller = new PcToolbarTouchController(game);
        game.Components.Add(controller);
        return controller;
    }

    public override void Update(GameTime gameTime)
    {
        try
        {
            if (_toolbarReady && !_toolbarDisabled)
                UpdateToolbarPolicy();
        }
        catch (Exception ex)
        {
            _toolbarDisabled = true;
            _policy.Reset();
            global::Android.Util.Log.Warn("SVL.PcInput", "物品栏触控适配已停用：" + ex.GetBaseException().GetType().Name);
        }
        finally
        {
            SvlPcAndroidMouseBridge.EndGameFrame();
        }
    }

    private void UpdateToolbarPolicy()
    {
        var mode = Convert.ToByte(_getGameMode!(null));
        var hudVisible = _getDisplayHud?.Invoke(null) is not false;
        var hasMenu = _getActiveClickableMenu?.Invoke(null) is not null;
        var hudActive = mode == PlayingGameMode && hudVisible && !hasMenu;
        if (!hudActive)
        {
            _policy.Reset();
            return;
        }

        var player = _getPlayer!(null);
        if (player is null)
        {
            _policy.Reset();
            return;
        }

        var toolbar = FindToolbar();
        if (toolbar is null)
        {
            _policy.Reset();
            return;
        }

        var mouse = SvlPcAndroidMouseBridge.GetState();
        var isDown = mouse.LeftButton == ButtonState.Pressed;
        var uiScale = GetUiScale();
        var uiX = (int)(mouse.X / uiScale);
        var uiY = (int)(mouse.Y / uiScale);
        var hitSlot = HitTestSlot(toolbar, uiX, uiY);
        var currentIndex = Convert.ToInt32(_getCurrentToolIndex!(player));

        var action = _policy.Process(isDown, hitSlot, currentIndex, hudActive: true);
        if (action == PcToolbarTapAction.EnterUseMode)
        {
            SvlPcAndroidMouseBridge.SetPosition(0, 0);
            _setHoverItem?.Invoke(toolbar, null);
            _setHoverTitle?.Invoke(toolbar, string.Empty);
        }
    }

    private float GetUiScale()
    {
        if (_getOptions is null || _getUiScale is null) return 1f;
        var options = _getOptions(null);
        if (options is null) return 1f;
        var raw = _getUiScale(options);
        if (raw is null) return 1f;
        var scale = Convert.ToSingle(raw);
        return float.IsFinite(scale) && scale > 0.01f ? scale : 1f;
    }

    private object? FindToolbar()
    {
        if (_getOnScreenMenus!(null) is not IList menus) return null;
        for (var i = 0; i < menus.Count; i++)
        {
            var menu = menus[i];
            if (menu is not null && _toolbarType!.IsInstanceOfType(menu))
                return menu;
        }
        return null;
    }

    private int HitTestSlot(object toolbar, int uiX, int uiY)
    {
        if (_getButtons!(toolbar) is not IList buttons) return -1;
        var count = Math.Min(buttons.Count, 12);
        for (var i = 0; i < count; i++)
        {
            var button = buttons[i];
            if (button is null) continue;
            if (_getBounds!(button) is Rectangle rect && rect.Contains(uiX, uiY))
                return i;
        }
        return -1;
    }
}
