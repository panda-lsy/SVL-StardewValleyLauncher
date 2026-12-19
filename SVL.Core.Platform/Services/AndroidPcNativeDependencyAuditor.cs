using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace SVL.Core.Platform.Services;

/// <summary>PC → Android GameHost 原生依赖审核项；仅解析 PE metadata，不加载或执行二进制。</summary>
public sealed record AndroidPcNativeImport(
    string AssemblyFile, string Method, string Library, string EntryPoint);

public sealed record AndroidPcNativeDependencyReport(
    string GameDirectory,
    IReadOnlyList<AndroidPcNativeImport> Imports,
    IReadOnlyList<string> DesktopOnlyLibraries,
    IReadOnlyList<string> MissingAssemblies,
    IReadOnlyList<string> Warnings)
{
    public int DistinctNativeLibraries => Imports.Select(x => x.Library)
        .Distinct(StringComparer.OrdinalIgnoreCase).Count();

    public bool HasUnresolvedDesktopLibraries => DesktopOnlyLibraries.Count > 0;

    public string ToDiagnosticText()
    {
        var lines = new List<string>
        {
            "SVL PC → Android P/Invoke 依赖预检（仅 metadata；并非可运行性证明）",
            $"导入方法 {Imports.Count} 个；不同原生库 {DistinctNativeLibraries} 个",
        };
        lines.AddRange(DesktopOnlyLibraries.Select(x => "Android 上需替换的桌面库: " + x));
        lines.AddRange(MissingAssemblies.Select(x => "缺少托管输入: " + x));
        lines.AddRange(Warnings.Select(x => "注意: " + x));
        foreach (var item in Imports.Take(40))
            lines.Add($"P/Invoke: {item.AssemblyFile}::{item.Method} -> {item.Library}!{item.EntryPoint}");
        return string.Join(Environment.NewLine, lines);
    }
}

/// <summary>
/// 不执行用户游戏文件。检查游戏/MonoGame 本身声明的原生库导入；
/// 不将 DesktopGL 的 P/Invoke 直接照搬到 Android MonoGame。
/// </summary>
public static class AndroidPcNativeDependencyAuditor
{
    private static readonly string[] InputAssemblies =
    [
        "Stardew Valley.dll",
        "StardewValley.GameData.dll",
        "MonoGame.Framework.dll"
    ];

    private static readonly string[] DesktopOnlyNames =
    [
        "user32", "gdi32", "kernel32", "ole32", "winmm", "imm32", "xinput",
        "sdl2", "openal32", "fna3d", "steam_api", "steam_api64", "sdkencryptedappticket64",
        "galaxy64", "dxgi", "d3d11",
        "lwjgl_lz4"
    ];

    public static AndroidPcNativeDependencyReport Inspect(string? gameDirectory)
    {
        var root = gameDirectory ?? string.Empty;
        var imports = new List<AndroidPcNativeImport>();
        var warnings = new List<string>();
        var missing = new List<string>();
        // The Steam build imports native APIs through its managed wrapper, not the game DLL.
        // Other distributions need not ship that wrapper.
        const string steamWrapper = "Steamworks.NET.dll";
        var referencesSteam = false;
        foreach (var file in InputAssemblies.Append(steamWrapper))
        {
            var path = Path.Combine(root, file);
            if (!File.Exists(path))
            {
                if (file != steamWrapper || referencesSteam) missing.Add(file);
                continue;
            }

            try
            {
                if (file == steamWrapper && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                {
                    warnings.Add(file + " 为链接，已跳过可选依赖扫描");
                    continue;
                }
                using var stream = File.OpenRead(path);
                using var pe = new PEReader(stream);
                if (!pe.HasMetadata)
                {
                    warnings.Add(file + " 没有 CLI 元数据");
                    continue;
                }

                var metadata = pe.GetMetadataReader();
                if (file == "Stardew Valley.dll")
                    referencesSteam = metadata.AssemblyReferences.Any(handle =>
                        metadata.StringComparer.Equals(metadata.GetAssemblyReference(handle).Name, "Steamworks.NET"));
                foreach (var methodHandle in metadata.MethodDefinitions)
                {
                    var method = metadata.GetMethodDefinition(methodHandle);
                    if ((method.Attributes & MethodAttributes.PinvokeImpl) == 0) continue;
                    var native = method.GetImport();
                    if (native.Module.IsNil)
                    {
                        warnings.Add(file + " 存在未声明原生库的 P/Invoke: " + metadata.GetString(method.Name));
                        continue;
                    }

                    var module = metadata.GetModuleReference(native.Module);
                    imports.Add(new AndroidPcNativeImport(file,
                        metadata.GetString(method.Name),
                        metadata.GetString(module.Name),
                        native.Name.IsNil ? metadata.GetString(method.Name) : metadata.GetString(native.Name)));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException)
            {
                warnings.Add(file + " 元数据解析失败: " + ex.Message);
            }
        }

        if (imports.Any(x => x.AssemblyFile == steamWrapper && x.EntryPoint == "SteamAPI_Init"))
            warnings.Add("游戏依赖桌面 Steamworks，Android 暂不支持 Steam 联机和成就。此项与下载账号登录无关，不代表单机启动失败。");
        var desktop = imports.Select(x => x.Library)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(IsDesktopLibrary)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        imports.Sort((x, y) =>
        {
            var c = StringComparer.Ordinal.Compare(x.AssemblyFile, y.AssemblyFile);
            return c != 0 ? c : StringComparer.Ordinal.Compare(x.Method, y.Method);
        });
        return new(root, imports.AsReadOnly(), desktop, missing.AsReadOnly(), warnings.AsReadOnly());
    }

    public static bool IsDesktopLibrary(string library)
    {
        if (string.IsNullOrWhiteSpace(library)) return false;
        var name = Path.GetFileName(library.Replace('\\', '/'));
        // macOS libSystem 与 GNU/Linux 版本化 libdl 不能直接以同名 soname 在 Android 上加载。
        if (name.Equals("libSystem.dylib", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("libdl.so.2", StringComparison.OrdinalIgnoreCase))
            return true;
        if (name.StartsWith("lib", StringComparison.OrdinalIgnoreCase)) name = name[3..];
        var dot = name.IndexOf('.');
        if (dot >= 0) name = name[..dot];
        return DesktopOnlyNames.Any(x => name.Equals(x, StringComparison.OrdinalIgnoreCase) ||
            (x is "xinput" && name.StartsWith("xinput", StringComparison.OrdinalIgnoreCase)));
    }
}
