using Mono.Cecil;
using Mono.Cecil.Cil;

namespace SVL.Android;

internal static class PcGameCacheSymbols
{
    // SpaceCore reads method-local names from the running game DLL. Load before any IL
    // edits so Cecil can remap the scopes and sequence points to the rewritten methods.
    // Do not search for or copy external .pdb files next to an imported game.
    internal static WriterParameters Prepare(ModuleDefinition module)
    {
        if (!module.GetDebugHeader().Entries.Any(entry =>
                entry.Directory.Type == ImageDebugType.EmbeddedPortablePdb))
            return new WriterParameters();

        if (!module.HasSymbols)
            module.ReadSymbols(new EmbeddedPortablePdbReaderProvider().GetSymbolReader(module, module.Name));

        return new WriterParameters
        {
            WriteSymbols = true,
            SymbolWriterProvider = new EmbeddedPortablePdbWriterProvider()
        };
    }
}
