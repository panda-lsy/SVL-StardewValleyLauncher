using global::Android.Content;
using global::Android.Content.Res;
using global::Android.Graphics;
using SVL.Avalonia.Services;

namespace SVL.Android;

/// <summary>只把当前已解析的主题色传给隔离游戏进程，不传配置或账户信息。</summary>
internal sealed record MobileLaunchTheme(int Background, int Surface, int Accent, int Text, int Muted, int Border, bool Animations)
{
    private const string Prefix = "svl.launch.theme.";
    private static readonly string[] Keys = ["WindowTransparencyFallbackBrush", "PanelBackgroundBrush",
        "AccentBrush", "TextPrimaryBrush", "TextSecondaryBrush", "PanelBorderBrush"];

    private static int Argb(global::Avalonia.Media.Color c) =>
        unchecked((int)(0xff000000u | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B));

    public static void Attach(Intent intent)
    {
        var app = global::Avalonia.Application.Current;
        if (app is not null)
            foreach (var key in Keys)
                if (app.Resources.TryGetResource(key, null, out var value) &&
                    value is global::Avalonia.Media.ISolidColorBrush brush)
                    intent.PutExtra(Prefix + key, Argb(brush.Color));
        intent.PutExtra(Prefix + "animations", ThemeService.AnimationsEnabled);
    }

    public static MobileLaunchTheme Current(Context context)
    {
        using var snapshot = new Intent();
        Attach(snapshot);
        return Read(context, snapshot);
    }

    public static MobileLaunchTheme Read(Context context, Intent? intent)
    {
        var dark = (context.Resources?.Configuration?.UiMode & UiMode.NightMask) == UiMode.NightYes;
        var defaults = dark
            ? new[] { "#202124", "#303134", "#A8C7FA", "#F1F3F4", "#BDC1C6", "#5F6368" }
            : new[] { "#F5EDE0", "#FAF7EE", "#D47748", "#3A2B22", "#8B7355", "#B89B7F" };
        int Get(int i) => intent?.GetIntExtra(Prefix + Keys[i], Color.ParseColor(defaults[i]).ToArgb())
            ?? Color.ParseColor(defaults[i]).ToArgb();
        return new(Get(0), Get(1), Get(2), Get(3), Get(4), Get(5),
            intent?.GetBooleanExtra(Prefix + "animations", true) ?? true);
    }
}
