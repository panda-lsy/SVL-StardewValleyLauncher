using System.Reflection;
using global::Android.App;
using global::Android.Views;
using global::Android.Views.InputMethods;
using global::Android.Widget;
using Microsoft.Xna.Framework;

namespace SVL.Android;

/// <summary>
/// Only the title-screen character editor may request a native editor. Game objects stay on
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
    private readonly PropertyInfo _subMenu, _selected, _text;
    private readonly Type _editor;
    private readonly (FieldInfo Field, string Label)[] _fields;
    private readonly MethodInfo _addCharacter;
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
        _subMenu = Menu("TitleMenu").GetProperty("subMenu", Members) ?? throw new MissingMemberException("subMenu");
        _editor = Menu("CharacterCustomization");
        var box = Menu("TextBox");
        _text = box.GetProperty("Text", Members) ?? throw new MissingMemberException("Text");
        _selected = box.GetProperty("Selected", Members) ?? throw new MissingMemberException("Selected");
        _addCharacter = box.GetMethod("RecieveTextInput", Members, [typeof(char)])
            ?? throw new MissingMethodException("RecieveTextInput(char)");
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
            var menu = _subMenu.GetValue(null);
            var isEditor = _editor.IsInstanceOfType(menu);
            var hideKeys = isEditor || _titleInput.HideKeys(menu);
            if (!isEditor) menu = null;
            if (!ReferenceEquals(menu, _currentMenu) || hideKeys != _keysHidden)
            {
                _currentMenu = menu;
                _keysHidden = hideKeys;
                _editing = null;
                Interlocked.Increment(ref _ticket);
                _activity.RunOnUiThread(() =>
                {
                    _dialog?.Dismiss();
                    _overlay.HideKeys(hideKeys);
                });
            }
            var result = Interlocked.Exchange(ref _result, null);
            if (menu is null) return;
            if (_editing is { } originalBox)
            {
                if (result is null || result.Ticket != _ticket) return;
                _editing = null;
                if (!_fields.Any(f => ReferenceEquals(f.Field.GetValue(menu), originalBox)) ||
                    _selected.GetValue(originalBox) is not true) return;
                try
                {
                    if (result.Value is { } value && value != _original && Equals(_text.GetValue(originalBox), _original))
                    {
                        // Use the game's own character validation, length and pixel-width limits.
                        _text.SetValue(originalBox, "");
                        try
                        {
                            foreach (var c in value)
                                if (!char.IsControl(c) && !char.IsSurrogate(c)) _addCharacter.Invoke(originalBox, [c]);
                            global::Android.Util.Log.Info("SVL.PcInput", "已提交角色创建页文字");
                        }
                        catch
                        {
                            _text.SetValue(originalBox, _original);
                            throw;
                        }
                    }
                }
                finally
                {
                    _selected.SetValue(originalBox, false);
                    _original = "";
                }
                return;
            }
            foreach (var (field, label) in _fields)
            {
                var box = field.GetValue(menu);
                if (box is null || _selected.GetValue(box) is not true) continue;
                _editing = box;
                var text = _original = _text.GetValue(box) as string ?? "";
                var ticket = Interlocked.Increment(ref _ticket);
                _activity.RunOnUiThread(() => ShowEditor(ticket, label, text));
                break;
            }
        }
        catch (Exception ex)
        {
            Enabled = false;
            global::Android.Util.Log.Warn("SVL.PcInput", "角色输入适配已停用：" + ex.GetBaseException().GetType().Name);
            _activity.RunOnUiThread(() => _overlay.HideKeys(false));
        }
    }

    private void ShowEditor(int ticket, string label, string text)
    {
        if (ticket != Volatile.Read(ref _ticket) || _activity.IsDestroyed || _activity.IsFinishing) return;
        try
        {
            var input = new EditText(_activity) { Text = text, ImeOptions = ImeAction.Done | (ImeAction)ImeFlags.NoExtractUi };
            input.SetSingleLine(true);
            input.SetMaxEms(32);
            input.SetFilters([new global::Android.Text.InputFilterLengthFilter(Math.Max(64, text.Length))]);
            input.SetSelection(text.Length);
            string? submitted = null;
            var builder = new AlertDialog.Builder(_activity, global::Android.Resource.Style.ThemeDeviceDefaultDialogAlert);
            builder.SetTitle(label);
            builder.SetView(input);
            builder.SetNegativeButton("取消", (_, _) => { });
            builder.SetPositiveButton("填写", (_, _) => submitted = input.Text);
            var dialog = _dialog = builder.Create() ?? throw new InvalidOperationException();
            dialog.DismissEvent += (_, _) =>
            {
                if (ReferenceEquals(_dialog, dialog)) _dialog = null;
                if (ticket == Volatile.Read(ref _ticket))
                    Interlocked.Exchange(ref _result, new Result(ticket, submitted));
            };
            input.EditorAction += (_, e) =>
            {
                if (e.ActionId != ImeAction.Done) return;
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

    public void CloseEditor()
    {
        Interlocked.Increment(ref _ticket);
        _dialog?.Dismiss();
    }
}
