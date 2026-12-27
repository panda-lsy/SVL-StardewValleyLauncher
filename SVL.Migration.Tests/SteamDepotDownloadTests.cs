using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class SteamDepotDownloadTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "svl-depot-test-" + Guid.NewGuid().ToString("N"));
    private string Staging => Path.Combine(_root, "depot-1-2");
    private string Resume => Staging + ".resume";
    private const long PlentyOfSpace = 512L * 1024 * 1024;
    private const string ChildRootVariable = "SVL_TEST_DEPOT_CRASH_ROOT";
    private const string SavedChunkMarker = "chunk-flushed";

    [TestInitialize]
    public void CreateRoot() => Directory.CreateDirectory(_root);

    [TestCleanup]
    public void DeleteRoot() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public async Task BoundsActualRequestsAndReportsMonotonicAggregateProgress()
    {
        var files = new[] { Fixture("first.bin", 2, 10), Fixture("Content/second.bin", 6, 20) };
        var inFlight = 0;
        var peak = 0;
        var initialRequests = new ConcurrentBag<byte>();
        var allSlotsEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var progress = new List<SteamDepotDownloadProgress>();
        var completed = await SteamDepotDownload.DownloadAsync(Staging, files,
            async (source, buffer, token) =>
            {
                var count = Interlocked.Increment(ref inFlight);
                try
                {
                    lock (initialRequests)
                    {
                        peak = Math.Max(peak, count);
                        if (!allSlotsEntered.Task.IsCompleted)
                            initialRequests.Add(source[0]);
                        if (count == SteamDepotDownload.MaxConcurrentChunks)
                            allSlotsEntered.TrySetResult();
                    }
                    await allSlotsEntered.Task.WaitAsync(token);
                    return await CopyAsync(source, buffer, token);
                }
                finally { Interlocked.Decrement(ref inFlight); }
            }, () => PlentyOfSpace, progress.Add, timeout.Token);

        Assert.AreEqual(2, completed);
        Assert.AreEqual(SteamDepotDownload.MaxConcurrentChunks, peak);
        Assert.IsTrue(initialRequests.Any(value => value < 20));
        Assert.IsTrue(initialRequests.Any(value => value >= 20));
        Assert.IsTrue(progress.Zip(progress.Skip(1)).All(pair =>
            pair.First.VerifiedBytes <= pair.Second.VerifiedBytes &&
            pair.First.SessionDownloadedBytes <= pair.Second.SessionDownloadedBytes));
        Assert.AreEqual(files.Sum(file => file.Length), progress[^1].VerifiedBytes);
        Assert.AreEqual(progress[^1].VerifiedBytes, progress[^1].SessionDownloadedBytes);
        foreach (var file in files) AssertCompleted(file);
        Assert.IsFalse(Directory.Exists(Resume));
    }

    [TestMethod]
    public async Task OpensLaterFilesWhileAnEarlyChunkIsStillRunning()
    {
        var files = Enumerable.Range(0, 16).Select(i => Fixture($"file-{i}.bin", 1, i)).ToArray();
        var releaseFirstChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var laterFileStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        var download = SteamDepotDownload.DownloadAsync(Staging, files, async (source, buffer, token) =>
        {
            if (source[0] == 0) await releaseFirstChunk.Task.WaitAsync(token);
            if (source[0] == 15) laterFileStarted.TrySetResult();
            return await CopyAsync(source, buffer, token);
        }, () => PlentyOfSpace, _ => { }, timeout.Token);

        try
        {
            await laterFileStarted.Task.WaitAsync(timeout.Token);
            Assert.IsFalse(download.IsCompleted);
            Assert.IsFalse(File.Exists(Path.Combine(Staging, files[0].RelativePath)));
        }
        finally
        {
            releaseFirstChunk.TrySetResult();
            await download;
        }
        Assert.AreEqual(16, await download);
        foreach (var file in files) AssertCompleted(file);
    }

    [TestMethod]
    public async Task ReopensPartialAndOnlyRequestsMissingOrCorruptRanges()
    {
        var file = Fixture("Content/archive.bin", 4, 10);
        var partial = Path.Combine(Resume, file.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(partial));
        await using (var staged = File.Create(partial))
        {
            // Out-of-order durable chunks are valid. File length alone would count both the
            // zero-filled gap and the corrupted chunk as complete.
            staged.SetLength(file.Length);
            staged.Position = file.Chunks[1].Offset;
            await staged.WriteAsync(file.Chunks[1].Source);
            staged.Position = file.Chunks[2].Offset;
            await staged.WriteAsync(new byte[] { 9, 9, 9 });
            staged.Position = file.Chunks[3].Offset;
            await staged.WriteAsync(file.Chunks[3].Source);
        }
        var requests = new ConcurrentBag<byte>();
        var progress = new List<SteamDepotDownloadProgress>();
        await SteamDepotDownload.DownloadAsync(Staging, [file], (source, buffer, token) =>
        {
            requests.Add(source[0]);
            return CopyAsync(source, buffer, token);
        }, () => PlentyOfSpace, progress.Add, CancellationToken.None);

        CollectionAssert.AreEquivalent(new byte[] { 10, 12 }, requests.ToArray());
        Assert.AreEqual(6L, progress[0].VerifiedBytes);
        Assert.AreEqual(0L, progress[0].SessionDownloadedBytes);
        Assert.AreEqual(6L, progress[^1].SessionDownloadedBytes);
        AssertCompleted(file);
    }

    [TestMethod]
    public async Task ReusesExistingCompleteFilesAndMigratesLegacyPartialWithOnlyMissingSpace()
    {
        var complete = Fixture("complete.bin", 2, 3);
        var fromLegacy = Fixture("legacy.bin", 3, 20);
        var legacyFile = Path.Combine(Staging, fromLegacy.RelativePath + ".svl-partial");
        var staleFile = Path.Combine(Staging, complete.RelativePath + ".svl-partial");
        Directory.CreateDirectory(Staging);
        await File.WriteAllBytesAsync(Path.Combine(Staging, complete.RelativePath), Bytes(complete));
        await File.WriteAllBytesAsync(legacyFile, Bytes(fromLegacy)[..6]);
        await File.WriteAllBytesAsync(staleFile, [0]);
        var requests = new ConcurrentBag<byte>();
        var completed = await SteamDepotDownload.DownloadAsync(Staging, [complete, fromLegacy], (source, buffer, token) =>
        {
            requests.Add(source[0]);
            return CopyAsync(source, buffer, token);
        }, () => 128L * 1024 * 1024 + 3, _ => { }, CancellationToken.None);

        Assert.AreEqual(2, completed);
        CollectionAssert.AreEqual(new byte[] { 22 }, requests.ToArray());
        Assert.IsFalse(File.Exists(legacyFile));
        Assert.IsFalse(File.Exists(staleFile));
        AssertCompleted(complete);
        AssertCompleted(fromLegacy);
    }

    [TestMethod]
    public async Task RejectsInvalidChunkDataAndIncorrectFullFileHashBeforePromotion()
    {
        var file = Fixture("archive.bin", 1, 10);
        var destination = Path.Combine(Staging, file.RelativePath);
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => RunAsync(file,
            (_, buffer, _) => Task.FromResult(buffer.Length)));
        Assert.IsFalse(File.Exists(destination));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => RunAsync(file,
            (_, buffer, _) => Task.FromResult(buffer.Length - 1)));
        Assert.IsFalse(File.Exists(destination));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => RunAsync(file with { Sha1 = new byte[20] }, CopyAsync));
        Assert.IsFalse(File.Exists(destination));
        var reuseCalls = 0;
        await RunAsync(file, (source, buffer, token) =>
        {
            Interlocked.Increment(ref reuseCalls);
            return CopyAsync(source, buffer, token);
        });
        Assert.AreEqual(0, reuseCalls);
        AssertCompleted(file);
    }

    [TestMethod]
    public async Task RejectsMalformedManifestBeforeCreatingStaging()
    {
        var file = Fixture("example", 1, 3);
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => SteamDepotDownload.DownloadAsync(Staging,
            [file, Fixture("EXAMPLE/inside.bin", 1, 4)], CopyAsync, () => PlentyOfSpace, _ => { }, CancellationToken.None));
        Assert.IsFalse(Directory.Exists(Staging));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => RunAsync(file with
        {
            Chunks = [file.Chunks[0] with { Offset = 1 }]
        }, CopyAsync));
        Assert.IsFalse(Directory.Exists(Staging));
    }

    [TestMethod]
    public async Task EmptyFileAndCompletedFileDoNotRequireFreeSpaceOrNetwork()
    {
        var file = Fixture("empty.bin", 0, 0);
        await SteamDepotDownload.DownloadAsync(Staging, [file],
            (_, _, _) => throw new AssertFailedException("Zero-length files have no chunks."),
            () => throw new AssertFailedException("No space is needed for pending bytes."), _ => { }, CancellationToken.None);
        AssertCompleted(file);
    }

    [TestMethod]
    public async Task ResumesAfterAnotherProcessIsKilledDuringDownload()
    {
        var childInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false
        };
        var type = typeof(SteamDepotDownloadTests);
        childInfo.ArgumentList.Add("vstest");
        childInfo.ArgumentList.Add(type.Assembly.Location);
        childInfo.ArgumentList.Add($"/TestCaseFilter:FullyQualifiedName={type.FullName}.{nameof(CrashFixtureChild)}");
        childInfo.Environment[ChildRootVariable] = _root;
        using var child = Process.Start(childInfo);
        Assert.IsNotNull(child);
        Process worker = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var marker = Path.Combine(_root, SavedChunkMarker);
            while (!File.Exists(marker) && !child.HasExited)
                await Task.Delay(25, timeout.Token);
            Assert.IsFalse(child.HasExited, "The child must remain in flight until killed.");
            worker = Process.GetProcessById(int.Parse(File.ReadAllText(marker)));
            Assert.IsFalse(File.Exists(Path.Combine(Staging, "crash.bin")));
        }
        finally
        {
            // dotnet vstest launches a separate testhost which owns the download lock.
            // Waiting for the CLI alone can race that worker's final handle cleanup.
            using var testHost = worker;
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
            if (testHost is not null)
                await testHost.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }

        // On Windows a terminated testhost may signal exit before kernel
        // cleanup releases its handles. Wait for the fixture to be quiescent,
        // without retrying the download or weakening the production lock.
        if (OperatingSystem.IsWindows())
        {
            var cleanup = Stopwatch.StartNew();
            foreach (var path in new[] { Resume + ".lock", Path.Combine(Resume, "crash.bin") })
            {
                while (true)
                {
                    try
                    {
                        using var probe = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
                        break;
                    }
                    catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020) &&
                                                 cleanup.Elapsed < TimeSpan.FromSeconds(5))
                    {
                        await Task.Delay(25);
                    }
                }
            }
        }

        var requests = new ConcurrentBag<byte>();
        var file = Fixture("crash.bin", 6, 30);
        await RunAsync(file, (source, buffer, token) =>
        {
            requests.Add(source[0]);
            return CopyAsync(source, buffer, token);
        });
        CollectionAssert.AreEquivalent(new byte[] { 31, 32, 33, 34, 35 }, requests.ToArray());
        AssertCompleted(file);
    }

    [TestMethod]
    public async Task CrashFixtureChild()
    {
        var root = Environment.GetEnvironmentVariable(ChildRootVariable);
        if (string.IsNullOrEmpty(root)) return;
        await SteamDepotDownload.DownloadAsync(Path.Combine(root, "depot-1-2"), [Fixture("crash.bin", 6, 30)],
            async (source, buffer, token) =>
            {
                if (source[0] != 30) await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return await CopyAsync(source, buffer, token);
            }, () => PlentyOfSpace, progress =>
            {
                if (progress.SessionDownloadedBytes <= 0) return;
                var marker = Path.Combine(root, SavedChunkMarker);
                File.WriteAllText(marker + ".tmp", Environment.ProcessId.ToString());
                File.Move(marker + ".tmp", marker);
            }, CancellationToken.None);
    }

    private Task<int> RunAsync(SteamDepotDownloadFile<byte[]> file,
        Func<byte[], byte[], CancellationToken, Task<int>> fetch) => SteamDepotDownload.DownloadAsync(Staging,
        [file], fetch, () => PlentyOfSpace, _ => { }, CancellationToken.None);

    private void AssertCompleted(SteamDepotDownloadFile<byte[]> file) =>
        CollectionAssert.AreEqual(Bytes(file), File.ReadAllBytes(Path.Combine(Staging, file.RelativePath)));

    private static SteamDepotDownloadFile<byte[]> Fixture(string path, int count, int start)
    {
        var chunks = new SteamDepotDownloadChunk<byte[]>[count];
        for (var index = 0; index < count; index++)
        {
            byte[] source = [(byte)(start + index), 41, 42];
            chunks[index] = new(index * 3L, 3, SHA1.HashData(source), source);
        }
        return new(path, count * 3L, SHA1.HashData(chunks.SelectMany(chunk => chunk.Source).ToArray()), chunks);
    }

    private static byte[] Bytes(SteamDepotDownloadFile<byte[]> file) =>
        file.Chunks.SelectMany(chunk => chunk.Source).ToArray();

    private static Task<int> CopyAsync(byte[] source, byte[] buffer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        source.CopyTo(buffer, 0);
        return Task.FromResult(source.Length);
    }
}
