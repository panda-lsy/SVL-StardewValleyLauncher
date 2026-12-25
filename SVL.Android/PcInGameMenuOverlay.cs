using global::Android.App;
using global::Android.Graphics;
using global::Android.Graphics.Drawables;
using global::Android.Views;
using global::Android.Widget;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>
/// FCL 风格游戏内悬浮菜单抽屉 + 顶部居中游戏内实时调键位工具条。
/// </summary>
internal sealed class PcInGameMenuOverlay : FrameLayout
{
    private readonly Activity _activity;
    private readonly Microsoft.Xna.Framework.Game _game;
    private readonly PcTouchOverlay _controls;
    private readonly PcSmapiLogOverlay _logOverlay;
    private readonly PcFpsTracker _fpsTracker;
    private readonly PcFpsHudOverlay _fpsHud;
    private readonly string _displayOptionsPath;
    private readonly Func<int, (int Width, int Height)> _previewRenderScale;
    private readonly Action<int, bool> _applyFramePacing;
    private readonly bool _smapi;
    private readonly Action? _onOverlayClosed;

    private readonly View _scrim;
    private readonly LinearLayout _drawer;
    private readonly TextView _subtitle;
    private readonly TextView _perfFpsText;
    private readonly TextView _perfDetailText;
    private readonly TextView _toggleFpsBtn;
    private readonly TextView _fpsPosBtn;
    private readonly TextView _fpsDetailBtn;
    private readonly TextView _renderScaleBtn;
    private readonly TextView _maxFpsBtn;
    private readonly TextView _vsyncBtn;
    private readonly TextView _shaderBudgetBtn;
    private readonly TextView _toggleKeysBtn;
    private readonly TextView _toggleLogBtn;
    private readonly PcUiTick _perfTick;

    private readonly LinearLayout _editBar;
    private readonly TextView _editKeyBtn;
    private readonly TextView _editRemoveBtn;
    private readonly PcInGameKeyPickerView _keyPicker;
    private PcDisplayOptions _displayOptions;
    private bool _drawerOpen;
    private bool _perfTickScheduled;
    private bool _disposed;

    private int Dp(int value) => (int)(value * Resources!.DisplayMetrics!.Density);

    public PcInGameMenuOverlay(
        Activity activity,
        Microsoft.Xna.Framework.Game game,
        PcTouchOverlay controls,
        PcSmapiLogOverlay logOverlay,
        PcFpsTracker fpsTracker,
        PcFpsHudOverlay fpsHud,
        PcDisplayOptions displayOptions,
        string displayOptionsPath,
        Func<int, (int Width, int Height)> previewRenderScale,
        Action<int, bool> applyFramePacing,
        bool smapi,
        Action? onOverlayClosed = null)
        : base(activity)
    {
        _activity = activity;
        _game = game;
        _controls = controls;
        _logOverlay = logOverlay;
        _fpsTracker = fpsTracker;
        _fpsHud = fpsHud;
        _displayOptions = displayOptions;
        _displayOptionsPath = displayOptionsPath;
        _previewRenderScale = previewRenderScale;
        _applyFramePacing = applyFramePacing;
        _smapi = smapi;
        _onOverlayClosed = onOverlayClosed;
        _perfTick = new PcUiTick(RefreshPerfAndReschedule);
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

        // 实时性能卡片（Sodium Extra 风格）
        var perfCard = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        var perfBg = new GradientDrawable();
        perfBg.SetColor(Color.Argb(180, 10, 18, 24));
        perfBg.SetCornerRadius(Dp(10));
        perfBg.SetStroke(Dp(1), Color.Argb(90, 27, 157, 139));
        perfCard.Background = perfBg;
        perfCard.SetPadding(Dp(12), Dp(8), Dp(12), Dp(8));

        _perfFpsText = new TextView(activity)
        {
            Text = "-- FPS",
            TextSize = 11.5f,
            Typeface = Typeface.Create(Typeface.Monospace, TypefaceStyle.Bold)
        };
        _perfFpsText.SetTextColor(Color.Rgb(74, 222, 128));
        perfCard.AddView(_perfFpsText, new LinearLayout.LayoutParams(-1, -2));

        _perfDetailText = new TextView(activity)
        {
            TextSize = 10f,
            Typeface = Typeface.Monospace
        };
        _perfDetailText.SetTextColor(Color.Argb(205, 198, 214, 224));
        _perfDetailText.SetPadding(0, Dp(2), 0, 0);
        perfCard.AddView(_perfDetailText, new LinearLayout.LayoutParams(-1, -2));
        _drawer.AddView(perfCard, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(10) });

