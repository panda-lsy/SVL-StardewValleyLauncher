using System.Linq.Expressions;
using System.Reflection;
using global::Android.App;
using global::Android.Views;
using global::Android.Views.InputMethods;
using global::Android.Widget;
using Microsoft.Xna.Framework;

namespace SVL.Android;

/// <summary>
/// Follow the game's focused TextBox across menus and chat. Game objects stay on
/// the game thread; Android owns the composition buffer and submits a single confirmed value.
/// </summary>
internal sealed class PcCharacterInput : GameComponent
{
    private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic |
                                         BindingFlags.Instance | BindingFlags.Static;
    private readonly Activity _activity;
    private readonly PcTouchOverlay _overlay;
    private readonly PcTitleMenuInput _titleInput = new();
    private bool _keysHidden;
    private readonly Func<object?> _getSubMenu, _getDispatcher;
    private readonly Func<object, object?> _getSubscriber;
    private readonly PcTextTarget _target;
    private readonly Type _editor;
    private readonly (FieldInfo Field, string Label)[] _fields;
    private readonly FieldInfo? _soundBank;
    private bool _loggedAudio;
    private object? _currentMenu;
    private object? _editing;
    private string _original = "";
    private sealed record Result(int Ticket, string? Value);
    private Result? _result;
    private int _ticket;
    private AlertDialog? _dialog;

    private PcCharacterInput(Game game, Activity activity, PcTouchOverlay overlay) : base(game)
    {
        _activity = activity;
        _overlay = overlay;
        var assembly = game.GetType().Assembly;
        if (assembly.GetType("StardewValley.Game1") is null)
            assembly = game.GetType().BaseType!.Assembly; // SMAPI SGameRunner
        Type Menu(string name) => assembly.GetType("StardewValley.Menus." + name, true)!;
        _soundBank = assembly.GetType("StardewValley.Game1")?.GetField("soundBank", Members);
        var subMenuProp = Menu("TitleMenu").GetProperty("subMenu", Members) ?? throw new MissingMemberException("subMenu");
        _editor = Menu("CharacterCustomization");
        var dispatcherProp = assembly.GetType("StardewValley.Game1")!.GetProperty("keyboardDispatcher", Members)
            ?? throw new MissingMemberException("keyboardDispatcher");
        var subscriberProp = dispatcherProp.PropertyType.GetProperty("Subscriber", Members)
            ?? throw new MissingMemberException("Subscriber");
        _getSubMenu = CompileStaticGetter(subMenuProp);
        _getDispatcher = CompileStaticGetter(dispatcherProp);
        _getSubscriber = CompileInstanceGetter(subscriberProp);
        _target = new PcTextTarget(Menu("TextBox"), assembly.GetType("StardewValley.Menus.ChatTextBox"));
        FieldInfo Field(string name) => _editor.GetField(name, Members) ?? throw new MissingFieldException(name);
        _fields = [(Field("nameBox"), "角色名"), (Field("farmnameBox"), "农场名"), (Field("favThingBox"), "最喜欢的东西")];
    }

    public static PcCharacterInput? Attach(Game game, Activity activity, PcTouchOverlay overlay)
    {
        try
        {
            var input = new PcCharacterInput(game, activity, overlay);
            game.Components.Add(input);
            return input;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("SVL.PcInput", "当前版本不支持原生文字输入：" + ex.GetType().Name);
            return null;
        }
    }

    public override void Update(GameTime gameTime)
    {
        try
        {
            if (!_loggedAudio && _soundBank?.GetValue(null) is { } bank)
            {
                _loggedAudio = true;
                global::Android.Util.Log.Info("SVL.PcAudio", "PC 音频后端：" + bank.GetType().Name);
            }
            var menu = _getSubMenu();
            var isEditor = _editor.IsInstanceOfType(menu);
            var hideKeys = isEditor || _titleInput.HideKeys(menu);
            if (!isEditor) menu = null;
            if (!ReferenceEquals(menu, _currentMenu) || hideKeys != _keysHidden)
            {
                _currentMenu = menu;
                _keysHidden = hideKeys;
                _editing = null;
                _original = "";
                Interlocked.Increment(ref _ticket);
                _activity.RunOnUiThread(() =>
                {
                    _dialog?.Dismiss();
                    _overlay.HideKeys(hideKeys);
                });
            }
            var result = Interlocked.Exchange(ref _result, null);
            var dispatcher = _getDispatcher();
            var box = dispatcher == null ? null : _getSubscriber(dispatcher);
            if (_editing is { } originalBox)
            {
                if (!ReferenceEquals(originalBox, box) || _target.Read(box) != _original)
                {
                    _editing = null;
                    _original = "";
                    Interlocked.Increment(ref _ticket);
                    _activity.RunOnUiThread(() => _dialog?.Dismiss());
                    return;
                }
                if (result is null || result.Ticket != _ticket) return;
                _editing = null;
                _target.Complete(originalBox, box, _original, result.Value);
                _original = "";
                return;
            }
            if (box is null || _target.Read(box) is not { } text) return;
            var chat = _target.IsChat(box);
            var label = chat ? "聊天（仅点发送才会提交）" : "输入文字";
            if (menu != null)
                foreach (var field in _fields)
                    if (ReferenceEquals(field.Field.GetValue(menu), box)) label = field.Label;
            _editing = box;
            _original = text;
            var ticket = Interlocked.Increment(ref _ticket);
            _activity.RunOnUiThread(() => ShowEditor(ticket, label, text, chat));
        }
        catch (Exception ex)
        {
            Enabled = false;
            global::Android.Util.Log.Warn("SVL.PcInput", "原生输入适配已停用：" + ex.GetBaseException().GetType().Name);
            _activity.RunOnUiThread(() => { CloseEditor(); _overlay.HideKeys(false); });
        }
    }

