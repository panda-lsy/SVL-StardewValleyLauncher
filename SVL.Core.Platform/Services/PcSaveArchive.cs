using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;

namespace SVL.Core.Platform.Services;

/// <summary>One PC farm per ZIP. Never deserialize game types or instantiate Mod objects here.</summary>
internal static class PcSaveArchive
{
    private const int MaxFiles = 4096;
    private const long MaxBytes = 512L * 1024 * 1024;
    private const int MaxDepth = 16;

    internal static bool IsSlot(string value)
    {
        int split = value.LastIndexOf('_');
        return split > 0 && split < value.Length - 1 && value.Length <= 120 &&
               value.AsSpan(split + 1).IndexOfAnyExceptInRange('0', '9') < 0 && SafePart(value);
    }

    private static bool SafePart(string value)
    {
        if (value is "" or "." or ".." || value.Length > 240 || value.EndsWith('.') || value.EndsWith(' ') ||
            value.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 || value.Any(char.IsControl))
            return false;
        // A portable Android ZIP may later be restored on Windows.
        string stem = value.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "AUX" or "NUL" or "PRN" or "CONIN$" or "CONOUT$") &&
               !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                 stem.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(stem[3]));
    }

    internal static void CheckSlot(string slot)
    {
        if (!IsSlot(slot)) throw new InvalidDataException("存档目录应为「角色名_数字」。");
    }

    internal static void CheckPath(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("存档目录含链接，已停止操作。");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    // Fingerprint every file, including Mod sidecars and the vanilla previous-day pair.
    internal static string Fingerprint(string directory, ZipArchive? output = null, CancellationToken token = default,
        bool reproducible = false)
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long remaining = MaxBytes;
        void Walk(string current, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > MaxDepth) throw new InvalidDataException("存档子目录过深。");
            CheckPath(current);
            foreach (var path in Directory.EnumerateFileSystemEntries(current))
            {
                token.ThrowIfCancellationRequested();
                CheckPath(path);
                if (!SafePart(Path.GetFileName(path)) || !seen.Add(path) || seen.Count > MaxFiles)
                    throw new InvalidDataException("存档文件名冲突、无效或条目过多。");
                if (Directory.Exists(path)) Walk(path, depth + 1);
                else paths.Add(path);
            }
        }
        Walk(directory, 0);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        foreach (var path in paths.Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(directory, path).Replace('\\', '/');
            using var source = File.OpenRead(path);
            long length = source.Length;
            if ((remaining -= length) < 0) throw new InvalidDataException("单个存档不能超过 512 MiB。");
            digest.AppendData(Encoding.UTF8.GetBytes(relative + "\0"));
            digest.AppendData(BitConverter.GetBytes(length));
            var item = output?.CreateEntry(Path.GetFileName(directory) + "/" + relative, CompressionLevel.Fastest);
            // Transfer snapshots must remain byte-identical after a restart. Leave regular backups unchanged.
            if (reproducible && item != null)
                item.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using var entry = item?.Open();
            int n;
            while ((n = source.Read(buffer)) > 0)
            {
                token.ThrowIfCancellationRequested();
                if ((length -= n) < 0) throw new IOException("存档在备份时发生变化。");
                digest.AppendData(buffer.AsSpan(0, n));
                entry?.Write(buffer, 0, n);
            }
            if (length != 0) throw new IOException("存档在备份时发生变化。");
        }
        return Convert.ToHexString(digest.GetHashAndReset());
    }

    // Extract only into an empty, private staging directory. Reject collisions across operating systems.
    internal static string Extract(string archive, string stage)
    {
        using var file = File.OpenRead(archive);
        if (file.Length > MaxBytes + 8 * 1024 * 1024) throw new InvalidDataException("存档压缩包过大。");
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        if (zip.Entries.Count is 0 or > MaxFiles) throw new InvalidDataException("压缩包为空或文件过多。");
        string? slot = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long remaining = MaxBytes;
        byte[] buffer = new byte[65536];
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            var folder = name.EndsWith('/');
            var parts = (folder ? name[..^1] : name).Split('/');
            if (parts.Length > MaxDepth + 2 || parts.Any(x => !SafePart(x)) ||
                !seen.Add(name.TrimEnd('/')) || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("压缩包内有不安全的路径、链接或重复文件。");
            slot ??= parts[0];
            CheckSlot(slot);
            if (slot != parts[0] || (!folder && parts.Length == 1))
                throw new InvalidDataException("每个 ZIP 只能包含一个完整的农场文件夹。");
            if (folder) continue;
            if ((remaining -= entry.Length) < 0) throw new InvalidDataException("解压内容超过 512 MiB。");
            string target = Path.Combine(stage, Path.Combine(parts));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var source = entry.Open();
            using var dest = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            long left = entry.Length;
            int n;
            while ((n = source.Read(buffer)) > 0)
            {
                if ((left -= n) < 0) throw new InvalidDataException("解压大小与声明不符。");
                dest.Write(buffer, 0, n);
            }
            if (left != 0) throw new InvalidDataException("存档文件不完整。");
            dest.Flush(true);
        }
        return slot!;
    }

    internal static string Describe(string directory, bool yesterday = false)
        => Inspect(directory, yesterday).Description;

    internal static (string Description, int? Day) Inspect(string directory, bool yesterday = false)
    {
        string suffix = yesterday ? "_old" : "";
        string slot = Path.GetFileName(directory);
        CheckPath(directory);
        var farmer = ReadFields(Path.Combine(directory, "SaveGameInfo" + suffix), "Farmer");
        var game = ReadFields(Path.Combine(directory, slot + suffix), "SaveGame");
        if (string.IsNullOrWhiteSpace(farmer.Name) || game.Name != farmer.Name ||
            (!string.IsNullOrEmpty(farmer.Farm) && !string.IsNullOrEmpty(game.Farm) && farmer.Farm != game.Farm))
            throw new InvalidDataException("角色信息和主存档不匹配。");
        return ($"{farmer.Farm} · {farmer.Name}  {game.Date}".Trim(), game.Day);
    }

    private static (string? Name, string? Farm, string Date, int? Day) ReadFields(string path, string root)
    {
        CheckPath(path);
        using var source = File.OpenRead(path);
        using var reader = XmlReader.Create(source, new XmlReaderSettings
        {
            CloseInput = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxBytes
        });
        if (reader.MoveToContent() != XmlNodeType.Element || reader.LocalName != root)
            throw new InvalidDataException("无法识别存档 XML。");
        string? name = null, farm = null, season = null, day = null, year = null;
        bool player = root == "Farmer";
        int depth = player ? 1 : 2;
        while (reader.Read())
        {
            if (reader.Depth == 1 && root == "SaveGame")
                player = reader.NodeType == XmlNodeType.Element && reader.LocalName == "player";
            if (reader.NodeType != XmlNodeType.Element) continue;
            if (player && reader.Depth == depth)
            {
                if (reader.LocalName == "name") name = reader.ReadString();
                else if (reader.LocalName == "farmName") farm = reader.ReadString();
            }
            else if (reader.Depth == 1 && root == "SaveGame")
            {
                if (reader.LocalName == "dayOfMonth") day = reader.ReadString();
                else if (reader.LocalName == "year") year = reader.ReadString();
                else if (reader.LocalName == "currentSeason") season = reader.ReadString();
            }
        }
        if (name?.Length > 128 || farm?.Length > 128 || season?.Length > 20 || day?.Length > 8 || year?.Length > 8)
            throw new InvalidDataException("存档信息过长。");
        season = season switch { "spring" => "春", "summer" => "夏", "fall" => "秋", "winter" => "冬", _ => season };
        var index = season switch { "春" => 0, "夏" => 1, "秋" => 2, "冬" => 3, _ => -1 };
        int? ordinal = index >= 0 && int.TryParse(year, out int y) && y is > 0 and <= 999999 &&
            int.TryParse(day, out int d) && d is >= 1 and <= 28 ? (y * 4 + index) * 28 + d : null;
        return (name, farm, year != null && day != null ? $"第 {year} 年 {season} {day} 日" : "", ordinal);
    }
}
