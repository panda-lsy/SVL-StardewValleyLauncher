using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using SVL.Core.Platform.Services;

namespace SVL.Android;

internal static class PcMenuScrollState
{
    // The game and touch callbacks run on separate threads. Publish a whole geometry snapshot.
    private static readonly object Gate = new();
    private static PcScrollableMenuBounds _current;
    public static PcScrollableMenuBounds Current
    {
        get { lock (Gate) return _current; }
        set { lock (Gate) _current = value; }
    }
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
    private readonly Func<byte>? _getGameModeByte;
    private readonly Func<object?, object?>? _getActiveClickableMenu;
    private readonly Func<object?, object?>? _getDisplayHud;
    private readonly Func<bool>? _getDisplayHudBool;
    private readonly Func<object?, object?>? _getOnScreenMenus;
    private readonly Func<object?, object?>? _getPlayer;
    private readonly Func<object?, object?>? _getCurrentToolIndex;
    private readonly Func<object, int>? _getCurrentToolIndexInt;
    private readonly Func<object?, object?>? _getOptions;
    private readonly Func<object?, object?>? _getUiScale;
    private readonly Func<object, float>? _getUiScaleFloat;
    private readonly Func<object?, object?>? _getHardwareCursor;
    private readonly Action<object?, object?>? _setHardwareCursor;
    private object? _lastCheckedOptions;
    private readonly Type? _toolbarType;
    private readonly Func<object?, object?>? _getButtons;
    private readonly Action<object?, object?>? _setHoverItem;
    private readonly Action<object?, object?>? _setHoverTitle;
    private readonly Func<object?, object?>? _getBounds;
    private readonly Func<object, Rectangle>? _getBoundsRect;
    private readonly Type? _gameMenuType;
    private readonly Func<object, object?>? _getCurrentPage;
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
            _getGameModeByte = ResolveStaticTypedGetter<byte>(game1, "gameMode");
            _getActiveClickableMenu = ResolveGetter(game1, "activeClickableMenu");
            _getDisplayHud = ResolveGetter(game1, "displayHUD");
            _getDisplayHudBool = ResolveStaticTypedGetter<bool>(game1, "displayHUD");
            _getOnScreenMenus = ResolveGetter(game1, "onScreenMenus");
            _getPlayer = ResolveGetter(game1, "player");
            _getCurrentToolIndex = ResolveGetter(farmer!, "CurrentToolIndex");
            _getCurrentToolIndexInt = ResolveInstanceTypedGetter<int>(farmer!, "CurrentToolIndex");
            _getOptions = ResolveGetter(game1, "options");
            var optionsType = assembly.GetType("StardewValley.Options");
            if (optionsType is not null)
            {
                _getUiScale = ResolveGetter(optionsType, "uiScale");
                _getUiScaleFloat = ResolveInstanceTypedGetter<float>(optionsType, "uiScale");
                _getHardwareCursor = ResolveGetter(optionsType, "hardwareCursor");
                _setHardwareCursor = ResolveSetter(optionsType, "hardwareCursor");
                BindZoom(game1, optionsType);
            }
            _getButtons = ResolveGetter(_toolbarType!, "buttons");
            _setHoverItem = ResolveSetter(_toolbarType!, "hoverItem");
            _setHoverTitle = ResolveSetter(_toolbarType!, "hoverTitle");
            _getBounds = ResolveGetter(clickableComponent!, "bounds");
            _getBoundsRect = ResolveInstanceTypedGetter<Rectangle>(clickableComponent!, "bounds");
            _gameMenuType = assembly.GetType("StardewValley.Menus.GameMenu");
            var currentPageMethod = _gameMenuType?.GetMethod("GetCurrentPage", Members, Type.EmptyTypes);
            _getCurrentPage = currentPageMethod is null ? null : CompileInstanceMethod(currentPageMethod);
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
        {
            try
            {
                var getter = prop.GetMethod;
                if (getter is not null)
                {
                    var targetParam = Expression.Parameter(typeof(object), "target");
                    Expression access = getter.IsStatic
                        ? Expression.Call(getter)
                        : Expression.Call(Expression.Convert(targetParam, prop.DeclaringType!), getter);
                    return Expression.Lambda<Func<object?, object?>>(
                        Expression.Convert(access, typeof(object)), targetParam).Compile();
                }
            }
            catch { }
            return target => prop.GetValue(target);
        }
        if (type.GetField(name, Members) is { } field)
        {
            try
            {
                var targetParam = Expression.Parameter(typeof(object), "target");
                Expression access = field.IsStatic
                    ? Expression.Field(null, field)
                    : Expression.Field(Expression.Convert(targetParam, field.DeclaringType!), field);
                return Expression.Lambda<Func<object?, object?>>(
                    Expression.Convert(access, typeof(object)), targetParam).Compile();
            }
            catch { }
            return target => field.GetValue(target);
        }
        return null;
    }

    private static Func<T>? ResolveStaticTypedGetter<T>(Type type, string name)
    {
        try
        {
            if (type.GetProperty(name, Members) is { CanRead: true, GetMethod: { IsStatic: true } getter } &&
                getter.ReturnType == typeof(T))
            {
                return Expression.Lambda<Func<T>>(Expression.Call(getter)).Compile();
            }
            if (type.GetField(name, Members) is { IsStatic: true } field &&
                field.FieldType == typeof(T))
            {
                return Expression.Lambda<Func<T>>(Expression.Field(null, field)).Compile();
            }
        }
        catch { }
        return null;
    }

    private static Func<object, T>? ResolveInstanceTypedGetter<T>(Type type, string name)
    {
        try
        {
            if (type.GetProperty(name, Members) is { CanRead: true, GetMethod: { IsStatic: false } getter } prop &&
                getter.ReturnType == typeof(T) && prop.DeclaringType is { } pdt)
            {
                var param = Expression.Parameter(typeof(object), "target");
                return Expression.Lambda<Func<object, T>>(
                    Expression.Call(Expression.Convert(param, pdt), getter), param).Compile();
            }
            if (type.GetField(name, Members) is { IsStatic: false } field &&
                field.FieldType == typeof(T) && field.DeclaringType is { } fdt)
            {
                var param = Expression.Parameter(typeof(object), "target");
                return Expression.Lambda<Func<object, T>>(
                    Expression.Field(Expression.Convert(param, fdt), field), param).Compile();
            }
        }
        catch { }
        return null;
    }

    private static Func<object, object?> CompileInstanceMethod(MethodInfo method)
    {
        try
        {
            if (!method.IsStatic && method.DeclaringType is { } dt)
            {
                var param = Expression.Parameter(typeof(object), "target");
                return Expression.Lambda<Func<object, object?>>(
                    Expression.Convert(Expression.Call(Expression.Convert(param, dt), method), typeof(object)),
                    param).Compile();
            }
        }
        catch { }
        return target => method.Invoke(target, null);
    }

    private static Action<object?, object?>? ResolveSetter(Type type, string name)
    {
        if (type.GetProperty(name, Members) is { CanWrite: true } prop)
        {
            try
            {
                var setter = prop.SetMethod;
                if (setter is not null)
                {
                    var targetParam = Expression.Parameter(typeof(object), "target");
                    var valueParam = Expression.Parameter(typeof(object), "value");
                    var convertedVal = Expression.Convert(valueParam, prop.PropertyType);
                    Expression call = setter.IsStatic
                        ? Expression.Call(setter, convertedVal)
                        : Expression.Call(Expression.Convert(targetParam, prop.DeclaringType!), setter, convertedVal);
                    return Expression.Lambda<Action<object?, object?>>(call, targetParam, valueParam).Compile();
                }
            }
            catch { }
            return (target, value) => prop.SetValue(target, value);
        }
        if (type.GetField(name, Members) is { } field)
        {
            try
            {
                if (!field.IsInitOnly)
                {
                    var targetParam = Expression.Parameter(typeof(object), "target");
                    var valueParam = Expression.Parameter(typeof(object), "value");
                    Expression member = field.IsStatic
                        ? Expression.Field(null, field)
                        : Expression.Field(Expression.Convert(targetParam, field.DeclaringType!), field);
                    var assign = Expression.Assign(member, Expression.Convert(valueParam, field.FieldType));
                    return Expression.Lambda<Action<object?, object?>>(assign, targetParam, valueParam).Compile();
                }
            }
            catch { }
            return (target, value) => field.SetValue(target, value);
        }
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

        var sceneBool = ResolveStaticTypedGetter<bool>(game, "eventUp");
        var dialogueBool = ResolveStaticTypedGetter<bool>(game, "dialogueUp");
        var chattingBool = ResolveStaticTypedGetter<bool>(game, "IsChatting");
        var readFloat = ResolveInstanceTypedGetter<float>(options, "desiredBaseZoomLevel");

        _canZoom = () => _getActiveClickableMenu != null &&
            (_getGameModeByte is not null ? _getGameModeByte() == PlayingGameMode : _getGameMode?.Invoke(null) is PlayingGameMode) &&
            (_getDisplayHudBool is not null ? _getDisplayHudBool() : _getDisplayHud?.Invoke(null) is true) &&
            (sceneBool is not null ? !sceneBool() : scene(null) is false) &&
            (dialogueBool is not null ? !dialogueBool() : dialogue(null) is false) &&
            (chattingBool is not null ? !chattingBool() : chatting(null) is false) &&
            mini(null) == null;
        _updateZoom = allowed =>
        {
            if (!allowed || _getOptions?.Invoke(null) is not { } target)
            {
                _zoom.Poll(false);
                return;
            }
            float current;
            if (readFloat is not null)
            {
                current = readFloat(target);
            }
            else if (read(target) is float boxed)
            {
                current = boxed;
            }
            else
            {
                _zoom.Poll(false);
                return;
            }
            if (!float.IsFinite(current))
            {
                _zoom.Poll(false);
                return;
            }
            var minZoom = SvlPcGraphicsApiCompat.MinZoomLevel;
            var ticks = _zoom.Poll(true, current, minZoom);
            if (ticks == 0) return;
            var next = PcPinchZoom.Apply(current, ticks, minZoom);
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

            var options = _getOptions?.Invoke(null);
            if (options is not null && !ReferenceEquals(options, _lastCheckedOptions))
                EnsureSoftwareCursor(options);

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
            PcMenuScrollState.Current = PcScrollableMenuBounds.ForWheelPage(type.FullName, uiScale);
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
                PcMenuScrollState.Current = PcScrollableMenuBounds.ForWheelPage(type.FullName, uiScale);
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
            return _getCurrentPage(activeMenu);
        if (_titleMenuType is not null && _titleMenuType.IsInstanceOfType(activeMenu) && _getTitleSubMenu is not null)
            return _getTitleSubMenu(null);
        return activeMenu;
    }

    private ScrollMenuAccessors? BuildScrollAccessors(Type type)
    {
        var runner = ResolveGetter(type, "scrollBarRunner") ?? ResolveGetter(type, "scrollBarBounds");
        var scrollBar = ResolveGetter(type, "scrollBar") ?? ResolveGetter(type, "Scrollbar") ?? ResolveGetter(type, "ScrollBar");
        var upArrow = ResolveGetter(type, "upArrow");
        var downArrow = ResolveGetter(type, "downArrow");
        if (runner is null && scrollBar is null && (upArrow is null || downArrow is null)) return null;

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
        var mode = _getGameModeByte is not null ? _getGameModeByte() : Convert.ToByte(_getGameMode!(null));
        var hudVisible = _getDisplayHudBool is not null ? _getDisplayHudBool() : _getDisplayHud?.Invoke(null) is not false;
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
        var currentIndex = _getCurrentToolIndexInt is not null ? _getCurrentToolIndexInt(player) : Convert.ToInt32(_getCurrentToolIndex!(player));

        var action = _policy.Process(isDown, hitSlot, currentIndex, hudActive: true);
        if (action == PcToolbarTapAction.EnterUseMode)
        {
            SvlPcAndroidMouseBridge.SetPosition(0, 0);
            _setHoverItem?.Invoke(toolbar, null);
            _setHoverTitle?.Invoke(toolbar, string.Empty);
        }
    }

    private void EnsureSoftwareCursor(object options)
    {
        _lastCheckedOptions = options;
        if (_getHardwareCursor is null || _setHardwareCursor is null)
            return;
        try
        {
            if (_getHardwareCursor(options) is true)
            {
                _setHardwareCursor(options, false);
                var msg = "Android 宿主已关闭 hardwareCursor，确保手柄与软件指针正常渲染";
                global::Android.Util.Log.Info("SVL.PcInput", msg);
                PcSmapiLogBuffer.Session?.Write("SVL", msg);
            }
        }
        catch { }
    }

    private float GetUiScale()
    {
        if (_getOptions is null) return 1f;
        var options = _getOptions(null);
        if (options is null) return 1f;
        float scale;
        if (_getUiScaleFloat is not null)
        {
            scale = _getUiScaleFloat(options);
        }
        else if (_getUiScale?.Invoke(options) is { } raw)
        {
            scale = Convert.ToSingle(raw);
        }
        else
        {
            return 1f;
        }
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
            if (_getBoundsRect is not null)
            {
                if (_getBoundsRect(button).Contains(uiX, uiY))
                    return i;
            }
            else if (_getBounds!(button) is Rectangle rect && rect.Contains(uiX, uiY))
            {
                return i;
            }
        }
        return -1;
    }
}
