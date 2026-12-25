namespace SVL.Core.Platform.Services;

/// <summary>启动页的用户可读诊断；原始异常由 Android 宿主独立保存。</summary>
public static class PcLaunchFailure
{
    /// <summary>大型 SMAPI 整合包首次扫描/加载数百个 Mod 耗时常超 90 秒，给予更充裕的首帧超时。</summary>
    public static int GetFirstFrameTimeoutSeconds(bool isSmapi) => isSmapi ? 300 : 90;

    public static string Describe(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (error.GetBaseException() is DllNotFoundException dll &&
            (dll.Message.Trim() is "steam_api64" or "steam_api" ||
             dll.Message.Contains("Unable to load shared library 'steam_api64'", StringComparison.Ordinal) ||
             dll.Message.Contains("Unable to load shared library 'steam_api'", StringComparison.Ordinal)))
            return "游戏或 Mod 需要桌面版 Steamworks，Android PC 宿主不提供 Steam 联机服务。请检查该组件的单机兼容性；重新登录下载账号无法解决此问题。";
        // 包括 Reflection、TypeInitialization 和 Aggregate 包装异常。
        var detail = error.ToString();
        if (detail.Contains("MonoMod.RuntimeDetour", StringComparison.Ordinal) ||
            detail.Contains("HarmonyLib.HarmonySharedState", StringComparison.Ordinal))
            return "SMAPI 的 Harmony/MonoMod 方法挂钩与当前 Android 运行时不兼容。请返回启动器，使用独立实例验证；本次没有回退原版。";
        if (error.GetBaseException() is TimeoutException)
            return "游戏启动超时，未收到首帧。请返回启动器检查版本或 Mod 后重试。";
        return error.GetBaseException().Message;
    }
}
