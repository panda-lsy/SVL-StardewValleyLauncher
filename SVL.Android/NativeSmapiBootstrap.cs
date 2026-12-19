#if SVL_A7_NATIVE_LOAD_PROBE || SVL_TEST_NATIVE_BOOTSTRAP
#nullable enable
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using FileAttributes = System.IO.FileAttributes;

namespace SVL.Android;

/// <summary>
/// Runs only the audited Android SMAPI 4.3.2.1 path initializers. No Game1, Constants
/// (which reads Game1.version), Program.Main, SCore, user files or process-wide resolver.
/// A collectible context is for dependency separation, not a sandbox for arbitrary DLLs.
/// </summary>
internal static class NativeSmapiBootstrap
{
    private const string Entry = "StardewModdingAPI.dll";
    private const string EntryHash = "C065A42769A2496FF2DB30017BED6ABE9BCC9A893F7040DA8399C43F83F825F7";
    private const int EntrySize = 1_242_112;
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    internal static void Verify(string preparedSmapi, CancellationToken token, Action<Assembly, string>? verifyActivity = null)
    {
        token.ThrowIfCancellationRequested();
        var image = ReadEntry(Path.Combine(preparedSmapi, Entry));
        var instance = Directory.CreateTempSubdirectory("svl-native-smapi-");
        try
        {
            var root = instance.FullName;
            var internalDir = Path.Combine(root, "smapi-internal");
            Directory.CreateDirectory(internalDir);
            foreach (var name in new[] { "config.json", "metadata.json", "blacklist.json" })
            {
                token.ThrowIfCancellationRequested();
                var source = new FileInfo(Path.Combine(preparedSmapi, "smapi-internal", name));
                if (!source.Exists || source.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    source.Length is <= 0 or > 4 * 1024 * 1024)
                    throw new InvalidDataException("Android SMAPI 缺少有效的 " + name);
                source.CopyTo(Path.Combine(internalDir, name));
            }

            token.ThrowIfCancellationRequested();
            var candidate = BindDataToInstance(image, root);
#if SVL_TEST_NATIVE_BOOTSTRAP
            NativeSmapiTestImage.AdaptMachine(candidate);
#endif
            token.ThrowIfCancellationRequested();
            CheckInitializers(candidate, root, internalDir, token, verifyActivity);
        }
        finally
        {
            instance.Delete(recursive: true);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void CheckInitializers(byte[] candidate, string root, string internalDir, CancellationToken token,
        Action<Assembly, string>? verifyActivity)
    {
        var context = new BootstrapContext();
        try
        {
            using var input = new MemoryStream(candidate, writable: false);
            var assembly = context.LoadFromStream(input);
            if (AssemblyLoadContext.GetLoadContext(assembly) != context)
                throw new InvalidDataException("Android SMAPI 未加载到独立实例。");
            var early = assembly.GetType("StardewModdingAPI.EarlyConstants", throwOnError: true)!;
            var program = assembly.GetType("StardewModdingAPI.Program", throwOnError: true)!;
            RuntimeHelpers.RunClassConstructor(early.TypeHandle);
            CheckPath(early, "<ExternalFilesDir>k__BackingField", root);
            CheckPath(early, "<GamePath>k__BackingField", root);
            CheckPath(early, "InternalFilesPath", internalDir);
            RuntimeHelpers.RunClassConstructor(program.TypeHandle);
            CheckPath(program, "DllSearchPath", internalDir);
            token.ThrowIfCancellationRequested();
            verifyActivity?.Invoke(assembly, root);
            if (context.Assemblies.Any(a => a != assembly))
                throw new InvalidOperationException("预初始化加载了非预期程序集。");
        }
        finally { context.Unload(); }
    }

    private static void CheckPath(Type type, string name, string expected)
    {
        var field = type.GetField(name, Static);
        if (field?.FieldType != typeof(string))
            throw new InvalidDataException($"Android SMAPI 路径字段缺失：{type.Name}.{name}");
        if (field.GetValue(null) is not string { Length: > 0 } value)
            throw new InvalidDataException($"Android SMAPI 路径未初始化：{type.Name}.{name}");
        if (value != expected)
            throw new InvalidDataException($"Android SMAPI 私有路径不匹配：{type.Name}.{name}");
    }

    private static byte[] ReadEntry(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length != EntrySize)
            throw new InvalidDataException("仅支持已核验的 Android SMAPI 4.3.2.1。");
        using var stream = file.OpenRead();
        var bytes = new byte[EntrySize];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1 || Convert.ToHexString(SHA256.HashData(bytes)) != EntryHash)
            throw new InvalidDataException("Android SMAPI 入口与已核验版本不一致。");
        return bytes;
    }

    // Program.Start ultimately uses ExternalFilesDir/Mods even when --mods-path is set.
    // Neither Android's shared data path nor Assembly.Location is the instance root.
    // Replace just the two producers in the pinned initializer, keeping the stores
    // and all dependent path computations. No game/enum assembly resolution.
    private static byte[] BindDataToInstance(byte[] image, string root)
    {
        using var module = ModuleDefMD.Load(image);
        var early = module.Find("StardewModdingAPI.EarlyConstants", false);
        var body = early?.FindStaticConstructor()?.Body;
        if (body is null || body.HasExceptionHandlers || body.Instructions.Count < 10)
            throw new InvalidDataException("Android SMAPI 路径初始化结构不匹配。");
        var code = body.Instructions;
        if (code[0].Operand is not IMethod { FullName: "Android.Content.Context Android.App.Application::get_Context()" } ||
            code[4].OpCode != OpCodes.Stsfld || code[4].Operand is not IField external ||
            external.Name != "<ExternalFilesDir>k__BackingField" ||
            code[5].Operand is not IMethod { FullName: "System.Reflection.Assembly System.Reflection.Assembly::GetExecutingAssembly()" } ||
            code[8].OpCode != OpCodes.Stsfld || code[8].Operand is not IField game ||
            game.Name != "<GamePath>k__BackingField")
            throw new InvalidDataException("Android SMAPI 路径初始化字段不匹配。");

        for (var i = 0; i < 8; i++)
        {
            if (i == 4) continue;
            code[i].OpCode = i is 0 or 5 ? OpCodes.Ldstr : OpCodes.Nop;
            code[i].Operand = i is 0 or 5 ? root : null;
        }
        using var output = new MemoryStream();
        module.Write(output);
        return output.ToArray();
    }

    private sealed class BootstrapContext() : AssemblyLoadContext("SVL.Native.Early", isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name is "System.Runtime" or "System.Collections" or "System.Private.CoreLib"
                or "mscorlib" or "netstandard" or "Mono.Android" or "Java.Interop")
                return Default.LoadFromAssemblyName(name);
            throw new FileLoadException("Android SMAPI 预初始化不允许加载：" + name.Name);
        }

        protected override IntPtr LoadUnmanagedDll(string name) =>
            throw new DllNotFoundException("Android SMAPI 预初始化不允许加载原生库。");
    }
}
#endif
