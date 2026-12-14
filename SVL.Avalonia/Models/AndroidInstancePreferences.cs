namespace SVL.Avalonia.Models;

/// <summary>与电脑实例配置隔离，保留系统 Android 游戏的启动器个性化信息。</summary>
public sealed class AndroidInstancePreferences
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool IsFavorite { get; set; }
    public string IconSource { get; set; } = string.Empty;
}
