using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using SVL.Avalonia.Models;
using SVL.Avalonia.Services;
using SVL.Avalonia.ViewModels;
using global::Android.App;
using global::Android.Content;
using global::Android.Text;
using ColorStateList = global::Android.Content.Res.ColorStateList;
using Color = global::Android.Graphics.Color;
using global::Android.Graphics.Drawables;
using global::Android.Views;
using global::Android.Widget;
using global::Android.Views.InputMethods;

namespace SVL.Android;

/// <summary>
/// 为同一份桌面 DialogService 提供 Android 原生系统模态框；桌面 Avalonia 对话框保持原样。
/// 系统对话框可以在 Android SingleView 的正常 Activity 上交互，不创建不受支持的 Window。
/// </summary>
internal sealed class AndroidDialogBridge(
    AppUserSettingsStore? settingsStore = null,
    Action? onDefaultFileManagerChanged = null) : IPlatformDialogBridge
{
    public Task<bool> ShowConfirmAsync(string title, string message) =>
        ShowConfirmAsync(title, message, CancellationToken.None);

    public async Task<bool> ShowConfirmAsync(string title, string message, CancellationToken token)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration registration = default;
        ShowOnUiThread(activity =>
        {
            if (token.IsCancellationRequested) { result.TrySetCanceled(token); return; }
            var builder = CreateBuilder(activity);
            builder.SetTitle(title);
            builder.SetMessage(message);
            builder.SetPositiveButton("确认", (_, _) => result.TrySetResult(true));
            builder.SetNegativeButton("取消", (_, _) => result.TrySetResult(false));
            var dialog = builder.Create() ?? throw new InvalidOperationException("无法创建确认对话框。");
            dialog.CancelEvent += (_, _) => result.TrySetResult(false);
            dialog.DismissEvent += (_, _) => result.TrySetResult(false);
            ShowResponsive(dialog, activity);
            registration = token.Register(() => activity.RunOnUiThread(() =>
            {
                if (result.TrySetCanceled(token) && dialog.IsShowing && !activity.IsDestroyed)
                    dialog.Dismiss();
            }));
        }, result);
        try { return await result.Task; }
        finally { registration.Dispose(); }
    }

    // Landscape IMEs can leave less than 180 dp of visible height. Keep the
    // editor and its label together, and never submit a draft on dismissal.
    public async Task<string?> EditModValueAsync(string label, string value, bool integer, CancellationToken token)
    {
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ShowOnUiThread(activity =>
        {
            if (token.IsCancellationRequested) { result.TrySetCanceled(token); return; }
            var input = new EditText(activity) { TextSize = 16, SaveEnabled = false };
            input.SetSingleLine(true);
            input.SetRawInputType(integer ? InputTypes.ClassNumber | InputTypes.NumberFlagSigned :
                InputTypes.ClassText | InputTypes.TextFlagNoSuggestions);
            input.ImeOptions = ImeAction.Done | (ImeAction)ImeFlags.NoExtractUi;
            input.SetPadding(Dp(activity, 14), 0, Dp(activity, 14), 0);
            input.SetMinHeight(Dp(activity, 38));
            input.SetFilters([new InputFilterLengthFilter(8192)]);
            input.Text = value;
            var header = new TextView(activity) { Text = label, TextSize = 15 };
            header.SetSingleLine(true);
            header.Ellipsize = TextUtils.TruncateAt.Middle;
            header.SetPadding(Dp(activity, 14), Dp(activity, 6), Dp(activity, 14), Dp(activity, 3));
            var builder = CreateBuilder(activity);
            builder.SetCustomTitle(header);
            builder.SetView(input);
            builder.SetPositiveButton("填写", (_, _) => result.TrySetResult(input.Text ?? ""));
            builder.SetNegativeButton("取消", (_, _) => result.TrySetResult(null));
            var dialog = builder.Create() ?? throw new InvalidOperationException("无法创建输入对话框。");
            input.EditorAction += (_, args) =>
            {
                if (args.ActionId != ImeAction.Done) return;
                args.Handled = true;
                result.TrySetResult(input.Text ?? "");
                dialog.Dismiss();
            };
            var registration = token.Register(() => activity.RunOnUiThread(() =>
            {
                result.TrySetCanceled(token);
                if (!activity.IsDestroyed && dialog.IsShowing) dialog.Dismiss();
            }));
            dialog.DismissEvent += (_, _) =>
            {
                registration.Dispose();
                result.TrySetResult(null);
            };
            if (token.IsCancellationRequested) { registration.Dispose(); result.TrySetCanceled(token); return; }
            input.RequestFocus();
            ShowResponsive(dialog, activity, focusInput: true);
            input.SelectAll();
        }, result);
        return await result.Task;
    }

    public Task<string?> ShowInputAsync(string title, string message, string defaultValue)
    {
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ShowOnUiThread(activity =>
        {
            var input = new EditText(activity) { Text = defaultValue };
            input.SetSingleLine(true);
            input.SetPadding(Dp(activity, 16), Dp(activity, 10), Dp(activity, 16), Dp(activity, 10));
            input.TextSize = 16;
            var builder = CreateBuilder(activity);
            builder.SetTitle(title);
            builder.SetMessage(message);
            builder.SetView(input);
            builder.SetPositiveButton("确认", (_, _) => result.TrySetResult(input.Text));
            builder.SetNegativeButton("取消", (_, _) => result.TrySetResult(null));
            var dialog = builder.Create() ?? throw new InvalidOperationException("无法创建输入对话框。");
            dialog.CancelEvent += (_, _) => result.TrySetResult(null);
            dialog.DismissEvent += (_, _) => result.TrySetResult(null);
            ShowResponsive(dialog, activity);
        }, result);
        return result.Task;
    }

    public Task ShowMessageAsync(string title, string message)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ShowOnUiThread(activity =>
        {
            var builder = CreateBuilder(activity);
            builder.SetTitle(title);
            builder.SetMessage(message);
            builder.SetPositiveButton("确定", (_, _) => result.TrySetResult(true));
            var dialog = builder.Create() ?? throw new InvalidOperationException("无法创建消息对话框。");
            dialog.CancelEvent += (_, _) => result.TrySetResult(true);
            dialog.DismissEvent += (_, _) => result.TrySetResult(true);
            ShowResponsive(dialog, activity);
        }, result);
        return result.Task;
    }

    public async Task<string?> PickGamePathAsync(string title, string description, string currentPath)
    {
        var lifetime = global::Avalonia.Application.Current?.ApplicationLifetime as ISingleViewApplicationLifetime;
        var storage = lifetime?.MainView is { } view ? TopLevel.GetTopLevel(view)?.StorageProvider : null;
        if (storage is null || !storage.CanPickFolder)
        {
            await ShowMessageAsync(title, "当前设备无法打开系统文件夹选择器。");
            return null;
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        var folder = folders.FirstOrDefault();
        if (folder is null) return null;
        using (folder)
        {
            var localPath = folder.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(localPath) && Directory.Exists(localPath))
            {
                var full = Path.GetFullPath(localPath);
                if (AndroidSvlStorage.IsInsideRoot(full)) return full;
            }

            if (!AndroidSvlStorage.HasAllFilesAccess())
            {
                await ShowMessageAsync(title, "请先授予 SVL「所有文件访问权限」，才能导入游戏目录到 /storage/emulated/0/SVL。");
                return null;
            }

            if (!await ShowConfirmAsync("导入所选游戏目录",
                    $"{description}\n\n安卓系统授权的外部目录不能直接作为游戏安装目录。将把“{folder.Name}”复制到 /storage/emulated/0/SVL/games，需要额外空间，原目录不会被修改。是否继续？"))
                return null;

            using var cancel = new CancellationTokenSource();
            var ready = new TaskCompletionSource<(AlertDialog Dialog, TextView Status)>(TaskCreationOptions.RunContinuationsAsynchronously);
            ShowOnUiThread(activity =>
            {
                var status = new TextView(activity) { Text = "正在检查并复制游戏目录…" };
                status.SetPadding(Dp(activity, 20), Dp(activity, 14), Dp(activity, 20), Dp(activity, 14));
                var builder = CreateBuilder(activity);
                builder.SetTitle("正在导入游戏");
                builder.SetView(status);
                builder.SetNegativeButton("取消", (_, _) => cancel.Cancel());
                var dialog = builder.Create() ?? throw new InvalidOperationException("无法创建进度对话框。");
                dialog.SetCanceledOnTouchOutside(false);
                dialog.CancelEvent += (_, _) => cancel.Cancel();
                ShowResponsive(dialog, activity);
                ready.TrySetResult((dialog, status));
            }, ready);
            var ui = await ready.Task;
            try
            {
                var progress = new Progress<string>(message =>
                    LauncherActivity.Current?.RunOnUiThread(() => ui.Status.Text = message));
                AndroidSvlStorage.EnsureBaseDirectories();
                return await AuthorizedGameFolderImporter.ImportAsync(folder, AndroidSvlStorage.GamesPath, progress, cancel.Token);
            }
            catch (OperationCanceledException) { return null; }
            catch (Exception ex)
            {
                await ShowMessageAsync("游戏目录导入失败", ex.Message);
                return null;
            }
            finally { LauncherActivity.Current?.RunOnUiThread(ui.Dialog.Dismiss); }
        }
    }

    public void OpenBrowser(string url)
    {
        using var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(url));
        intent.AddFlags(ActivityFlags.NewTask);
        global::Android.App.Application.Context.StartActivity(intent);
    }

    public async Task<bool> OpenFolderAsync(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return false;
        var context = global::Android.App.Application.Context;
        var options = AndroidFileManagerLauncher.Discover(context);
        if (options.Count == 0)
        {
            await ShowMessageAsync("无法打开文件夹", $"未检测到可用的文件管理器。\n\n目录路径：{folderPath}");
            return false;
        }

        var savedPackage = settingsStore?.Load().AndroidDefaultFileManagerPackage;
        if (!string.IsNullOrWhiteSpace(savedPackage))
        {
            var saved = options.FirstOrDefault(item => string.Equals(item.PackageName, savedPackage, StringComparison.Ordinal));
            if (!string.IsNullOrWhiteSpace(saved.PackageName))
            {
                return AndroidFileManagerLauncher.TryOpenFolder(context, saved, folderPath);
            }
        }

        var choice = new TaskCompletionSource<(FileManagerOption Option, bool SetDefault)?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ShowOnUiThread(activity =>
        {
            var selectedIndex = 0;
            var labels = options.Select(item => item.Label).ToArray();
            var builder = CreateBuilder(activity);
            builder.SetTitle("选择打开文件夹的应用");
            var header = new TextView(activity)
            {
                Text = $"选择打开文件夹的应用\n{folderPath}",
                TextSize = 15
            };
            header.SetPadding(Dp(activity, 24), Dp(activity, 16), Dp(activity, 24), Dp(activity, 8));
            builder.SetCustomTitle(header);
            builder.SetSingleChoiceItems(labels, selectedIndex, (_, args) => selectedIndex = args.Which);
            builder.SetPositiveButton("设为默认并打开", (_, _) =>
                choice.TrySetResult((options[Math.Clamp(selectedIndex, 0, options.Count - 1)], true)));
            builder.SetNeutralButton("仅本次", (_, _) =>
                choice.TrySetResult((options[Math.Clamp(selectedIndex, 0, options.Count - 1)], false)));
            builder.SetNegativeButton("取消", (_, _) => choice.TrySetResult(null));
            var dialog = builder.Create() ?? throw new InvalidOperationException("无法创建文件管理器选择对话框。");
            dialog.CancelEvent += (_, _) => choice.TrySetResult(null);
            dialog.DismissEvent += (_, _) => choice.TrySetResult(null);
            ShowResponsive(dialog, activity);
        }, choice);

        var picked = await choice.Task;
        if (picked is null) return false;
        if (picked.Value.SetDefault && settingsStore is not null)
        {
            var settings = settingsStore.Load();
            settings.AndroidDefaultFileManagerPackage = picked.Value.Option.PackageName;
            settings.AndroidDefaultFileManagerLabel = picked.Value.Option.Label;
            settingsStore.Save(settings);
            onDefaultFileManagerChanged?.Invoke();
        }
        return AndroidFileManagerLauncher.TryOpenFolder(context, picked.Value.Option, folderPath);
    }

    public Task<(string PackageName, string Label)?> PickDefaultFileManagerAsync(string? currentPackage)
    {
        var completion = new TaskCompletionSource<(string PackageName, string Label)?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ShowOnUiThread(activity =>
        {
            var options = AndroidFileManagerLauncher.Discover(activity);
            if (options.Count == 0)
            {
                var empty = CreateBuilder(activity);
                empty.SetTitle("默认文件管理器");
                empty.SetMessage("未检测到可用的文件管理器。");
                empty.SetPositiveButton("确定", (_, _) => completion.TrySetResult(null));
                var emptyDialog = empty.Create() ?? throw new InvalidOperationException("无法创建对话框。");
                emptyDialog.DismissEvent += (_, _) => completion.TrySetResult(null);
                ShowResponsive(emptyDialog, activity);
                return;
            }

            var selectedIndex = Array.FindIndex(
                options.ToArray(),
                item => string.Equals(item.PackageName, currentPackage, StringComparison.Ordinal));
            if (selectedIndex < 0) selectedIndex = 0;

            var builder = CreateBuilder(activity);
            builder.SetTitle("选择默认文件管理器");
            builder.SetSingleChoiceItems(options.Select(item => $"{item.Label}\n{item.PackageName}").ToArray(),
                selectedIndex, (_, args) => selectedIndex = args.Which);
            builder.SetPositiveButton("设为默认", (_, _) =>
            {
                var chosen = options[Math.Clamp(selectedIndex, 0, options.Count - 1)];
                completion.TrySetResult((chosen.PackageName, chosen.Label));
            });
            builder.SetNegativeButton("取消", (_, _) => completion.TrySetResult(null));
            var dialog = builder.Create() ?? throw new InvalidOperationException("无法创建文件管理器对话框。");
            dialog.CancelEvent += (_, _) => completion.TrySetResult(null);
            dialog.DismissEvent += (_, _) => completion.TrySetResult(null);
            ShowResponsive(dialog, activity);
        }, completion);
        return completion.Task;
    }

    public Task<NexusLoginResult?> ShowNexusLoginAsync(NexusLoginDialogViewModel model)
    {
        var completion = new TaskCompletionSource<NexusLoginResult?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ShowOnUiThread(activity =>
        {
            var layout = new LinearLayout(activity) { Orientation = Orientation.Vertical };
            layout.SetPadding(Dp(activity, 20), Dp(activity, 12), Dp(activity, 20), Dp(activity, 8));
            var status = new TextView(activity) { TextSize = 14 };
            status.SetPadding(0, 0, 0, Dp(activity, 10));
            var oauth = new global::Android.Widget.Button(activity) { Text = "浏览器授权登录" };
            var callback = new EditText(activity) { Hint = "回调未成功时粘贴完整回调地址" };
            callback.SetSingleLine(true);
            var submit = new global::Android.Widget.Button(activity) { Text = "提交回调地址" };
            var key = new EditText(activity)
            {
                Hint = "或输入 Nexus API Key",
                Text = model.ApiKey,
                InputType = InputTypes.ClassText | InputTypes.TextVariationPassword
            };
            key.SetSingleLine(true);
            var validate = new global::Android.Widget.Button(activity) { Text = "验证 API Key" };
            var getKey = new global::Android.Widget.Button(activity) { Text = "打开 Nexus API Key 管理页" };
            getKey.Click += (_, _) => model.OpenApiKeyPageCommand.Execute(null);
            layout.AddView(status);
            layout.AddView(oauth);
            layout.AddView(callback);
            layout.AddView(submit);
            layout.AddView(key);
            layout.AddView(validate);
            layout.AddView(getKey);

            var scroll = new global::Android.Widget.ScrollView(activity);
            scroll.AddView(layout);
            var builder = CreateBuilder(activity);
            builder.SetTitle("Nexus Mods 登录");
            builder.SetView(scroll);
            builder.SetNegativeButton("关闭", (_, _) => completion.TrySetResult(null));
            var dialog = builder.Create() ?? throw new InvalidOperationException("无法创建 Nexus 登录对话框。");

            void UpdateStatus()
            {
                status.Text = model.StatusMessage + "\n" + model.OauthStatusMessage;
                validate.Enabled = !model.IsBusy;
                oauth.Enabled = !model.IsBusy;
                // 手动回调恰恰需要在 OAuth 正在等待时可提交。
                submit.Enabled = model.ShowManualOAuthCallback;
            }
            System.ComponentModel.PropertyChangedEventHandler changed = (_, _) =>
                activity.RunOnUiThread(UpdateStatus);
            EventHandler<NexusLoginResult?> closed = (_, result) => activity.RunOnUiThread(() =>
            {
                completion.TrySetResult(result);
                dialog.Dismiss();
            });
            model.PropertyChanged += changed;
            model.RequestClose += closed;
            oauth.Click += (_, _) => model.LoginCommand.Execute(null);
            submit.Click += (_, _) =>
            {
                model.OauthCallbackInput = callback.Text ?? string.Empty;
                model.CompleteOAuthLoginCommand.Execute(null);
            };
            validate.Click += (_, _) =>
            {
                model.ApiKey = key.Text ?? string.Empty;
                model.ValidateAndLoginCommand.Execute(null);
            };
            dialog.DismissEvent += (_, _) =>
            {
                model.CancelPendingOAuth();
                model.PropertyChanged -= changed;
                model.RequestClose -= closed;
                completion.TrySetResult(null);
            };
            ShowResponsive(dialog, activity);
            UpdateStatus();
            _ = model.InitializeAsync();
        }, completion);
        return completion.Task;
    }

    public Task<ModInstallTargetDialogResult> ShowModInstallTargetDialogAsync(
        IReadOnlyList<(string DisplayName, string TargetPath)> targets,
        string title, string? selectedPath, string? message)
    {
        var completion = new TaskCompletionSource<ModInstallTargetDialogResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ShowOnUiThread(activity =>
        {
            var choices = targets.Where(x => !string.IsNullOrWhiteSpace(x.TargetPath)).ToArray();
            var index = Array.FindIndex(choices, x =>
                string.Equals(x.TargetPath, selectedPath, StringComparison.OrdinalIgnoreCase));
            if (index < 0 && choices.Length > 0) index = 0;
            var builder = CreateBuilder(activity);
            builder.SetTitle(title);
            if (!string.IsNullOrWhiteSpace(message) && choices.Length > 0)
            {
                var header = new TextView(activity) { Text = title + "\n\n" + message, TextSize = 16 };
                header.SetPadding(Dp(activity, 24), Dp(activity, 16), Dp(activity, 24), Dp(activity, 8));
                builder.SetCustomTitle(header);
            }
            if (choices.Length == 0) builder.SetMessage("没有可选择的版本。");
            if (choices.Length > 0)
                builder.SetSingleChoiceItems(choices.Select(x => x.DisplayName + "\n" + x.TargetPath).ToArray(),
                    index, (_, args) => index = args.Which);
            builder.SetPositiveButton("确定", (_, _) => completion.TrySetResult(
                index >= 0 && index < choices.Length
                    ? new(ModInstallTargetDialogAction.Confirm, choices[index].TargetPath)
                    : new(ModInstallTargetDialogAction.Cancel)));
            builder.SetNeutralButton("另存为", (_, _) => completion.TrySetResult(
                new(ModInstallTargetDialogAction.SaveAs)));
            builder.SetNegativeButton("取消", (_, _) => completion.TrySetResult(
                new(ModInstallTargetDialogAction.Cancel)));
            var dialog = builder.Create() ?? throw new InvalidOperationException("无法创建版本选择对话框。");
            dialog.DismissEvent += (_, _) => completion.TrySetResult(new(ModInstallTargetDialogAction.Cancel));
            ShowResponsive(dialog, activity);
        }, completion);
        return completion.Task;
    }

    public async Task<string?> PickFilePathAsync(string title, IReadOnlyList<FilePickerFileType>? types = null)
    {
        var lifetime = global::Avalonia.Application.Current?.ApplicationLifetime as ISingleViewApplicationLifetime;
        var storage = lifetime?.MainView is { } view ? TopLevel.GetTopLevel(view)?.StorageProvider : null;
        if (storage is null || !storage.CanOpen)
            throw new IOException("当前设备无法打开系统文件选择器。");
        var selected = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title, AllowMultiple = false, FileTypeFilter = types
        });
        var file = selected.FirstOrDefault();
        if (file is null) return null;
        using (file)
        {
            var local = file.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(local) && File.Exists(local)) return local;
            // Android SAF normally returns a content URI, not a usable filesystem path.
            // Copy it into an app-owned temporary file before handing it to desktop services.
            var cache = global::Android.App.Application.Context.CacheDir?.AbsolutePath
                ?? throw new IOException("无法访问 Android 缓存目录。");
            var folder = Path.Combine(cache, "selected-files", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var name = Path.GetFileName(file.Name);
            if (string.IsNullOrWhiteSpace(name)) name = "selected-file";
            var target = Path.Combine(folder, name);
            try
            {
                await using var source = await file.OpenReadAsync();
                await using var destination = new FileStream(target, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 131072, useAsync: true);
                var buffer = new byte[131072];
                long total = 0;
                bool profile = types?.Contains(global::SVL.Avalonia.ViewModels.VersionSettingsPageViewModel.ProfileJsonType) == true;
                int count;
                while ((count = await source.ReadAsync(buffer)) > 0)
                {
                    total += count;
                    if (profile && total > 16L * 1024 * 1024)
                        throw new InvalidDataException("配置方案文件超过 16 MiB。");
                    if (total > 4L * 1024 * 1024 * 1024)
                        throw new InvalidDataException("所选文件超过 4 GiB。");
                    await destination.WriteAsync(buffer.AsMemory(0, count));
                }
                return target;
            }
            catch
            {
                if (File.Exists(target)) File.Delete(target);
                throw;
            }
        }
    }

    public void ReleasePickedFile(string path)
    {
        // Only a staged SAF copy belongs to us. Never delete the picker's original.
        var cache = global::Android.App.Application.Context.CacheDir?.AbsolutePath;
        var folder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (cache == null || folder == null || Path.GetDirectoryName(folder) != Path.Combine(cache, "selected-files")
            || !Guid.TryParseExact(Path.GetFileName(folder), "N", out _)) return;
        try { File.Delete(path); Directory.Delete(folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public async Task<string?> PickSaveFilePathAsync(
        string title, string suggestedFileName, IReadOnlyList<FilePickerFileType>? types = null)
    {
        var lifetime = global::Avalonia.Application.Current?.ApplicationLifetime as ISingleViewApplicationLifetime;
        var storage = lifetime?.MainView is { } view ? TopLevel.GetTopLevel(view)?.StorageProvider : null;
        if (storage is null || !storage.CanSave)
            throw new IOException("当前设备无法打开系统另存为。");
        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedFileName,
            FileTypeChoices = types,
            ShowOverwritePrompt = true
        });
        if (file is null) return null;
        using (file)
        {
            var local = file.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(local)) return local;
            var uriText = file.Path.ToString();
            using var uri = global::Android.Net.Uri.Parse(uriText);
            if (uri is null || !string.Equals(uri.Scheme, "content", StringComparison.OrdinalIgnoreCase))
                throw new IOException("系统返回了不支持的保存位置。");
            var resolver = global::Android.App.Application.Context.ContentResolver
                ?? throw new IOException("无法访问 Android 文件服务。");
            try { resolver.TakePersistableUriPermission(uri, ActivityFlags.GrantWriteUriPermission); }
            catch (Java.Lang.RuntimeException) { /* provider may grant only a temporary permission */ }

            var cache = global::Android.App.Application.Context.CacheDir?.AbsolutePath
                ?? throw new IOException("无法访问 Android 缓存目录。");
            var directory = Path.Combine(cache, "pending-saf-save", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var name = Path.GetFileName(file.Name);
            if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileName(suggestedFileName);
            if (string.IsNullOrWhiteSpace(name) || name == ".svl-save-uri") name = "download.zip";
            await File.WriteAllTextAsync(Path.Combine(directory, ".svl-save-uri"), uriText);
            return Path.Combine(directory, name);
        }
    }

    public async Task<string> CompleteSaveFilePathAsync(string localPath)
    {
        var cache = global::Android.App.Application.Context.CacheDir?.AbsolutePath
            ?? throw new IOException("无法访问 Android 缓存目录。");
        var root = Path.GetFullPath(Path.Combine(cache, "pending-saf-save"));
        var path = Path.GetFullPath(localPath);
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return localPath;
        var directory = Path.GetDirectoryName(path)
            ?? throw new IOException("保存暂存路径无效。");
        if (!string.Equals(Path.GetDirectoryName(directory), root, StringComparison.Ordinal) ||
            !Guid.TryParseExact(Path.GetFileName(directory), "N", out _))
            throw new IOException("保存暂存路径无效。");
        var marker = Path.Combine(directory, ".svl-save-uri");
        if (!File.Exists(marker))
            throw new IOException("系统保存授权已丢失，请重新选择保存位置；下载文件保留在应用缓存中。");
        var uriText = await File.ReadAllTextAsync(marker);
        using var uri = global::Android.Net.Uri.Parse(uriText);
        if (uri is null || !string.Equals(uri.Scheme, "content", StringComparison.OrdinalIgnoreCase))
            throw new IOException("系统保存位置无效。");
        var resolver = global::Android.App.Application.Context.ContentResolver
            ?? throw new IOException("无法访问 Android 文件服务。");
        await using (var input = File.OpenRead(path))
        await using (var output = resolver.OpenOutputStream(uri, "wt")
            ?? throw new IOException("无法写入所选系统文件。请重新选择保存位置。"))
        {
            await input.CopyToAsync(output);
            await output.FlushAsync();
        }

        // 成功写入后仅清理本次应用私有暂存；失败时保留文件供用户重试。
        // 清理失败不能把已经成功的导出误报成失败。
        try
        {
            File.Delete(path);
            File.Delete(marker);
            Directory.Delete(directory);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return uriText;
    }

    private static AlertDialog.Builder CreateBuilder(Activity activity)
    {
        var color = new Color(MobileLaunchTheme.Current(activity).Surface);
        // Android 本身负责对话框控件状态、滚动项及系统触控反馈的深浅适配。
        var dark = (color.R * 299 + color.G * 587 + color.B * 114) < 128000;
        return new AlertDialog.Builder(activity, dark
            ? global::Android.Resource.Style.ThemeMaterialDialogAlert
            : global::Android.Resource.Style.ThemeMaterialLightDialogAlert);
    }

    private static int Dp(Context activity, int value) =>
        (int)Math.Round(value * (activity.Resources?.DisplayMetrics?.Density ?? 1f));

    // 原生对话框保留 Android 的键盘、无障碍和返回键行为。
    // 横屏使用有上限的居中宽度，避免按整块屏幕比例拉伸。
    private static void ShowResponsive(AlertDialog dialog, Activity activity, bool focusInput = false)
    {
        var theme = MobileLaunchTheme.Current(activity);
        var mode = SoftInput.AdjustResize;
        if (focusInput)
        {
            mode |= SoftInput.StateAlwaysVisible;
            dialog.Window?.SetSoftInputMode(mode);
        }
        dialog.Show();
        if (dialog.Window is { } window)
        {
            var metrics = activity.Resources?.DisplayMetrics;
            var available = metrics?.WidthPixels ?? Dp(activity, 640);
            window.SetLayout(Math.Min(Dp(activity, 640), Math.Max(Dp(activity, 240), available - Dp(activity, 48))),
                global::Android.Views.ViewGroup.LayoutParams.WrapContent);
            window.SetSoftInputMode(mode);
            var background = new GradientDrawable();
            background.SetColor(theme.Surface);
            background.SetCornerRadius(Dp(activity, 20));
            background.SetStroke(Dp(activity, 1), new Color(theme.Border));
            window.SetBackgroundDrawable(background);
            window.SetDimAmount(0.45f);
            if (window.DecorView is { } decor)
            {
                ApplyTheme(decor, theme);
                if (theme.Animations)
                {
                    decor.Alpha = 0f;
                    decor.ScaleX = 0.92f;
                    decor.ScaleY = 0.92f;
                    decor.Animate()?.Alpha(1f)?.ScaleX(1f)?.ScaleY(1f)
                        ?.SetDuration(220)
                        ?.SetInterpolator(new global::Android.Views.Animations.DecelerateInterpolator())
                        ?.Start();
                }
            }
        }
        foreach (var which in new[] { (int)DialogButtonType.Positive, (int)DialogButtonType.Negative, (int)DialogButtonType.Neutral })
        {
            var button = dialog.GetButton(which);
            if (button is null) continue;
            button.SetMinHeight(Dp(activity, 48));
            button.SetAllCaps(false);
            button.SetTextColor(new Color(which == (int)DialogButtonType.Positive ? theme.Accent : theme.Text));
        }
        var message = dialog.FindViewById<TextView>(global::Android.Resource.Id.Message);
        if (message is not null)
        {
            message.TextSize = 16;
            message.SetLineSpacing(Dp(activity, 3), 1f);
        }
    }

    private static void ApplyTheme(global::Android.Views.View view, MobileLaunchTheme theme)
    {
        // 不替换原生点击/焦点反馈、单选控件和滚动区域的结构。
        if (view is TextView text)
        {
            text.SetTextColor(new Color(theme.Text));
            text.SetHintTextColor(new Color(theme.Muted));
        }
        if (view is EditText edit)
            edit.BackgroundTintList = ColorStateList.ValueOf(new Color(theme.Accent));
        if (view is CompoundButton check)
            check.ButtonTintList = ColorStateList.ValueOf(new Color(theme.Accent));
        if (view is CheckedTextView choice)
            choice.CheckMarkTintList = ColorStateList.ValueOf(new Color(theme.Accent));
        if (view is global::Android.Widget.Button button)
        {
            button.SetMinHeight(Dp(view.Context!, 48));
            button.SetAllCaps(false);
        }
        if (view is ViewGroup group)
            for (var i = 0; i < group.ChildCount; i++)
                if (group.GetChildAt(i) is { } child) ApplyTheme(child, theme);
    }

    private static void ShowOnUiThread<T>(Action<LauncherActivity> display,
        TaskCompletionSource<T> completion)
    {
        var activity = LauncherActivity.Current;
        if (activity is null || activity.IsFinishing || activity.IsDestroyed)
        {
            completion.TrySetException(new InvalidOperationException("Android Activity 已关闭，无法打开对话框。"));
            return;
        }

        activity.RunOnUiThread(() =>
        {
            try { display(activity); }
            catch (Exception ex) { completion.TrySetException(ex); }
        });
    }
}