        var scroll = new ScrollView(activity);
        var items = new LinearLayout(activity) { Orientation = Orientation.Vertical };

        _toggleFpsBtn = MakeMenuButton("帧率浮窗：已关闭", Color.Argb(58, 255, 255, 255), () =>
        {
            SaveDisplayOptions(_displayOptions with { ShowFpsHud = !_displayOptions.ShowFpsHud });
            RefreshDrawerLabels();
        });
        items.AddView(_toggleFpsBtn, ItemLp());

        var fpsRow = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        _fpsPosBtn = MakeMenuButton("浮窗位置：左上", Color.Argb(46, 255, 255, 255), () =>
        {
            SaveDisplayOptions(_displayOptions with { FpsHudPosition = PcDisplayOptions.NextPosition(_displayOptions.FpsHudPosition) });
            RefreshDrawerLabels();
        });
        _fpsPosBtn.TextSize = 12f;
        _fpsPosBtn.SetPadding(Dp(6), Dp(9), Dp(6), Dp(9));
        fpsRow.AddView(_fpsPosBtn, new LinearLayout.LayoutParams(0, -2, 1f));

        _fpsDetailBtn = MakeMenuButton("详情显示：开", Color.Argb(46, 255, 255, 255), () =>
        {
            SaveDisplayOptions(_displayOptions with { DetailedFpsHud = !_displayOptions.DetailedFpsHud });
            RefreshDrawerLabels();
        });
        _fpsDetailBtn.TextSize = 12f;
        _fpsDetailBtn.SetPadding(Dp(6), Dp(9), Dp(6), Dp(9));
        fpsRow.AddView(_fpsDetailBtn, new LinearLayout.LayoutParams(0, -2, 1f) { LeftMargin = Dp(6) });
        items.AddView(fpsRow, ItemLp());

        _renderScaleBtn = MakeMenuButton("渲染分辨率：75% 高清", Color.Argb(64, 27, 157, 139), () =>
        {
            var basePercent = _displayOptions.RenderScalePercent == 0
                ? SvlPcGraphicsApiCompat.EffectiveScalePercent
                : _displayOptions.RenderScalePercent;
            var nextPercent = PcDisplayOptions.NextRenderScalePercent(basePercent);
            var (nw, nh) = _previewRenderScale(nextPercent);
            if (!SaveDisplayOptions(_displayOptions with { RenderScalePercent = nextPercent })) return;
            RefreshDrawerLabels();
            Toast.MakeText(_activity, $"渲染分辨率已设为 {PcDisplayOptions.DescribeScale(nextPercent)} ({nw}×{nh})，重进游戏生效", ToastLength.Short)?.Show();
        });
        items.AddView(_renderScaleBtn, ItemLp());

        _maxFpsBtn = MakeMenuButton("帧率上限：60 FPS 标准", Color.Argb(58, 255, 255, 255), () =>
        {
            var nextFps = PcDisplayOptions.NextMaxFps(_displayOptions.MaxFps);
            if (!SaveDisplayOptions(_displayOptions with { MaxFps = nextFps })) return;
            _applyFramePacing(nextFps, _displayOptions.VSyncEnabled);
            RefreshDrawerLabels();
            var desc = PcDisplayOptions.DescribeMaxFps(nextFps);
            var tip = (nextFps == 0 || nextFps > 60) && _displayOptions.VSyncEnabled
                ? $"帧率上限已设为 {desc}（开启垂直同步时受屏幕刷新率约束）"
                : $"帧率上限已设为 {desc}（游戏逻辑保持 60Hz，已立即生效）";
            Toast.MakeText(_activity, tip, ToastLength.Short)?.Show();
        });
        items.AddView(_maxFpsBtn, ItemLp());

