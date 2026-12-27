using Mono.Cecil;

// Metadata only. Never load a game's code or fall back to the development PC's runtime.
internal static class AndroidTrimCheck
{
    public static int Run(string[] args)
    {
        if (args.Length is 0 or 2)
        {
            Console.Error.WriteLine("Usage: --check-android-trim <linked-dir> [<android-mono-runtime-dir> <client.dll> ...]");
            return 2;
        }

        try
        {
            using var linked = new PackResolver(args[0]);
            CheckHost(linked);
            Console.WriteLine("Linked PC host: MonoGame, SMAPI PNG decoding, Harmony, MonoMod, Mono emit and XML contracts OK.");
            if (args.Length == 1) return 0;

            // Compare against the APK's patched Android MonoGame, not the PC DLL or
            // the NuGet original. Both can differ from the actual pre-link ABI.
            using var original = new PackResolver(Path.Combine(args[1], "native"), Path.Combine(args[1], "lib", "net10.0"),
                Path.Combine(args[0], "..", "svl-audio"));
            original.RequireType("MonoGame.Framework", "Microsoft.Xna.Framework.Input.GamePadState");
            original.RequireType("System.Private.CoreLib", "System.Reflection.Emit.DynamicMethod");
            var missing = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var client in args.Skip(2))
            {
                var before = ResolveFrameworkReferences(client, original);
                if (before.Count == 0)
                    throw new InvalidDataException($"No Android framework references resolved for {Path.GetFileName(client)}.");
                var count = before.Count;
                before.ExceptWith(ResolveFrameworkReferences(client, linked));
                var affected = before.Select(r => r.Split(':', 2)[0]).Distinct().Order(StringComparer.Ordinal);
                var detail = before.Count == 0 ? "" : $" [{string.Join(", ", affected)}]";
                Console.WriteLine($"{Path.GetFileName(client)}: {before.Count} missing / {count} Android framework references.{detail}");
                missing.UnionWith(before);
            }

            foreach (var name in missing.Take(30)) Console.Error.WriteLine(name);
            Console.WriteLine($"Distinct missing framework references: {missing.Count}");
            return missing.Count == 0 ? 0 : 1;
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or InvalidDataException or AssemblyResolutionException)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    private static void CheckHost(PackResolver linked)
    {
        var adapter = linked.RequireType("SVL.Android", "SVL.Android.SvlAndroidMonoModSystem");
        const MethodImplAttributes flags = MethodImplAttributes.NoInlining | MethodImplAttributes.NoOptimization;
        if (!adapter.Methods.Any(m => m.Name == "IflagsProbe" && (m.ImplAttributes & flags) == flags))
            throw new InvalidDataException("The MonoMethod flags probe or its attributes are missing.");
        var dynamicMethod = linked.RequireType("System.Private.CoreLib", "System.Reflection.Emit.DynamicMethod");
        if (!dynamicMethod.Methods.Any(m => m.Name == "CreateDynMethod") ||
            !dynamicMethod.Fields.Any(f => f.Name is "_mhandle" or "mhandle"))
            throw new InvalidDataException("Mono DynamicMethod contract changed; recheck the ARM64 adapter.");

        // Game1.oldPadState is resolved during SMAPI startup, before game creation.
        linked.RequireType("MonoGame.Framework", "Microsoft.Xna.Framework.Input.GamePadState");
        linked.RequireMethod("System.Threading.Tasks.Parallel", "System.Threading.Tasks.Parallel", "For",
            "System.Int32", "System.Int32", "System.Threading.Tasks.ParallelOptions", "System.Action`1<System.Int32>");
        var blend = linked.RequireType("MonoGame.Framework", "Microsoft.Xna.Framework.Graphics.GraphicsExtensions")
            .Methods.Single(m => m.Name == "GetBlendEquationMode");
        var modes = blend.Body.Instructions.Single(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Switch)
            .Operand as Mono.Cecil.Cil.Instruction[];
        if (modes is not { Length: 5 } || !Equals(modes[3].Operand, 0x8007) || !Equals(modes[4].Operand, 0x8008))
            throw new InvalidDataException("Missing ES3 Min/Max blend equations for DynamicShader.");
        const string audio = "Microsoft.Xna.Framework.Audio.";
        var engine = linked.RequireType("MonoGame.Framework", audio + "AudioEngine");
        var reverb = linked.RequireType("MonoGame.Framework", audio + "ReverbSettings");
        if (!reverb.IsPublic || !engine.Fields.Any(f => f.IsPublic && f.Name == "_reverbSettings" &&
                f.FieldType.FullName == reverb.FullName))
            throw new InvalidDataException("Missing MonoGame XACT reverb bridge.");
        linked.RequireMethod("MonoGame.Framework", reverb.FullName, "set_Item", "System.Int32", "System.Single");
        var sound = linked.RequireType("MonoGame.Framework", audio + "SoundEffect");
        // These references are resolved only after SMAPI loads external Mods.
        // Tractor probes the desktop Ogg device. UI Info Suite 2 registers a
        // single-effect cue and uses the nested enum in a nullable signature.
        var ogg = linked.RequireType("MonoGame.Framework", audio + "OggStreamSoundEffect");
        var cue = linked.RequireType("MonoGame.Framework", audio + "CueDefinition");
        var limit = cue.NestedTypes.SingleOrDefault(t => t.Name == "LimitBehavior");
        if (!ogg.IsPublic || ogg.BaseType.FullName != sound.FullName ||
            limit is not { IsNestedPublic: true, IsEnum: true } ||
            !limit.Fields.Any(f => f.Name == "ReplaceOldest" && Equals(f.Constant, 2)) ||
            !limit.Fields.Any(f => f.Name == "FailToPlay" && Equals(f.Constant, 0)) ||
            !cue.Fields.Any(f => f.IsPublic && f.Name == "instanceLimit" && f.FieldType.FullName == "System.Int32") ||
            !cue.Fields.Any(f => f.IsPublic && f.Name == "limitBehavior" && f.FieldType.FullName == limit.FullName))
            throw new InvalidDataException("Missing desktop Mod audio contracts.");
        linked.RequireMethod("MonoGame.Framework", ogg.FullName, ".ctor", "System.String");
        foreach (var argument in new[] { sound.FullName, sound.FullName + "[]" })
            linked.RequireMethod("MonoGame.Framework", cue.FullName, "SetSound", argument,
                "System.Int32", "System.Boolean", "System.Boolean");
        var apply = sound.Methods.SingleOrDefault(m => m.Name == "PlatformSetReverbSettings");
        foreach (var getter in new[] { "get_DecayTimeSec", "get_ReverbGainDb" })
            if (apply?.HasBody != true || !apply.Body.Instructions.Any(i =>
                    i.Operand is MethodReference m && m.DeclaringType.FullName == reverb.FullName && m.Name == getter))
                throw new InvalidDataException($"Missing XACT reverb mapping: {getter}.");
        // SMAPI 4.5.2 ModContentManager.LoadRawImageData is loaded after linking.
        // Avalonia alone doesn't retain the Stream overload or premultiplied pixels.
        var bitmap = linked.RequireType("SkiaSharp", "SkiaSharp.SKBitmap");
        var color = linked.RequireType("SkiaSharp", "SkiaSharp.SKPMColor");
        RequireSignature(bitmap, "SkiaSharp.SKBitmap SkiaSharp.SKBitmap::Decode(System.IO.Stream)");
        RequireSignature(bitmap, "SkiaSharp.SKColor[] SkiaSharp.SKBitmap::get_Pixels()");
        foreach (var dimension in new[] { "Width", "Height" })
            RequireSignature(bitmap, $"System.Int32 SkiaSharp.SKBitmap::get_{dimension}()");
        RequireSignature(color, "SkiaSharp.SKPMColor[] SkiaSharp.SKPMColor::PreMultiply(SkiaSharp.SKColor[])");
        foreach (var channel in new[] { "Red", "Green", "Blue", "Alpha" })
            RequireSignature(color, $"System.Byte SkiaSharp.SKPMColor::get_{channel}()");
        linked.RequireType("0Harmony", "HarmonyLib.Harmony");
        linked.RequireType("MonoMod.Core", "MonoMod.Core.Platforms.PlatformTriple");
        linked.RequireType("MonoMod.Utils", "MonoMod.Utils.DynamicMethodDefinition");
        linked.RequireType("System.Private.Xml", "System.Xml.Serialization.XmlSerializer");
        linked.RequireType("System.Private.Xml", "System.Xml.Serialization.XmlArrayAttribute");
        linked.RequireType("System.IO.FileSystem.Watcher", "System.IO.FileSystemWatcher");
        // Keep representative members used by dynamically loaded mods in the
        // no-game CI check too. A type alone can survive while its overloads don't.
        linked.RequireMethod("Microsoft.CSharp", "Microsoft.CSharp.RuntimeBinder.Binder", "GetMember");
        linked.RequireMethod("System.Reflection.Metadata", "System.Reflection.Metadata.MetadataReader", "GetLocalScopes");
        linked.RequireMethod("System.Collections.Concurrent", "System.Collections.Concurrent.ConcurrentDictionary`2", "AddOrUpdate");
        linked.RequireType("System.Net.Mail", "System.Net.Mime.MediaTypeNames");
        linked.RequireMethod("System.Text.Json", "System.Text.Json.JsonSerializer", "Deserialize",
            "System.IO.Stream", "System.Text.Json.JsonSerializerOptions");
        linked.RequireMethod("System.IO.Pipes", "System.IO.Pipes.NamedPipeClientStream", ".ctor",
            "System.String", "System.String", "System.IO.Pipes.PipeDirection", "System.IO.Pipes.PipeOptions");
    }

