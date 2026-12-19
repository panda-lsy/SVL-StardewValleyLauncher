using Mono.Cecil;
using Mono.Cecil.Cil;

if (args is ["--check-android-trim", .. var inputs])
    return AndroidTrimCheck.Run(inputs);

if (args is ["--inspect-native", var gameDirectory] && Directory.Exists(gameDirectory))
{
    var report = SVL.Core.Platform.Services.AndroidPcNativeDependencyAuditor.Inspect(gameDirectory);
    Console.WriteLine(report.ToDiagnosticText());
    return report.MissingAssemblies.Count == 0 ? 0 : 1;
}

if (args.Length is < 1 or > 2 || !File.Exists(args[0]))
{
    Console.Error.WriteLine("Usage: SvlPcEntryInspection <owned-game-dll> [official-android-monogame-dll]");
    Console.Error.WriteLine("       SvlPcEntryInspection --inspect-native <owned-game-directory>");
    return 2;
}

using var assembly = AssemblyDefinition.ReadAssembly(args[0], new ReaderParameters
{
    ReadingMode = ReadingMode.Immediate, ReadSymbols = false
});

static IEnumerable<TypeDefinition> Traverse(TypeDefinition type)
{
    yield return type;
    foreach (var nested in type.NestedTypes)
        foreach (var child in Traverse(nested))
            yield return child;
}
var gameTypes = assembly.MainModule.Types.SelectMany(Traverse).ToList();

if (args.Length == 2 && File.Exists(args[1]))
{
    using var android = AssemblyDefinition.ReadAssembly(args[1], new ReaderParameters
    { ReadingMode = ReadingMode.Immediate, ReadSymbols = false });
    var androidTypes = android.MainModule.Types.SelectMany(Traverse).ToList();
    foreach (var typeName in new[] {
        "Microsoft.Xna.Framework.Audio.ReverbSettings",
        "Microsoft.Xna.Framework.Audio.AudioEngine",
        "Microsoft.Xna.Framework.Audio.Cue",
        "Microsoft.Xna.Framework.Audio.CueDefinition",
        "Microsoft.Xna.Framework.Audio.OggStreamSoundEffect",
        "Microsoft.Xna.Framework.Audio.SoundBank",
        "Microsoft.Xna.Framework.GameWindow",
    })
    {
        var type = androidTypes.FirstOrDefault(x => x.FullName == typeName);
        Console.WriteLine($"Android [{typeName}]: {(type is null ? "MISSING" : $"visibility={type.Attributes}, isValue={type.IsValueType}")}");
        if (type is null) continue;
        foreach (var method in type.Methods.Where(x => x.Name.Contains("Reverb", StringComparison.OrdinalIgnoreCase) ||
            x.Name.Contains("Category", StringComparison.OrdinalIgnoreCase) ||
            x.Name.Contains("TextInput", StringComparison.OrdinalIgnoreCase) ||
            x.Name.Contains("Pitch", StringComparison.OrdinalIgnoreCase) ||
            x.Name.Contains("Volume", StringComparison.OrdinalIgnoreCase)))
            Console.WriteLine($"  {method.FullName} virtual={method.IsVirtual} access={method.Attributes}");
    }
}

var nativeAudioLibrary = Path.Combine(Path.GetDirectoryName(args[0])!, "MonoGame.Framework.dll");
if (File.Exists(nativeAudioLibrary))
{
    using var pcMono = AssemblyDefinition.ReadAssembly(nativeAudioLibrary);
    foreach (var wanted in new[] { "Microsoft.Xna.Framework.Audio.CueDefinition", "Microsoft.Xna.Framework.Audio.OggStreamSoundEffect", "Microsoft.Xna.Framework.Audio.SoundBank", "Microsoft.Xna.Framework.Audio.SoundEffect" })
    {
        var type = pcMono.MainModule.Types.SelectMany(Traverse).FirstOrDefault(x=>x.FullName==wanted);
        Console.WriteLine($"PC AUDIO TYPE {wanted} => {type?.Attributes} value={type?.IsValueType} base={type?.BaseType?.FullName}");
        if (type == null) continue;
        foreach (var field in type.Fields) Console.WriteLine($" PC FIELD {field.FullName} access={field.Attributes}");
        foreach (var method in type.Methods.Where(x=>x.IsPublic || x.Name==".ctor"))
            Console.WriteLine($" PC METHOD {method.FullName} virt={method.IsVirtual}");
    }
}

