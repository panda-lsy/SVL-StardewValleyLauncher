using Avalonia.Controls;

namespace SVL.Avalonia.Services;

/// <summary>Android 提供版本选择页的导入和检测操作。</summary>
public static class PlatformInstanceActions
{
    public static Func<Control?>? Create { get; set; }
}
