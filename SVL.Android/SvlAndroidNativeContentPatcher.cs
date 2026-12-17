using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace SVL.Android;

/// <summary>Produces an in-memory, content and event compatibility candidate from a
/// verified prepared game assembly. Does not execute or persist the result.</summary>
internal static class SvlAndroidNativeContentPatcher
{
    internal sealed record Candidate(byte[] Image, string OriginalSha256, string CandidateSha256, int EnumResolutions);
    private const string OriginalBase = "Microsoft.Xna.Framework.Content.ContentManager";
    private const string Localized = "StardewValley.LocalizedContentManager";

    internal static Candidate Prepare(string verifiedGamePath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input = File.OpenRead(verifiedGamePath);
        if (input.Length is <= 0 or > 48 * 1024 * 1024)
            throw new InvalidDataException("Native game assembly size invalid.");
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new InvalidDataException("Native game changed.");
        using var original = new MemoryStream(bytes, writable: false);
        // Cecil must resolve enum constants in the verified adjacent GameData
        // and original MonoGame metadata when writing the private candidate.
        // This resolver is metadata-only; it never loads those assemblies into CLR.
        using var resolver = new SvlNativeExactMetadataAssemblies(Path.GetDirectoryName(Path.GetFullPath(verifiedGamePath))!);
        using var reference = typeof(SvlAndroidNativeContentPatcher).Assembly.GetManifestResourceStream(SvlNativeMetadataResolver.ResourceName)
            ?? throw new InvalidDataException("SDK reference metadata missing.");
        using var metadata = new SvlNativeMetadataResolver(resolver, reference);
        using var assembly = AssemblyDefinition.ReadAssembly(original,
            new ReaderParameters { InMemory = true, AssemblyResolver = resolver, MetadataResolver = metadata });
        if (assembly.Name.Name != "StardewValley" || assembly.Name.Version != new Version(1, 6, 15, 3) ||
            assembly.Name.HasPublicKey)
            throw new NotSupportedException("Unverified native game identity.");
        var module = assembly.MainModule;
        var type = module.GetType(Localized) ?? throw new InvalidDataException("LocalizedContentManager missing.");
        if (type.BaseType?.FullName != OriginalBase)
            throw new InvalidDataException("Unexpected localized content base.");

        var ctor = type.Methods.Single(m => m.IsConstructor && !m.IsStatic && m.HasBody &&
            m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(
                new[] { "System.IServiceProvider", "System.String", "System.Globalization.CultureInfo" }));
        var baseCall = ctor.Body.Instructions.Single(i => i.OpCode == OpCodes.Call &&
            i.Operand is MethodReference r && r.DeclaringType.FullName == OriginalBase && r.Name == ".ctor" &&
            r.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(
                new[] { "System.IServiceProvider", "System.String" }));
        var load = type.Methods.Single(m => m.Name == "LoadImpl" && m.HasBody && m.GenericParameters.Count == 1);
        var loadCall = load.Body.Instructions.Single(i => i.OpCode == OpCodes.Call &&
            i.Operand is GenericInstanceMethod r && r.DeclaringType.FullName == OriginalBase && r.Name == "Load" &&
            r.GenericArguments.Count == 1 && r.Parameters.Count == 1);
        var exists = type.Methods.Single(m => m.Name == "DoesAssetExistInternal" && m.HasBody &&
            !m.IsStatic && m.ReturnType.MetadataType == MetadataType.Boolean && m.Parameters.Count == 1 &&
            m.Parameters[0].ParameterType.MetadataType == MetadataType.String);
        if (!exists.Body.Instructions.Any(i => i.Operand is MethodReference r &&
            r.DeclaringType.FullName == Localized && r.Name == "EnsureManifestInitialized") ||
            exists.Body.ExceptionHandlers.Count != 0)
            throw new InvalidDataException("Unexpected localized manifest lookup.");

        var bridge = typeof(SvlAndroidNativeContentManager);
        type.BaseType = module.ImportReference(bridge);
        baseCall.Operand = module.ImportReference(bridge.GetConstructor([typeof(IServiceProvider), typeof(string)])!);
        var loadBridge = new GenericInstanceMethod(module.ImportReference(bridge.GetMethod("Load")!));
        loadBridge.GenericArguments.Add(load.GenericParameters[0]);
        loadCall.Operand = loadBridge;
        // Replace only the manifest-based asset existence lookup with the
        // mounted APK index. Preserve localization fallback and all other methods.
        exists.Body.Instructions.Clear();
        exists.Body.Variables.Clear();
        exists.Body.InitLocals = false;
        var il = exists.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, module.ImportReference(bridge.GetMethod(nameof(SvlAndroidNativeContentManager.ContainsNativeAsset))!));
        il.Emit(OpCodes.Ret);
        PatchEvents(module, token);
        token.ThrowIfCancellationRequested();
        using var output = new MemoryStream();
        assembly.Write(output, new WriterParameters { DeterministicMvid = true });
        var candidate = output.ToArray();
        // Re-read the candidate and check the exact three edits before reporting.
        using var check = AssemblyDefinition.ReadAssembly(new MemoryStream(candidate, writable: false));
        var changed = check.MainModule.GetType(Localized);
        if (changed.BaseType.FullName != bridge.FullName ||
            !changed.Methods.Single(m => m.Name == "LoadImpl" && m.GenericParameters.Count == 1)
                .Body.Instructions.Any(i => i.Operand is MethodReference r && r.DeclaringType.FullName == bridge.FullName && r.Name == "Load") ||
            !changed.Methods.Single(m => m.Name == "DoesAssetExistInternal").Body.Instructions
                .Any(i => i.Operand is MethodReference r && r.DeclaringType.FullName == bridge.FullName && r.Name == "ContainsNativeAsset"))
            throw new InvalidDataException("Native content candidate verification failed.");
        VerifyEvents(check.MainModule, token);
        return new(candidate, Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Convert.ToHexStringLower(SHA256.HashData(candidate)), metadata.EnumResolutions);
    }

    // Exact call sites observed in the installed 1.6.15.3 build. A new
    // caller or changed shape requires review rather than silently skipping.
    private static readonly (string Type, string Method, string Owner, string Name, string Handler, string Bridge)[] EventSites =
    [
        ("StardewValley.GameRunner", ".ctor", "Microsoft.Xna.Framework.Game", "add_Exiting",
            "System.EventHandler`1<System.EventArgs>", nameof(SvlAndroidNativeEventBridge.RegisterExiting)),
        ("StardewValley.KeyboardDispatcher", ".ctor", "Microsoft.Xna.Framework.GameWindow", "add_TextInput",
            "System.EventHandler`1<Microsoft.Xna.Framework.TextInputEventArgs>", nameof(SvlAndroidNativeEventBridge.RegisterTextInput)),
        ("StardewValley.KeyboardDispatcher", "Cleanup", "Microsoft.Xna.Framework.GameWindow", "remove_TextInput",
            "System.EventHandler`1<Microsoft.Xna.Framework.TextInputEventArgs>", nameof(SvlAndroidNativeEventBridge.UnregisterTextInput))
    ];

    private static void PatchEvents(ModuleDefinition module, CancellationToken token)
    {
        foreach (var site in EventSites)
        {
            token.ThrowIfCancellationRequested();
            var type = module.GetType(site.Type) ?? throw new InvalidDataException("Native event owner missing.");
            var calls = type.Methods.Where(m => m.Name == site.Method && m.HasBody)
                .SelectMany(m => m.Body.Instructions)
                .Where(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
                    i.Operand is MethodReference r && r.HasThis && r.DeclaringType.FullName == site.Owner &&
                    r.Name == site.Name && r.ReturnType.MetadataType == MetadataType.Void &&
                    r.Parameters.Count == 1 && r.Parameters[0].ParameterType.FullName == site.Handler).ToArray();
            if (calls.Length != 1) throw new InvalidDataException("Unexpected native event call: " + site.Name);
            var bridge = typeof(SvlAndroidNativeEventBridge).GetMethod(site.Bridge)
                ?? throw new InvalidDataException("Native event bridge missing.");
            calls[0].OpCode = OpCodes.Call;
            calls[0].Operand = module.ImportReference(bridge);
        }
    }

    private static void VerifyEvents(ModuleDefinition module, CancellationToken token)
    {
        foreach (var site in EventSites)
        {
            token.ThrowIfCancellationRequested();
            var methods = module.GetType(site.Type).Methods.Where(m => m.Name == site.Method && m.HasBody);
            var calls = methods.SelectMany(m => m.Body.Instructions).ToArray();
            if (calls.Count(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference r &&
                r.DeclaringType.FullName == typeof(SvlAndroidNativeEventBridge).FullName && r.Name == site.Bridge &&
                !r.HasThis && r.Parameters.Count == 2 && r.ReturnType.MetadataType == MetadataType.Void) != 1 ||
                calls.Any(i => i.Operand is MethodReference r && r.DeclaringType.FullName == site.Owner && r.Name == site.Name))
                throw new InvalidDataException("Native event candidate verification failed: " + site.Name);
        }
    }
}
