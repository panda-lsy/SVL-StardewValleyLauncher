using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace SVL.Core.Platform.Services;

public sealed record SteamDepotDownloadChunk<T>(long Offset, int Length, byte[] Sha1, T Source);

public sealed record SteamDepotDownloadFile<T>(string RelativePath, long Length, byte[] Sha1,
    IReadOnlyList<SteamDepotDownloadChunk<T>> Chunks);

public readonly record struct SteamDepotDownloadProgress(long VerifiedBytes, long SessionDownloadedBytes,
    string RelativePath);

/// <summary>Stages one authorized depot manifest. The caller owns SDK access and installation.</summary>
public static class SteamDepotDownload
{
    public const int MaxConcurrentChunks = 6;
    private const int MaxOpenFiles = 12;
    private const long FreeSpaceReserve = 128L * 1024 * 1024;
    private const string LegacyPartialSuffix = ".svl-partial";

    public static async Task<int> DownloadAsync<T>(string staging,
        IReadOnlyList<SteamDepotDownloadFile<T>> manifestFiles,
        Func<T, byte[], CancellationToken, Task<int>> fetchChunkAsync,
        Func<long> getAvailableBytes, Action<SteamDepotDownloadProgress> reportProgress,
        CancellationToken token, int concurrentChunks = MaxConcurrentChunks)
    {
        if (concurrentChunks is < 1 or > MaxConcurrentChunks)
            throw new ArgumentOutOfRangeException(nameof(concurrentChunks));

        // Validate every manifest path, checksum and offset before touching staged content.
        var files = ValidateManifest(manifestFiles, token);
        staging = Path.TrimEndingDirectorySeparator(Path.GetFullPath(staging));
        var parent = Path.GetDirectoryName(staging)!;
        var stagingName = Path.GetFileName(staging);
        var resumeRoot = staging + ".resume";
        SteamDepotFileSafety.EnsureNoLinksAlongPath(parent, stagingName);
        SteamDepotFileSafety.EnsureNoLinksAlongPath(parent, stagingName + ".resume");
        SteamDepotFileSafety.EnsureNoLinksAlongPath(parent, stagingName + ".resume.lock");
        Directory.CreateDirectory(staging);
        // Keep the lock inode in place so another process always locks the same file.
        using var downloadLock = new FileStream(staging + ".resume.lock", FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        Directory.CreateDirectory(resumeRoot);

        var manifestPaths = new HashSet<string>(files.Select(file => file.RelativePath),
            StringComparer.OrdinalIgnoreCase);
        var progress = new ProgressTracker(reportProgress);
        var completedFiles = 0;
        var reservedBytes = 0L;
        var spaceGate = new object();
        using var networkSlots = new SemaphoreSlim(concurrentChunks);

        // Each file advances independently. Finishing a small file immediately opens the next
        // file, even while a slow chunk from another file is still running. All files share
        // one queue for network and buffer slots, including when only one file remains.
        await Parallel.ForEachAsync(files, new ParallelOptions
        {
            MaxDegreeOfParallelism = MaxOpenFiles,
            CancellationToken = token
        }, async (file, current) =>
        {
            var destination = GetSafePath(staging, file.RelativePath);
            var partial = GetSafePath(resumeRoot, file.RelativePath);
            var legacy = file.RelativePath + LegacyPartialSuffix;
            var legacyPartial = manifestPaths.Contains(legacy) ? null : GetSafePath(staging, legacy);

            if (File.Exists(destination) && new FileInfo(destination).Length == file.Length &&
                await CheckFileHashAsync(destination, file.Sha1, current).ConfigureAwait(false))
            {
                DeletePartial(partial);
                DeletePartial(legacyPartial);
                Interlocked.Increment(ref completedFiles);
                progress.Add(file.Length, 0, file.RelativePath);
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(partial)!);
            if (!File.Exists(partial) && legacyPartial is not null && File.Exists(legacyPartial))
                File.Move(legacyPartial, partial);

            // The partial file is the checkpoint. After interruption, only ranges with the
            // exact manifest SHA-1 are counted. No separate progress journal can get ahead of it.
            using var pending = new PendingFile<T>(file, partial);
            var reusedBytes = await pending.FindValidChunksAsync(current).ConfigureAwait(false);
            progress.Add(reusedBytes, 0, file.RelativePath);
            var remainingReservation = file.Length - reusedBytes;
            if (remainingReservation > 0)
            {
                lock (spaceGate)
                {
                    if (getAvailableBytes() < checked(remainingReservation + reservedBytes + FreeSpaceReserve))
                        throw new IOException("Steam 下载剩余空间不足，已校验分块会保留供下次恢复。");
                    reservedBytes += remainingReservation;
                }
            }

            try
            {
                await Parallel.ForEachAsync(pending.Missing, new ParallelOptions
                {
                    MaxDegreeOfParallelism = concurrentChunks,
                    CancellationToken = current
                }, async (chunk, workToken) =>
                {
                    await networkSlots.WaitAsync(workToken).ConfigureAwait(false);
                    try
                    {
                        var buffer = ArrayPool<byte>.Shared.Rent(chunk.Length);
                        try
                        {
                            var count = await fetchChunkAsync(chunk.Source, buffer, workToken).ConfigureAwait(false);
                            if (count != chunk.Length || !CheckChunkHash(buffer.AsSpan(0, chunk.Length), chunk.Sha1))
                                throw new InvalidDataException("Steam CDN 分块长度或 SHA-1 与 Manifest 不符：" + file.RelativePath);
                            await RandomAccess.WriteAsync(pending.Handle, buffer.AsMemory(0, count), chunk.Offset, workToken)
                                .ConfigureAwait(false);
                            lock (spaceGate)
                            {
                                remainingReservation -= count;
                                reservedBytes -= count;
                            }
                        }
                        finally { ArrayPool<byte>.Shared.Return(buffer); }
                    }
                    finally { networkSlots.Release(); }

                    // Group disk flushes and release the slot before flushing. The final file
                    // is flushed and fully hashed before the atomic rename below.
                    pending.Checkpoint(chunk.Length);
                    progress.Add(chunk.Length, chunk.Length, file.RelativePath);
                }).ConfigureAwait(false);

                current.ThrowIfCancellationRequested();
                RandomAccess.SetLength(pending.Handle, file.Length);
                RandomAccess.FlushToDisk(pending.Handle);
                pending.Dispose();
                if (!await CheckFileHashAsync(partial, file.Sha1, current).ConfigureAwait(false))
                    throw new InvalidDataException("Steam 文件 SHA-1 与 Manifest 不符：" + file.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(partial, destination, overwrite: true);
                DeletePartial(legacyPartial);
                Interlocked.Increment(ref completedFiles);
            }
            finally
            {
                lock (spaceGate) reservedBytes -= remainingReservation;
            }
        }).ConfigureAwait(false);

        // Shared directories must remain in place until all workers have released their handles.
        var resumeDirectories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var directory = Path.GetDirectoryName(GetSafePath(resumeRoot, file.RelativePath))!;
            resumeDirectories.Add(directory);
        }
        foreach (var directory in resumeDirectories.OrderByDescending(path => path.Length))
            if (Directory.Exists(directory)) RemoveEmptyParents(resumeRoot, directory);
        if (!Directory.EnumerateFileSystemEntries(resumeRoot).Any()) Directory.Delete(resumeRoot);
        progress.Complete(files[^1].RelativePath);
        return completedFiles;
    }

    private static SteamDepotDownloadFile<T>[] ValidateManifest<T>(
        IReadOnlyList<SteamDepotDownloadFile<T>> files, CancellationToken token)
    {
        if (files.Count is 0 or > SteamDepotFileSafety.MaxFiles)
            throw new InvalidDataException("Steam Depot 文件数超限。");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var totalBytes = 0L;
        var normalized = new SteamDepotDownloadFile<T>[files.Count];
        for (var index = 0; index < files.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var file = files[index];
            var relative = SteamDepotFileSafety.NormalizeRelativeFile(file.RelativePath);
            if (!paths.Add(relative) || directories.Contains(relative))
                throw new InvalidDataException("Steam Depot 文件与其他文件或目录路径冲突：" + relative);
            for (var slash = relative.LastIndexOf('/'); slash >= 0; slash = relative.LastIndexOf('/', slash - 1))
            {
                var directory = relative[..slash];
                if (paths.Contains(directory))
                    throw new InvalidDataException("Steam Depot 文件与目录路径冲突：" + directory);
                if (!directories.Add(directory)) break;
            }
            if (file.Sha1 is not { Length: 20 } || file.Chunks.Any(chunk => chunk.Sha1 is not { Length: 20 }))
                throw new InvalidDataException("Steam 文件或分块缺少 Manifest SHA-1：" + relative);
            var chunks = file.Chunks.OrderBy(chunk => chunk.Offset).ToArray();
            SteamDepotFileSafety.ValidateChunkLayout(file.Length, chunks.Select(chunk => (chunk.Offset, (long)chunk.Length)));
            totalBytes += file.Length;
            if (totalBytes > SteamDepotFileSafety.MaxTotalBytes)
                throw new InvalidDataException("Steam Depot 大小超限。");
            normalized[index] = file with { RelativePath = relative, Chunks = chunks };
        }
        return normalized;
    }

    private static string GetSafePath(string root, string relative)
    {
        SteamDepotFileSafety.EnsureNoLinksAlongPath(root, relative);
        return SteamDepotFileSafety.GetFullDestination(root, relative);
    }

    private static bool CheckChunkHash(ReadOnlySpan<byte> bytes, byte[] expected)
    {
        Span<byte> digest = stackalloc byte[20];
        SHA1.HashData(bytes, digest);
        return CryptographicOperations.FixedTimeEquals(digest, expected);
    }

    private static async Task<bool> CheckFileHashAsync(string path, byte[] expected, CancellationToken token)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA1.HashDataAsync(input, token).ConfigureAwait(false);
        return CryptographicOperations.FixedTimeEquals(hash, expected);
    }

