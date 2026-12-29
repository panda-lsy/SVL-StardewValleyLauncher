using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace SVL.Avalonia.Services;

/// <summary>
/// One archive / drop / local import is a unit. Keep both sides on the instance volume,
/// outside Mods, and persist the plan before renames. Recovery uses the actual presence
/// of incoming and original directories, including a crash between the two renames.
/// </summary>
internal sealed class ModInstallTransaction : IDisposable
{
    internal sealed record Change(string Name, string? Before, string? After);
    internal sealed record Receipt(string Key, DateTimeOffset Time, Change[] Changes, bool Pending);

    private readonly string _root;
    private readonly string _history;
    private readonly FileStream _lease;
    private readonly string _session;
    private readonly Dictionary<string, Change> _changes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _retired = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _created = new(StringComparer.OrdinalIgnoreCase);
    internal bool UseArchiveNames => _retired.Count > 0;
    private readonly CancellationToken _token;
    private bool _keep;
    private bool _closed;
    internal string Workspace => _session;
    internal string Incoming => Path.Combine(_session, "new");
    private string Original => Path.Combine(_session, "old");
    private string Journal => Path.Combine(_session, "journal.json");

    internal ModInstallTransaction(string modsRoot, CancellationToken token = default)
        : this(modsRoot, null, token) { }

