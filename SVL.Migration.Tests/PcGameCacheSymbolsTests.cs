using System.Reflection.PortableExecutable;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SVL.Android;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class PcGameCacheSymbolsTests
{
    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void CacheRetainsOnlyEmbeddedSymbols(bool embedded)
    {
        using var original = ModuleDefinition.CreateModule("Sample", ModuleKind.Dll);
        var method = new MethodDefinition("Run", MethodAttributes.Public | MethodAttributes.Static, original.TypeSystem.Void);
        original.Types[0].Methods.Add(method);
        var variable = new VariableDefinition(original.TypeSystem.Int32);
        method.Body.Variables.Add(variable);
        var ret = Instruction.Create(OpCodes.Ret);
        method.Body.Instructions.Add(ret);
        method.DebugInformation.Scope = new ScopeDebugInformation(ret, null);
        method.DebugInformation.Scope.Variables.Add(new VariableDebugInformation(variable, "sampleLocal"));
        using var input = OpenTemporaryImage();
        original.Write(input, new WriterParameters
        {
            WriteSymbols = embedded,
            SymbolWriterProvider = embedded ? new EmbeddedPortablePdbWriterProvider() : null
        });
        input.Position = 0;
        using var module = ModuleDefinition.ReadModule(input);
        var writer = PcGameCacheSymbols.Prepare(module);
        module.Types[0].Methods[0].Body.Instructions.Insert(0, Instruction.Create(OpCodes.Nop));
        using var output = OpenTemporaryImage();
        module.Write(output, writer);
        output.Position = 0;
        using var pe = new PEReader(output);
        Assert.AreEqual(embedded ? 1 : 0, pe.ReadDebugDirectory().Count(e => e.Type == DebugDirectoryEntryType.EmbeddedPortablePdb));
        if (embedded) CollectionAssert.Contains(ReadLocalNames(pe), "sampleLocal");
    }

    [TestMethod]
    public void SteamAssemblyPreservesNamedLocalsForSpaceCore()
    {
        var root = Environment.GetEnvironmentVariable("SVL_TEST_PC_GAME_DIR");
        var file = Path.Combine(root ?? "", "Stardew Valley.dll");
        if (string.IsNullOrEmpty(root) || !File.Exists(file)) Assert.Inconclusive("Requires PC game metadata.");
        using var input = new MemoryStream(File.ReadAllBytes(file), writable: false);
        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(root);
        using var game = AssemblyDefinition.ReadAssembly(input, new ReaderParameters { AssemblyResolver = resolver });
        var writer = PcGameCacheSymbols.Prepare(game.MainModule);
        if (!writer.WriteSymbols) Assert.Inconclusive("This game build has no embedded symbols.");
        using var output = OpenTemporaryImage();
        game.Write(output, writer);
        output.Position = 0;
        using var sourcePe = new PEReader(File.OpenRead(file));
        using var cachedPe = new PEReader(output);
        var names = ReadLocalNames(sourcePe);
        Assert.IsTrue(names.Length > 0);
        CollectionAssert.AreEquivalent(names, ReadLocalNames(cachedPe));
    }

    // Cecil embeds a CodeView file name even when all PDB bytes stay inside the DLL.
    private static FileStream OpenTemporaryImage() => new(
        Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew,
        FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);

    private static string[] ReadLocalNames(PEReader pe)
    {
        var entry = pe.ReadDebugDirectory().Single(e => e.Type == DebugDirectoryEntryType.EmbeddedPortablePdb);
        using var symbols = pe.ReadEmbeddedPortablePdbDebugDirectoryData(entry);
        var reader = symbols.GetMetadataReader();
        return reader.LocalVariables.Select(handle => reader.GetString(reader.GetLocalVariable(handle).Name)).ToArray();
    }
}