    private void ShowEditor(int ticket, string label, string text, bool chat)
    {
        if (ticket != Volatile.Read(ref _ticket) || _activity.IsDestroyed || _activity.IsFinishing) return;
        try
        {
            var input = new EditText(_activity) { Text = text, ImeOptions = ImeAction.Done | (ImeAction)ImeFlags.NoExtractUi };
            input.SetSingleLine(true);
            // A landscape IME can leave less than 170dp. The stock title and field
            // padding together clip the baseline under AdjustResize on vivo.
            int Dp(int n) => (int)Math.Round(n * (_activity.Resources?.DisplayMetrics?.Density ?? 1));
            input.TextSize = 16;
            input.Gravity = GravityFlags.CenterVertical | GravityFlags.Start;
            input.SetPadding(Dp(12), 0, Dp(12), 0);
            input.SetMinHeight(Dp(36));
            input.SetMaxEms(32);
            input.SaveEnabled = false;
            input.SetFilters([new global::Android.Text.InputFilterLengthFilter(Math.Max(chat ? 256 : 128, text.Length))]);
            input.SetSelection(text.Length);
            string? submitted = null;
            var builder = new AlertDialog.Builder(_activity, global::Android.Resource.Style.ThemeDeviceDefaultDialogAlert);
            var heading = new TextView(_activity) { Text = label, TextSize = 15 };
            heading.SetTextColor(global::Android.Graphics.Color.White);
            heading.SetPadding(Dp(12), Dp(6), Dp(12), Dp(4));
            builder.SetCustomTitle(heading);
            builder.SetView(input);
            builder.SetNegativeButton("取消", (_, _) => { });
            builder.SetPositiveButton(chat ? "发送" : "填写", (_, _) => submitted = input.Text);
            var dialog = _dialog = builder.Create() ?? throw new InvalidOperationException();
            dialog.DismissEvent += (_, _) =>
            {
                if (ReferenceEquals(_dialog, dialog)) _dialog = null;
                if (ticket == Volatile.Read(ref _ticket))
                    Interlocked.Exchange(ref _result, new Result(ticket, submitted));
            };
            input.EditorAction += (_, e) =>
            {
                if (chat || e.ActionId != ImeAction.Done) return;
                e.Handled = true;
                submitted = input.Text;
                dialog.Dismiss();
            };
            input.RequestFocus();
            dialog.Window?.SetSoftInputMode(SoftInput.StateAlwaysVisible | SoftInput.AdjustResize);
            dialog.Show();
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("SVL.PcInput", "无法打开输入框：" + ex.GetType().Name);
            Interlocked.Exchange(ref _result, new Result(ticket, null));
        }
    }

    private static Func<object?> CompileStaticGetter(PropertyInfo prop)
    {
        try
        {
            if (prop.GetMethod is { IsStatic: true } getter)
            {
                var body = Expression.Convert(Expression.Call(getter), typeof(object));
                return Expression.Lambda<Func<object?>>(body).Compile();
            }
        }
        catch { }
        return () => prop.GetValue(null);
    }

    private static Func<object, object?> CompileInstanceGetter(PropertyInfo prop)
    {
        try
        {
            if (prop.GetMethod is { IsStatic: false } getter && prop.DeclaringType is { } dt)
            {
                var param = Expression.Parameter(typeof(object), "target");
                var cast = Expression.Convert(param, dt);
                var body = Expression.Convert(Expression.Call(cast, getter), typeof(object));
                return Expression.Lambda<Func<object, object?>>(body, param).Compile();
            }
        }
        catch { }
        return target => prop.GetValue(target);
    }

    public void CloseEditor()
    {
        Interlocked.Increment(ref _ticket);
        _dialog?.Dismiss();
    }
}
