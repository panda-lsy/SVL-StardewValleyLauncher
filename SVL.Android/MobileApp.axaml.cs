using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using SVL.Avalonia.Services;
using SVL.Avalonia.ViewModels;
using SVL.Avalonia.Views;
using Button = global::Avalonia.Controls.Button;

namespace SVL.Android;

public sealed partial class MobileApp : global::Avalonia.Application
{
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

    private static void ShowMainView(ISingleViewApplicationLifetime lifetime)
    {
        try
        {
            var context = global::Android.App.Application.Context;
            var files = context.FilesDir?.AbsolutePath ?? throw new IOException("Android 应用数据目录不存在。");
            var storage = Path.Combine(files, "settings");
            DialogService.PlatformDialogBridge = new AndroidDialogBridge();
            SteamMobileInstallFolder.DeleteAndroidDocument = AndroidSteamInstallDocuments.DeleteCreatedDocument;
            SteamMobileDepotBridge.Current ??= new SvlSteamKitMobileDepotClient();
            PlatformInstalledGames.Current = new AndroidInstalledGames();
            var settingsStore = new AppUserSettingsStore(storage);
            PlatformAndroidSmapi.Current = new AndroidSmapiPreparation(settingsStore);
            var registry = new InstanceRegistryStore(storage);
            var keymaps = new KeymapPageViewModel(AndroidPcSession.ProfilePath(files), DialogService.PlatformDialogBridge,
                () => AndroidPcSession.InstalledGames(files), id => AndroidPcSession.Start(files, id));
            var vm = new MainWindowViewModel(settingsStore, registry, keymaps);
            var pcGameZipImport = new AndroidPcGameZipImport(vm, settingsStore, registry,
                () => lifetime.MainView is { } view ? TopLevel.GetTopLevel(view)?.StorageProvider : null,
                Path.Combine(files, "games"));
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
}