    private static void RequireSignature(TypeDefinition type, string signature)
    {
        if (!type.Methods.Any(m => m.IsPublic && m.FullName == signature))
            throw new InvalidDataException($"Missing SMAPI PNG API: {signature}.");
    }

    private static HashSet<string> ResolveFrameworkReferences(string client, PackResolver resolver)
    {
        using var module = ModuleDefinition.ReadModule(client, new ReaderParameters { AssemblyResolver = resolver });
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in module.GetTypeReferences().Cast<MemberReference>().Concat(module.GetMemberReferences()))
        {
            var type = (member as TypeReference ?? member.DeclaringType).GetElementType();
            if (type.Scope is not AssemblyNameReference scope || !resolver.Contains(scope.Name)) continue;
            try
            {
                if (member.Resolve() is not null)
                    found.Add($"{scope.Name}: {member.FullName}");
            }
            catch (AssemblyResolutionException) { /* e.g. a missing forwarded type's assembly */ }
            catch (ResolutionException) { /* not available in this pack */ }
        }
        return found;
    }

    // Index only actual pack files. Cecil's default search also probes the GAC and host runtime.
    private sealed class PackResolver(params string[] directories) : DefaultAssemblyResolver
    {
        private readonly Dictionary<string, string> _paths = directories
            .SelectMany(dir => Directory.EnumerateFiles(dir, "*.dll"))
            .ToDictionary(path => Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase);

        public bool Contains(string name) => _paths.ContainsKey(name);

        public override AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
        {
            if (!_paths.TryGetValue(name.Name, out var path)) throw new AssemblyResolutionException(name);
            return AssemblyDefinition.ReadAssembly(path, new ReaderParameters { AssemblyResolver = this });
        }

        public TypeDefinition RequireType(string assembly, string type) =>
            Resolve(new AssemblyNameReference(assembly, null)).MainModule.GetType(type)
            ?? throw new InvalidDataException($"Missing {assembly}: {type}.");

        public void RequireMethod(string assembly, string type, string method, params string[] parameters)
        {
            if (!RequireType(assembly, type).Methods.Any(m => m.Name == method &&
                (parameters.Length == 0 || m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(parameters))))
                throw new InvalidDataException($"Missing {assembly}: {type}.{method}.");
        }
    }
}