foreach (var type in gameTypes)
{
    foreach (var method in type.Methods)
    {
        var missingTypes = new[] { "CueDefinition", "OggStreamSoundEffect" };
        if (missingTypes.Any(t=>method.FullName.Contains(t)))
            Console.WriteLine($"GAME AUDIO METHOD {method.FullName}");
        if (!method.HasBody) continue;
        foreach (var instruction in method.Body.Instructions)
        {
            if (instruction.Operand is not MemberReference member) continue;
            if (missingTypes.Any(t=>member.FullName.Contains(t)) ||
                (member.FullName.Contains("Microsoft.Xna.Framework.Audio.SoundBank") &&
                    (member.Name is "AddCue" or "Exists" or "GetCueDefinition")))
                Console.WriteLine($"GAME AUDIO CALL {method.FullName} IL_{instruction.Offset:x4}: {instruction.OpCode} {member.FullName}");
        }
    }
}

// Resource host diagnostics: inspect the actual content-loading inheritance/constructors.
foreach (var name in new[] { "StardewValley.LocalizedContentManager", "StardewValley.InstanceGame" })
{
    var t = gameTypes.FirstOrDefault(x=>x.FullName==name);
    Console.WriteLine($"GAME CONTENT TYPE {name} base={t?.BaseType?.FullName}");
    if (t is null) continue;
    foreach (var m in t.Methods.Where(x => x.Name is ".ctor" or "CreateContentManager" or "OpenStream" or "Load" or "get_Content" or "set_Content"))
        Console.WriteLine($" GAME CONTENT METHOD {m.FullName} virtual={m.IsVirtual}");
}
if (args.Length == 2 && File.Exists(args[1]))
{
    using var a = AssemblyDefinition.ReadAssembly(args[1]);
    foreach (var name in new[] { "Microsoft.Xna.Framework.Game", "Microsoft.Xna.Framework.Content.ContentManager" })
    {
        var t = a.MainModule.Types.FirstOrDefault(x=>x.FullName==name);
        Console.WriteLine($"ANDROID CONTENT TYPE {name} base={t?.BaseType?.FullName}");
        if (t is null) continue;
        foreach (var p in t.Properties.Where(x=>x.Name == "Content"))
            Console.WriteLine($" ANDROID CONTENT PROPERTY {p.Name} get={p.GetMethod?.Attributes} set={p.SetMethod?.Attributes}");
        foreach (var m in t.Methods.Where(x => x.Name is ".ctor" or "OpenStream" or "get_Content" or "set_Content"))
            Console.WriteLine($" ANDROID CONTENT METHOD {m.FullName} virtual={m.IsVirtual} attributes={m.Attributes}");
    }
}
// Precisely inspect names/signatures missing from Android MonoGame.
var missingApiNames = new HashSet<string>(StringComparer.Ordinal)
{
    "GetDisplayIndex", "GetDisplayBounds", "CenterOnDisplay",
    "SetImageSize", "get_ActualWidth", "get_ActualHeight",
    "GetCategoryIndex", "get_Pitch", "set_Pitch", "get_Volume", "set_Volume",
    "get_IsPitchBeingControlledByRPC"
};
using (var pc = AssemblyDefinition.ReadAssembly(Path.Combine(
    Path.GetDirectoryName(args[0])!, "MonoGame.Framework.dll")))
{
    foreach (var type in pc.MainModule.Types.SelectMany(Traverse).Where(x =>
        x.FullName is "Microsoft.Xna.Framework.GameWindow"
        or "Microsoft.Xna.Framework.Graphics.Texture2D"
        or "Microsoft.Xna.Framework.Audio.Cue"
        or "Microsoft.Xna.Framework.Audio.AudioEngine"))
        foreach (var method in type.Methods.Where(x => missingApiNames.Contains(x.Name)))
            Console.WriteLine($"MISSING PC SIGNATURE {method.FullName} virtual={method.IsVirtual}");
}
foreach (var type in gameTypes)
    foreach (var method in type.Methods.Where(x=>x.HasBody))
        foreach (var inst in method.Body.Instructions)
            if (inst.Operand is MethodReference member && missingApiNames.Contains(member.Name) &&
                member.DeclaringType.Scope.Name.StartsWith("MonoGame.Framework", StringComparison.OrdinalIgnoreCase))
                Console.WriteLine($"MISSING PC CALL {method.FullName} IL_{inst.Offset:x4}: {member.FullName}");

