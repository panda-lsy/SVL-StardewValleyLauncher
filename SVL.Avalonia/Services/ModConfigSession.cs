using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SVL.Avalonia.Services;

// Only operates on the selected instance's Mod. Never open a path supplied by
// a config value and never load the Mod's assemblies to discover its settings.
internal sealed class ModConfigSession
{
    private readonly string _root, _directory, _id, _path, _history, _backup;
    private readonly byte[] _original;
    private readonly byte[] _manifest;
    private readonly byte[]? _schema;
    internal ModConfigDocument Document { get; }
    internal bool CanRestore { get; }

    internal ModConfigSession(string root, string directory, string uniqueId)
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        _id = uniqueId;
        _path = Path.Combine(_directory, "config.json");
        _history = Path.Combine(Path.GetDirectoryName(_root)!, $".{Path.GetFileName(_root)}.svl-config");
        _manifest = ValidateIdentity();
        _original = ReadFile(_path, ModConfigDocument.MaxBytes);
        Document = new ModConfigDocument(_original);
        var content = Path.Combine(_directory, "content.json");
        if (File.Exists(content))
        {
            try
            {
                var metadata = ReadFile(content, 2 * ModConfigDocument.MaxBytes);
                Document.UseContentPatcherSchema(metadata);
                if (Document.Fields.Any(f => f.Choices.Length > 0)) _schema = SHA256.HashData(metadata);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                // Optional schema. Never evaluate the content pack or require it to edit config.json.
            }
        }
        string key = Path.GetRelativePath(_root, _directory) + "\0" + _id + "\0" + Convert.ToHexString(_manifest);
        _backup = Path.Combine(_history, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".bak");
        try { CanRestore = ReadBackup() != null; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            CanRestore = false;
        }
    }

    private static void RejectLink(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("为保护原文件，不能编辑链接目录或链接文件。");
    }

    private static byte[] ReadFile(string path, int limit)
    {
        RejectLink(path);
        using var input = File.OpenRead(path);
        if (input.Length <= 0 || input.Length > limit) throw new InvalidDataException("文件为空或超过编辑器大小限制。");
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new IOException("文件读取期间发生变化。");
        return bytes;
    }

    private byte[] ValidateIdentity()
    {
        string relative = Path.GetRelativePath(_root, _directory);
        if (Path.IsPathRooted(relative) || relative is "." or ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar) ||
            string.IsNullOrWhiteSpace(_id)) throw new IOException("当前 Mod 不在所选实例内或缺少身份信息。");
        string path = _root;
        RejectLink(path);
        foreach (string part in relative.Split(Path.DirectorySeparatorChar))
        {
            path = Path.Combine(path, part);
            RejectLink(path);
        }
        byte[] bytes = ReadFile(Path.Combine(path, "manifest.json"), ModConfigDocument.MaxBytes);
        using var manifest = JsonDocument.Parse(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'),
            new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var ids = manifest.RootElement.ValueKind == JsonValueKind.Object
            ? manifest.RootElement.EnumerateObject().Where(p =>
                p.Name.Replace("_", "").Equals("UniqueID", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray()
            : [];
        if (ids.Length != 1 || ids[0].Value.ValueKind != JsonValueKind.String ||
            !_id.Equals(ids[0].Value.GetString(), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Mod 身份已变化，请刷新列表。");
        if (!File.Exists(_path)) throw new IOException("未找到 config.json。部分 Mod 需要先启动游戏一次，退出后再打开配置。");
        return SHA256.HashData(bytes);
    }

    // A crash between the config replacement and backup promotion leaves a
    // complete pending snapshot. Only a snapshot for the live bytes can match.
    private string Pending => _backup + ".pending";
    private byte[]? ReadBackup() => ReadSnapshot(Pending) ?? ReadSnapshot(_backup);

    private byte[]? ReadSnapshot(string path)
    {
        if (!Directory.Exists(_history)) return null;
        RejectLink(_history);
        if (!File.Exists(path)) return null;
        var bytes = ReadFile(path, ModConfigDocument.MaxBytes + 64);
        if (bytes.Length <= 64 || !bytes.AsSpan(0, 32).SequenceEqual(SHA256.HashData(_original)) ||
            !bytes.AsSpan(32, 32).SequenceEqual(SHA256.HashData(bytes.AsSpan(64)))) return null;
        return bytes[64..];
    }

    private void EnsureUnchanged()
    {
        if (!_manifest.SequenceEqual(ValidateIdentity()) || !_original.SequenceEqual(ReadFile(_path, ModConfigDocument.MaxBytes)))
            throw new IOException("配置或 Mod 已被其他程序修改，请关闭后重新打开。");
        if (_schema != null && !_schema.SequenceEqual(SHA256.HashData(
            ReadFile(Path.Combine(_directory, "content.json"), 2 * ModConfigDocument.MaxBytes))))
            throw new IOException("配置选项已变化，请重新打开。");
        if (File.GetAttributes(_path).HasFlag(FileAttributes.ReadOnly)) throw new IOException("配置文件为只读。");
    }

    private static void Flush(string path, params byte[][] parts)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        foreach (var part in parts) stream.Write(part);
        stream.Flush(true);
    }

    // Share the install lock so updates, rollbacks and writes cannot cross.
    // Keep one reversible snapshot outside Mods. A mismatched snapshot is never offered.
    internal ModConfigSession Save(IReadOnlyList<string>? values, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        EnsureUnchanged();
        using var lease = new ModInstallTransaction(_root, token);
        byte[] output = values == null
            ? ReadBackup() ?? throw new IOException("没有与当前配置匹配的备份。")
            : Document.Render(values);
        if (output.SequenceEqual(_original)) return this;
        _ = new ModConfigDocument(output);
        Directory.CreateDirectory(_history);
        RejectLink(_history);
        if (File.Exists(_backup)) RejectLink(_backup);
        var backup = Path.Combine(lease.Workspace, "prior");
        var staged = Path.Combine(lease.Workspace, "edited");
        Flush(backup, SHA256.HashData(output), SHA256.HashData(_original), _original);
        Flush(staged, output);
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsAndroid())
        {
            File.SetUnixFileMode(backup, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.SetUnixFileMode(staged, File.GetUnixFileMode(_path));
        }
        EnsureUnchanged();
        token.ThrowIfCancellationRequested();
        if (File.Exists(Pending))
        {
            RejectLink(Pending);
            if (ReadSnapshot(Pending) != null) File.Move(Pending, _backup, true);
        }
        // Preserve the last usable backup if replacing the config fails, e.g.
        // when another process holds it open. Never discard a committed edit.
        File.Move(backup, Pending, true);
        try
        {
            token.ThrowIfCancellationRequested();
            File.Move(staged, _path, true);
        }
        catch
        {
            // The pending target hash differs from the unchanged live bytes.
            try { File.Delete(Pending); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
        try { File.Move(Pending, _backup, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // ReadBackup can recover this committed snapshot on reopen.
        }
        return new ModConfigSession(_root, _directory, _id);
    }
}