        _shaderBudgetBtn = MakeMenuButton("光影稳帧", Color.Argb(64, 27, 157, 139), () =>
        {
            var enabled = !_displayOptions.AdaptiveShader;
            if (!SaveDisplayOptions(_displayOptions with { AdaptiveShader = enabled })) return;
            SvlPcShaderPacing.Configure(enabled);
            RefreshShaderLabel();
            Toast.MakeText(_activity, enabled
                ? "持续掉帧时依次暂停景深、场景光和水面反射，不改动 Mod 配置"
                : "已按 Mod 原有设置恢复光影", ToastLength.Long)?.Show();
        });
        items.AddView(_shaderBudgetBtn, ItemLp());

        _vsyncBtn = MakeMenuButton("垂直同步：开启", Color.Argb(58, 255, 255, 255), () =>
        {
            var nextVsync = !_displayOptions.VSyncEnabled;
            if (!SaveDisplayOptions(_displayOptions with { VSyncEnabled = nextVsync })) return;
            _applyFramePacing(_displayOptions.MaxFps, nextVsync);
            RefreshDrawerLabels();
            var tip = nextVsync
                ? "已请求开启垂直同步，实际刷新率由设备决定"
                : "已请求关闭垂直同步，部分设备仍会限制刷新率";
            Toast.MakeText(_activity, tip, ToastLength.Short)?.Show();
        });
        items.AddView(_vsyncBtn, ItemLp());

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
            _fpsHud.RefreshLayoutForKeyVisibility();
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

        // 顶部居中游戏内实时调键位工具栏（与启动器端 KeymapPageView 样式一致）
        _editBar = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        _editBar.SetGravity(GravityFlags.CenterVertical);
        var barBg = new GradientDrawable();
        barBg.SetColor(Color.Argb(212, 16, 26, 32));
        barBg.SetCornerRadius(Dp(16));
        barBg.SetStroke(Dp(1), Color.Argb(64, 255, 255, 255));
        _editBar.Background = barBg;
        _editBar.SetPadding(Dp(7), Dp(5), Dp(7), Dp(5));
        _editBar.Visibility = ViewStates.Gone;

        _keyPicker = new PcInGameKeyPickerView(activity);
        _keyPicker.KeyPicked += (keyCode, addMode) =>
        {
            string? msg;
            if (addMode)
                _controls.AddSpecificKey(keyCode, out msg);
            else
                _controls.RebindSelectedKey(keyCode, out msg);
            if (!string.IsNullOrEmpty(msg))
                Toast.MakeText(activity, msg, ToastLength.Short)?.Show();
        };

        _editKeyBtn = MakeToolChip("键位: -- ▾", Color.Argb(48, 255, 255, 255), () =>
        {
            if (!_controls.CanRebindSelectedKey)
            {
                Toast.MakeText(activity, "SVL 图标为悬浮菜单入口，不可替换，可直接拖动调整位置", ToastLength.Short)?.Show();
                return;
            }
            _keyPicker.Open(addMode: false, _controls);
        });
        _editBar.AddView(_editKeyBtn, new LinearLayout.LayoutParams(-2, -2));

