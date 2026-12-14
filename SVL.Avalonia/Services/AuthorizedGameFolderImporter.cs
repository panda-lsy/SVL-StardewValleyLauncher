using Avalonia.Platform.Storage;
using SVL.Core.Platform.IO;

namespace SVL.Avalonia.Services;

public interface IAuthorizedGameFolder
{
    IAsyncEnumerable<IAuthorizedGameEntry> GetItemsAsync();
}

public interface IAuthorizedGameEntry : IDisposable
{
    string Name { get; }
    IAuthorizedGameFolder? Folder { get; }
    Task<Stream> OpenReadAsync();
}

/// <summary>将用户授权的 SAF 游戏目录复制为可由现有实例服务使用的私有目录。</summary>
public static class AuthorizedGameFolderImporter
{
    private const long MaxBytes = 8L * 1024 * 1024 * 1024;
    private const int MaxEntries = 100_000;
    private const int MaxDepth = 48;

    public static async Task<string> ImportAsync(IStorageFolder source, string gamesRoot,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => await ImportAsync(new StorageFolder(source ?? throw new ArgumentNullException(nameof(source))), gamesRoot, progress, cancellationToken);

    public static async Task<string> ImportAsync(IAuthorizedGameFolder source, string gamesRoot,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(gamesRoot);
        var rootItems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var item in source.GetItemsAsync().WithCancellation(cancellationToken))
        {
            using (item)
            {
                cancellationToken.ThrowIfCancellationRequested();
                rootItems.Add(item.Name);
                if (rootItems.Count > MaxEntries) throw new InvalidDataException("游戏目录包含过多文件。");
            }
        }
        if (!rootItems.Contains("Stardew Valley.dll") || !rootItems.Contains("StardewValley.GameData.dll") || !rootItems.Contains("Content"))
            throw new InvalidDataException("请选择包含 Stardew Valley.dll、GameData 和 Content 的电脑版游戏根目录。");

        Directory.CreateDirectory(gamesRoot);
        var id = Guid.NewGuid().ToString("N");
        var staging = Path.Combine(gamesRoot, ".folder-import-" + id);
        var destination = Path.Combine(gamesRoot, "game-" + id);
        if (Directory.Exists(staging) || Directory.Exists(destination)) throw new IOException("导入目录已存在，请重试。");
        Directory.CreateDirectory(staging);
        var state = new CopyState();
        try
        {
            await CopyFolderAsync(source, staging, state, 0, progress, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!PcGameTransferArchive.IsPcGameDirectory(staging))
                throw new InvalidDataException("选择的目录缺少完整的电脑游戏内容，请检查后重试。");
            Directory.Move(staging, destination);
            return destination;
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    private static async Task CopyFolderAsync(IAuthorizedGameFolder source, string destination, CopyState state, int depth,
        IProgress<string>? progress, CancellationToken cancellationToken)
    {
        if (depth > MaxDepth) throw new InvalidDataException("目录嵌套过深。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var item in source.GetItemsAsync().WithCancellation(cancellationToken))
        {
            using (item)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = item.Name;
                if (string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
                    name.Any(ch => ch is '/' or '\\' or ':' || char.IsControl(ch)) || !names.Add(name))
                    throw new InvalidDataException("目录中包含不安全或重复的文件名。");
                if (++state.Entries > MaxEntries) throw new InvalidDataException("游戏目录包含过多文件。");
                var target = Path.Combine(destination, name);
                if (item.Folder is { } folder)
                {
                    Directory.CreateDirectory(target);
                    await CopyFolderAsync(folder, target, state, depth + 1, progress, cancellationToken);
                }
                else
                {
                    if (state.Entries % 25 == 1) progress?.Report($"正在复制游戏文件（已处理 {state.Entries} 项）…");
                    await using var input = await item.OpenReadAsync();
                    await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true);
                    var buffer = new byte[131072];
                    int count;
                    while ((count = await input.ReadAsync(buffer, cancellationToken)) > 0)
                    {
                        state.Bytes += count;
                        if (state.Bytes > MaxBytes) throw new InvalidDataException("游戏目录超过 8 GiB，已停止复制。");
                        await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                    }
                }
            }
        }
    }

    private sealed class CopyState
    {
        public int Entries;
        public long Bytes;
    }

    private sealed class StorageFolder(IStorageFolder folder) : IAuthorizedGameFolder
    {
        public async IAsyncEnumerable<IAuthorizedGameEntry> GetItemsAsync()
        {
            await foreach (var item in folder.GetItemsAsync()) yield return new StorageEntry(item);
        }
    }

    private sealed class StorageEntry(IStorageItem item) : IAuthorizedGameEntry
    {
        public string Name => item.Name;
        public IAuthorizedGameFolder? Folder => item is IStorageFolder folder ? new StorageFolder(folder) : null;
        public Task<Stream> OpenReadAsync() => item is IStorageFile file
            ? file.OpenReadAsync()
            : throw new InvalidDataException("目录中包含无法识别的条目。");
        public void Dispose() => item.Dispose();
    }
}
