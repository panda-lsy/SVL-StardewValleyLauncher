#nullable enable
using System.Reflection;

namespace SVL.Android;

/// <summary>Keep the virtual pad off GMCM's title menus, except when capturing a key.</summary>
internal sealed class PcTitleMenuInput
{
    private Type? _menuType;
    private bool _list;
    private FieldInfo? _bindingOverlay;

    // Called only on the game thread. Cache metadata, not the menu or any Mod data.
    internal bool HideKeys(object? subMenu)
    {
        var type = subMenu?.GetType();
        if (type != _menuType)
        {
            _menuType = type;
            _list = type?.FullName == "GenericModConfigMenu.Framework.ModConfigMenu";
            // GMCM 1.16.0's IsBindingKey tests this field for null. If a different
            // version changes the contract, leave its virtual keyboard available.
            _bindingOverlay = type?.FullName == "GenericModConfigMenu.Framework.SpecificModConfigMenu"
                ? type.GetField("ActiveKeybindOverlay", BindingFlags.NonPublic | BindingFlags.Instance)
                : null;
        }
        return _list || (_bindingOverlay is not null && _bindingOverlay.GetValue(subMenu) is null);
    }
}
