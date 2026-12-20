using System.Collections;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using SVL.Core.Platform.Services;

namespace SVL.Android;

internal static class PcMenuScrollState
{
    public static PcScrollableMenuBounds Current;
}

/// <summary>
/// 在每帧游戏更新结束时运行：
/// 1) 发布当前可见可滚动菜单的轨道与箭头边界（PcMenuScrollState.Current）；
/// 2) 处理顶部物品栏的「首次点击使用态 / 再次点击描述态」切换；
/// 3) 推进 SvlPcAndroidMouseBridge 的帧状态，保证同一帧内游戏和 Mod 读到一致的 MouseState。
/// </summary>
internal sealed class PcToolbarTouchController : GameComponent
{
    private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic |
                                         BindingFlags.Instance | BindingFlags.Static;
    private const byte PlayingGameMode = 3;

    private readonly PcToolbarTouchPolicy _policy = new();
    private readonly PcPinchZoom _zoom;
    private Func<bool>? _canZoom;
    private Action<bool>? _updateZoom;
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
    private readonly Type? _gameMenuType;
    private readonly MethodInfo? _getCurrentPage;
    private readonly Type? _titleMenuType;
    private readonly Func<object?, object?>? _getTitleSubMenu;
    private readonly Dictionary<Type, ScrollMenuAccessors?> _scrollAccessorCache = [];
    private bool _toolbarDisabled;

    private sealed record ScrollMenuAccessors(
        Func<object?, object?>? GetRunner,
        Func<object?, object?>? GetScrollBar,
        Func<object?, object?>? GetUpArrow,
        Func<object?, object?>? GetDownArrow,
        Func<object?, object?>? GetRectFromComponent,
        Func<object?, object?>? GetRectFromScrollBar);