    private ModInstallTransaction(string modsRoot, Receipt? requested, CancellationToken token)
    {
        _token = token;
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modsRoot));
        var parent = Path.GetDirectoryName(_root) ?? throw new IOException("无效的 Mods 根目录。");
        _history = Path.Combine(parent, $".{Path.GetFileName(_root)}.svl-installs");
        Directory.CreateDirectory(_root);
        CheckLink(_root);
        Directory.CreateDirectory(_history);
        CheckLink(_history);
        string gate = Path.Combine(_history, "install.lock");
        CheckLink(gate);
        _lease = File.Open(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            var last = Latest(_history);
            if (requested != null)
            {
                if (last == null || last.Key != requested.Key || last.Pending != requested.Pending ||
                    !last.Changes.SequenceEqual(requested.Changes))
                    throw new IOException("安装记录已变化，请重新确认。");
                _session = Path.Combine(_history, last.Key);
                _keep = true;
                return;
            }
            if (last?.Pending == true)
                throw new IOException("上次安装中断，请先在 Mod 管理中回滚上次安装。");
            long sequence = last == null ? 1 : checked(long.Parse(last.Key[..19]) + 1);
            _session = Path.Combine(_history, $"{sequence:D19}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Incoming);
            Directory.CreateDirectory(Original);
        }
        catch { _lease.Dispose(); throw; }
    }

    internal static Receipt? Peek(string modsRoot)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modsRoot));
        var history = Path.Combine(Path.GetDirectoryName(root)!, $".{Path.GetFileName(root)}.svl-installs");
        CheckLink(history);
        return Directory.Exists(history) ? Latest(history) : null;
    }

    private static Receipt? Latest(string history)
    {
        foreach (var dir in Directory.EnumerateDirectories(history).OrderDescending(StringComparer.Ordinal))
        {
            string key = Path.GetFileName(dir);
            if (key.Length != 52 || key[19] != '-' || !key[..19].All(char.IsAsciiDigit) ||
                !Guid.TryParseExact(key[20..], "N", out _)) continue;
            CheckLink(dir);
            var path = Path.Combine(dir, "journal.json");
            CheckLink(path);
            if (!File.Exists(path)) continue;
            var entry = JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(path));
            if (entry?.Key != key || entry.Changes is not { Length: > 0 })
                throw new InvalidDataException("安装记录损坏。");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var change in entry.Changes)
            {
                ValidateName(change.Name);
                if (!seen.Add(change.Name) || change.Before == null && change.After == null)
                    throw new InvalidDataException("安装记录包含重复或无效目录。");
            }
            return entry;
        }
        return null;
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.EndsWith('.') ||
            name != name.Trim() || name.IndexOfAny(['/', '\\', ':']) >= 0 ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Equals("_staging", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"无效的 Mod 目录名：{name}");
    }

    private static void CheckLink(string path)
    {
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"无法安全处理链接：{Path.GetFileName(path)}");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    // Keep empty directories in the fingerprint. Do not follow links during copy or hashing.
    private static string? Snapshot(string path, CancellationToken token, string? copyTo = null)
    {
        CheckLink(path);
        if (File.Exists(path)) throw new IOException("Mod 目录与已有文件重名。");
        if (!Directory.Exists(path)) return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var queue = new Queue<string>();
        queue.Enqueue(path);
        while (queue.TryDequeue(out var folder))
        {
            foreach (var src in Directory.EnumerateFileSystemEntries(folder).Order(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                CheckLink(src);
                var relative = Path.GetRelativePath(path, src);
                bool isDir = Directory.Exists(src);
                hash.AppendData(Encoding.UTF8.GetBytes((isDir ? "D" : "F") + relative + "\0"));
                if (isDir)
                {
                    if (copyTo != null) Directory.CreateDirectory(Path.Combine(copyTo, relative));
                    queue.Enqueue(src);
                    continue;
                }
                if (copyTo != null) File.Copy(src, Path.Combine(copyTo, relative));
                else
                {
                    using var stream = File.OpenRead(src);
                    hash.AppendData(SHA256.HashData(stream));
                }
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal string Create(string name, bool overwrite = true)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        ValidateName(name);
        _token.ThrowIfCancellationRequested();
        var before = Snapshot(Path.Combine(_root, name), _token);
        if (_retired.Contains(name) && _changes.TryGetValue(name, out var prior))
        {
            if (!overwrite || prior.Before != before || Directory.Exists(Path.Combine(Incoming, name)) ||
                !string.Equals(prior.Name, name, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new IOException($"目标目录重复或已变化：{name}");
        }
        else if (before != null && (!overwrite || UseArchiveNames) || !_changes.TryAdd(name, new(name, before, null)))
            throw new IOException($"目标目录重复或未确认覆盖：{name}");
        _created.Add(name);
        return Directory.CreateDirectory(Path.Combine(Incoming, name)).FullName;
    }

    internal string Stage(string name, string source, bool overwrite = true)
    {
        var path = Create(name, overwrite);
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)) + Path.DirectorySeparatorChar;
        if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || Snapshot(source, _token, path) == null)
            throw new IOException("导入目录无效或包含安装暂存目录。");
        return path;
    }

    // A confirmed update may replace an old bundle A with a differently named B + C.
    internal void Retire(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!string.Equals(Path.GetDirectoryName(full), _root,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new IOException("更新目标不属于当前实例。");
        string name = Path.GetFileName(full);
        ValidateName(name);
        if (_changes.TryGetValue(name, out var existing))
        {
            if (existing.Name != name) throw new IOException("更新目录仅大小写不同，请分批操作。");
            return;
        }
        var before = Snapshot(full, _token) ?? throw new IOException("待更新目录已变化。");
        _changes.Add(name, new(name, before, null));
        _retired.Add(name);
    }

    // A second download may have installed a folder between the preview and
    // acquisition of the instance lease. Never silently overwrite a new target.
    internal static IReadOnlyDictionary<string, string> CaptureApproval(IEnumerable<string> paths, CancellationToken token = default)
    {
        var result = new Dictionary<string, string>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var path in paths)
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            result[full] = Snapshot(full, token) ?? throw new IOException("待覆盖目录已变化，请重新确认。");
        }
        return result;
    }

    internal void RequireApproval(IEnumerable<string> approved, IReadOnlyDictionary<string, string>? previews = null)
    {
        var paths = approved.Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)))
            .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var change in _changes.Values)
        {
            if (change.Before == null) continue;
            string path = Path.Combine(_root, change.Name);
            if (!paths.Contains(path))
                throw new IOException($"检测到未确认覆盖的目录 {change.Name}，请重新检查并安装。");
            if (previews != null && (!previews.TryGetValue(path, out var before) || before != change.Before))
                throw new IOException($"确认后目录 {change.Name} 已变化，请重新检查并安装。");
        }
    }

    private void Write(Receipt receipt)
    {
        string temp = Path.Combine(_session, Guid.NewGuid().ToString("N") + ".tmp");
        using (var file = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, receipt);
            file.Flush(true);
        }
        File.Move(temp, Journal, true);
    }

    internal void Commit(Action<int>? switched = null)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        _closed = true;
        _token.ThrowIfCancellationRequested();
        var changes = _changes.Values.Select(item => item with
        {
            After = Snapshot(Path.Combine(Incoming, item.Name), _token)
        }).ToArray();
        if (changes.Any(c => (c.After != null) != _created.Contains(c.Name)))
            throw new IOException("已暂存的更新目录丢失，请重试。");
        if (changes.All(c => c.After == null)) throw new IOException("没有可安装的 Mod。");
        foreach (var item in changes)
            Match(Path.Combine(_root, item.Name), item.Before, _token);
        var plan = new Receipt(Path.GetFileName(_session), DateTimeOffset.Now, changes, true);
        Write(plan);
        _keep = true;
        try
        {
            int count = 0;
            foreach (var item in changes)
            {
                _token.ThrowIfCancellationRequested();
                var target = Path.Combine(_root, item.Name);
                if (item.Before != null) Directory.Move(target, Path.Combine(Original, item.Name));
                if (item.After != null) Directory.Move(Path.Combine(Incoming, item.Name), target);
                switched?.Invoke(++count);
            }
            _token.ThrowIfCancellationRequested();
            Write(plan with { Pending = false });
        }
        catch (Exception original)
        {
            try { Restore(plan); }
            catch (Exception recovery)
            {
                throw new IOException($"安装未完成，已保留恢复记录，请回滚上次安装。{recovery.Message}", original);
            }
            throw;
        }
    }

    private static void Match(string path, string? expected, CancellationToken token = default)
    {
        if (Snapshot(path, token) != expected)
            throw new IOException($"目录 {Path.GetFileName(path)} 已变化，为保护配置和文件，本次操作已停止。");
    }

    internal static void Rollback(string root, Receipt expected)
    {
        using var transaction = new ModInstallTransaction(root, expected, default);
        transaction.Restore(expected);
    }

    private void Restore(Receipt receipt)
    {
        CheckLink(Original);
        CheckLink(Incoming);
        // Never recursively discard unrecorded files, e.g. manually added backups.
        var allowed = receipt.Changes.Select(c => c.Name).ToHashSet(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFileSystemEntries(_session))
            if (path != Journal && path != Incoming && path != Original &&
                !(Path.GetExtension(path) == ".tmp" && Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _)))
                throw new IOException("恢复记录包含额外文件，请先将其另存。");
        foreach (var folder in new[] { Original, Incoming })
            if (Directory.EnumerateFileSystemEntries(folder).Any(path => !allowed.Contains(Path.GetFileName(path))))
                throw new IOException("备份或暂存目录包含其他文件，已停止回滚。");
        // Validate the entire batch before touching even the first live folder.
        foreach (var item in receipt.Changes)
        {
            string old = Path.Combine(Original, item.Name);
            string staged = Path.Combine(Incoming, item.Name);
            bool saved = Directory.Exists(old);
            bool waiting = Directory.Exists(staged);
            if ((!receipt.Pending && (waiting || saved != (item.Before != null))) ||
                saved && item.Before == null || waiting && item.After == null)
                throw new IOException("恢复目录与安装记录不符。");
            Match(old, saved ? item.Before : null);
            Match(staged, waiting ? item.After : null);
            bool untouched = !saved && item.Before != null;
            if (untouched && item.After != null && !waiting)
                throw new IOException("原始备份缺失，已停止回滚。");
            Match(Path.Combine(_root, item.Name), untouched ? item.Before : waiting ? null : item.After);
        }
        if (!receipt.Pending) Write(receipt with { Pending = true });
        foreach (var item in receipt.Changes.Reverse())
        {
            string old = Path.Combine(Original, item.Name);
            string staged = Path.Combine(Incoming, item.Name);
            string live = Path.Combine(_root, item.Name);
            if (item.After != null && !Directory.Exists(staged)) Directory.Move(live, staged);
            if (Directory.Exists(old)) Directory.Move(old, live);
        }
        // A writer may have kept a file open while its directory was renamed. Never
        // discard a displaced tree that no longer matches the approved installation.
        foreach (var item in receipt.Changes)
            Match(Path.Combine(Incoming, item.Name), item.After);
        File.Delete(Journal);
        _keep = false;
    }

    public void Dispose()
    {
        if (!_keep)
        {
            try { Directory.Delete(_session, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        _keep = true;
        _closed = true;
        _lease.Dispose();
    }
}
