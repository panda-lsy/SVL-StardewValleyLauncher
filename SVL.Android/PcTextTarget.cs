#nullable enable
using System.Collections;
using System.Reflection;

namespace SVL.Android;

/// <summary>Read and commit only on the game thread. Never mirror passwords or overwrite a draft.</summary>
internal sealed class PcTextTarget(Type boxType, Type? chatType)
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private readonly PropertyInfo? _selected = boxType.GetProperty("Selected", Members);
    private readonly PropertyInfo? _password = boxType.GetProperty("PasswordBox", Members);
    private readonly PropertyInfo? _text = boxType.GetProperty("Text", Members);
    private readonly MethodInfo? _add = boxType.GetMethod("RecieveTextInput", Members, [typeof(char)]);
    private readonly FieldInfo? _snippets = chatType?.GetField("finalText", Members);
    private readonly FieldInfo? _message = chatType?.GetField("finalText", Members)?.FieldType
        .GetGenericArguments().FirstOrDefault()?.GetField("message", Members);
    private readonly MethodInfo? _setChat = chatType?.GetMethod("setText", Members, [typeof(string)]);
    private readonly MethodInfo? _enter = chatType?.GetMethod("RecieveCommandInput", Members, [typeof(char)]);

    internal bool IsChat(object box) => chatType?.IsInstanceOfType(box) == true;

    internal string? Read(object? box)
    {
        if (!boxType.IsInstanceOfType(box) || _selected?.GetValue(box) is not true ||
            _password?.GetValue(box) is not false) return null;
        if (IsChat(box))
        {
            if (_setChat == null || _enter == null || _snippets?.GetValue(box) is not IList parts) return null;
            // ChatBox.activate() calls setText(""), which can leave one empty snippet.
            // An emoji has a null message. Never flatten it or an existing draft.
            return parts.Count == 0 || SingleMessage(parts) == "" ? "" : null;
        }
        return _text?.CanWrite == true && _add != null ? _text.GetValue(box) as string : null;
    }

    private string? SingleMessage(IList parts) =>
        parts.Count == 1 && parts[0] != null ? _message?.GetValue(parts[0]) as string : null;

    internal void Complete(object box, object? subscriber, string original, string? value)
    {
        if (!ReferenceEquals(box, subscriber) || Read(box) != original) return;
        try
        {
            if (value == null || value == original) return;
            if (IsChat(box))
            {
                if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl)) return;
                _setChat!.Invoke(box, [value]);
                // The game can reject an over-wide string. Never send a truncated command.
                if (_snippets!.GetValue(box) is IList parts && SingleMessage(parts) == value)
                    _enter!.Invoke(box, ['\r']);
                return;
            }

            // Keep the game's per-character filters, limits and width measurement.
            _text!.SetValue(box, "");
            try
            {
                foreach (var c in value)
                    if (!char.IsControl(c) && !char.IsSurrogate(c)) _add!.Invoke(box, [c]);
            }
            catch
            {
                _text.SetValue(box, original);
                throw;
            }
        }
        finally
        {
            _selected!.SetValue(box, false);
        }
    }
}
