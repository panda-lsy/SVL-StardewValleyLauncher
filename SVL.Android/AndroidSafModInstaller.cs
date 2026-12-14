using Avalonia.Platform.Storage;
using SVL.Core.Platform.IO;

namespace SVL.Android;

/// <summary>
/// 通用 SAF 导出组件（只在用户授权目标目录后使用），不包含 Cinderbox 或其他第三方宿主的路径。
/// Mod 的 ZIP 校验、UniqueID、防越界、防覆盖逻辑仍统一由 ModArchiveImporter 负责。
/// 当前 SVL 管理的版本目录直接在应用内存储，不需要经过此跨应用导出组件。
/// </summary>
internal static class AndroidSafModInstaller
{
    public static async Task<string> ExportAsync(Stream archive, IStorageFolder userChosenModsFolder,
        string cacheDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(userChosenModsFolder);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        if (!string.Equals(userChosenModsFolder.Name, "Mods", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请通过系统目录选择器明确授权一个名为 Mods 的目标目录。");

        var stagingRoot = Path.Combine(cacheDirectory, "svl-saf-export-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingRoot);
        try
        {
            var staged = await ModArchiveImporter.ImportZipToModsAsync(
                archive, Path.Combine(stagingRoot, "Mods"), cancellationToken: cancellationToken);
            var folderName = Path.GetFileName(staged);
            await foreach (var item in userChosenModsFolder.GetItemsAsync())
            {
                if (string.Equals(item.Name, folderName, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("目标目录已有同名 Mod，不允许覆盖。");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var target = await userChosenModsFolder.CreateFolderAsync(folderName)
                ?? throw new IOException("无法创建目标 Mod 文件夹。");
            try
            {
                if (target.Name != folderName)
                    throw new IOException("文件提供程序改变了目标目录名称，已取消操作。");
                await CopyAsync(staged, target, cancellationToken);
            }
            catch (Exception error)
            {
                try { await target.DeleteAsync(); }
                catch (Exception cleanupError)
                {
                    throw new IOException("复制失败且无法清理部分文件，请手动检查目标目录。",
                        new AggregateException(error, cleanupError));
                }
                throw;
            }
            return folderName;
        }
        finally
        {
            if (Directory.Exists(stagingRoot))
                Directory.Delete(stagingRoot, recursive: true);
        }
    }

    private static async Task CopyAsync(string source, IStorageFolder destination, CancellationToken ct)
    {
        foreach (var childFolder in Directory.EnumerateDirectories(source))
        {
            ct.ThrowIfCancellationRequested();
            var target = await destination.CreateFolderAsync(Path.GetFileName(childFolder))
                ?? throw new IOException("不能创建目标子目录。");
            await CopyAsync(childFolder, target, ct);
        }

        foreach (var path in Directory.EnumerateFiles(source))
        {
            ct.ThrowIfCancellationRequested();
            var target = await destination.CreateFileAsync(Path.GetFileName(path))
                ?? throw new IOException("不能创建目标文件。");
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, 131072, FileOptions.Asynchronous);
            await using var output = await target.OpenWriteAsync();
            await input.CopyToAsync(output, ct);
        }
    }
}
