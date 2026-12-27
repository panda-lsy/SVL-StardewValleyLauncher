#nullable enable
using Mono.Cecil;
using Mono.Cecil.Cil;
using Work = SVL.Android.PcSessionMetrics.Work;

namespace SVL.Android;

// Applied only to the hash-checked SMAPI Linux 4.5.2 entry in memory. Measure
// successful calls, without moving them onto other threads or changing exceptions.
internal static class PcSmapiStartupPatch
{
    // Cecil doesn't automatically relax short jumps across an insertion.
    private static void ExpandBranches(MethodDefinition method)
    {
        foreach (var i in method.Body.Instructions)
        {
            if (i.OpCode.OperandType != OperandType.ShortInlineBrTarget) continue;
            i.OpCode = i.OpCode.Code switch
            {
                Code.Br_S => OpCodes.Br, Code.Brfalse_S => OpCodes.Brfalse, Code.Brtrue_S => OpCodes.Brtrue,
                Code.Beq_S => OpCodes.Beq, Code.Bne_Un_S => OpCodes.Bne_Un,
                Code.Bge_S => OpCodes.Bge, Code.Bgt_S => OpCodes.Bgt, Code.Ble_S => OpCodes.Ble, Code.Blt_S => OpCodes.Blt,
                Code.Bge_Un_S => OpCodes.Bge_Un, Code.Bgt_Un_S => OpCodes.Bgt_Un,
                Code.Ble_Un_S => OpCodes.Ble_Un, Code.Blt_Un_S => OpCodes.Blt_Un,
                Code.Leave_S => OpCodes.Leave, _ => i.OpCode
            };
        }
    }

    // The verified 4.5.2 entry pushes the current IModMetadata just before
    // each invocation. Reuse that exact owner (not the delegate assembly).
    internal static void MeasureMods(ModuleDefinition module, System.Reflection.MethodInfo track,
        System.Reflection.MethodInfo begin, System.Reflection.MethodInfo end)
    {
        var manifest = module.GetType("StardewModdingAPI.IModInfo").Methods.Single(m => m.Name == "get_Manifest");
        var id = module.GetMemberReferences().OfType<MethodReference>().Single(m =>
            m.Name == "get_UniqueID" && m.DeclaringType.FullName == "StardewModdingAPI.IManifest");
        var load = module.GetType("StardewModdingAPI.Framework.SCore").Methods.Single(m => m.Name == "LoadMods");
        var entry = load.Body.Instructions.Single(i => i.Operand is MethodReference { Name: "Entry" });
        var owner = load.Body.Instructions.TakeWhile(i => i != entry)
            .Last(i => i.Operand is MethodReference { Name: "Push" }).Previous;
        var events = module.GetType("StardewModdingAPI.Framework.Events.ManagedEvent`1");
        var raise = events.Methods.Single(m => m.Name == "Raise" && m.Parameters.Count == 1 &&
            m.Parameters[0].ParameterType is GenericParameter);
        var code = raise.Body.Instructions;
        var invoke = code.Single(i => i.Operand is MethodReference { Name: "Invoke" });
        var source = code.Single(i => i.Operand is MethodReference { Name: "get_SourceMod" });
        var handlers = (MethodReference)code.Single(i => i.Operand is MethodReference { Name: "GetHandlers" }).Operand;
        var name = new MethodReference("get_EventName", module.TypeSystem.String, handlers.DeclaringType) { HasThis = true };
        if (owner.Operand is not VariableDefinition { VariableType.Name: "IModMetadata" } metadata ||
            source.Previous.OpCode != OpCodes.Ldloc_2 || invoke.Next.OpCode != OpCodes.Leave_S)
            throw new InvalidDataException("SMAPI 回调计时入口不匹配。");

        // Keep the existing try/catch/finally and delegate invocation.
        ExpandBranches(load);
        ExpandBranches(raise);
        Wrap(load, entry, true);
        Wrap(raise, invoke, false);

        void Wrap(MethodDefinition method, Instruction call, bool isEntry)
        {
            var il = method.Body.GetILProcessor();
            var token = new VariableDefinition(module.TypeSystem.Object);
            method.Body.Variables.Add(token);
            void Before(Instruction step) => il.InsertBefore(call, step);
            if (isEntry)
            {
                Before(il.Create(OpCodes.Ldstr, "Entry"));
                Before(il.Create(OpCodes.Ldloc, metadata));
            }
            else
            {
                Before(il.Create(OpCodes.Ldnull));
                Before(il.Create(OpCodes.Stloc, token));
                Before(il.Create(OpCodes.Ldarg_0));
                Before(il.Create(OpCodes.Call, name));
                Before(il.Create(OpCodes.Call, module.ImportReference(track)));
                Before(il.Create(OpCodes.Brfalse, call));
                Before(il.Create(OpCodes.Ldarg_0));
                Before(il.Create(OpCodes.Call, name));
                Before(il.Create(OpCodes.Ldloc_2));
                Before(il.Create(OpCodes.Callvirt, (MethodReference)source.Operand));
            }
            // Unknown owners are counted under "other". A missing owner or
            // manifest must never prevent the real event handler from running.
            var missing = il.Create(OpCodes.Pop);
            var record = il.Create(OpCodes.Call, module.ImportReference(begin));
            Before(il.Create(OpCodes.Dup));
            Before(il.Create(OpCodes.Brfalse, missing));
            Before(il.Create(OpCodes.Callvirt, manifest));
            Before(il.Create(OpCodes.Dup));
            Before(il.Create(OpCodes.Brfalse, missing));
            Before(il.Create(OpCodes.Callvirt, id));
            Before(il.Create(OpCodes.Br, record));
            Before(missing);
            Before(il.Create(OpCodes.Ldnull));
            Before(record);
            Before(il.Create(OpCodes.Stloc, token));
            var after = call.Next;
            il.InsertBefore(after, il.Create(OpCodes.Ldloc, token));
            il.InsertBefore(after, il.Create(OpCodes.Brfalse, after));
            il.InsertBefore(after, il.Create(OpCodes.Ldloc, token));
            il.InsertBefore(after, il.Create(OpCodes.Call, module.ImportReference(end)));
        }
    }

