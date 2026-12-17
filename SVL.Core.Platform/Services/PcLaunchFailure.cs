namespace SVL.Core.Platform.Services;

/// <summary>启动页的用户可读诊断；原始异常由 Android 宿主独立保存。</summary>
public static class PcLaunchFailure
{
    public static string Describe(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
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
