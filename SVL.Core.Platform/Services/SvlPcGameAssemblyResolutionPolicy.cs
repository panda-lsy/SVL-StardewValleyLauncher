namespace SVL.Core.Platform.Services;

/// <summary>
/// Android PC GameHost 的托管程序集来源策略。禁止从用户 PC 游戏目录覆盖
/// Android 自带的 MonoGame/.NET/Java/Skia 程序集；允许游戏实际使用的独立 NuGet 库。
/// 仅返回解析策略，实际路径访问还需由调用方校验沙盒、符号链接和文件后缀。
/// </summary>
public static class SvlPcGameAssemblyResolutionPolicy
{
    public static bool CanResolveFromPrivateGameDirectory(string? assemblyName)
    {
        if (string.IsNullOrWhiteSpace(assemblyName) ||
            assemblyName.IndexOfAny(['/', '\\', ':', '\0']) >= 0 ||
            assemblyName is "." or "..")
            return false;

        // Stardew 1.6.15 的这三个独立 NuGet 库采用 System.Data.* 名称，
        // 不是 BCL。否则 Game1 类型初始化会失败。
        if (assemblyName is "System.Data.HashFunction.Interfaces"
            or "System.Data.HashFunction.Core"
            or "System.Data.HashFunction.xxHash")
            return true;

        if (assemblyName.Equals("MonoGame.Framework", StringComparison.OrdinalIgnoreCase) ||
            assemblyName.Equals("netstandard", StringComparison.OrdinalIgnoreCase) ||
            assemblyName.Equals("mscorlib", StringComparison.OrdinalIgnoreCase) ||
            assemblyName.Equals("System", StringComparison.OrdinalIgnoreCase) ||
            assemblyName.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
            assemblyName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
            assemblyName.Equals("SkiaSharp", StringComparison.OrdinalIgnoreCase) ||
            assemblyName.StartsWith("Android", StringComparison.OrdinalIgnoreCase) ||
            assemblyName.StartsWith("Java.", StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }
}
