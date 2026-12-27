using System.Security.Cryptography;

namespace SVL.Core.Platform.Services;

// Only incoming bytes survive a process exit. No session tickets, codes or unapproved imports.
// At most one receive slot per private pairing directory, protected even during final promotion.
internal sealed class FarmDownload(string directory) : IDisposable
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    private readonly FileStream lease = Lock(directory);
    private string? partial;
    private string? promoted;

    private static FileStream Lock(string directory)
    {
        if (!Path.IsPathFullyQualified(directory)) throw new IOException("无法访问本机配对目录。");
        PcSaveArchive.CheckPath(directory);
        var path = Path.Combine(directory, "receive.lock");
        PcSaveArchive.CheckPath(path);
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
        catch (IOException e) { throw new IOException("无法锁定接收目录，请检查其他同步任务和目录权限。", e); }
    }

    private static IEnumerable<string> Parts(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "receive-*.part"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (name.Length == 72 && name.StartsWith("receive-", StringComparison.Ordinal) &&
                name.AsSpan(8).IndexOfAnyExcept("0123456789ABCDEF") < 0)
            {
                PcSaveArchive.CheckPath(file);
                yield return file;
            }
        }
    }

    private static bool Expired(string file)
    {
        var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(file);
        return age >= Lifetime || age < -TimeSpan.FromMinutes(5);
    }

    internal bool Pending(bool paired)
    {
        bool found = false;
        foreach (var file in Parts(directory))
        {
            if (!paired || Expired(file) || new FileInfo(file).Length < 16384) File.Delete(file);
            else found = true;
        }
        return found;
    }

    internal void Discard()
    {
        foreach (var file in Parts(directory)) File.Delete(file);
    }

    internal FileStream Open(byte[] pin, byte[] header)
    {
        string id = Convert.ToHexString(SHA256.HashData([.. pin, .. header]));
        var path = Path.Combine(directory, $"receive-{id}.part");
        foreach (var file in Parts(directory))
            if (file != path || Expired(file)) File.Delete(file);
        PcSaveArchive.CheckPath(path);
        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None,
            BufferSize = 65536, Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var result = new FileStream(path, options);
        partial = path;
        return result;
    }

    internal void Promote(string destination)
    {
        File.Move(partial!, destination);
        promoted = destination;
    }

    internal void Finish(bool complete, bool keep)
    {
        if (partial == null || complete) return;
        if (!keep) File.Delete(promoted ?? partial);
        // A pause can race the final receipt. Restore the verified ZIP before scratch cleanup.
        else if (promoted != null) File.Move(promoted, partial);
    }

    public void Dispose() => lease.Dispose();
}
