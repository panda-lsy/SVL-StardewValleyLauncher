using global::Android.Content;
using global::Android.Graphics;
using global::Android.Graphics.Drawables;
using global::Android.Views;
using global::Android.Widget;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>
/// 与启动器端 KeymapPageView 一致的 FCL 风格游戏内虚拟键盘与鼠标键选择器。
/// </summary>
internal sealed class PcInGameKeyPickerView : FrameLayout
{
    private readonly record struct VkSpec(string? KeyCode, string Label, float Weight);

    private static readonly Color CardBg = Color.Argb(244, 19, 30, 37);
    private static readonly Color CardStroke = Color.Argb(72, 255, 255, 255);
    private static readonly Color ScrimBg = Color.Argb(176, 8, 14, 18);
    private static readonly Color ActiveFill = Color.Rgb(27, 157, 139);
    private static readonly Color UsedFill = Color.Argb(88, 27, 157, 139);
    private static readonly Color KeyFill = Color.Rgb(35, 50, 60);
    private static readonly Color KeyStroke = Color.Argb(68, 255, 255, 255);
    private static readonly Color KeyText = Color.Argb(238, 255, 255, 255);
    private static readonly Color SectionText = Color.Argb(170, 255, 255, 255);

    private readonly Context _context;
    private readonly TextView _titleView;
    private readonly List<(string KeyCode, TextView View)> _keyButtons = [];
    private bool _addMode;
    private PcTouchOverlay? _controls;

    public event Action<string, bool>? KeyPicked;

    private int Dp(int value) => (int)MathF.Round(value * Resources!.DisplayMetrics!.Density);
    private int DpF(float value) => (int)MathF.Round(value * Resources!.DisplayMetrics!.Density);

