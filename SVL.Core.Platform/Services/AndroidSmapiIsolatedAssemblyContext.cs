using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;

namespace SVL.Core.Platform.Services;

/// <summary>Exact-identity, explicitly supplied private files; no default resolver registration.
/// This is a loader primitive, not a native game entry point or compatibility override.</summary>
public sealed class AndroidSmapiIsolatedAssemblyContext : AssemblyLoadContext
{
    private sealed record Input(string Path, AssemblyName Identity, byte[] Digest);
    private readonly Dictionary<string, Input> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Assembly> _shared = new(StringComparer.OrdinalIgnoreCase);

    public AndroidSmapiIsolatedAssemblyContext(IEnumerable<string> files, IEnumerable<Assembly> shared)
        : base("SVL.Android.NativeProbe", isCollectible: true)
    {
        foreach (var assembly in shared)
        {
            var name = assembly.GetName();
            if (!_shared.TryAdd(name.Name!, assembly)) throw new InvalidDataException("重复共享程序集。");
        }
        foreach (var path in files)
        {
            var full = Path.GetFullPath(path);
            if (new FileInfo(full).Length > 48 * 1024 * 1024 || File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("私有程序集超限或为链接。");
            var name = AssemblyName.GetAssemblyName(full);
            if (IsProtected(name.Name!) || _shared.ContainsKey(name.Name!))
                throw new InvalidDataException("禁止加载私有框架副本：" + name.Name);
            using var stream = File.OpenRead(full);
            if (!_files.TryAdd(name.Name!, new(full, name, SHA256.HashData(stream))))
                throw new InvalidDataException("重复私有程序集：" + name.Name);
        }
    }

    public static bool IsProtected(string name) =>
        new[] { "mscorlib", "netstandard", "System", "Mono.Android", "Java.Interop", "MonoGame.Framework" }
            .Contains(name, StringComparer.OrdinalIgnoreCase) ||
        name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("SVL.", StringComparison.OrdinalIgnoreCase);

    public static bool ExactIdentity(AssemblyName requested, AssemblyName candidate) =>
        string.Equals(requested.Name, candidate.Name, StringComparison.OrdinalIgnoreCase) &&
        requested.Version == candidate.Version &&
        string.Equals(requested.CultureName ?? "", candidate.CultureName ?? "", StringComparison.OrdinalIgnoreCase) &&
        (requested.GetPublicKeyToken() ?? []).SequenceEqual(candidate.GetPublicKeyToken() ?? []);

    protected override Assembly Load(AssemblyName request)
    {
        if (request.Name is { } name)
        {
            if (_shared.TryGetValue(name, out var shared) && ExactIdentity(request, shared.GetName()))
                return shared;
            if (_files.TryGetValue(name, out var input) && ExactIdentity(request, input.Identity))
            {
                // Check the same byte buffer that is loaded, avoiding a path/hash race.
                using var file = File.OpenRead(input.Path);
                if (file.Length > 48 * 1024 * 1024) throw new FileLoadException("私有程序集过大：" + name);
                var data = new byte[(int)file.Length];
                file.ReadExactly(data);
                if (file.ReadByte() != -1 || !SHA256.HashData(data).SequenceEqual(input.Digest))
                    throw new FileLoadException("私有程序集已改变：" + name);
                using var stream = new MemoryStream(data, writable: false);
                return LoadFromStream(stream);
            }
        }
        throw new FileLoadException("未批准的程序集身份：" + request.FullName);
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName) =>
        throw new DllNotFoundException("原生依赖尚未批准：" + unmanagedDllName);
}
