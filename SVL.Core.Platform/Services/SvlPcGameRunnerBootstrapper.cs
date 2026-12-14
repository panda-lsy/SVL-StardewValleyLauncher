using System.Reflection;

namespace SVL.Core.Platform.Services;

/// <summary>
/// 将 SVL Android 的直接 GameRunner 构造顺序与 PC Program.Main 的关键静态状态对齐。
/// 只有游戏本身声明了准确匹配的静态 instance 字段才会设置；不执行桌面 Program.Main。
/// </summary>
public static class SvlPcGameRunnerBootstrapper
{
    public static void Bind(Type runnerType, object runner)
    {
        ArgumentNullException.ThrowIfNull(runnerType);
        ArgumentNullException.ThrowIfNull(runner);
        if (!runnerType.IsInstanceOfType(runner))
            throw new ArgumentException("GameRunner 实例类型与其运行时类型不匹配。", nameof(runner));

        var instanceField = runnerType.GetField("instance",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(runnerType.FullName, "instance");
        if (!instanceField.IsStatic || instanceField.IsInitOnly ||
            !instanceField.FieldType.IsAssignableFrom(runnerType))
            throw new InvalidOperationException("GameRunner.instance 的字段类型或可写性不符合当前游戏版本。");

        var previous = instanceField.GetValue(null);
        if (previous is not null && !ReferenceEquals(previous, runner))
            throw new InvalidOperationException("另一个 GameRunner 已占用游戏静态入口；拒绝覆盖其运行状态。");
        instanceField.SetValue(null, runner);
    }

    public static void Unbind(Type runnerType, object runner)
    {
        ArgumentNullException.ThrowIfNull(runnerType);
        ArgumentNullException.ThrowIfNull(runner);
        var field = runnerType.GetField("instance",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        if (field is { IsInitOnly: false } && ReferenceEquals(field.GetValue(null), runner))
            field.SetValue(null, null);
    }
}
