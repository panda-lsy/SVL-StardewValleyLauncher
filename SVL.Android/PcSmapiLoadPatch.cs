using Mono.Cecil;
using Mono.Cecil.Cil;

namespace SVL.Android;

internal static class PcSmapiLoadPatch
{
    // 仅对已校验的 4.5.2 内存副本生效。保留 SMAPI 的原迭代、事件和异常路径。
    internal static void Apply(TypeDefinition core, System.Reflection.MethodInfo beforeStep)
    {
        var update = core.Methods.Single(m => m.Name == "OnPlayerInstanceUpdating");
        var code = update.Body.Instructions;
        var advance = code.Single(i => i.Operand is MethodReference
            { Name: "UpdateTitleScreenDuringLoadingMode", DeclaringType.FullName: "StardewValley.Game1" });
        var repeat = code.Single(i => i.OpCode == OpCodes.Brtrue && i.Operand == advance.Previous);
        var loader = code.First(i => i.Operand is FieldReference
            { Name: "currentLoader", DeclaringType.FullName: "StardewValley.Game1" });
        var start = loader.Next.Next;
        if (loader.OpCode != OpCodes.Ldsfld || loader.Next.OpCode != OpCodes.Brfalse ||
            loader.Previous.OpCode != OpCodes.Stloc_3 || update.Body.Variables[3].VariableType.MetadataType != MetadataType.Boolean ||
            start.Next.Next.Operand as string != "Game loader synchronizing..." ||
            repeat.Previous.Operand is not MethodReference { Name: "get_HasValue" } ||
            code[^1].OpCode != OpCodes.Ret)
            throw new InvalidDataException("SMAPI 读档循环结构不匹配。");

        var mode = (MethodReference)code.First(i => i.Operand is MethodReference
            { Name: "get_gameMode", DeclaringType.FullName: "StardewValley.Game1" }).Operand;
        var il = update.Body.GetILProcessor();
        var gate = il.Create(OpCodes.Ldsfld, (FieldReference)loader.Operand);
        il.InsertBefore(start, gate);
        il.InsertBefore(start, il.Create(OpCodes.Call, mode));
        il.InsertBefore(start, il.Create(OpCodes.Ldloca, update.Body.Variables[3]));
        il.InsertBefore(start, il.Create(OpCodes.Call, core.Module.ImportReference(beforeStep)));
        // Begin：原始开始日志；Continue：原始 MoveNext；Yield：退出本次 Update。
        il.InsertBefore(start, il.Create(OpCodes.Switch, new[] { start, advance.Previous }));
        il.InsertBefore(start, il.Create(OpCodes.Leave, code[^1]));
        repeat.Operand = gate;
    }
}
