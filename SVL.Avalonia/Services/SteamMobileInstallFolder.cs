using System.Globalization;
using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SVL.Core.Platform.Services;

namespace SVL.Avalonia.Services;

/// <summary>本次会话的 Android 系统目录授权。运行所需的游戏文件仍由私有安装目录管理。</summary>
public sealed class SteamMobileInstallFolder : IDisposable
{
    private const int CopyBufferSize = 128 * 1024;
    private IInstallFolder? _folder;
    private readonly SemaphoreSlim _copies = new(1, 1);

    // AndroidDocumentsContract 使用文档 URI 删除已创建的条目。
    // Avalonia Android 11.3.13 自带的目录递归删除会重复使用外层目录的 URI。
    public static Func<Uri, bool>? DeleteAndroidDocument { private get; set; }

    internal SteamMobileInstallFolder(IInstallFolder folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        var name = folder.Name;
        DisplayName = string.IsNullOrWhiteSpace(name) ? "所选本机文件夹" : name;
        _folder = folder;
    }

    public string DisplayName { get; }

    public string GetDestinationDisplayName(ulong manifestId) => $"{DisplayName} / {GetVersionFolderName(manifestId)}";

    public static async Task<SteamMobileInstallFolder?> PickAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!Dispatcher.UIThread.CheckAccess())
            return await Dispatcher.UIThread.InvokeAsync(() => PickAsync(token));

        var lifetime = global::Avalonia.Application.Current?.ApplicationLifetime as ISingleViewApplicationLifetime;
        var storage = lifetime?.MainView is { } view ? TopLevel.GetTopLevel(view)?.StorageProvider : null;
        if (storage is null || !storage.CanPickFolder)
            throw new NotSupportedException("当前设备未提供系统文件夹选择器。");

        var deleteDocument = DeleteAndroidDocument
            ?? throw new NotSupportedException("当前应用缺少 Android 文件夹写入支持。");
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择本机游戏保存文件夹",
            AllowMultiple = false
        });
        SteamMobileInstallFolder? selected = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (folders.Count == 0) return null;
            var folder = folders[0];
            if (!IsLocalAndroidTree(folder.Path))
                throw new NotSupportedException("请选择手机内部共享存储或 SD 卡中的文件夹。");

            selected = new SteamMobileInstallFolder(new StorageFolder(folder, deleteDocument));
            return selected;
        }
        finally
        {
            for (var i = selected is null ? 0 : 1; i < folders.Count; i++) folders[i].Dispose();
        }
    }

    public async Task<string> CopyFromAsync(string source, ulong manifestId,
        IReadOnlyList<string> verifiedRelativePaths, CancellationToken token = default)
    {
        var name = GetVersionFolderName(manifestId);
        await _copies.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var target = _folder ?? throw new ObjectDisposedException(nameof(SteamMobileInstallFolder));
            // Android 的文件提供方查询和创建可同步阻塞，放到工作线程。
            return await Task.Run(() => CopyAsync(target, source, manifestId, name, verifiedRelativePaths, token), token)
                .ConfigureAwait(false);
        }
        finally { _copies.Release(); }
    }

    private async Task<string> CopyAsync(IInstallFolder target, string source, ulong manifestId, string name,
        IReadOnlyList<string> verifiedRelativePaths, CancellationToken token)
    {
        var root = Path.GetFullPath(source);
        var plan = BuildCopyPlan(root, verifiedRelativePaths, token);
        if (await ContainsNameAsync(target, name, token).ConfigureAwait(false))
            throw new IOException($"“{GetDestinationDisplayName(manifestId)}”已存在。请选择其他文件夹。");

        var created = new List<IInstallItem>();
        try
        {
            token.ThrowIfCancellationRequested();
            var destination = RememberCreated(await target.CreateFolderAsync(name).ConfigureAwait(false), name, created);
            await CopyDirectoryAsync(root, destination, plan, created, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return GetDestinationDisplayName(manifestId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!await RemoveCreatedItemsAsync(created).ConfigureAwait(false))
                throw new IOException($"另存失败，可能有未完成文件留在“{DisplayName}”。请检查后选择文件夹重试。", ex);
            throw;
        }
        finally
        {
            for (var i = created.Count - 1; i >= 0; i--) created[i].Dispose();
        }
    }

    private static CopyDirectory BuildCopyPlan(string source, IReadOnlyList<string> paths, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count is 0 or > SteamDepotFileSafety.MaxFiles)
            throw new InvalidDataException("已验证的游戏文件清单为空或超出上限。");

        var plan = new CopyDirectory(string.Empty);
        long totalBytes = 0;
        foreach (var rawPath in paths)
        {
            token.ThrowIfCancellationRequested();
            var relative = SteamDepotFileSafety.NormalizeRelativeFile(rawPath);
            var segments = relative.Split('/');
            if (segments.Length > 48 || segments.Any(InvalidStorageName))
                throw new InvalidDataException("Steam 清单包含文件夹无法保存的文件名或路径。");

            SteamDepotFileSafety.EnsureNoLinksAlongPath(source, relative);
            var info = new FileInfo(SteamDepotFileSafety.GetFullDestination(source, relative));
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"已校验的游戏文件已丢失或发生变化：{relative}");
            totalBytes = checked(totalBytes + info.Length);
            if (totalBytes > SteamDepotFileSafety.MaxTotalBytes)
                throw new InvalidDataException("需另存的游戏文件超过允许的大小。");

            var directory = plan;
            for (var i = 0; i < segments.Length - 1; i++)
            {
                var segment = segments[i];
                if (directory.Files.ContainsKey(segment))
                    throw new InvalidDataException("游戏清单中的文件与文件夹名称重叠。");
                if (!directory.Directories.TryGetValue(segment, out var child))
                    directory.Directories.Add(segment, child = new CopyDirectory(segment));
                if (child.Name != segment)
                    throw new InvalidDataException("游戏清单中的文件夹名称大小写不一致。");
                directory = child;
            }
            var fileName = segments[^1];
            if (directory.Directories.ContainsKey(fileName) ||
                !directory.Files.TryAdd(fileName, new CopyFile(relative, info.Length)))
                throw new InvalidDataException("游戏清单包含重复文件或文件夹名称冲突。");
        }
        return plan;
    }

    private static async Task CopyDirectoryAsync(string source, IInstallFolder destination, CopyDirectory plan,
        List<IInstallItem> created, CancellationToken token)
    {
        foreach (var (name, entry) in plan.Files)
        {
            token.ThrowIfCancellationRequested();
            SteamDepotFileSafety.EnsureNoLinksAlongPath(source, entry.RelativePath);
            var path = SteamDepotFileSafety.GetFullDestination(source, entry.RelativePath);
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (input.Length != entry.Length)
                throw new IOException($"已校验的游戏文件大小发生变化：{entry.RelativePath}");
            var file = RememberCreated(await destination.CreateFileAsync(name).ConfigureAwait(false), name, created);
            await using var output = await file.OpenWriteAsync().ConfigureAwait(false);
            await input.CopyToAsync(output, CopyBufferSize, token).ConfigureAwait(false);
            await output.FlushAsync(token).ConfigureAwait(false);
            if (input.Position != entry.Length)
                throw new IOException($"已校验的游戏文件大小发生变化：{entry.RelativePath}");
        }

        foreach (var child in plan.Directories.Values)
        {
            token.ThrowIfCancellationRequested();
            var folder = RememberCreated(await destination.CreateFolderAsync(child.Name).ConfigureAwait(false), child.Name, created);
            await CopyDirectoryAsync(source, folder, child, created, token).ConfigureAwait(false);
        }
    }

    private static T RememberCreated<T>(T? item, string name, List<IInstallItem> created) where T : class, IInstallItem
    {
        if (item is null) throw new IOException($"系统未创建“{name}”，请检查文件夹授权和可用空间。");
        created.Add(item);
        if (!string.Equals(name, item.Name, StringComparison.Ordinal))
            throw new IOException($"系统修改了名称“{name}”，请检查该文件夹是否已有同名文件。");
        return item;
    }

    private static async Task<bool> ContainsNameAsync(IInstallFolder folder, string name, CancellationToken token)
    {
        await foreach (var itemName in folder.GetItemNamesAsync().WithCancellation(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (string.Equals(itemName, name, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private async Task<bool> RemoveCreatedItemsAsync(List<IInstallItem> created)
    {
        var clean = true;
        for (var i = created.Count - 1; i >= 0; i--)
        {
            var item = created[i];
            try
            {
                // 只删 Create* 返回的条目。若目录中有其他文件，保留该目录。
                if (item is IInstallFolder folder && !await IsEmptyAsync(folder).ConfigureAwait(false))
                {
                    clean = false;
                    continue;
                }
                await item.DeleteAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { clean = false; }
        }
        return clean;
    }

    private static async Task<bool> IsEmptyAsync(IInstallFolder folder)
    {
        await foreach (var _ in folder.GetItemNamesAsync().ConfigureAwait(false)) return false;
        return true;
    }

    private static bool InvalidStorageName(string name) => name.EndsWith('.') || name.EndsWith(' ') ||
        name.IndexOfAny(['"', '*', '<', '>', '?', '|']) >= 0 || Encoding.UTF8.GetByteCount(name) > 255;

    internal static bool IsLocalAndroidTree(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == "content" &&
        uri.Authority == "com.android.externalstorage.documents" &&
        uri.AbsolutePath.StartsWith("/tree/", StringComparison.Ordinal);

    private static string GetVersionFolderName(ulong manifestId)
    {
        ArgumentOutOfRangeException.ThrowIfZero(manifestId);
        return "Stardew Valley - " + manifestId.ToString(CultureInfo.InvariantCulture);
    }

    public void Dispose() => Interlocked.Exchange(ref _folder, null)?.Dispose();

    internal interface IInstallItem : IDisposable
    {
        string Name { get; }
        Task DeleteAsync();
    }

    internal interface IInstallFolder : IInstallItem
    {
        IAsyncEnumerable<string> GetItemNamesAsync();
        Task<IInstallFolder?> CreateFolderAsync(string name);
        Task<IInstallFile?> CreateFileAsync(string name);
    }

    internal interface IInstallFile : IInstallItem
    {
        Task<Stream> OpenWriteAsync();
    }

    private abstract class StorageItem(IStorageItem item, Func<Uri, bool> deleteDocument) : IInstallItem
    {
        protected Func<Uri, bool> DeleteDocument { get; } = deleteDocument;
        public string Name => item.Name;

        public Task DeleteAsync()
        {
            if (!IsLocalAndroidTree(item.Path) || !DeleteDocument(item.Path))
                throw new IOException("系统未移除本次创建的未完成文件。");
            return Task.CompletedTask;
        }

        public void Dispose() => item.Dispose();
    }

    private sealed class StorageFolder(IStorageFolder folder, Func<Uri, bool> deleteDocument)
        : StorageItem(folder, deleteDocument), IInstallFolder
    {
        public async IAsyncEnumerable<string> GetItemNamesAsync()
        {
            await foreach (var item in folder.GetItemsAsync().ConfigureAwait(false))
                using (item) yield return item.Name;
        }

        public async Task<IInstallFolder?> CreateFolderAsync(string name) =>
            await folder.CreateFolderAsync(name).ConfigureAwait(false) is { } created
                ? new StorageFolder(created, DeleteDocument) : null;

        public async Task<IInstallFile?> CreateFileAsync(string name) =>
            await folder.CreateFileAsync(name).ConfigureAwait(false) is { } created
                ? new StorageFile(created, DeleteDocument) : null;
    }

    private sealed class StorageFile(IStorageFile file, Func<Uri, bool> deleteDocument)
        : StorageItem(file, deleteDocument), IInstallFile
    {
        public Task<Stream> OpenWriteAsync() => file.OpenWriteAsync();
    }

    private sealed class CopyDirectory(string name)
    {
        internal string Name { get; } = name;
        internal Dictionary<string, CopyDirectory> Directories { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, CopyFile> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record CopyFile(string RelativePath, long Length);
}
