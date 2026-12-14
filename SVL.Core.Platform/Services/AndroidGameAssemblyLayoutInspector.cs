namespace SVL.Core.Platform.Services;

/// <summary>
/// 检查合法安装的 Android 游戏 APK 使用哪一种 .NET 程序集封装格式。
/// 仅检查 ZIP 目录项，不提取/复制/发布任何游戏 DLL 或资产。
/// 供未来 SVL 自有 Android GameHost 选择 AssemblyStore 解码适配器。
/// </summary>
public enum AndroidGameAssemblyLayout
{
    Unknown,
    AssemblyStoreV1,
    AssemblyStoreV2,
    LooseAssemblies,
    AssemblyStoreV3
}

public sealed record AndroidGamePackageLayout(
    AndroidGameAssemblyLayout Layout, IReadOnlyList<string> Architectures,
    bool HasMonoGameAssemblyFile, int EntriesInspected)
{
    public string Description => Layout switch
    {
        AndroidGameAssemblyLayout.AssemblyStoreV2 => "AssemblyStore（ELF .blob.so），需检查 v2/v3 头",
        AndroidGameAssemblyLayout.AssemblyStoreV3 => "AssemblyStore v3（ELF .blob.so）",
        AndroidGameAssemblyLayout.AssemblyStoreV1 => "AssemblyStore v1（.blob），需专用读取器",
        AndroidGameAssemblyLayout.LooseAssemblies => "包含独立 .NET 程序集",
        _ => "无法从 APK 目录识别程序集布局"
    };
}

public static class AndroidGameAssemblyLayoutInspector
{
    public static AndroidGamePackageLayout Inspect(IEnumerable<string> apkEntryNames)
    {
        ArgumentNullException.ThrowIfNull(apkEntryNames);
        var architectures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool v1 = false, v2 = false, loose = false, monogame = false;
        int count = 0;

        foreach (var raw in apkEntryNames)
        {
            count++;
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var entry = raw.Replace('\\', '/');
            if (entry.Contains("MonoGame.Framework", StringComparison.OrdinalIgnoreCase))
                monogame = true;

            var parts = entry.Split('/');
            if (parts.Length >= 3 && parts[0].Equals("lib", StringComparison.OrdinalIgnoreCase))
                architectures.Add(parts[1]);

            if (entry.Contains("/libassemblies.", StringComparison.OrdinalIgnoreCase) &&
                entry.EndsWith(".blob.so", StringComparison.OrdinalIgnoreCase))
                v2 = true;
            else if (entry.StartsWith("assemblies/", StringComparison.OrdinalIgnoreCase) &&
                entry.EndsWith(".blob", StringComparison.OrdinalIgnoreCase))
                v1 = true;
            else if (entry.StartsWith("assemblies/", StringComparison.OrdinalIgnoreCase) &&
                entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                loose = true;
        }

        return new(
            v2 ? AndroidGameAssemblyLayout.AssemblyStoreV2 :
            v1 ? AndroidGameAssemblyLayout.AssemblyStoreV1 :
            loose ? AndroidGameAssemblyLayout.LooseAssemblies : AndroidGameAssemblyLayout.Unknown,
            architectures.OrderBy(x => x, StringComparer.Ordinal).ToArray(), monogame, count);
    }
}