// Android input method/constructor ABI used to adapt PC MouseState to touch.
if (args.Length == 2 && File.Exists(args[1]))
{
    using var androidInput = AssemblyDefinition.ReadAssembly(args[1]);
    foreach (var wanted in new[] {
        "Microsoft.Xna.Framework.Input.Mouse",
        "Microsoft.Xna.Framework.Input.MouseState",
        "Microsoft.Xna.Framework.Input.Touch.TouchPanel",
        "Microsoft.Xna.Framework.Input.Touch.TouchCollection" })
    {
        var type = androidInput.MainModule.Types.FirstOrDefault(x=>x.FullName==wanted);
        Console.WriteLine($"ANDROID INPUT TYPE {wanted} base={type?.BaseType?.FullName}");
        if (type is null) continue;
        foreach (var m in type.Methods.Where(x=>x.IsPublic && (
            x.Name is ".ctor" or "GetState" or "SetPosition" or "get_X" or "get_Y"
            or "get_LeftButton" or "get_RightButton" or "get_ScrollWheelValue" or "get_Position")))
            Console.WriteLine($" ANDROID INPUT METHOD {m.FullName}");
        foreach (var f in type.Fields.Where(x=>x.IsPublic))
            Console.WriteLine($" ANDROID INPUT FIELD {f.FullName}");
    }
}
foreach (var type in gameTypes)
    foreach (var method in type.Methods.Where(x=>x.HasBody))
        foreach (var inst in method.Body.Instructions)
            if (inst.Operand is MethodReference member &&
                (member.DeclaringType.FullName is "Microsoft.Xna.Framework.Input.Mouse"
                 or "Microsoft.Xna.Framework.Input.Touch.TouchPanel") &&
                member.Name is "GetState" or "SetPosition")
                Console.WriteLine($"GAME INPUT CALL {method.FullName} IL_{inst.Offset:x4}: {member.FullName}");

foreach (var type in gameTypes)
    foreach (var method in type.Methods.Where(x => x.HasBody))
        foreach (var inst in method.Body.Instructions)
            if (inst.Operand is MethodReference member &&
                member.DeclaringType.FullName == "Microsoft.Xna.Framework.Input.Keyboard" &&
                member.Name == "GetState")
                Console.WriteLine($"GAME KEYBOARD CALL {method.FullName} IL_{inst.Offset:x4}: {member.FullName}");

var term = "Microsoft.Xna.Framework.Audio.ReverbSettings";
foreach (var type in gameTypes)
{
    foreach (var method in type.Methods)
    {
        if (method.ReturnType.FullName.Contains(term) ||
            method.Parameters.Any(p => p.ParameterType.FullName.Contains(term)) ||
            method.Overrides.Any(x => x.FullName.Contains(term)))
            Console.WriteLine($"Game method with ReverbSettings in signature: {method.FullName} virtual={method.IsVirtual} overrides={string.Join(",", method.Overrides.Select(x=>x.FullName))}");
        if (!method.HasBody) continue;
        var instructions = method.Body.Instructions;
        var hits = instructions.Where(i => i.Operand is MemberReference member &&
            member.FullName.Contains("ReverbSettings", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (hits.Length > 0)
        {
            Console.WriteLine($"Game references ReverbSettings: {method.FullName} ({hits.Length})");
            foreach (var hit in hits.Take(6))
                Console.WriteLine($"   IL_{hit.Offset:x4}: {hit.OpCode} {hit.Operand}");
        }
    }
}
foreach (var methodName in new[] { "StardewValley.Game1", "StardewValley.GameRunner", "StardewValley.LocalizedContentManager" })
{
    var type = gameTypes.FirstOrDefault(x => x.FullName == methodName);
    if (type is null) continue;
    foreach (var method in type.Methods.Where(m => m.HasBody &&
        (m.IsConstructor && !m.IsStatic || m.Name is "Initialize" or "InitializeSounds" or "InitializeMainInstance" or "DoThreadedInitTask")))
    {
        Console.WriteLine($"METHOD: {method.FullName}");
        foreach (var inst in method.Body.Instructions.Take(260))
        {
            var operand = inst.Operand is MemberReference member ? member.FullName : inst.Operand?.ToString();
            Console.WriteLine($"  IL_{inst.Offset:x4}: {inst.OpCode} {operand}");
        }
    }
}
return 0;