        _editBar.AddView(MakeToolChip("缩小", Color.Argb(48, 255, 255, 255), () => _controls.ResizeSelected(-0.01)), ChipLp());
        _editBar.AddView(MakeToolChip("放大", Color.Argb(48, 255, 255, 255), () => _controls.ResizeSelected(0.01)), ChipLp());
        _editBar.AddView(MakeToolChip("更淡", Color.Argb(48, 255, 255, 255), () => _controls.AdjustOpacity(-0.05)), ChipLp());
        _editBar.AddView(MakeToolChip("更实", Color.Argb(48, 255, 255, 255), () => _controls.AdjustOpacity(0.05)), ChipLp());
        _editBar.AddView(MakeToolChip("＋ 按键", Color.Argb(48, 255, 255, 255), () =>
        {
            if (_controls.CurrentLayout.Keys.Length >= PcTouchLayout.MaxKeys)
            {
                Toast.MakeText(activity, "每个方案最多 24 个按键", ToastLength.Short)?.Show();
                return;
            }
            _keyPicker.Open(addMode: true, _controls);
        }), ChipLp());
        _editRemoveBtn = MakeToolChip("移除", Color.Argb(48, 255, 255, 255), () =>
        {
            if (!_controls.RemoveSelectedKey(out var msg) && msg is not null)
                Toast.MakeText(activity, msg, ToastLength.Short)?.Show();
        });
        _editBar.AddView(_editRemoveBtn, ChipLp());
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
            TopMargin = Dp(58)
        };
        AddView(_editBar, editLp);
        AddView(_keyPicker, new LayoutParams(-1, -1));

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
        view.SetPadding(Dp(7), Dp(5), Dp(7), Dp(5));
        var bg = new GradientDrawable();
        bg.SetColor(bgColor);
        bg.SetCornerRadius(Dp(8));
        view.Background = bg;
        view.Click += (_, _) => onClick();
        return view;
    }

    private void ApplyToolChipState(TextView view, bool enabled)
    {
        view.Enabled = enabled;
        view.Clickable = enabled;
        var bg = new GradientDrawable();
        bg.SetColor(enabled ? Color.Argb(48, 255, 255, 255) : Color.Argb(28, 255, 255, 255));
        bg.SetCornerRadius(Dp(8));
        view.Background = bg;
        view.SetTextColor(enabled ? Color.White : Color.Argb(122, 255, 255, 255));
    }

    private bool SaveDisplayOptions(PcDisplayOptions updated)
    {
        try { updated.Save(_displayOptionsPath); }
        catch (Exception ex)
        {
            var message = $"显示设置保存失败，已保留原设置：{ex.Message}";
            global::Android.Util.Log.Warn("SVL.PcHost", message);
            PcSmapiLogBuffer.Session?.Write("SVL", message);
            Toast.MakeText(_activity, message, ToastLength.Long)?.Show();
            return false;
        }
        _displayOptions = updated;
        _fpsHud.ApplyOptions(updated);
        return true;
    }

    private void RefreshDrawerLabels()
    {
        var mode = _smapi ? "SMAPI" : "原版";
        _subtitle.Text = $"{mode} · {_controls.CurrentLayout.Name}";
        _toggleFpsBtn.Text = _displayOptions.ShowFpsHud ? "帧率浮窗：已开启（Sodium 风格）" : "帧率浮窗：已关闭";
        _fpsPosBtn.Text = $"浮窗位置：{PcDisplayOptions.DescribePosition(_displayOptions.FpsHudPosition)}";
        _fpsDetailBtn.Text = _displayOptions.DetailedFpsHud ? "详情显示：开" : "详情显示：关";
        var pp = _game.GraphicsDevice?.PresentationParameters;
        var w = pp is { BackBufferWidth: > 0 } ? pp.BackBufferWidth : SvlPcGraphicsApiCompat.PhysicalSize.Width;
        var h = pp is { BackBufferHeight: > 0 } ? pp.BackBufferHeight : SvlPcGraphicsApiCompat.PhysicalSize.Height;
        var activePercent = SvlPcGraphicsApiCompat.EffectiveScalePercent;
        var savedPercent = _displayOptions.RenderScalePercent == 0 ? activePercent : _displayOptions.RenderScalePercent;
        _renderScaleBtn.Text = savedPercent != activePercent
            ? $"渲染分辨率：{activePercent}% → 重进 {PcDisplayOptions.DescribeScale(savedPercent)}"
            : $"渲染分辨率：{PcDisplayOptions.DescribeScale(activePercent)} ({w}×{h})";
        _maxFpsBtn.Text = $"帧率上限：{PcDisplayOptions.DescribeMaxFps(_displayOptions.MaxFps)}";
        _vsyncBtn.Text = _displayOptions.VSyncEnabled ? "垂直同步：开启" : "垂直同步：关闭";
        _toggleKeysBtn.Text = _controls.IsKeysHiddenByUser ? "显示虚拟按键" : "隐藏虚拟按键";
        _toggleLogBtn.Text = _logOverlay.IsOpen ? "隐藏 SMAPI 日志浮窗" : "显示 SMAPI 实时日志";
    }

    private void RefreshShaderLabel()
    {
        _shaderBudgetBtn.Visibility = SvlPcShaderPacing.Installed ? ViewStates.Visible : ViewStates.Gone;
        if (!SvlPcShaderPacing.Installed) return;
        var label = _displayOptions.AdaptiveShader
            ? "光影稳帧：自动 · " + SvlPcShaderPacing.Describe(SvlPcShaderPacing.Level)
            : "光影稳帧：关 · 原始设置";
        if (_shaderBudgetBtn.Text != label) _shaderBudgetBtn.Text = label;
    }

    private void RefreshPerfCard()
    {
        RefreshShaderLabel();
        var snap = _fpsTracker.GetSnapshot(System.Diagnostics.Stopwatch.GetTimestamp(), System.Diagnostics.Stopwatch.Frequency);
        _perfFpsText.Text = PcFpsTracker.FormatSodiumCompact(snap);
        var color = snap.IsStale || snap.SampleCount == 0
            ? Color.Argb(210, 200, 214, 224)
            : PcFpsTracker.ClassifyTier(snap.CurrentFps, _displayOptions.MaxFps) switch
            {
                PcFpsTier.Good => Color.Rgb(74, 222, 128),
                PcFpsTier.Fair => Color.Rgb(251, 191, 36),
                _ => Color.Rgb(248, 113, 113)
            };
        _perfFpsText.SetTextColor(color);

        var pp = _game.GraphicsDevice?.PresentationParameters;
        var w = pp is { BackBufferWidth: > 0 } ? pp.BackBufferWidth : SvlPcGraphicsApiCompat.PhysicalSize.Width;
        var h = pp is { BackBufferHeight: > 0 } ? pp.BackBufferHeight : SvlPcGraphicsApiCompat.PhysicalSize.Height;
        _perfDetailText.Text = PcFpsTracker.FormatDetailLine(
            w, h, SvlPcGraphicsApiCompat.EffectiveScalePercent, GC.GetTotalMemory(false));
    }

    private void StartPerfTick()
    {
        if (_perfTickScheduled || _disposed || !_drawerOpen) return;
        _perfTickScheduled = true;
        PostDelayed(_perfTick, 500);
    }

    private void StopPerfTick()
    {
        if (!_perfTickScheduled) return;
        _perfTickScheduled = false;
        RemoveCallbacks(_perfTick);
    }

    private void RefreshPerfAndReschedule()
    {
        _perfTickScheduled = false;
        if (_disposed || !_drawerOpen) return;
        RefreshPerfCard();
        StartPerfTick();
    }

    public void DisposeOverlay()
    {
        if (_disposed) return;
        _disposed = true;
        StopPerfTick();
        _perfTick.Dispose();
    }

    private void RefreshEditStatus()
    {
        var key = _controls.SelectedKey;
        _editKeyBtn.Text = $"键位: {key.Label} ▾";
        ApplyToolChipState(_editKeyBtn, _controls.CanRebindSelectedKey);
        ApplyToolChipState(_editRemoveBtn, _controls.CanRemoveSelectedKey);
        if (_keyPicker.Visibility == ViewStates.Visible)
            _keyPicker.RefreshHighlights(_controls);
    }

    private void ToggleDrawer()
    {
        if (_drawerOpen) CloseDrawer();
        else OpenDrawer();
    }

    public void OpenDrawer()
    {
        if (_controls.IsEditing || _disposed) return;
        _drawerOpen = true;
        RefreshDrawerLabels();
        RefreshPerfCard();
        StartPerfTick();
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
        StopPerfTick();
        _scrim.Animate()?.Alpha(0f)?.SetDuration(160)?.Start();
        _drawer.Animate()?.TranslationX(-Dp(280))?.SetDuration(180)?.Start();
        PostDelayed(() =>
        {
            if (_drawerOpen) return;
            _scrim.Visibility = ViewStates.Gone;
            _drawer.Visibility = ViewStates.Gone;
            if (_editBar.Visibility != ViewStates.Visible)
            {
                Visibility = ViewStates.Gone;
                _onOverlayClosed?.Invoke();
            }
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
        _keyPicker.Close();
        _editBar.Visibility = ViewStates.Gone;
        if (!_drawerOpen)
        {
            Visibility = ViewStates.Gone;
            _onOverlayClosed?.Invoke();
        }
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
            if (!string.IsNullOrWhiteSpace(_displayOptions.PreferredTouchProfileName))
                SaveDisplayOptions(_displayOptions with { PreferredTouchProfileName = _controls.CurrentLayout.Name });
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