    private static void DeletePartial(string? path)
    {
        if (path is not null && File.Exists(path)) File.Delete(path);
    }

    private static void RemoveEmptyParents(string root, string directory)
    {
        while (directory != root && !Directory.EnumerateFileSystemEntries(directory).Any())
        {
            Directory.Delete(directory);
            directory = Path.GetDirectoryName(directory)!;
        }
    }

    private sealed class PendingFile<T> : IDisposable
    {
        public SteamDepotDownloadFile<T> Entry { get; }
        public SafeFileHandle Handle { get; }
        public List<SteamDepotDownloadChunk<T>> Missing { get; } = [];
        private long _dirtyBytes;
        private int _flushing;

        public PendingFile(SteamDepotDownloadFile<T> entry, string partial)
        {
            Entry = entry;
            Handle = File.OpenHandle(partial, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                FileOptions.Asynchronous);
        }

        public void Checkpoint(int bytes)
        {
            const long flushThreshold = 8L * 1024 * 1024;
            if (Interlocked.Add(ref _dirtyBytes, bytes) < flushThreshold ||
                Interlocked.CompareExchange(ref _flushing, 1, 0) != 0) return;

            try
            {
                if (Volatile.Read(ref _dirtyBytes) < flushThreshold) return;
                Interlocked.Exchange(ref _dirtyBytes, 0);
                RandomAccess.FlushToDisk(Handle);
            }
            finally { Volatile.Write(ref _flushing, 0); }
        }

