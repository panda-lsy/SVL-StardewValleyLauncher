using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace SVL.Core.Platform.Services;

/// <summary>
/// 只读诊断用户自己导入的 PC 游戏程序集。PEReader 只解析元数据，不执行文件内容。
/// 该诊断与运行时就绪相互独立：通过预检不代表能在 Android 运行 PC MonoGame 游戏。
/// </summary>
public sealed record AndroidPcGameBinaryReport(
    string GameDirectory,
    bool GameFilesPresent,
    bool IsManagedAssembly,
    string AssemblyIdentity,
    string GameAssemblyVersion,
    string? MonoGameReference,
    IReadOnlyList<string> AssemblyReferences,
    IReadOnlyList<string> NativeOrWindowsReferences,
    IReadOnlyList<string> Problems)
{
    public bool IsEligibleForHostIntegration =>
        GameFilesPresent && IsManagedAssembly && Problems.Count == 0;

    public string Summary =>
        IsEligibleForHostIntegration
            ? "游戏文件与托管程序集元数据检查通过；仍需 SVL Android GameHost 的 MonoGame/原生库和 API 重定向。"
            : "PC 游戏宿主预检未通过：" + string.Join("；", Problems);
}

public static class AndroidPcGameBinaryInspector
{
    private static readonly string[] WindowsOnlyPrefixes =
    [
        "Microsoft.Xna.Framework.Xact",
        "PresentationFramework",
        "PresentationCore",
        "WindowsBase",
        "System.Windows.Forms",
        "Microsoft.WindowsDesktop.App"
    ];

    public static AndroidPcGameBinaryReport Inspect(string? directory)
    {
        var errors = new List<string>();
        var root = directory ?? string.Empty;
        var gameFile = Path.Combine(root, "Stardew Valley.dll");
        var content = Path.Combine(root, "Content");
        var gameData = Path.Combine(root, "StardewValley.GameData.dll");

        var hasFiles = !string.IsNullOrWhiteSpace(directory) &&
            File.Exists(gameFile) && File.Exists(gameData) && Directory.Exists(content);
        if (!hasFiles)
            errors.Add("缺少 Stardew Valley.dll、StardewValley.GameData.dll 或 Content");

        string identity = string.Empty;
        string gameVersion = string.Empty;
        string? monoGame = null;
        bool managed = false;
        var references = new List<string>();
        var incompatible = new List<string>();

        if (File.Exists(gameFile))
        {
            try
            {
                using var stream = new FileStream(gameFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
                if (!pe.HasMetadata)
                {
                    errors.Add("Stardew Valley.dll 没有托管程序集元数据");
                }
                else
                {
                    var metadata = pe.GetMetadataReader();
                    if (!metadata.IsAssembly)
                    {
                        errors.Add("Stardew Valley.dll 是模块而非 .NET 程序集");
                    }
                    else
                    {
                        managed = true;
                        var assembly = metadata.GetAssemblyDefinition();
                        identity = metadata.GetString(assembly.Name);
                        gameVersion = assembly.Version.ToString();
                        foreach (var handle in metadata.AssemblyReferences)
                        {
                            var reference = metadata.GetAssemblyReference(handle);
                            var name = metadata.GetString(reference.Name);
                            references.Add(name + ", Version=" + reference.Version);
                            if (name.Contains("MonoGame.Framework", StringComparison.OrdinalIgnoreCase))
                                monoGame = name + ", Version=" + reference.Version;
                            if (WindowsOnlyPrefixes.Any(prefix =>
                                name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                                incompatible.Add(name);
                        }
                        references.Sort(StringComparer.OrdinalIgnoreCase);
                    }
                }
            }
            catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                errors.Add("无法读取游戏 PE 元数据：" + ex.Message);
            }
        }

        if (managed && monoGame is null)
            errors.Add("游戏程序集未显式引用 MonoGame.Framework；需确认实际游戏版本和运行时");
        if (incompatible.Count > 0)
            errors.Add("检测到可能需要 Android 重写的 Windows 依赖：" + string.Join(", ", incompatible));

        return new(root, hasFiles, managed, identity, gameVersion, monoGame,
            references.AsReadOnly(), incompatible.AsReadOnly(), errors.AsReadOnly());
    }
}
