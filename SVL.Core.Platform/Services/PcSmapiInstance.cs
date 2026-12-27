using System.IO.Compression;
using System.Security.Cryptography;

namespace SVL.Core.Platform.Services;

/// <summary>Android Steam 的轻量实例。只允许直属 versions 子目录，Base 由父目录决定，绝不跟随清单里的外部路径。</summary>
public static class PcSmapiInstance
{
    public const string Version = "4.5.2";
    public const string Entry = "StardewModdingAPI.dll";
    private const string Marker = ".svl-steam-base";
    // 仅支持已经适配入口布局的官方托管载荷；上游重新打包时必须先复核再加入。
    private const string PayloadHash = "4DAD351E50661038060EFF7402A3C2A6D7AF8E0F58C89AFBEEAA9E8A282B8E88";
    private const int MaxZip = 64 * 1024 * 1024;

    private static bool Regular(string path, bool directory) =>
        (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) ==
        (directory ? FileAttributes.Directory : 0);

    public static bool IsInstance(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(Path.Combine(path, Marker))) return false;
        try
        {
            var dir = new DirectoryInfo(path);
            return dir.Parent?.Name == "versions" && !dir.Name.StartsWith('.') &&
                Regular(dir.Parent.FullName, true) && Regular(path, true) &&
                Regular(Path.Combine(path, Marker), false) && Regular(Path.Combine(path, Entry), false) &&
                Regular(Path.Combine(path, "smapi-internal"), true) && Regular(Path.Combine(path, "Mods"), true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static string BaseOf(string path) => IsInstance(path)
        ? Directory.GetParent(path)!.Parent!.FullName : path;

    public static string Resolve(string gameRoot, string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.StartsWith('.') || name.IndexOfAny(['/', '\\', ':', '\0']) >= 0)
            throw new InvalidDataException("请选择独立的 SMAPI 实例。");
        var path = Path.Combine(gameRoot, "versions", name);
        if (!IsInstance(path)) throw new IOException("SMAPI 实例缺失、链接或不完整。");
        return path;
    }

    // SMAPI 会遍历 Mods 下的所有 ZIP，甚至会把纯下载缓存报告为 Skipped mod。
    // 桌面及尚未完成的导入保留旧布局。已安装的移动实例把缓存放到 Mods 的同级。
    private const string ArchiveCache = ".svl-downloads";

    public static string DownloadDirectory(string modsPath) =>
        OperatingSystem.IsAndroid() ? MobileDownloadDirectory(modsPath) : Path.Combine(modsPath, "_downloads");

    internal static string MobileDownloadDirectory(string modsPath)
    {
        var legacy = Path.Combine(modsPath, "_downloads");
        var mods = new DirectoryInfo(modsPath);
        if (mods.Name != "Mods" || mods.Parent is not { } parent || !IsInstance(parent.FullName))
            return CheckedCache(legacy);
        var cache = Path.Combine(parent.FullName, ArchiveCache);
        return CheckedCache(Path.Exists(cache) || !Path.Exists(legacy) ? cache : legacy);

        static string CheckedCache(string path)
        {
            if (Path.Exists(path) && !Regular(path, true))
                throw new IOException("实例下载缓存必须是普通目录，不能为链接或文件。");
            return path;
        }
    }

    // 仅迁移 SVL 按项目/文件 ID 命名的纯缓存，整目录改名，不合并、不覆盖、不解压。
    public static bool TryIsolateDownloadCache(string instance)
    {
        if (!IsInstance(instance)) return false;
        var source = Path.Combine(instance, "Mods", "_downloads");
        var target = Path.Combine(instance, ArchiveCache);
        try
        {
            if (!Directory.Exists(source) || !Regular(source, true)) return false;
            var empty = true;
            foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                    !System.Text.RegularExpressions.Regex.IsMatch(entry.Name, @"\Acf-[0-9]+-[0-9]+\.zip\z"))
                    return false;
                empty = false;
            }
            if (empty) Directory.Delete(source, recursive: false);
            else if (!Path.Exists(target)) Directory.Move(source, target);
            else return false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // 旧版安装器可能遗留空 _staging；仅处理已验证的实例，不删除任何事务备份。
    public static bool TryRemoveEmptyStaging(string instance)
    {
        if (!IsInstance(instance)) return false;
        var path = Path.Combine(instance, "Mods", "_staging");
        try
        {
            if (!Directory.Exists(path) || !Regular(path, true)) return false;
            Directory.Delete(path, recursive: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static string Install(string gameRoot, string zipPath, string? instanceName = null)
    {
        if (instanceName is not null && (string.IsNullOrWhiteSpace(instanceName) ||
            instanceName != instanceName.Trim() || instanceName.StartsWith('.') ||
            instanceName.IndexOfAny(['/', '\\', ':', '\0', '<', '>', '"', '|', '?', '*']) >= 0))
            throw new InvalidDataException("实例名称无效。");
        if (!Directory.Exists(gameRoot) || !Directory.Exists(Path.Combine(gameRoot, "Content")) ||
            !File.Exists(Path.Combine(gameRoot, "Stardew Valley.dll")) ||
            !Regular(gameRoot, true) || !Regular(Path.Combine(gameRoot, "Content"), true) ||
            !Regular(Path.Combine(gameRoot, "Stardew Valley.dll"), false))
            throw new IOException("需要已安装的 Steam Base。");
        using var file = File.OpenRead(zipPath);
        if (file.Length > MaxZip) throw new InvalidDataException("安装包过大。");
        using var payload = ReadPayload(file, true);
        if (Convert.ToHexString(SHA256.HashData(payload)) != PayloadHash)
            throw new InvalidDataException("此安装包不是已适配的 SMAPI 4.5.2 官方载荷。");
        payload.Position = 0;
        using var archive = new ZipArchive(payload, ZipArchiveMode.Read);
        var versions = Path.Combine(gameRoot, "versions");
        Directory.CreateDirectory(versions);
        if (!Regular(versions, true)) throw new IOException("版本目录不能是链接。");
        // 同一文件系统内发布，私有目录不能跨分区移动。
        var stage = Directory.CreateDirectory(Path.Combine(versions, ".install-" + Guid.NewGuid().ToString("N")));
        try
        {
            foreach (var entry in archive.Entries)
            {
                var key = entry.FullName;
                if (key != Entry && !(key.StartsWith("smapi-internal/", StringComparison.Ordinal) &&
                    (key.EndsWith(".json", StringComparison.Ordinal) || key.EndsWith(".dll", StringComparison.Ordinal))))
                    continue;
                if (key.Contains('\\') || key.Split('/').Any(s => s is "" or "." or ".."))
                    throw new InvalidDataException("无效的安装包文件名。");
                var target = Path.Combine(stage.FullName, key);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target);
            }
            Directory.CreateDirectory(Path.Combine(stage.FullName, "Mods"));
            File.WriteAllText(Path.Combine(stage.FullName, "smapi-internal", "config.user.json"),
                """{"CheckForUpdates":false,"CheckContentIntegrity":false,"ListenForConsoleInput":false,"FixHarmony":false,"ConsoleColorScheme":"DarkBackground"}""");
            File.WriteAllText(Path.Combine(stage.FullName, Marker), Version);
            var targetName = instanceName ?? "SMAPI " + Version;
            var path = Path.Combine(versions, targetName);
            if (instanceName is not null && (Directory.Exists(path) || File.Exists(path)))
                throw new IOException("实例名称已存在，请使用其他名称。");
            if (instanceName is null)
                for (var i = 2; Directory.Exists(path) || File.Exists(path); i++)
                    path = Path.Combine(versions, $"{targetName} ({i})");
            Directory.Move(stage.FullName, path);
            return path;
        }
        finally
        {
            if (Directory.Exists(stage.FullName)) Directory.Delete(stage.FullName, true);
        }
    }

    public static bool IsOfficialArchive(string zipPath)
    {
        try
        {
            using var file = File.OpenRead(zipPath);
            if (file.Length > MaxZip) return false;
            using var payload = ReadPayload(file, true);
            return Convert.ToHexString(SHA256.HashData(payload)) == PayloadHash;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static MemoryStream ReadPayload(Stream file, bool allowWrapper)
    {
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        var matches = zip.Entries.Where(e => ("/" + e.FullName).EndsWith(
            "/internal/linux/install.dat", StringComparison.OrdinalIgnoreCase)).ToArray();
        var nested = matches.Length == 0 && allowWrapper;
        if (nested) matches = zip.Entries.Where(e => e.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1 || matches[0].Length is <= 0 or > MaxZip)
            throw new InvalidDataException("请选择 SMAPI 4.5.2 官方安装 ZIP（支持双层压缩）。");
        using var input = matches[0].Open();
        var bytes = new byte[(int)matches[0].Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new InvalidDataException("安装包大小不一致。");
        var stream = new MemoryStream(bytes, writable: false);
        if (!nested) return stream;
        using (stream) return ReadPayload(stream, false);
    }
}