    public PcInGameKeyPickerView(Context context) : base(context)
    {
        _context = context;
        SetBackgroundColor(ScrimBg);
        Clickable = true;
        Elevation = Dp(26);
        Visibility = ViewStates.Gone;
        Click += (_, _) => Close();

        var card = new LinearLayout(context) { Orientation = Orientation.Vertical, Clickable = true };
        var cardBg = new GradientDrawable();
        cardBg.SetColor(CardBg);
        cardBg.SetCornerRadius(Dp(12));
        cardBg.SetStroke(Dp(1), CardStroke);
        card.Background = cardBg;
        card.SetPadding(Dp(10), Dp(8), Dp(10), Dp(8));

        // 标题栏与图例
        var header = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetPadding(0, 0, 0, Dp(6));

        _titleView = new TextView(context)
        {
            TextSize = 13f,
            Typeface = Typeface.DefaultBold
        };
        _titleView.SetTextColor(Color.White);
        _titleView.SetSingleLine(true);
        _titleView.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
        header.AddView(_titleView, new LinearLayout.LayoutParams(0, -2, 1f));

        header.AddView(MakeLegend(ActiveFill, Color.Gold, 1.2f, "当前选中"),
            new LinearLayout.LayoutParams(-2, -2) { LeftMargin = Dp(8) });
        header.AddView(MakeLegend(UsedFill, ActiveFill, 1f, "已在布局"),
            new LinearLayout.LayoutParams(-2, -2) { LeftMargin = Dp(8) });

        var closeBtn = new TextView(context)
        {
            Text = "关闭",
            TextSize = 12f,
            Gravity = GravityFlags.Center
        };
        closeBtn.SetTextColor(Color.White);
        closeBtn.SetPadding(Dp(10), Dp(4), Dp(10), Dp(4));
        var closeBg = new GradientDrawable();
        closeBg.SetColor(Color.Argb(48, 255, 255, 255));
        closeBg.SetCornerRadius(Dp(8));
        closeBtn.Background = closeBg;
        closeBtn.Click += (_, _) => Close();
        header.AddView(closeBtn, new LinearLayout.LayoutParams(-2, Dp(28)) { LeftMargin = Dp(10) });

        card.AddView(header, new LinearLayout.LayoutParams(-1, -2));

        // 主体：左侧 6 行比例 ANSI QWERTY 键盘 + 右侧鼠标与特殊键区
        var body = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        var keyboard = new LinearLayout(context) { Orientation = Orientation.Vertical };

        VkSpec[][] rows =
        [
            [
                new("Escape", "Esc", 1.15f), new(null, "", 0.30f),
                new("F1", "F1", 1f), new("F2", "F2", 1f), new("F3", "F3", 1f), new("F4", "F4", 1f), new(null, "", 0.22f),
                new("F5", "F5", 1f), new("F6", "F6", 1f), new("F7", "F7", 1f), new("F8", "F8", 1f), new(null, "", 0.22f),
                new("F9", "F9", 1f), new("F10", "F10", 1f), new("F11", "F11", 1f), new("F12", "F12", 1f), new(null, "", 0.22f),
                new("Insert", "Ins", 1f), new("Delete", "Del", 1f)
            ],
            [
                new("OemTilde", "`", 1f), new("D1", "1", 1f), new("D2", "2", 1f), new("D3", "3", 1f),
                new("D4", "4", 1f), new("D5", "5", 1f), new("D6", "6", 1f), new("D7", "7", 1f),
                new("D8", "8", 1f), new("D9", "9", 1f), new("D0", "0", 1f), new("OemMinus", "-", 1f),
                new("OemPlus", "=", 1f), new("Back", "⌫", 2.2f)
            ],
            [
                new("Tab", "Tab", 1.5f), new("Q", "Q", 1f), new("W", "W", 1f), new("E", "E", 1f),
                new("R", "R", 1f), new("T", "T", 1f), new("Y", "Y", 1f), new("U", "U", 1f),
                new("I", "I", 1f), new("O", "O", 1f), new("P", "P", 1f),
                new("OemOpenBrackets", "[", 1f), new("OemCloseBrackets", "]", 1f), new("OemPipe", "\\", 1.7f)
            ],
            [
                new("CapsLock", "Caps", 1.8f), new("A", "A", 1f), new("S", "S", 1f), new("D", "D", 1f),
                new("F", "F", 1f), new("G", "G", 1f), new("H", "H", 1f), new("J", "J", 1f),
                new("K", "K", 1f), new("L", "L", 1f), new("OemSemicolon", ";", 1f), new("OemQuotes", "'", 1f),
                new("Enter", "↵", 2.4f)
            ],
            [
                new("LeftShift", "Shift", 2.2f), new("Z", "Z", 1f), new("X", "X", 1f), new("C", "C", 1f),
                new("V", "V", 1f), new("B", "B", 1f), new("N", "N", 1f), new("M", "M", 1f),
                new("OemComma", ",", 1f), new("OemPeriod", ".", 1f), new("OemQuestion", "/", 1f),
                new(null, "", 1f), new("Up", "↑", 1f), new(null, "", 1f)
            ],
            [
                new("LeftControl", "Ctrl", 1.7f), new("LeftAlt", "Alt", 1.5f),
                new("Space", "空格", 7.5f), new(null, "", 1.5f),
                new("Left", "←", 1f), new("Down", "↓", 1f), new("Right", "→", 1f)
            ]
        ];

        for (var r = 0; r < rows.Length; r++)
        {
            keyboard.AddView(BuildRow(rows[r], 34),
                new LinearLayout.LayoutParams(-1, Dp(34)) { BottomMargin = r < rows.Length - 1 ? Dp(1) : 0 });
        }
        body.AddView(keyboard, new LinearLayout.LayoutParams(0, -2, 1f));

        var extra = new LinearLayout(context) { Orientation = Orientation.Vertical };
        extra.AddView(MakeSectionHeader("鼠标键"));
        extra.AddView(BuildRow(
        [
            new(PcTouchKey.MouseLeft, "左键", 1f),
            new(PcTouchKey.MouseMiddle, "中键", 1f),
            new(PcTouchKey.MouseRight, "右键", 1f)
        ], 38), new LinearLayout.LayoutParams(-1, Dp(38)) { BottomMargin = Dp(3) });
        extra.AddView(BuildRow(
        [
            new(PcTouchKey.MouseWheelUp, "滚轮↑", 1f),
            new(PcTouchKey.MouseWheelDown, "滚轮↓", 1f)
        ], 34), new LinearLayout.LayoutParams(-1, Dp(34)) { BottomMargin = Dp(8) });

        extra.AddView(MakeSectionHeader("特殊与导航"));
        extra.AddView(BuildRow(
        [
            new(PcTouchKey.Stick, "摇杆", 1f),
            new(PcTouchKey.SvlMenu, "SVL菜单", 1f)
        ], 34), new LinearLayout.LayoutParams(-1, Dp(34)) { BottomMargin = Dp(3) });
        extra.AddView(BuildRow(
        [
            new("Home", "Home", 1f),
            new("End", "End", 1f)
        ], 32), new LinearLayout.LayoutParams(-1, Dp(32)) { BottomMargin = Dp(3) });
        extra.AddView(BuildRow(
        [
            new("PageUp", "PgUp", 1f),
            new("PageDown", "PgDn", 1f)
        ], 32), new LinearLayout.LayoutParams(-1, Dp(32)));

        body.AddView(extra, new LinearLayout.LayoutParams(Dp(148), -2) { LeftMargin = Dp(10) });
        card.AddView(body, new LinearLayout.LayoutParams(-1, -2));

        var dm = Resources!.DisplayMetrics!;
        var cardWidth = Math.Min(Dp(756), dm.WidthPixels - Dp(20));
        AddView(card, new LayoutParams(Math.Max(Dp(320), cardWidth), -2, GravityFlags.Center));
    }

