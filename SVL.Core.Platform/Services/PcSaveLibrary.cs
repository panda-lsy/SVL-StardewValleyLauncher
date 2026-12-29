using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml;
using static SVL.Core.Platform.Services.PcSaveArchive;

namespace SVL.Core.Platform.Services;

public sealed record PcFarm(string Slot, string Description, bool Exists, bool Valid, bool HasYesterday);
public sealed record PcSaveBackup(string Slot, string FileName, string Kind, DateTime CreatedUtc, long Bytes);
public enum FarmDifference { Added, Identical, IncomingNewer, LocalNewer, SameDay, Unknown }
public sealed record PcSavePreview(string Slot, string Description, bool Overwrites,
    bool Identical = false, string? CurrentDescription = null, FarmDifference Difference = FarmDifference.Added)
{
    public bool Risk => Difference is FarmDifference.LocalNewer or FarmDifference.SameDay or FarmDifference.Unknown;
    public string Comparison => Difference switch
    {
        FarmDifference.IncomingNewer => "收到的存档游戏日期更晚。",
        FarmDifference.LocalNewer => "本机进度更靠后，覆盖会回退游戏日期。",
        FarmDifference.SameDay => "两端游戏日期相同，但文件内容不同，可能存在两份独立进度。",
        FarmDifference.Unknown => "无法可靠判断新旧，请先核对角色、进度和 Mod 环境。",
        FarmDifference.Identical => "存档内容相同。",
        _ => "本机尚无这个农场。"
    };
}

