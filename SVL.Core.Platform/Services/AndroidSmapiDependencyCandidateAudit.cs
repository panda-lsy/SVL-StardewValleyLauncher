using System.Security.Cryptography;

namespace SVL.Core.Platform.Services;

public sealed record AndroidSmapiDependencyCandidatePin(string FileName,
    AndroidSmapiAssemblyReference Identity, string Sha256);

/// <summary>
/// Validates explicitly pinned managed dependency candidates, without loading them or
/// writing to the active runtime. The caller must independently establish the provenance
/// of each pin; a matching hash is not a proof of publisher trust or ABI compatibility.
/// </summary>
public static class AndroidSmapiDependencyCandidateAudit
{
    public static AndroidSmapiHostDependencyReport Inspect(string directory,
        IReadOnlyList<AndroidSmapiDependencyCandidatePin> pins, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (pins.Count is 0 or > 64) throw new InvalidDataException("候选依赖清单数量无效。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pin in pins)
        {
            if (!pin.Identity.HasIdentity || string.IsNullOrWhiteSpace(pin.Identity.Name) ||
                AndroidSmapiIsolatedAssemblyContext.IsProtected(pin.Identity.Name) ||
                !string.Equals(pin.FileName, pin.Identity.Name + ".dll", StringComparison.OrdinalIgnoreCase) ||
                pin.FileName.IndexOfAny(['/', '\\', ':']) >= 0 ||
                pin.Sha256.Length != 64 || !pin.Sha256.All(char.IsAsciiHexDigit) ||
                !names.Add(pin.FileName) || !identities.Add(pin.Identity.Name))
                throw new InvalidDataException("候选依赖清单包含无效、重复或受保护的身份。");
        }
        var root = Path.GetFullPath(directory);
        if (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("候选目录不能是链接。");
        var files = Directory.EnumerateFileSystemEntries(root).Take(65).ToArray();
        if (files.Length != pins.Count || files.Any(path => !names.Contains(Path.GetFileName(path)) ||
            (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0))
            throw new InvalidDataException("候选目录必须仅包含明确列出的普通 DLL 文件。");
        var inventories = new List<AndroidSmapiAssemblyInventory>();
        long remaining = 64L * 1024 * 1024;
        foreach (var path in files)
        {
            token.ThrowIfCancellationRequested();
            var pin = pins.Single(p => string.Equals(p.FileName, Path.GetFileName(path), StringComparison.OrdinalIgnoreCase));
            using var stream = File.OpenRead(path);
            if (stream.Length <= 0 || stream.Length > 16L * 1024 * 1024 || (remaining -= stream.Length) < 0)
                throw new InvalidDataException("候选依赖大小超限。");
            var image = new byte[checked((int)stream.Length)];
            stream.ReadExactly(image);
            if (stream.ReadByte() != -1 ||
                !string.Equals(Convert.ToHexString(SHA256.HashData(image)), pin.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("候选依赖哈希不匹配：" + pin.FileName);
            using var verified = new MemoryStream(image, writable: false);
            AndroidSmapiAssemblyInventory inventory;
            try { inventory = AndroidSmapiHostDependencyAudit.ReadInventory(verified, pin.FileName, token); }
            catch (BadImageFormatException ex) { throw new InvalidDataException("候选依赖元数据无效：" + pin.FileName, ex); }
            if (!inventory.Identity.MatchesIdentity(pin.Identity))
                throw new InvalidDataException("候选依赖完整身份不匹配：" + pin.FileName);
            inventories.Add(inventory);
        }
        var audit = AndroidSmapiHostDependencyAudit.Summarize(inventories, []);
        if (audit.Assemblies.Count != pins.Count || audit.DuplicateAssemblyNames.Count != 0 ||
            audit.UnreadableAssemblies.Count != 0)
            throw new InvalidDataException("候选依赖元数据审计失败。");
        return audit;
    }
}
