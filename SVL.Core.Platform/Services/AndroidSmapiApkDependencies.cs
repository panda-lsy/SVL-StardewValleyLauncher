using System.Reflection;
using System.Security.Cryptography;

namespace SVL.Core.Platform.Services;

public sealed record AndroidSmapiExtractedDependency(string FileName, string FullIdentity, string Sha256, long Size);
public sealed record AndroidSmapiDependencyClosure(IReadOnlyList<AndroidSmapiExtractedDependency> Extracted,
    AndroidSmapiHostDependencyReport Audit, int ScanRounds, IReadOnlyList<string> MissingAllowedFiles)
{
    public string ToDiagnosticText() => AndroidSmapiApkDependencies.ToDiagnosticText(Extracted) +
        $"\n允许列表传递依赖扫描：{ScanRounds} 轮，未找到 {MissingAllowedFiles.Count} 个已请求文件。" +
        (MissingAllowedFiles.Count == 0 ? "" : "\n未找到：" + string.Join("、", MissingAllowedFiles)) +
        "\n仅允许列表内的静态闭包，不代表完整运行时依赖闭包。";
}

/// <summary>Only known game libraries, never the installed game's CLR/platform assemblies.</summary>
public static class AndroidSmapiApkDependencies
{
    private static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        "BmFont.dll", "Lidgren.Network.dll", "System.Data.HashFunction.Interfaces.dll",
        "System.Data.HashFunction.Core.dll", "System.Data.HashFunction.xxHash.dll", "Newtonsoft.Json.dll", "Newtonsoft.Json.Bson.dll",
        "SkiaSharp.dll", "CPExtBmFont.dll", "xTile.dll", "0Harmony.dll", "MonoMod.Utils.dll",
        "MonoMod.RuntimeDetour.dll", "MonoMod.Common.dll"
    };

    public static bool IsAllowed(string fileName) => Allowed.Contains(fileName);

    // Caller supplies an empty, disposable scratch directory. On failure no input runtime
    // or active pointer is changed. The caller must discard the scratch directory.
    public static IReadOnlyList<AndroidSmapiExtractedDependency> Extract(
        IReadOnlyList<string> apks, IEnumerable<string> referencedNames, string scratch,
        CancellationToken token = default)
    {
        ValidateScratch(scratch);
        var requested = referencedNames.Select(name => name + ".dll").Where(IsAllowed)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var extracted = new List<AndroidSmapiExtractedDependency>();
        ExtractRound(apks, requested, scratch, extracted, token);
        return extracted.OrderBy(item => item.FileName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // Each allowed name is attempted at most once, even when absent or in a cycle.
    // The byte limit applies across all rounds; no executable code is loaded.
    public static AndroidSmapiDependencyClosure ExtractClosure(IReadOnlyList<string> apks,
        AndroidSmapiHostDependencyReport root, string scratch, CancellationToken token = default)
    {
        ValidateScratch(scratch);
        var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var local = root.Assemblies.Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var extracted = new List<AndroidSmapiExtractedDependency>();
        var audit = AndroidSmapiHostDependencyAudit.Inspect(scratch, token);
        var rounds = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var requested = root.ExternalAssemblyNames.Concat(audit.ExternalAssemblyNames)
                .Where(name => !local.Contains(name)).Select(name => name + ".dll")
                .Where(name => IsAllowed(name) && attempted.Add(name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (requested.Count == 0) break;
            if (++rounds > Allowed.Count) throw new InvalidDataException("传递依赖扫描轮次超限。");
            ExtractRound(apks, requested, scratch, extracted, token);
            audit = AndroidSmapiHostDependencyAudit.Inspect(scratch, token);
            if (audit.UnreadableAssemblies.Count != 0 || audit.DuplicateAssemblyNames.Count != 0)
                throw new InvalidDataException("额外依赖元数据不可读或身份重复。");
        }
        var found = extracted.Select(item => item.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new(extracted.OrderBy(item => item.FileName, StringComparer.OrdinalIgnoreCase).ToArray(), audit, rounds,
            attempted.Where(name => !found.Contains(name)).Order(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static void ValidateScratch(string scratch)
    {
        if (!Directory.Exists(scratch) || Directory.EnumerateFileSystemEntries(scratch).Any() ||
            File.GetAttributes(scratch).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("依赖提取需要独立空目录。");
    }

    private static void ExtractRound(IReadOnlyList<string> apks, HashSet<string> requested, string scratch,
        List<AndroidSmapiExtractedDependency> extracted, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long remaining = 64L * 1024 * 1024 - extracted.Sum(item => item.Size);
        if (requested.Count == 0) return;
        AndroidGameAssemblyStoreInspector.InspectInstalledArchives(apks, "arm64-v8a", (name, raw) =>
        {
            token.ThrowIfCancellationRequested();
            var image = AndroidSmapiRuntime.DecodeAndVerify(name, raw, gameAssembly: false);
            if ((remaining -= image.Length) < 0) throw new InvalidDataException("额外依赖提取总大小超限。");
            var path = Path.Combine(scratch, name);
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) file.Write(image);
            // GetAssemblyName parses the file identity, not executable code.
            var identity = AssemblyName.GetAssemblyName(path);
            extracted.Add(new(name, identity.FullName!, Convert.ToHexStringLower(SHA256.HashData(image)), image.Length));
        }, token, name => requested.Contains(name) ? Allowed.Single(item =>
            string.Equals(item, name, StringComparison.OrdinalIgnoreCase)) : null);
    }

    public static string ToDiagnosticText(IReadOnlyList<AndroidSmapiExtractedDependency> dependencies) =>
        "APK 选择性提取（独立临时目录，未加载）：" + dependencies.Count + " 个，" +
        dependencies.Sum(item => item.Size) + " bytes。" +
        string.Concat(dependencies.Select(item => "\n" + item.FullIdentity + " · SHA256 " + item.Sha256[..12])) +
        "\n系统框架、许可服务及 Android MonoGame 不进入额外依赖提取列表。";
}