/// <summary>
/// One library per PC save pool, not per SMAPI instance. The Android game process
/// keeps the same exclusive lease as the manager until it terminates.
/// </summary>
public sealed class PcSaveLibrary : IDisposable
{
    public static string GameDataPath
    {
        get
        {
            var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "StardewValley");
            if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return appData;
            var config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "StardewValley");
            return Directory.Exists(Path.Combine(config, "Saves")) || !Directory.Exists(Path.Combine(appData, "Saves"))
                ? config : appData;
        }
    }
    public const int AutoLimit = 5;
    public string? AppliedSlot { get; private set; }
    private readonly string saves, vault, stage, pending;
    private readonly FileStream lease;
    private readonly Func<bool>? gameRunning;
    private PcSavePreview? prepared;
    private string? preparedHash, liveHash;

    public PcSaveLibrary(string gameDataPath, Func<bool>? gameRunning = null)
    {
        this.gameRunning = gameRunning;
        EnsureGameClosed();
        if (!Path.IsPathFullyQualified(gameDataPath)) throw new IOException("无法定位游戏存档目录。");
        saves = Path.Combine(gameDataPath, "Saves");
        vault = Path.Combine(gameDataPath, "SVL-Backups");
        stage = Path.Combine(vault, ".stage");
        pending = Path.Combine(vault, ".pending");
        CheckPath(saves);
        lease = OpenLease(gameDataPath, vault);
        try
        {
            CheckPath(stage);
            CheckPath(pending);
            Recover();
            ClearStage();
        }
        catch { lease.Dispose(); throw; }
    }

    // Mod maintenance needs mutual exclusion with a running game, but must not
    // open the library, replay a pending save restore or discard a staged import.
    public static IDisposable AcquireGameLock(string gameDataPath, Func<bool>? gameRunning = null)
    {
        if (gameRunning?.Invoke() == true) throw new IOException("请先退出游戏再操作 Mod。");
        if (!Path.IsPathFullyQualified(gameDataPath)) throw new IOException("无法定位游戏数据目录。");
        return OpenLease(gameDataPath, Path.Combine(gameDataPath, "SVL-Backups"));
    }

    private static FileStream OpenLease(string gameDataPath, string vault)
    {
        CheckPath(gameDataPath);
        CheckPath(vault);
        Directory.CreateDirectory(vault);
        string lockFile = Path.Combine(vault, ".lock");
        CheckPath(lockFile);
        try { return File.Open(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException e) { throw new IOException("无法锁定存档。请先退出游戏或等待存档操作完成，再重试。", e); }
    }

    private void EnsureGameClosed()
    {
        if (gameRunning?.Invoke() == true)
            throw new IOException("检测到星露谷或 SMAPI 正在运行，请退出游戏后再操作存档。");
    }

    private void RequireLease() => ObjectDisposedException.ThrowIf(!lease.CanRead, this);
    public void Dispose()
    {
        if (!lease.CanRead) return;
        try { ClearStage(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* retry on next open */ }
        finally { lease.Dispose(); }
    }

    private string AutoDisabled => Path.Combine(vault, ".auto-disabled");
    public bool AutoEnabled
    {
        get { RequireLease(); return !File.Exists(AutoDisabled); }
        set
        {
            RequireLease();
            CheckPath(AutoDisabled);
            if (value) File.Delete(AutoDisabled);
            else File.WriteAllText(AutoDisabled, "");
        }
    }

    private static IEnumerable<string> Slots(string parent) => Directory.Exists(parent)
        ? Directory.EnumerateDirectories(parent).Select(p => Path.GetFileName(p)!).Where(IsSlot) : [];

    private static bool TryDescribe(string directory, bool yesterday, out string description)
    {
        try { description = Describe(directory, yesterday); return true; }
        catch (Exception e) when (e is IOException or XmlException or InvalidDataException or UnauthorizedAccessException)
        {
            description = "主文件或角色信息异常，可从历史备份恢复";
            return false;
        }
    }

    public IReadOnlyList<PcFarm> Farms()
    {
        RequireLease();
        var farms = new List<PcFarm>();
        foreach (string slot in Slots(saves).Union(Slots(vault)).Order(StringComparer.Ordinal))
        {
            var folder = Path.Combine(saves, slot);
            if (Directory.Exists(folder))
            {
                var valid = TryDescribe(folder, false, out var description);
                farms.Add(new(slot, description, true, valid, TryDescribe(folder, true, out _)));
            }
            else if (Backups(slot).Count > 0)
                farms.Add(new(slot, "当前存档缺失，可从历史备份恢复", false, false, false));
        }
        return farms;
    }

    private static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private string History(string slot)
    {
        RequireLease();
        CheckSlot(slot);
        string history = Path.Combine(vault, slot);
        CheckPath(history);
        return history;
    }

    public IReadOnlyList<PcSaveBackup> Backups(string slot)
    {
        string history = History(slot);
        var result = new List<PcSaveBackup>();
        if (!Directory.Exists(history)) return result;
        foreach (string path in Directory.EnumerateFiles(history, "*.zip"))
        {
            var fields = Path.GetFileNameWithoutExtension(path).Split('-');
            if (fields.Length != 4 || fields[1] is not ("auto" or "manual" or "safety") ||
                fields[2].Length != 64 || fields[3].Length != 64 ||
                !DateTime.TryParseExact(fields[0], "yyyyMMddHHmmssfffffff", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)) continue;
            CheckPath(path);
            result.Add(new(slot, Path.GetFileName(path), fields[1], time, new FileInfo(path).Length));
        }
        return result.OrderByDescending(x => x.CreatedUtc).ToArray();
    }

    private string VerifiedPath(PcSaveBackup item)
    {
        var known = Backups(item.Slot).FirstOrDefault(x => x == item)
            ?? throw new IOException("备份文件已更新，请刷新列表。");
        var path = Path.Combine(History(item.Slot), known.FileName);
        if (Digest(path) != Path.GetFileNameWithoutExtension(known.FileName).Split('-')[3])
            throw new InvalidDataException("备份校验失败，请选择其他时间点。");
        return path;
    }

    private string ReminderOff => Path.Combine(vault, ".no-sync-reminder");
    private string Baseline => Path.Combine(vault, ".before-play");
    public bool RemindAfterGame
    {
        get { RequireLease(); return !File.Exists(ReminderOff); }
        set
        {
            RequireLease();
            CheckPath(ReminderOff);
            if (value) File.Delete(ReminderOff);
            else { File.WriteAllText(ReminderOff, ""); File.Delete(Baseline); }
        }
    }

    // Survives an Android game process exit or SVL closing itself after desktop launch.
    // Consume only under the normal save lease, never while another process is playing.
    public static bool HasSession(string gameDataPath) =>
        File.Exists(Path.Combine(gameDataPath, "SVL-Backups", ".before-play"));

    public IReadOnlyList<string> TakeChangedFarms()
    {
        RequireLease();
        EnsureGameClosed();
        CheckPath(Baseline);
        if (!RemindAfterGame || !File.Exists(Baseline)) return [];
        var before = File.ReadAllLines(Baseline).ToHashSet(StringComparer.Ordinal);
        var changed = new List<string>();
        foreach (var slot in Slots(saves))
        {
            string folder = Path.Combine(saves, slot);
            if (!before.Contains(Fingerprint(folder) + slot) && TryDescribe(folder, false, out _))
                changed.Add(slot);
        }
        File.Delete(Baseline);
        return changed;
    }

    public int BeforeGame()
    {
        EnsureGameClosed();
        bool backup = AutoEnabled, remind = RemindAfterGame;
        if (!backup && !remind) return 0;
        var baseline = new List<string>();
        int count = 0;
        foreach (var slot in Slots(saves))
        {
            var folder = Path.Combine(saves, slot);
            CheckPath(folder);
            var hash = Fingerprint(folder);
            if (remind) baseline.Add(hash + slot);
            if (!backup) continue;
            var previous = Backups(slot).FirstOrDefault(b => b.Kind == "auto");
            if (previous != null && previous.FileName.Split('-')[2] == hash)
            {
                try { VerifiedPath(previous); continue; }
                catch (InvalidDataException) { /* Replace the corrupt copy. */ }
            }
            // Do not parse unchanged saves twice per launch, or rotate out known-good
            // history if the game was interrupted mid-save.
            if (!TryDescribe(folder, false, out _)) continue;
            Create(slot, "auto", hash);
            count++;
            foreach (var old in Backups(slot).Where(b => b.Kind == "auto").Skip(AutoLimit))
                File.Delete(Path.Combine(History(slot), old.FileName));
        }
        if (remind)
        {
            var tmp = Path.Combine(vault, ".session-" + Guid.NewGuid().ToString("N"));
            try
            {
                File.WriteAllLines(tmp, baseline);
                File.Move(tmp, Baseline, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { System.Diagnostics.Trace.WriteLine("无法记录存档提醒，本次仍可正常启动。"); }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }
        return count;
    }

    public PcSaveBackup Backup(string slot) => Create(slot, "manual");

    // A temporary transfer snapshot must not accumulate entries in manual backup history.
    public void WriteTransfer(string slot, string destination) => WriteTransfer(slot, destination, default);

    public void WriteTransfer(string slot, string destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RequireLease();
        EnsureGameClosed();
        CheckSlot(slot);
        string folder = Path.Combine(saves, slot);
        Describe(folder);
        bool created = false;
        try
        {
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            created = true;
            string hash;
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                hash = Fingerprint(folder, zip, token, reproducible: true);
            if (hash != Fingerprint(folder, token: token)) throw new IOException("打包期间存档发生变化，请重试。");
            token.ThrowIfCancellationRequested();
        }
        catch
        {
            if (created) File.Delete(destination);
            throw;
        }
    }

    private PcSaveBackup Create(string slot, string kind, string? expected = null)
    {
        EnsureGameClosed();
        string history = History(slot);
        string folder = Path.Combine(saves, slot);
        if (kind == "manual") Describe(folder);
        Directory.CreateDirectory(history);
        string temp = Path.Combine(history, ".writing");
        CheckPath(temp);
        try
        {
            string hash;
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
                    hash = Fingerprint(folder, zip);
                file.Flush(true);
            }
            if (hash != (expected ?? Fingerprint(folder)))
                throw new IOException("备份期间存档有变化，操作已取消。");
            var time = DateTime.UtcNow;
            var stamp = time.ToString("yyyyMMddHHmmssfffffff", CultureInfo.InvariantCulture);
            string fileName = $"{stamp}-{kind}-{hash}-{Digest(temp)}.zip";
            var bytes = new FileInfo(temp).Length;
            File.Move(temp, Path.Combine(history, fileName));
            return new(slot, fileName, kind, time, bytes);
        }
        finally { File.Delete(temp); }
    }

    public void Export(PcSaveBackup item, string destination, bool replaceConfirmed = false)
    {
        string source = VerifiedPath(item);
        var path = Path.GetFullPath(destination);
        foreach (var parent in new[] { saves, vault })
            if (path.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("请将文件导出到存档与备份目录之外。");
        if (!replaceConfirmed)
        {
            File.Copy(source, path, overwrite: false);
            return;
        }
        if (!string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase))
            throw new IOException("请选择 ZIP 文件名。");
        for (var directory = Directory.GetParent(path); directory != null; directory = directory.Parent)
            CheckPath(directory.FullName);
        CheckPath(path);
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".svl-{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(source, temp);
            if (Digest(temp) != Digest(source)) throw new IOException("导出结果校验失败。");
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    public PcSavePreview PreviewBackup(PcSaveBackup item)
    {
        string source = VerifiedPath(item);
        return Prepare(source, item.Slot, item.FileName.Split('-')[2]);
    }

    public PcSavePreview PreviewImport(string file) => Prepare(file, null, null);

    private void ClearStage()
    {
        prepared = null;
        preparedHash = null;
        liveHash = null;
        if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
    }

    private PcSavePreview Prepare(string file, string? expectedSlot, string? hash)
    {
        RequireLease();
        ClearStage();
        Directory.CreateDirectory(stage);
        var slot = Extract(file, stage);
        if (expectedSlot != null && expectedSlot != slot) throw new InvalidDataException("备份与农场不匹配。");
        return ValidateStage(slot, hash);
    }

    public PcSavePreview PreviewYesterday(string slot)
    {
        RequireLease();
        CheckSlot(slot);
        ClearStage();
        var current = Path.Combine(saves, slot);
        Describe(current, true);
        var folder = Path.Combine(stage, slot);
        Directory.CreateDirectory(folder);
        // Preserve ancillary files. Only the two vanilla XML files have _old versions.
        Fingerprint(current);
        foreach (var file in Directory.EnumerateFiles(current, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(folder, Path.GetRelativePath(current, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        foreach (string name in new[] { slot, "SaveGameInfo" })
            File.Copy(Path.Combine(folder, name + "_old"), Path.Combine(folder, name), true);
        return ValidateStage(slot, null);
    }

    private PcSavePreview ValidateStage(string slot, string? expected)
    {
        var folder = Path.Combine(stage, slot);
        var incoming = Inspect(folder);
        var hash = Fingerprint(folder);
        if (expected != null && expected != hash) throw new InvalidDataException("解压后内容与备份不一致。");
        preparedHash = hash;
        var live = Path.Combine(saves, slot);
        liveHash = Directory.Exists(live) ? Fingerprint(live) : null;
        string? current = null;
        int? localDay = null;
        if (liveHash != null)
        {
            try { (current, localDay) = Inspect(live); }
            catch (Exception e) when (e is IOException or XmlException or InvalidDataException or UnauthorizedAccessException)
            { current = "主文件或角色信息异常"; }
        }
        var difference = liveHash == null ? FarmDifference.Added :
            liveHash == hash ? FarmDifference.Identical :
            localDay == null || incoming.Day == null ? FarmDifference.Unknown :
            incoming.Day > localDay ? FarmDifference.IncomingNewer :
            incoming.Day < localDay ? FarmDifference.LocalNewer : FarmDifference.SameDay;
        return prepared = new(slot, incoming.Description, liveHash != null, liveHash == hash, current, difference);
    }

    // Only the exact preview shown under this lease can be committed, once.
    public void Apply(PcSavePreview preview)
    {
        RequireLease();
        if (!ReferenceEquals(prepared, preview) || preview == null) throw new InvalidOperationException("请先重新预览存档。");
        prepared = null;
        EnsureGameClosed();
        string slot = preview.Slot;
        var folder = Path.Combine(stage, slot);
        var live = Path.Combine(saves, slot);
        var original = Path.Combine(pending, slot);
        CheckPath(saves);
        CheckPath(live);
        CheckPath(pending);
        CheckPath(stage);
        if (preview.Overwrites != Directory.Exists(live) || Fingerprint(folder) != preparedHash)
            throw new IOException("存档已发生变化，请刷新后重试。");
        Directory.CreateDirectory(saves);
        if (preview.Overwrites)
        {
            // Preserve even broken XML so a recovery never discards the user's original files.
            var backup = Create(slot, "safety", liveHash);
            VerifiedPath(backup);
            EnsureGameClosed();
            if (Fingerprint(live) != liveHash) throw new IOException("存档在确认后发生变化，已取消替换。");
            Directory.CreateDirectory(pending);
            Directory.Move(live, original);
        }
        try { Directory.Move(folder, live); }
        catch
        {
            if (preview.Overwrites && !Directory.Exists(live)) Directory.Move(original, live);
            throw;
        }
        AppliedSlot = slot;
        if (preview.Overwrites) Directory.Delete(original, recursive: true);
    }

    private void Recover()
    {
        if (!Directory.Exists(pending)) return;
        foreach (var original in Directory.GetDirectories(pending))
        {
            string slot = Path.GetFileName(original);
            CheckSlot(slot);
            CheckPath(original);
            string live = Path.Combine(saves, slot);
            CheckPath(live);
            if (!Directory.Exists(live))
            {
                Directory.CreateDirectory(saves);
                Directory.Move(original, live);
            }
            else
            {
                // The second rename completed. Retain the safety ZIP before removing the duplicate.
                var copy = Backups(slot).FirstOrDefault(x => x.Kind == "safety")
                    ?? throw new IOException("检测到未完成的恢复，缺少保护备份。");
                VerifiedPath(copy);
                Directory.Delete(original, recursive: true);
            }
        }
    }
}
