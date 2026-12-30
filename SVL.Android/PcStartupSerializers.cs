#nullable enable
using System.Diagnostics;
using System.Xml.Serialization;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace SVL.Android;

// Scoped to construction of SMAPI's core, before mods run. The original
// SaveGame initializer still publishes all five fields in their original order.
// Workers build only serializers, never a SaveGame instance or any save data.
public sealed class PcStartupSerializers : IDisposable
{
    [ThreadStatic] private static PcStartupSerializers? _current;
    private readonly Dictionary<Type, (Type[] Extras, Task<XmlSerializer?> Pending)> _pending = new();
    private int _calls, _hits;
    private long _ticks;
    private readonly Func<long>? _cpuNs;
    private readonly bool _parallel;
    internal int PendingCount => _pending.Count;
    private readonly string?[] _roots = new string?[2];
    internal string Summary => $"serializerHits={_hits}/{_calls}; serializerMs={_ticks * 1000 / Stopwatch.Frequency}" +
        _roots[0] + _roots[1];

    internal PcStartupSerializers(Func<long>? cpuNs = null, bool parallel = false)
    {
        _cpuNs = cpuNs;
        _parallel = parallel;
        _current = this;
    }

    public static void Queue(Type type, Type[] extras)
    {
        // Generating even the three smaller serializers concurrently runs Mono
        // code generation inside SaveGame..cctor. Never wait for workers there.
        if (_current is not { _parallel: true } active || active._pending.Count >= 4 || active._pending.ContainsKey(type) ||
            Environment.ProcessorCount < 4) return;
        active._pending.Add(type, (extras, Task.Run<XmlSerializer?>(() =>
        {
            try { return new XmlSerializer(type, extras); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
        })));
    }

    public static XmlSerializer Create(Type type, Type[] extras)
    {
        if (_current is not { } active) return new XmlSerializer(type, extras);
        int position = active._calls++;
        var cpu = position < 2 ? active._cpuNs?.Invoke() ?? -1 : -1;
        var start = Stopwatch.GetTimestamp();
        try
        {
            // Never wait on a worker inside a type initializer: it might itself
            // require a type lock. Failures and late work use the original ctor.
            if (active._pending.Remove(type, out var slot) && extras.AsSpan().SequenceEqual(slot.Extras) &&
                slot.Pending.IsCompletedSuccessfully && slot.Pending.Result is { } serializer)
            {
                active._hits++;
                return serializer;
            }
            return new XmlSerializer(type, extras);
        }
        finally
        {
            long ticks = Stopwatch.GetTimestamp() - start;
            active._ticks += ticks;
            if (position < 2)
            {
                long finish = cpu >= 0 ? active._cpuNs!() : -1;
                string field = position == 0 ? "SaveGame" : "Farmer";
                active._roots[position] = $"; xml{field}Us={ticks * 1000000 / Stopwatch.Frequency}" +
                    $"; xml{field}CpuUs={(cpu < 0 || finish < cpu ? -1 : (finish - cpu) / 1000)}";
            }
        }
    }

    public void Dispose()
    {
        _pending.Clear();
        if (ReferenceEquals(_current, this)) _current = null;
    }

    // Only enter the verified five-field initializer early. CLR still owns
    // publication and any initialization failure. Never wait inside the cctor.
    internal const string Verified = "__SvlSerializerWarmupV2";

    // Mono can hoist beforefieldinit checks even for a string dictionary.
    // Keep all five loads at their original branches, behind non-inlined
    // getters that read the live field (including any subsequent Mod edits).
    private static void IsolateXmlReads(ModuleDefinition module, TypeDefinition save, string[] roots)
    {
        var lookup = module.GetType("StardewValley.SaveSerialization.SaveSerializer");
        var get = lookup?.Methods.FirstOrDefault(m => m.Name == "GetSerializer" && m.IsStatic && m.Parameters.Count == 1);
        if (lookup == null || get?.HasBody != true ||
            lookup.Methods.Any(m => m.Name.StartsWith("__SvlRead", StringComparison.Ordinal))) return;
        var reads = get.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldsfld &&
            i.Operand is FieldDefinition f && f.DeclaringType == save).ToArray();
        if (!reads.Select(i => ((FieldDefinition)i.Operand).Name).SequenceEqual(roots)) return;
        foreach (var site in reads)
        {
            var field = (FieldDefinition)site.Operand;
            var getter = new MethodDefinition("__SvlRead" + field.Name,
                MethodAttributes.Private | MethodAttributes.Static, field.FieldType) { NoInlining = true };
            lookup.Methods.Add(getter);
            var il = getter.Body.GetILProcessor();
            il.Emit(OpCodes.Ldsfld, field);
            il.Emit(OpCodes.Ret);
            site.OpCode = OpCodes.Call;
            site.Operand = getter;
        }
    }