    // Use the same verified Toolkit that owns the loose-file iterator. Only the
    // ReadAllText call changes; its exception filters and generic parser stay intact.
    internal static byte[]? AdaptToolkit(byte[] original, System.Reflection.MethodInfo read,
        string libraries, string gameRoot)
    {
        if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(original)) !=
            "CE38D32ABF69888AD810A13AAA95B9060CFE373FD11839E6E74A78E130AA3F78") return null;
        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(libraries);
        resolver.AddSearchDirectory(gameRoot);
        using var input = new MemoryStream(original, writable: false);
        using var module = ModuleDefinition.ReadModule(input, new ReaderParameters { AssemblyResolver = resolver });
        var helper = module.GetType("StardewModdingAPI.Toolkit.Serialization.JsonHelper");
        var method = helper.Methods.Single(m => m.Name == "ReadJsonFileIfExists");
        var call = method.Body.Instructions.Single(i => i.OpCode == OpCodes.Call &&
            i.Operand is MethodReference { FullName: "System.String System.IO.File::ReadAllText(System.String)" });
        call.Operand = module.ImportReference(read);
        using var result = new MemoryStream();
        module.Write(result);
        return result.ToArray();
    }

    internal static void Apply(ModuleDefinition module, System.Reflection.MethodInfo begin,
        System.Reflection.MethodInfo end, System.Reflection.MethodInfo copy, System.Reflection.MethodInfo warm,
        System.Reflection.MethodInfo openPng, System.Reflection.MethodInfo? reuse = null,
        System.Reflection.MethodInfo? remember = null, bool directPixels = true)
    {
        var start = module.ImportReference(begin);
        var stop = module.ImportReference(end);
        static MethodDefinition Method(TypeDefinition type, string name) => type.Methods.Single(m => m.Name == name);
        static Instruction Call(MethodDefinition method, string name) =>
            method.Body.Instructions.Single(i => i.Operand is MethodReference m && m.Name == name);
        void Measure(MethodDefinition method, Instruction first, Instruction after, Work work)
        {
            var il = method.Body.GetILProcessor();
            var timer = new VariableDefinition(module.TypeSystem.Int64);
            method.Body.Variables.Add(timer);
            il.InsertBefore(first, il.Create(OpCodes.Call, start));
            il.InsertBefore(first, il.Create(OpCodes.Stloc, timer));
            il.InsertBefore(after, il.Create(OpCodes.Ldloc, timer));
            il.InsertBefore(after, il.Create(OpCodes.Ldc_I4, (int)work));
            il.InsertBefore(after, il.Create(OpCodes.Call, stop));
        }
        void MeasureCall(MethodDefinition method, string name, Work work)
        {
            var call = Call(method, name);
            Measure(method, call, call.Next, work);
        }

        var pack = module.GetType("StardewModdingAPI.Framework.ContentPack");
        var content = module.GetType("StardewModdingAPI.Framework.ContentManagers.ModContentManager");
        MeasureCall(Method(pack, "GetFile"), "GetFile", Work.Lookup);
        MeasureCall(Method(content, "GetModFile"), "GetFile", Work.Lookup);
        MeasureCall(Method(pack, "ReadJsonFile"), "ReadJsonFileIfExists", Work.Json);
        MeasureCall(Method(content, "LoadDataFile"), "ReadJsonFileIfExists", Work.ModData);
        var core = module.GetType("StardewModdingAPI.Framework.SCore");
        var loadMods = Method(core, "LoadMods");
        MeasureCall(loadMods, "Entry", Work.Entry);
        MeasureCall(loadMods, "ReloadTranslations", Work.Translations);
        var initialize = Method(core, "InitializeBeforeFirstAssetLoaded");
        var manifests = Call(initialize, "ReadManifests");
        // ReadManifests returns a deferred iterator: include the consuming ToArray.
        if (manifests.Next.Operand is MethodReference { Name: "ToArray" })
            Measure(initialize, manifests, manifests.Next.Next, Work.MetadataRead);
        MeasureCall(initialize, "ValidateManifests", Work.Validate);
        var process = Call(initialize, "ProcessDependencies");
        if (process.Next.Operand is MethodReference { Name: "ToArray" })
            Measure(initialize, process, process.Next.Next, Work.Dependencies);
        var update = Method(core, "OnPlayerInstanceUpdating");
        var launch = update.Body.Instructions.Single(i => i.Operand is MethodReference { Name: "Raise" } m &&
            m.DeclaringType.FullName.Contains("<StardewModdingAPI.Events.GameLaunchedEventArgs>", StringComparison.Ordinal));
        Measure(update, launch, launch.Next, Work.GameLaunched);
        // First regular (non-save/loading) game tick. Multiple event branches
        // jump over the tick, so extend their short displacements before writing.
        var tick = update.Body.Instructions.Last(i => i.Operand is MethodReference
            { Name: "Invoke", DeclaringType.FullName: "System.Action" });
        ExpandBranches(update);
        foreach (var instruction in update.Body.Instructions.Where(i => i.Offset > launch.Offset).ToArray())
        {
            if (instruction.Operand is GenericInstanceMethod { Name: "RaiseEmpty" } ev)
            {
                var phase = ev.GenericArguments[0].Name switch
                {
                    "UpdateTickingEventArgs" => Work.TickEvents,
                    "UpdateTickedEventArgs" => Work.Ticked,
                    "OneSecondUpdateTickingEventArgs" or "OneSecondUpdateTickedEventArgs" => Work.SecondTick,
                    _ => Work.Unvalidated
                };
                Measure(update, instruction, instruction.Next, phase);
            }
        }
        Measure(update, tick, tick.Next, Work.GameUpdate);

        // Only the real content-pack arm, after SetMod and registration. No DLL mods,
        // virtual packs, skipped mods or changes to SMAPI's original load ordering.
        var load = Method(core, "TryLoadMod");
        var packCtor = load.Body.Instructions.Single(i => i.OpCode == OpCodes.Newobj &&
            i.Operand is MethodReference m && m.DeclaringType == pack);
        var register = load.Body.Instructions.First(i => i.Offset > packCtor.Offset &&
            i.Operand is MethodReference { Name: "Add", DeclaringType.Name: "ModRegistry" });
        if (packCtor.Previous.OpCode == OpCodes.Ldloc_1 &&
            load.Body.Variables[1].VariableType.Name == "IFileLookup")
        {
            var il = load.Body.GetILProcessor();
            var lookup = il.Create(OpCodes.Ldloc_1);
            il.InsertAfter(register, lookup);
            il.InsertAfter(lookup, il.Create(OpCodes.Call, module.ImportReference(warm)));
        }

        // CPU wall time for construction and SetData, not GPU execution time.
        var image = Method(content, "LoadImageFile");
        var create = image.Body.Instructions.Single(i => i.OpCode == OpCodes.Newobj &&
            i.Operand is MethodReference { DeclaringType.Name: "Texture2D" });
        Measure(image, create, Call(image, "SetData").Next, Work.Submit);
        var raw = Method(content, "LoadRawImageData");
        ExpandBranches(raw);
        var open = Call(raw, "OpenRead");
        var streamLoad = Call(raw, "Decode").Previous;
        MeasureCall(raw, "OpenRead", Work.OpenPng);
        MeasureCall(raw, "Decode", Work.DecodePng);
        // Only the reviewed File.OpenRead -> Stream -> SKBitmap.Decode(Stream)
        // pattern. Keep SMAPI's decode, invalid image errors and both finally blocks.
        if (open.Operand is MethodReference { DeclaringType.FullName: "System.IO.File" } &&
            raw.Body.Variables[4].VariableType.FullName == "System.IO.FileStream" &&
            Call(raw, "Decode").Operand is MethodReference decode &&
            decode.Parameters.Count == 1 && decode.Parameters[0].ParameterType.FullName == "System.IO.Stream")
        {
            raw.Body.Variables[4].VariableType = decode.Parameters[0].ParameterType;
            open.Operand = module.ImportReference(openPng);
        }

        if (!directPixels) return;
        var pixels = Call(raw, "get_Pixels");
        var ctor = raw.Body.Instructions.Single(i => i.OpCode == OpCodes.Newobj &&
            i.Operand is MethodReference { DeclaringType.Name: "RawTextureData" });
        var result = ctor.Previous.Previous.Previous;
        var locals = raw.Body.Variables;
        if (result.OpCode != OpCodes.Ldloc_0 || result.Next.OpCode != OpCodes.Ldloc_1 ||
            ctor.Previous.OpCode != OpCodes.Ldloc_3 || pixels.Previous.Operand != locals[5] ||
            locals[3].VariableType.FullName != "Microsoft.Xna.Framework.Color[]" ||
            locals[5].VariableType.FullName != "SkiaSharp.SKBitmap" || raw.Body.ExceptionHandlers.Count != 2)
            throw new InvalidDataException("SMAPI 贴图加载入口不匹配。");

        // Include disposal of both streams/bitmap in the conversion window.
        Measure(raw, pixels, ctor, Work.Convert);
        var body = raw.Body.GetILProcessor();
        bool cachePixels = reuse != null && remember != null && raw.Body.InitLocals &&
            locals[4].VariableType.FullName == "System.IO.Stream" && streamLoad.Operand == locals[4] &&
            streamLoad.OpCode == OpCodes.Ldloc_S && raw.Body.ExceptionHandlers.Any(e =>
                e.TryStart == streamLoad && e.HandlerType == ExceptionHandlerType.Finally);
        if (cachePixels)
        {
            // Already inside the outer try, but not the bitmap try. A hit
            // disposes only the stream. The unstarted conversion timer is zero.
            var before = streamLoad.Next;
            var miss = body.Create(OpCodes.Ldloc, locals[4]);
            body.InsertBefore(before, body.Create(OpCodes.Ldloca, locals[0]));
            body.InsertBefore(before, body.Create(OpCodes.Ldloca, locals[1]));
            body.InsertBefore(before, body.Create(OpCodes.Call, module.ImportReference(reuse!)));
            body.InsertBefore(before, body.Create(OpCodes.Isinst, locals[3].VariableType));
            body.InsertBefore(before, body.Create(OpCodes.Stloc_3));
            body.InsertBefore(before, body.Create(OpCodes.Ldloc_3));
            body.InsertBefore(before, body.Create(OpCodes.Brfalse, miss));
            body.InsertBefore(before, body.Create(OpCodes.Leave, result));
            body.InsertBefore(before, miss);
        }
        var original = body.Create(OpCodes.Ldloc, locals[5]);
        body.InsertBefore(pixels, body.Create(OpCodes.Ldloca, locals[0]));
        body.InsertBefore(pixels, body.Create(OpCodes.Ldloca, locals[1]));
        body.InsertBefore(pixels, body.Create(OpCodes.Call, module.ImportReference(copy)));
        body.InsertBefore(pixels, body.Create(OpCodes.Isinst, locals[3].VariableType));
        body.InsertBefore(pixels, body.Create(OpCodes.Stloc_3));
        body.InsertBefore(pixels, body.Create(OpCodes.Ldloc_3));
        body.InsertBefore(pixels, body.Create(OpCodes.Brfalse, original));
        if (cachePixels)
        {
            // Only cache the host-validated Color[] conversion, before a Mod
            // can observe or mutate it. Unsupported layouts always fall back.
            body.InsertBefore(pixels, body.Create(OpCodes.Ldloc, locals[4]));
            body.InsertBefore(pixels, body.Create(OpCodes.Ldloc_3));
            body.InsertBefore(pixels, body.Create(OpCodes.Ldloc_0));
            body.InsertBefore(pixels, body.Create(OpCodes.Ldloc_1));
            body.InsertBefore(pixels, body.Create(OpCodes.Call, module.ImportReference(remember!)));
        }
        // Leave (not Br) so both original finally blocks dispose their resources.
        body.InsertBefore(pixels, body.Create(OpCodes.Leave, result));
        body.InsertBefore(pixels, original);
    }
}
