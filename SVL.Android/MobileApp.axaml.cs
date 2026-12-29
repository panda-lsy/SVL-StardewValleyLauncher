using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using SVL.Avalonia.Services;
using SVL.Avalonia.ViewModels;
using SVL.Avalonia.Views;
using Button = global::Avalonia.Controls.Button;
using ProgressBar = global::Avalonia.Controls.ProgressBar;

namespace SVL.Android;

public sealed partial class MobileApp : global::Avalonia.Application
{
    private static MainWindowViewModel? _mainVm;
    private static KeymapPageViewModel? _keymapsVm;
    private static bool _storagePromptShown;
    private static readonly Queue<string> PendingNxm = new();

    internal static void OnHostResumed()
    {
        if (!AndroidSvlStorage.HasAllFilesAccess()) return;
        try { AndroidSvlStorage.EnsureBaseDirectories(); } catch { }
        global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _keymapsVm?.ReloadFromDisk();
            if (_mainVm is { } vm)
            {
                vm.InstancesPage.RefreshFromSettingsChange();
                vm.LaunchPage.RefreshFromSettingsAndEnvironment();
                _ = vm.CheckFarmChangesAsync();
            }
        });
    }

    internal static void ReceiveNxm(string link)
    {
        // 不记录包含 Nexus 临时下载授权的原始 URL。
        if (link.Length > 8192 ||
            !new SVL.Core.Platform.Abstractions.NxmLinkParser().TryParse(link, out var info, out _) ||
            !string.Equals(info.GameDomain, "stardewvalley", StringComparison.OrdinalIgnoreCase)) return;
        global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_mainVm is { } vm) _ = DispatchNxmAsync(vm, link);
            else if (PendingNxm.Count < 8 && !PendingNxm.Contains(link)) PendingNxm.Enqueue(link);
        });
    }

    private static async Task DispatchNxmAsync(MainWindowViewModel vm, string link)
    {
        try { await vm.HandleExternalNxmLinkAsync(link); }
        catch { global::Android.Util.Log.Warn("SVL.Nexus", "NXM 回调处理失败。"); }
    }

    private static bool OpenWebUrl(string url)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                return false;
            DialogService.PlatformDialogBridge?.OpenBrowser(url);
            return DialogService.PlatformDialogBridge is not null;
        }
        catch { return false; }
    }
    public override void Initialize()
    {
        // 部分 Android 系统仅有常规字重的中文字体，强制加粗可能显示为方块。
        TextBlock.FontWeightProperty.Changed.AddClassHandler<TextBlock>((control, _) =>
        {
            if (control.FontWeight != FontWeight.Normal)
                control.SetCurrentValue(TextBlock.FontWeightProperty, FontWeight.Normal);
        });
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
            ShowMainView(singleView);
        base.OnFrameworkInitializationCompleted();
    }

    private static (Border Root, TextBlock Stage) CreateSplash(string message)
    {
        var stage = new TextBlock { Text = message, FontSize = 16, TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Center };
        Control? junimo = null;
        try
        {
            using var iconStream = global::Avalonia.Platform.AssetLoader.Open(
                new Uri("avares://SVL.Avalonia/Assets/Icons/Junimo.png"));
            junimo = new Image
            {
                Source = new global::Avalonia.Media.Imaging.Bitmap(iconStream),
                Width = 44,
                Height = 44,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Center
            };
        }
        catch
        {
        }

        var stack = new StackPanel { Spacing = 10 };
        if (junimo is not null) stack.Children.Add(junimo);
        stack.Children.Add(new TextBlock { Text = "S V L  /  LAUNCHER", FontSize = 13, HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Center });
        stack.Children.Add(new TextBlock { Text = "Stardew Valley Launcher", FontSize = 24, HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Center });
        var progress = new ProgressBar { IsIndeterminate = ThemeService.AnimationsEnabled, Maximum = 2, Value = 1, Height = 6, CornerRadius = new CornerRadius(3) };
        stack.Children.Add(progress);
        stack.Children.Add(stage);

        var card = new Border
        {
            CornerRadius = new CornerRadius(20), Padding = new Thickness(26), MaxWidth = 480,
            Margin = new Thickness(24), BorderThickness = new Thickness(1),
            BoxShadow = global::Avalonia.Media.BoxShadows.Parse("0 8 24 0 #20000000"),
            VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center,
            HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch,
            Child = stack
        };
        IBrush Brush(string key) => Current?.Resources.TryGetResource(key, null, out var value) == true && value is IBrush brush
            ? brush : Brushes.Transparent;
        card.Background = Brush("PanelBackgroundBrush");
        card.BorderBrush = Brush("PanelBorderBrush");
        foreach (var label in stack.Children.OfType<TextBlock>())
            label.Foreground = Brush("TextPrimaryBrush");
        if (stack.Children.OfType<TextBlock>().FirstOrDefault() is { } eyebrow)
            eyebrow.Foreground = Brush("AccentBrush");
        progress.Foreground = Brush("AccentBrush");
        return (new Border { Background = Brush("WindowTransparencyFallbackBrush"), Child = card }, stage);
    }

    private static async void ShowMainView(ISingleViewApplicationLifetime lifetime)
    {
        try
        {
            var context = global::Android.App.Application.Context;
            var files = context.FilesDir?.AbsolutePath ?? throw new IOException("Android 应用数据目录不存在。");
            var storage = Path.Combine(files, "settings");
            var splash = CreateSplash("正在读取本地配置");
            lifetime.MainView = splash.Root;
            var (settingsStore, initialSettings) = await Task.Run(() =>
            {
                var store = new AppUserSettingsStore(storage);
                return (store, store.Load());
            });
            ThemeService.RestoreFromSettings(initialSettings);
            ThemeService.SetAnimationsEnabled(initialSettings.EnableAnimations);
            splash.Stage.Text = "正在准备启动器及本地实例";
            // 让加载页先得到一次渲染机会；UI 对象仍在 UI 线程创建。
            await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { },
                global::Avalonia.Threading.DispatcherPriority.Background);
            DialogService.PlatformDialogBridge = new AndroidDialogBridge(
                settingsStore,
                () => global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    _mainVm?.SettingsPage.RefreshAndroidFileManagerDisplay()));
            SteamMobileInstallFolder.DeleteAndroidDocument = AndroidSteamInstallDocuments.DeleteCreatedDocument;
            SteamMobileDepotBridge.Current ??= new SvlSteamKitMobileDepotClient();
            PlatformInstalledGames.Current = new AndroidInstalledGames();
            PlatformAndroidSmapi.Current = new AndroidSmapiPreparation(settingsStore);
            var registry = new InstanceRegistryStore(storage);
            var storageRoot = AndroidSvlStorage.RootPath;
            try { AndroidSvlStorage.EnsureBaseDirectories(); } catch { }
            var keymaps = new KeymapPageViewModel(AndroidPcSession.ProfilePath(storageRoot), DialogService.PlatformDialogBridge);
            var vm = new MainWindowViewModel(settingsStore, registry, keymaps, OpenWebUrl);
            var pcGameZipImport = new AndroidPcGameZipImport(vm, settingsStore, registry,
                () => lifetime.MainView is { } view ? TopLevel.GetTopLevel(view)?.StorageProvider : null,
                AndroidSvlStorage.GamesPath);
            vm.DownloadPage.PcGameZipImportHandler = pcGameZipImport.RunAsync;
            PlatformInstanceActions.Create = () => new AndroidRuntimePanel(vm, pcGameZipImport.RunAsync);

            var shell = new MainWindowContentView { FontSize = vm.GlobalFontSize, DataContext = vm };
            shell.ConfigureForMobile();
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainWindowViewModel.GlobalFontSize)) shell.FontSize = vm.GlobalFontSize;
            };
            var notifications = new NotificationService();
            shell.NotificationContainerControl.ItemsSource = notifications.ActiveNotifications;
            NotificationService.RegisterHost(notifications);
            notifications.IsEnabled = vm.SettingsPage.ShowNotifications;
            vm.SettingsPage.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SettingsPageViewModel.ShowNotifications))
                    notifications.IsEnabled = vm.SettingsPage.ShowNotifications;
            };
            lifetime.MainView = shell;
            if (ThemeService.AnimationsEnabled)
            {
                global::Avalonia.Threading.Dispatcher.UIThread.Post(
                    () => MotionHelper.AnimatePop(shell, 0.985d, 1.0d, 220),
                    global::Avalonia.Threading.DispatcherPriority.Loaded);
            }
            _mainVm = vm;
            global::Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = vm.CheckFarmChangesAsync());
            _keymapsVm = keymaps;
            global::Android.Util.Log.Info("SVL.Android.MainShell", "启动器界面就绪");
            while (PendingNxm.TryDequeue(out var link)) _ = DispatchNxmAsync(vm, link);
            if (!_storagePromptShown && !AndroidSvlStorage.HasAllFilesAccess())
            {
                _storagePromptShown = true;
                _ = PromptAllFilesAccessAsync();
            }
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Error("SVL.Android.MainShell", "Main UI initialization failed: " + ex);
            try
            {
                var files = global::Android.App.Application.Context.FilesDir?.AbsolutePath;
                if (files is not null) File.WriteAllText(Path.Combine(files, "desktop-shell-fallback.log"), ex.ToString());
            }
            catch { /* 日志写入失败不影响重试。 */ }

            // 不能静默切回旧页面；启动失败时保留明确的重试入口。
            var retry = new Button { Content = "重试", HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Left };
            retry.Click += (_, _) => ShowMainView(lifetime);
            lifetime.MainView = new Border
            {
                Padding = new Thickness(24),
                Child = new StackPanel
                {
                    Spacing = 12,
                    Children =
                    {
                        new TextBlock { Text = "启动器界面加载失败", FontSize = 20 },
                        new TextBlock { Text = "请重试；如果仍然失败，请查看应用日志。", TextWrapping = TextWrapping.Wrap },
                        retry
                    }
                }
            };
        }
    }

    private static async Task PromptAllFilesAccessAsync()
    {
        try
        {
            if (DialogService.PlatformDialogBridge is not { } bridge) return;
            var confirmed = await bridge.ShowConfirmAsync(
                "需要所有文件访问权限",
                "SVL 默认将 Steam 电脑版游戏与键位文件保存在 /storage/emulated/0/SVL。\n\n请前往系统设置授予 SVL「所有文件访问权限」，完成后返回启动器即可使用。");
            if (confirmed && LauncherActivity.Current is { } activity)
            {
                activity.RunOnUiThread(() => AndroidSvlStorage.OpenAllFilesAccessSettings(activity));
            }
        }
        catch
        {
        }
    }
}
