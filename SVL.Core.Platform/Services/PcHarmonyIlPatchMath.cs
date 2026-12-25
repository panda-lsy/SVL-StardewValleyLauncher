using System.Reflection.Emit;

namespace SVL.Core.Platform.Services;

/// <summary>
/// 描述单条 IL 指令的操作码及其操作数是否为 float32 局部变量。
/// </summary>
public readonly record struct IlOpDescriptor(OpCode OpCode, bool IsSingleLocal);

/// <summary>
/// 检测第三方 Mod Transpiler 产生的非法 int32 * float32 乘法模式（ECMA-335 III.1.5 Table 2），
/// 供 Android Mono ARM64 JIT 兼容修补层幂等修正。
/// </summary>
public static class PcHarmonyIlPatchMath
{
    /// <summary>
    /// 查找所有 <c>ldc.i4.4; mul; ldloc/ldloc.s &lt;Single&gt;; mul</c> 序列，
    /// 返回其中 <c>ldloc</c> 指令的索引（即需在其前插入 <c>conv.r4</c>、在第二个 <c>mul</c> 后插入 <c>conv.i4</c> 的位置）。
    /// 该检测天然幂等：插入 <c>conv.r4</c> 后再次扫描结果为空。
    /// </summary>
    public static List<int> FindInt32TimesSingleMulSites(IReadOnlyList<IlOpDescriptor> instructions)
    {
        var sites = new List<int>();
        if (instructions is null || instructions.Count < 4)
            return sites;

        for (var i = 0; i <= instructions.Count - 4; i++)
        {
            if (instructions[i].OpCode == OpCodes.Ldc_I4_4 &&
                instructions[i + 1].OpCode == OpCodes.Mul &&
                (instructions[i + 2].OpCode == OpCodes.Ldloc || instructions[i + 2].OpCode == OpCodes.Ldloc_S) &&
                instructions[i + 2].IsSingleLocal &&
                instructions[i + 3].OpCode == OpCodes.Mul)
            {
                sites.Add(i + 2);
            }
        }

        return sites;
    }
}