    private PcToolbarTouchController(Game game, PcPinchZoom zoom) : base(game)
    {
        _zoom = zoom;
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
            {
                _getUiScale = ResolveGetter(optionsType, "uiScale");
                BindZoom(game1, optionsType);
            }
            _getButtons = ResolveGetter(_toolbarType!, "buttons");
            _setHoverItem = ResolveSetter(_toolbarType!, "hoverItem");
            _setHoverTitle = ResolveSetter(_toolbarType!, "hoverTitle");
            _getBounds = ResolveGetter(clickableComponent!, "bounds");
            _gameMenuType = assembly.GetType("StardewValley.Menus.GameMenu");
            _getCurrentPage = _gameMenuType?.GetMethod("GetCurrentPage", Members, Type.EmptyTypes);
            _titleMenuType = assembly.GetType("StardewValley.Menus.TitleMenu");
            if (_titleMenuType is not null)
                _getTitleSubMenu = ResolveGetter(_titleMenuType, "subMenu");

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

    private void BindZoom(Type game, Type options)
    {
        if (ResolveGetter(game, "eventUp") is not { } scene ||
            ResolveGetter(game, "dialogueUp") is not { } dialogue ||
            ResolveGetter(game, "IsChatting") is not { } chatting ||
            ResolveGetter(game, "currentMinigame") is not { } mini ||
            ResolveGetter(options, "desiredBaseZoomLevel") is not { } read ||
            ResolveSetter(options, "desiredBaseZoomLevel") is not { } write ||
            ResolveSetter(game, "forceSnapOnNextViewportUpdate") is not { } snap) return;
        _canZoom = () => _getActiveClickableMenu != null &&
            _getGameMode?.Invoke(null) is PlayingGameMode && _getDisplayHud?.Invoke(null) is true &&
            scene(null) is false && dialogue(null) is false && chatting(null) is false && mini(null) == null;
        _updateZoom = allowed =>
        {
            if (!allowed || _getOptions?.Invoke(null) is not { } target ||
                read(target) is not float current || !float.IsFinite(current))
            {
                _zoom.Poll(false);
                return;
            }
            var ticks = _zoom.Poll(true, current);
            if (ticks == 0) return;
            var next = PcPinchZoom.Apply(current, ticks);
            if (next == current) return;
            write(target, next);
            snap(null, true);
        };
    }

    public static PcToolbarTouchController Attach(Game game, PcPinchZoom zoom)
    {
        var controller = new PcToolbarTouchController(game, zoom);
        game.Components.Add(controller);
        return controller;
    }

    public override void Update(GameTime gameTime)
    {
        try
        {
            var uiScale = GetUiScale();
            var activeMenu = _getActiveClickableMenu?.Invoke(null);
            try
            {
                _updateZoom?.Invoke(activeMenu == null && _canZoom?.Invoke() == true);
            }
            catch (Exception ex)
            {
                _canZoom = null;
                _zoom.Poll(false);
                global::Android.Util.Log.Warn("SVL.PcInput", "缩放适配已停用：" + ex.GetBaseException().GetType().Name);
            }
            UpdateScrollableMenuBounds(activeMenu, uiScale);

            if (_toolbarReady && !_toolbarDisabled)
                UpdateToolbarPolicy(activeMenu, uiScale);
        }
        catch (Exception ex)
        {
            _toolbarDisabled = true;
            _policy.Reset();
            PcMenuScrollState.Current = PcScrollableMenuBounds.Inactive;
            global::Android.Util.Log.Warn("SVL.PcInput", "物品栏触控适配已停用：" + ex.GetBaseException().GetType().Name);
        }
        finally
        {
            SvlPcAndroidMouseBridge.EndGameFrame();
        }
    }

    private void UpdateScrollableMenuBounds(object? activeMenu, float uiScale)
    {
        var page = UnwrapActiveMenu(activeMenu);
        if (page is null)
        {
            PcMenuScrollState.Current = PcScrollableMenuBounds.Inactive;
            return;
        }

        var type = page.GetType();
        if (!_scrollAccessorCache.TryGetValue(type, out var accessors))
        {
            accessors = BuildScrollAccessors(type);
            _scrollAccessorCache[type] = accessors;
        }

        if (accessors is null)
        {
            PcMenuScrollState.Current = PcScrollableMenuBounds.Inactive;
            return;
        }

        var runner = TryReadRect(accessors.GetRunner?.Invoke(page), null);
        var scrollBarRect = TryReadRect(accessors.GetScrollBar?.Invoke(page), accessors.GetRectFromScrollBar ?? accessors.GetRectFromComponent);
        var upRect = TryReadRect(accessors.GetUpArrow?.Invoke(page), accessors.GetRectFromComponent);
        var downRect = TryReadRect(accessors.GetDownArrow?.Invoke(page), accessors.GetRectFromComponent);

        if (runner is not { Width: > 0, Height: > 0 } track)
        {
            if (scrollBarRect is { Width: > 0, Height: > 0 } sb)
            {
                var top = upRect is { Height: > 0 } u ? u.Bottom : sb.Top;
                var bottom = downRect is { Height: > 0 } d && d.Top > top ? d.Top : sb.Bottom;
                track = new Rectangle(sb.X, top, sb.Width, Math.Max(sb.Height, bottom - top));
            }
            else if (upRect is { Width: > 0, Height: > 0 } u && downRect is { Width: > 0, Height: > 0 } d && d.Top > u.Bottom)
            {
                track = new Rectangle(u.X, u.Bottom, Math.Max(u.Width, d.Width), d.Top - u.Bottom);
            }
            else
            {
                PcMenuScrollState.Current = PcScrollableMenuBounds.Inactive;
                return;
            }
        }

        var up = upRect ?? Rectangle.Empty;
        var down = downRect ?? Rectangle.Empty;
        PcMenuScrollState.Current = new PcScrollableMenuBounds(
            Active: true,
            TrackLeft: track.X * uiScale,
            TrackTop: track.Y * uiScale,
            TrackWidth: track.Width * uiScale,
            TrackHeight: track.Height * uiScale,
            UpLeft: up.X * uiScale,
            UpTop: up.Y * uiScale,
            UpWidth: up.Width * uiScale,
            UpHeight: up.Height * uiScale,
            DownLeft: down.X * uiScale,
            DownTop: down.Y * uiScale,
            DownWidth: down.Width * uiScale,
            DownHeight: down.Height * uiScale,
            UiScale: uiScale);
    }

    private object? UnwrapActiveMenu(object? activeMenu)
    {
        if (activeMenu is null) return null;
        if (_gameMenuType is not null && _gameMenuType.IsInstanceOfType(activeMenu) && _getCurrentPage is not null)
            return _getCurrentPage.Invoke(activeMenu, null);
        if (_titleMenuType is not null && _titleMenuType.IsInstanceOfType(activeMenu) && _getTitleSubMenu is not null)
            return _getTitleSubMenu(null);
        return activeMenu;
    }

    private ScrollMenuAccessors? BuildScrollAccessors(Type type)
    {
        var runner = ResolveGetter(type, "scrollBarRunner");
        var scrollBar = ResolveGetter(type, "scrollBar") ?? ResolveGetter(type, "Scrollbar") ?? ResolveGetter(type, "ScrollBar");
        var upArrow = ResolveGetter(type, "upArrow");
        var downArrow = ResolveGetter(type, "downArrow");
        if (runner is null && scrollBar is null) return null;

        Func<object?, object?>? rectFromScrollBar = null;
        if (scrollBar is not null)
        {
            var sbMemberType = type.GetProperty("scrollBar", Members)?.PropertyType
                ?? type.GetField("scrollBar", Members)?.FieldType
                ?? type.GetProperty("Scrollbar", Members)?.PropertyType
                ?? type.GetField("Scrollbar", Members)?.FieldType
                ?? type.GetProperty("ScrollBar", Members)?.PropertyType
                ?? type.GetField("ScrollBar", Members)?.FieldType;
            if (sbMemberType is not null && sbMemberType != typeof(Rectangle))
                rectFromScrollBar = ResolveGetter(sbMemberType, "bounds") ?? ResolveGetter(sbMemberType, "Bounds");
        }

        return new ScrollMenuAccessors(runner, scrollBar, upArrow, downArrow, _getBounds, rectFromScrollBar);
    }

    private static Rectangle? TryReadRect(object? value, Func<object?, object?>? componentBounds)
    {
        if (value is null) return null;
        if (value is Rectangle rect) return rect;
        if (componentBounds is not null && componentBounds(value) is Rectangle nested) return nested;
        return null;
    }

    private void UpdateToolbarPolicy(object? activeMenu, float uiScale)
    {
        var mode = Convert.ToByte(_getGameMode!(null));
        var hudVisible = _getDisplayHud?.Invoke(null) is not false;
        var hasMenu = activeMenu is not null;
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