        public async Task<long> FindValidChunksAsync(CancellationToken token)
        {
            var existingLength = RandomAccess.GetLength(Handle);
            byte[]? buffer = null;
            long verified = 0;
            foreach (var chunk in Entry.Chunks)
            {
                token.ThrowIfCancellationRequested();
                if (chunk.Offset + chunk.Length <= existingLength)
                {
                    if (buffer is null || buffer.Length < chunk.Length)
                        buffer = new byte[chunk.Length];
                    var data = buffer.AsMemory(0, chunk.Length);
                    var read = 0;
                    while (read < data.Length)
                    {
                        var count = await RandomAccess.ReadAsync(Handle, data[read..], chunk.Offset + read, token)
                            .ConfigureAwait(false);
                        if (count == 0) break;
                        read += count;
                    }
                    if (read == data.Length && CheckChunkHash(data.Span, chunk.Sha1))
                    {
                        verified += chunk.Length;
                        continue;
                    }
                }
                Missing.Add(chunk);
            }
            return verified;
        }

        public void Dispose() => Handle.Dispose();
    }

    private sealed class ProgressTracker(Action<SteamDepotDownloadProgress> report)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly object _gate = new();
        private TimeSpan? _lastReport;
        private long _verified;
        private long _downloaded;

        public void Add(long verified, long downloaded, string relativePath)
        {
            if (verified == 0 && downloaded == 0) return;
            lock (_gate)
            {
                _verified += verified;
                _downloaded += downloaded;
                var now = _clock.Elapsed;
                if (_lastReport is null || now - _lastReport >= TimeSpan.FromMilliseconds(150))
                {
                    report(new(_verified, _downloaded, relativePath));
                    _lastReport = now;
                }
            }
        }

        public void Complete(string relativePath) => report(new(_verified, _downloaded, relativePath));
    }
}
