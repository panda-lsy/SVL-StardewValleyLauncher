using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input.TextInput;

namespace SVL.Avalonia.Controls;

/// <summary>Inline Steam input with a named accessibility node that exposes no secret value.</summary>
public sealed class SteamSecretTextBox : TextBox
{
    public SteamSecretTextBox()
    {
        PasswordChar = '•';
        IsUndoEnabled = false;
        TextInputOptions.SetContentType(this, TextInputContentType.Password);
    }

    protected override Type StyleKeyOverride => typeof(TextBox);

    protected override AutomationPeer OnCreateAutomationPeer() => new SecretPeer(this);

    private sealed class SecretPeer(SteamSecretTextBox owner) : ControlAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Edit;
        protected override IReadOnlyList<AutomationPeer> GetOrCreateChildrenCore() => [];
    }
}
