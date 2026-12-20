using global::Android.App;
using global::Android.Graphics;
using global::Android.Graphics.Drawables;
using global::Android.Views;
using global::Android.Widget;

namespace SVL.Android;

/// <summary>
/// FCL 风格游戏内悬浮菜单抽屉 + 顶部居中游戏内实时调键位工具条。
/// </summary>
internal sealed class PcInGameMenuOverlay : FrameLayout
{
    private readonly Activity _activity;
    private readonly PcTouchOverlay _controls;
    private readonly PcSmapiLogOverlay _logOverlay;
    private readonly bool _smapi;

    private readonly View _scrim;
    private readonly LinearLayout _drawer;
    private readonly TextView _subtitle;
    private readonly TextView _toggleKeysBtn;
    private readonly TextView _toggleLogBtn;

    private readonly LinearLayout _editBar;
    private readonly TextView _editStatus;
    private bool _drawerOpen;

    private int Dp(int value) => (int)(value * Resources!.DisplayMetrics!.Density);

    public PcInGameMenuOverlay(Activity activity, PcTouchOverlay controls, PcSmapiLogOverlay logOverlay, bool smapi)
        : base(activity)
    {
        _activity = activity;
        _controls = controls;
        _logOverlay = logOverlay;
        _smapi = smapi;
        Elevation = Dp(18);
        Visibility = ViewStates.Gone;

        // 半透明遮罩（点击空白收起抽屉）
        _scrim = new View(activity);
        _scrim.SetBackgroundColor(Color.Argb(128, 0, 0, 0));
        _scrim.Click += (_, _) => CloseDrawer();
        _scrim.Visibility = ViewStates.Gone;
        AddView(_scrim, new LayoutParams(-1, -1));

        // 左侧 FCL 风格抽屉
        _drawer = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        var drawerBg = new GradientDrawable();
        drawerBg.SetColor(Color.Argb(240, 16, 26, 34));
        drawerBg.SetCornerRadii([0, 0, Dp(16), Dp(16), Dp(16), Dp(16), 0, 0]);
        drawerBg.SetStroke(Dp(1), Color.Argb(90, 255, 255, 255));
        _drawer.Background = drawerBg;
        _drawer.SetPadding(Dp(16), Dp(16), Dp(16), Dp(16));
        _drawer.Clickable = true;
        _drawer.Visibility = ViewStates.Gone;

        // 头部
        var header = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetPadding(0, 0, 0, Dp(12));
        var iconView = new ImageView(activity);
        iconView.SetImageResource(Resource.Drawable.icon);
        header.AddView(iconView, new LinearLayout.LayoutParams(Dp(34), Dp(34)) { RightMargin = Dp(10) });

        var titleStack = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        var title = new TextView(activity) { Text = "SVL 悬浮菜单", TextSize = 15, Typeface = Typeface.DefaultBold };
        title.SetTextColor(Color.White);
        titleStack.AddView(title);
        _subtitle = new TextView(activity) { TextSize = 11.5f };
        _subtitle.SetTextColor(Color.Rgb(126, 212, 198));
        titleStack.AddView(_subtitle);
        header.AddView(titleStack, new LinearLayout.LayoutParams(0, -2, 1f));
        _drawer.AddView(header, new LinearLayout.LayoutParams(-1, -2));

        var scroll = new ScrollView(activity);
        var items = new LinearLayout(activity) { Orientation = Orientation.Vertical };

        items.AddView(MakeMenuButton("调整游戏键位", Color.Rgb(27, 157, 139), () =>
        {
            CloseDrawer();
            _controls.BeginEditMode();
            ShowEditBar();
        }), ItemLp());

        items.AddView(MakeMenuButton("切换键位方案", Color.Argb(58, 255, 255, 255), ShowProfilePicker), ItemLp());

        _toggleKeysBtn = MakeMenuButton("隐藏虚拟按键", Color.Argb(58, 255, 255, 255), () =>
        {
            _controls.SetUserHidden(!_controls.IsKeysHiddenByUser);
            RefreshDrawerLabels();
        });
        items.AddView(_toggleKeysBtn, ItemLp());

        _toggleLogBtn = MakeMenuButton("显示 SMAPI 实时日志", Color.Argb(58, 255, 255, 255), () =>
        {
            _logOverlay.Toggle();
            RefreshDrawerLabels();
            if (_logOverlay.IsOpen) CloseDrawer();
        });
        items.AddView(_toggleLogBtn, ItemLp());

        items.AddView(MakeMenuButton("继续游戏", Color.Argb(45, 255, 255, 255), CloseDrawer), ItemLp());

        items.AddView(MakeMenuButton("退出游戏返回启动器", Color.Argb(150, 196, 62, 62), ConfirmExit), ItemLp());

        scroll.AddView(items, new ViewGroup.LayoutParams(-1, -2));
        _drawer.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1f));

        AddView(_drawer, new LayoutParams(Dp(272), -1, GravityFlags.Start));

        // 顶部居中游戏内实时调键位工具栏
        _editBar = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        _editBar.SetGravity(GravityFlags.CenterVertical);
        var barBg = new GradientDrawable();
        barBg.SetColor(Color.Argb(228, 16, 26, 34));
        barBg.SetCornerRadius(Dp(14));
        barBg.SetStroke(Dp(1), Color.Argb(110, 255, 255, 255));
        _editBar.Background = barBg;
        _editBar.SetPadding(Dp(10), Dp(6), Dp(10), Dp(6));
        _editBar.Visibility = ViewStates.Gone;

        _editStatus = new TextView(activity) { TextSize = 11.5f };
        _editStatus.SetTextColor(Color.White);
        _editStatus.SetPadding(Dp(2), 0, Dp(8), 0);
        _editBar.AddView(_editStatus);

        _editBar.AddView(MakeToolChip("缩小", Color.Argb(64, 255, 255, 255), () => _controls.ResizeSelected(-0.01)), ChipLp());
        _editBar.AddView(MakeToolChip("放大", Color.Argb(64, 255, 255, 255), () => _controls.ResizeSelected(0.01)), ChipLp());
        _editBar.AddView(MakeToolChip("更淡", Color.Argb(64, 255, 255, 255), () => _controls.AdjustOpacity(-0.05)), ChipLp());
        _editBar.AddView(MakeToolChip("更实", Color.Argb(64, 255, 255, 255), () => _controls.AdjustOpacity(0.05)), ChipLp());
        _editBar.AddView(MakeToolChip("＋按键", Color.Argb(64, 255, 255, 255), () =>
        {
            if (!_controls.AddNextKey(out var msg) && msg is not null)
                Toast.MakeText(activity, msg, ToastLength.Short)?.Show();
        }), ChipLp());
        _editBar.AddView(MakeToolChip("移除", Color.Argb(64, 255, 255, 255), () =>
        {
            if (!_controls.RemoveSelectedKey(out var msg) && msg is not null)
                Toast.MakeText(activity, msg, ToastLength.Short)?.Show();
        }), ChipLp());
        _editBar.AddView(MakeToolChip("取消", Color.Argb(90, 140, 150, 160), () =>
        {
            _controls.EndEditMode(save: false, out _);
            HideEditBar();
        }), ChipLp());
        _editBar.AddView(MakeToolChip("保存", Color.Rgb(27, 157, 139), () =>
        {
            if (_controls.EndEditMode(save: true, out var err))
            {
                HideEditBar();
                Toast.MakeText(activity, "键位已保存到 /storage/emulated/0/SVL/pc-touch.json", ToastLength.Short)?.Show();
            }
            else
            {
                Toast.MakeText(activity, "保存失败：" + err, ToastLength.Long)?.Show();
            }
        }), ChipLp());

        var editLp = new LayoutParams(-2, -2, GravityFlags.Top | GravityFlags.CenterHorizontal)
        {
            TopMargin = Dp(62)
        };
        AddView(_editBar, editLp);

        _controls.SvlMenuRequested += ToggleDrawer;
        _controls.EditStateChanged += RefreshEditStatus;
    }

    private LinearLayout.LayoutParams ItemLp() => new(-1, -2) { BottomMargin = Dp(8) };
    private LinearLayout.LayoutParams ChipLp() => new(-2, -2) { LeftMargin = Dp(4) };

    private TextView MakeMenuButton(string text, Color bgColor, Action onClick)
    {
        var view = new TextView(_activity)
        {
            Text = text,
            TextSize = 13.5f,
            Gravity = GravityFlags.Center
        };
        view.SetTextColor(Color.White);
        view.SetPadding(Dp(12), Dp(11), Dp(12), Dp(11));
        var bg = new GradientDrawable();
        bg.SetColor(bgColor);
        bg.SetCornerRadius(Dp(10));
        view.Background = bg;
        view.Click += (_, _) => onClick();
        return view;
    }

    private TextView MakeToolChip(string text, Color bgColor, Action onClick)
    {
        var view = new TextView(_activity)
        {
            Text = text,
            TextSize = 11.5f,
            Gravity = GravityFlags.Center
        };
        view.SetTextColor(Color.White);
        view.SetPadding(Dp(9), Dp(6), Dp(9), Dp(6));
        var bg = new GradientDrawable();
        bg.SetColor(bgColor);
        bg.SetCornerRadius(Dp(8));
        view.Background = bg;
        view.Click += (_, _) => onClick();
        return view;
    }

    private void RefreshDrawerLabels()
    {
        var mode = _smapi ? "SMAPI" : "原版";
        _subtitle.Text = $"{mode} · {_controls.CurrentLayout.Name}";
        _toggleKeysBtn.Text = _controls.IsKeysHiddenByUser ? "显示虚拟按键" : "隐藏虚拟按键";
        _toggleLogBtn.Text = _logOverlay.IsOpen ? "隐藏 SMAPI 日志浮窗" : "显示 SMAPI 实时日志";
    }

    private void RefreshEditStatus()
    {
        var key = _controls.SelectedKey;
        _editStatus.Text = $"{key.Label} · {_controls.CurrentLayout.Opacity:P0}";
    }

    private void ToggleDrawer()
    {
        if (_drawerOpen) CloseDrawer();
        else OpenDrawer();
    }

    public void OpenDrawer()
    {
        if (_controls.IsEditing) return;
        _drawerOpen = true;
        RefreshDrawerLabels();
        Visibility = ViewStates.Visible;
        _scrim.Visibility = ViewStates.Visible;
        _drawer.Visibility = ViewStates.Visible;
        _drawer.TranslationX = -Dp(280);
        _scrim.Alpha = 0f;
        _scrim.Animate()?.Alpha(1f)?.SetDuration(180)?.Start();
        _drawer.Animate()?.TranslationX(0f)?.SetDuration(220)
            ?.SetInterpolator(new global::Android.Views.Animations.DecelerateInterpolator())?.Start();
        BringToFront();
        _logOverlay.BringToFront();
    }

    public void CloseDrawer()
    {
        if (!_drawerOpen) return;
        _drawerOpen = false;
        _scrim.Animate()?.Alpha(0f)?.SetDuration(160)?.Start();
        _drawer.Animate()?.TranslationX(-Dp(280))?.SetDuration(180)?.Start();
        PostDelayed(() =>
        {
            if (_drawerOpen) return;
            _scrim.Visibility = ViewStates.Gone;
            _drawer.Visibility = ViewStates.Gone;
            if (_editBar.Visibility != ViewStates.Visible) Visibility = ViewStates.Gone;
        }, 190);
    }

    private void ShowEditBar()
    {
        RefreshEditStatus();
        Visibility = ViewStates.Visible;
        _editBar.Visibility = ViewStates.Visible;
        BringToFront();
        _logOverlay.BringToFront();
    }

    private void HideEditBar()
    {
        _editBar.Visibility = ViewStates.Gone;
        if (!_drawerOpen) Visibility = ViewStates.Gone;
    }

    private void ShowProfilePicker()
    {
        var profiles = _controls.Profiles;
        var names = profiles.Profiles.Select(p => p.Name).ToArray();
        var selected = profiles.Active;
        var builder = new AlertDialog.Builder(_activity);
        builder.SetTitle("切换键位方案");
        builder.SetSingleChoiceItems(names, selected, (_, args) => selected = args.Which);
        builder.SetPositiveButton("切换", (_, _) =>
        {
            _controls.SwitchProfile(selected);
            RefreshDrawerLabels();
        });
        builder.SetNegativeButton("取消", (_, _) => { });
        builder.Show();
    }

    private void ConfirmExit()
    {
        var theme = MobileLaunchTheme.Read(_activity, _activity.Intent);
        var dialog = new Dialog(_activity);
        dialog.RequestWindowFeature((int)WindowFeatures.NoTitle);
        var shape = new GradientDrawable();
        shape.SetColor(theme.Surface);
        shape.SetCornerRadius(Dp(20));
        shape.SetStroke(Dp(1), new Color(theme.Border));
        var panel = new LinearLayout(_activity)
        {
            Orientation = global::Android.Widget.Orientation.Vertical, Background = shape
        };
        panel.SetPadding(Dp(22), Dp(20), Dp(22), Dp(18));
        var title = new TextView(_activity) { Text = "退出游戏并返回启动器？", TextSize = 19 };
        title.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        title.SetTextColor(new Color(theme.Text));
        panel.AddView(title, -1, -2);
        var note = new TextView(_activity) { Text = "退出不会自动保存。如果今天还没睡觉存档，当天的进度会丢失。", TextSize = 14 };
        note.SetTextColor(new Color(theme.Muted));
        note.SetPadding(0, Dp(10), 0, Dp(20));
        panel.AddView(note, -1, -2);
        var actions = new LinearLayout(_activity) { Orientation = global::Android.Widget.Orientation.Horizontal };
        var cancel = MakeMenuButton("继续游戏", new Color(theme.Background), () =>
        {
            dialog.Dismiss();
            CloseDrawer();
        });
        cancel.SetTextColor(new Color(theme.Text));
        var exit = MakeMenuButton("确认退出", Color.Rgb(178, 55, 46), () =>
        {
            dialog.Dismiss();
            _activity.Finish();
        });
        cancel.Focusable = exit.Focusable = true;
        actions.AddView(cancel, new LinearLayout.LayoutParams(0, Dp(48), 1));
        actions.AddView(exit, new LinearLayout.LayoutParams(0, Dp(48), 1) { LeftMargin = Dp(12) });
        panel.AddView(actions, -1, -2);
        dialog.SetContentView(panel);
        dialog.Window?.SetBackgroundDrawable(new ColorDrawable(Color.Transparent));
        dialog.Window?.SetDimAmount(0.54f);
        dialog.Show();
        dialog.Window?.SetLayout(Math.Min(Dp(420), Resources!.DisplayMetrics!.WidthPixels - Dp(40)), -2);
        cancel.RequestFocus();
    }
}