    internal static Task<string> Start(Type saveGame, Func<long>? cpuNs)
    {
        return Task.Run(() =>
        {
            using var scope = new PcStartupSerializers(cpuNs, parallel: true);
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(saveGame.TypeHandle);
            return scope.Summary;
        });
    }

    internal static bool Apply(ModuleDefinition module, bool parallelFarmer = true, bool isolateReads = false)
    {
        // Clone only verified constant typeof/Type[] expressions, never game logic.
        if (module.Assembly.Name.Version is not { Major: 1, Minor: 6, Build: 15 }) return false;
        var ctor = module.GetType("StardewValley.SaveGame")?.Methods.SingleOrDefault(m => m.Name == ".cctor");
        if (ctor?.HasBody != true || ctor.Body.HasExceptionHandlers ||
            ctor.DeclaringType.Fields.Any(f => f.Name == Verified)) return false;
        var code = ctor.Body.Instructions;
        string[] fields = ["serializer", "farmerSerializer", "locationSerializer",
            "descriptionElementSerializer", "legacyDescriptionElementSerializer"];
        var calls = new List<Instruction>();
        var warm = new List<Instruction>();
        int first = 0;
        for (var i = 0; i < code.Count - 1; i++)
        {
            var step = code[i];
            if (step.OpCode == OpCodes.Newobj)
            {
                if (calls.Count >= fields.Length || step.Operand is not MethodReference
                    { FullName: "System.Void System.Xml.Serialization.XmlSerializer::.ctor(System.Type,System.Type[])" } ||
                    code[i + 1].OpCode != OpCodes.Stsfld || code[i + 1].Operand is not FieldReference field ||
                    field.DeclaringType != ctor.DeclaringType || field.Name != fields[calls.Count]) return false;
                if (calls.Count >= (parallelFarmer ? 1 : 2))
                {
                    for (var j = first; j < i; j++)
                    {
                        var clone = Instruction.Create(OpCodes.Nop);
                        clone.OpCode = code[j].OpCode;
                        clone.Operand = code[j].Operand;
                        warm.Add(clone);
                    }
                    warm.Add(Instruction.Create(OpCodes.Call, module.ImportReference(
                        typeof(PcStartupSerializers).GetMethod(nameof(Queue))!)));
                }
                calls.Add(step);
                first = ++i + 1;
            }
            else if (!(step.OpCode == OpCodes.Ldtoken && step.Operand is TypeReference ||
                       step.OpCode == OpCodes.Call && step.Operand is MethodReference
                           { FullName: "System.Type System.Type::GetTypeFromHandle(System.RuntimeTypeHandle)" } ||
                       step.OpCode == OpCodes.Newarr && step.Operand is TypeReference { FullName: "System.Type" } ||
                       step.OpCode.Code is Code.Dup or Code.Stelem_Ref or Code.Ldc_I4_0 or Code.Ldc_I4_1 or
                       Code.Ldc_I4_2 or Code.Ldc_I4_3 or Code.Ldc_I4_4 or Code.Ldc_I4_5)) return false;
        }
        if (calls.Count != fields.Length || first != code.Count - 1 || code[^1].OpCode != OpCodes.Ret) return false;
        if (isolateReads) IsolateXmlReads(module, ctor.DeclaringType, fields);
        var il = ctor.Body.GetILProcessor();
        var head = code[0];
        foreach (var instruction in warm) il.InsertBefore(head, instruction);
        var create = module.ImportReference(typeof(PcStartupSerializers).GetMethod(nameof(Create))!);
        foreach (var call in calls)
        {
            call.OpCode = OpCodes.Call;
            call.Operand = create;
        }
        ctor.DeclaringType.Fields.Add(new FieldDefinition(Verified,
            FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.Literal |
            FieldAttributes.HasDefault, module.TypeSystem.Boolean) { Constant = true });
        return true;
    }
}
