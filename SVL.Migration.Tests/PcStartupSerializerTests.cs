using System.Xml.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SVL.Android;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class PcStartupSerializerTests
{
    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task PatchedInitializerRoundTripsInMemoryWithoutGameData(bool early)
    {
        using var assembly = AssemblyDefinition.CreateAssembly(
            new AssemblyNameDefinition("XmlProbe" + Guid.NewGuid().ToString("N"), new Version(1, 6, 15, 0)),
            "XmlProbe", ModuleKind.Dll);
        var module = assembly.MainModule;
        var holder = new TypeDefinition("StardewValley", "SaveGame",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed, module.TypeSystem.Object);
        module.Types.Add(holder);
        var ctor = new MethodDefinition(".cctor", MethodAttributes.Private | MethodAttributes.Static |
            MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, module.TypeSystem.Void);
        holder.Methods.Add(ctor);
        var il = ctor.Body.GetILProcessor();
        var getType = module.ImportReference(typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle)));
        var build = module.ImportReference(typeof(XmlSerializer).GetConstructor([typeof(Type), typeof(Type[])]));
        var examples = new (string Name, object Value)[]
        {
            ("serializer", "春天"), ("farmerSerializer", 42), ("locationSerializer", 19L),
            ("descriptionElementSerializer", false), ("legacyDescriptionElementSerializer", 5.5)
        };
        foreach (var (name, value) in examples)
        {
            var field = new FieldDefinition(name, FieldAttributes.Static | FieldAttributes.Public,
                module.ImportReference(typeof(XmlSerializer)));
            holder.Fields.Add(field);
            il.Emit(OpCodes.Ldtoken, module.ImportReference(value.GetType()));
            il.Emit(OpCodes.Call, getType);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Newarr, module.ImportReference(typeof(Type)));
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldtoken, module.ImportReference(typeof(decimal)));
            il.Emit(OpCodes.Call, getType);
            il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Newobj, build);
            il.Emit(OpCodes.Stsfld, field);
        }
        il.Emit(OpCodes.Ret);
        var lookup = new TypeDefinition("StardewValley.SaveSerialization", "SaveSerializer",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed, module.TypeSystem.Object);
        module.Types.Add(lookup);
        var read = new MethodDefinition("GetSerializer", MethodAttributes.Public | MethodAttributes.Static,
            module.ImportReference(typeof(XmlSerializer)));
        read.Parameters.Add(new ParameterDefinition(module.ImportReference(typeof(Type))));
        lookup.Methods.Add(read);
        var select = read.Body.GetILProcessor();
        foreach (var (name, value) in examples)
        {
            var next = select.Create(OpCodes.Nop);
            select.Emit(OpCodes.Ldarg_0);
            select.Emit(OpCodes.Ldtoken, module.ImportReference(value.GetType()));
            select.Emit(OpCodes.Call, getType);
            select.Emit(OpCodes.Bne_Un, next);
            select.Emit(OpCodes.Ldsfld, holder.Fields.Single(f => f.Name == name));
            select.Emit(OpCodes.Ret);
            select.Append(next);
        }
        select.Emit(OpCodes.Ldnull);
        select.Emit(OpCodes.Ret);
        Assert.IsTrue(PcStartupSerializers.Apply(module, parallelFarmer: early, isolateReads: early));
        Assert.AreEqual(early ? 5 : 0, lookup.Methods.Count(m => m.NoInlining));
        Assert.AreEqual(early ? 4 : 3, ctor.Body.Instructions.Count(i => i.Operand is MethodReference { Name: "Queue" }));
        using var stream = new MemoryStream();
        assembly.Write(stream);
        var type = System.Reflection.Assembly.Load(stream.ToArray()).GetType(holder.FullName, true);
        var resolve = type.Assembly.GetType(lookup.FullName, true).GetMethod(read.Name)
            .CreateDelegate<Func<Type, XmlSerializer>>();
        Assert.IsNull(resolve(typeof(DateTime)));
        long cpuNs = 0;
        string summary;
        if (early)
        {
            Assert.IsTrue(type.GetField(PcStartupSerializers.Verified,
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).IsLiteral);
            summary = await PcStartupSerializers.Start(type, () => cpuNs += 1000).WaitAsync(TimeSpan.FromSeconds(10));
        }
        else
        {
            using var scope = new PcStartupSerializers(() => cpuNs += 1000);
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(type.TypeHandle);
            summary = scope.Summary;
        }
        foreach (var (name, value) in examples)
        {
            var serializer = (XmlSerializer)type.GetField(name).GetValue(null);
            Assert.AreSame(serializer, resolve(value.GetType()));
            using var data = new MemoryStream();
            serializer.Serialize(data, value);
            data.Position = 0;
            Assert.AreEqual(value, serializer.Deserialize(data));
        }
        // A later Mod may replace the serializer. Never memoize the old instance.
        var replacement = new XmlSerializer(typeof(int));
        type.GetField("farmerSerializer").SetValue(null, replacement);
        Assert.AreSame(replacement, resolve(typeof(int)));
        StringAssert.Contains(summary, "/5;");
        StringAssert.Contains(summary, "xmlSaveGameCpuUs=1;");
        StringAssert.Contains(summary, "xmlFarmerCpuUs=1");
    }
}