    private LinearLayout MakeLegend(Color fill, Color stroke, float strokeDp, string text)
    {
        var row = new LinearLayout(_context) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        var swatch = new View(_context);
        var bg = new GradientDrawable();
        bg.SetColor(fill);
        bg.SetCornerRadius(Dp(2));
        bg.SetStroke(Math.Max(1, DpF(strokeDp)), stroke);
        swatch.Background = bg;
        row.AddView(swatch, new LinearLayout.LayoutParams(Dp(10), Dp(10)) { RightMargin = Dp(4) });
        var label = new TextView(_context) { Text = text, TextSize = 10f };
        label.SetTextColor(Color.Argb(204, 255, 255, 255));
        row.AddView(label);
        return row;
    }

    private TextView MakeSectionHeader(string text)
    {
        var view = new TextView(_context) { Text = text, TextSize = 11f };
        view.SetTextColor(SectionText);
        view.SetPadding(Dp(2), 0, 0, Dp(2));
        return view;
    }

    private LinearLayout BuildRow(VkSpec[] specs, int heightDp)
    {
        var row = new LinearLayout(_context) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        var gap = Math.Max(1, DpF(1.5f));
        var h = Dp(heightDp - 3);
        foreach (var spec in specs)
        {
            if (spec.KeyCode is null)
            {
                row.AddView(new View(_context), new LinearLayout.LayoutParams(0, h, spec.Weight));
                continue;
            }
            var btn = new TextView(_context)
            {
                Text = spec.Label,
                TextSize = 11f,
                Gravity = GravityFlags.Center
            };
            btn.SetSingleLine(true);
            btn.SetPadding(Dp(2), 0, Dp(2), 0);
            btn.SetTextColor(KeyText);
            var code = spec.KeyCode;
            btn.Click += (_, _) =>
            {
                Close();
                KeyPicked?.Invoke(code, _addMode);
            };
            var lp = new LinearLayout.LayoutParams(0, h, spec.Weight);
            lp.SetMargins(gap, gap, gap, gap);
            row.AddView(btn, lp);
            _keyButtons.Add((code, btn));
        }
        return row;
    }

    public void Open(bool addMode, PcTouchOverlay controls)
    {
        _addMode = addMode;
        _controls = controls;
        RefreshHighlights(controls);
        Visibility = ViewStates.Visible;
        BringToFront();
    }

    public void Close()
    {
        Visibility = ViewStates.Gone;
    }

    public void RefreshHighlights(PcTouchOverlay controls)
    {
        _controls = controls;
        var selected = controls.SelectedKey;
        _titleView.Text = _addMode
            ? "添加按键（点击键位直接添加）"
            : $"更换键位 · 当前：{selected.Label}";
        var radius = Dp(5);
        var normalStroke = Math.Max(1, Dp(1));
        var activeStroke = Math.Max(2, Dp(2));
        foreach (var (keyCode, view) in _keyButtons)
        {
            var bg = new GradientDrawable();
            bg.SetCornerRadius(radius);
            if (keyCode == selected.Key)
            {
                bg.SetColor(ActiveFill);
                bg.SetStroke(activeStroke, Color.Gold);
                view.SetTextColor(Color.White);
            }
            else if (controls.IsKeyUsed(keyCode))
            {
                bg.SetColor(UsedFill);
                bg.SetStroke(normalStroke, ActiveFill);
                view.SetTextColor(Color.White);
            }
            else
            {
                bg.SetColor(KeyFill);
                bg.SetStroke(normalStroke, KeyStroke);
                view.SetTextColor(KeyText);
            }
            view.Background = bg;
        }
    }
}
