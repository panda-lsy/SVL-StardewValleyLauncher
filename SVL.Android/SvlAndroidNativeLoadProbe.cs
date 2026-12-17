#if SVL_A7_NATIVE_LOAD_PROBE
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Audio;
using Mono.Cecil;
using MonoMod.Core.Platforms;
using MonoMod.Utils;
using Newtonsoft.Json;
using Newtonsoft.Json.Bson;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>
/// Opt-in debug-only isolated read-only load probe for prepared native
/// StardewValley 1.6.15.3 + SMAPI 4.3.2.1. Only loads assemblies and inspects
/// types/inheritance/signatures in a collectible AssemblyLoadContext; never runs
/// Game.Run, SCore.RunInteractively, class constructors, or save/Mod IO.
/// </summary>
internal static class SvlAndroidNativeLoadProbe
{
    private const int MaxLines = 400;

    internal static string Run(string? packageName, long build, string? fingerprint,
        int contentAssetCount, string reportPath, Action<string> record, CancellationToken token)
    {
        var lines = new List<string>();
        DirectoryInfo? scratch = null;
        NativeProbeLoadContext? alc = null;
        try
        {
            lines.Add($"A7.6b start {DateTime.UtcNow:O}");
            lines.Add($"runtime={RuntimeInformation.FrameworkDescription}; compiled={System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled}");
            SvlAndroidMonoModSystem.EnsureInstalled(line => lines.Add(line));

            var apkPaths = AndroidSmapiPreparation.ResolveVerifiedApkPaths(packageName, build, fingerprint, token);
            var runtimeRoot = AndroidSmapiPreparation.RuntimeRoot(packageName!, build);
            var prepared = AndroidSmapiRuntime.Inspect(runtimeRoot, contentAssetCount, token)
                ?? throw new InvalidOperationException("No prepared native SMAPI runtime found.");
            lines.Add($"prepared={prepared.Version}; dir={prepared.Directory}");

            var dependencies = AndroidSmapiHostDependencyAudit.Inspect(prepared.Directory, token);
            scratch = Directory.CreateTempSubdirectory("svl-native-load-deps-");
            var closure = AndroidSmapiApkDependencies.ExtractClosure(apkPaths, dependencies, scratch.FullName, token);
            lines.Add($"extracted={closure.Extracted.Count} missingAllowed={string.Join(",", closure.MissingAllowedFiles)}");
            foreach (var dep in closure.Extracted)
                lines.Add($"  dep {dep.FileName} -> {dep.FullIdentity} ({dep.Size}B)");

            var gameDllPath = Path.Combine(prepared.Directory, "game", "StardewValley.dll");
            var candidate = SvlAndroidNativeContentPatcher.Prepare(gameDllPath, token);
            lines.Add($"patchedGame={candidate.Image.Length}B sha256={candidate.CandidateSha256[..12]} enums={candidate.EnumResolutions}");

            alc = new NativeProbeLoadContext(prepared.Directory, scratch.FullName, lines);
            var svAsm = alc.LoadStardewValley(candidate.Image);
            lines.Add($"loaded {svAsm.GetName().FullName}");

            var (svTotal, svOk, svFail) = ScanCoreAndTypes(svAsm, "StardewValley",
            [
                ("StardewValley.GameRunner", t => $"game={typeof(Game).IsAssignableFrom(t)}"),
                ("StardewValley.Game1", _ => "ok"),
                ("StardewValley.LocalizedContentManager", t => $"nativeContent={typeof(SvlAndroidNativeContentManager).IsAssignableFrom(t)}"),
                ("StardewValley.KeyboardDispatcher", _ => "ok")
            ], () => new MemoryStream(candidate.Image, writable: false), lines, token);

            var smapiPath = Path.Combine(prepared.Directory, "smapi", "StardewModdingAPI.dll");
            var smapiAsm = alc.LoadFromPathIfRegular(smapiPath);
            lines.Add($"loaded {smapiAsm.GetName().FullName}");

            var (smTotal, smOk, smFail) = ScanCoreAndTypes(smapiAsm, "StardewModdingAPI",
            [
                ("StardewModdingAPI.Framework.SCore", _ => "ok"),
                ("StardewModdingAPI.Framework.SGameRunner", t => $"game={typeof(Game).IsAssignableFrom(t)}"),
                ("StardewModdingAPI.Framework.SGame", t => $"game={typeof(Game).IsAssignableFrom(t)}"),
                ("StardewModdingAPI.Mobile.Facade.OggStreamSoundEffect", InspectOggStreamSoundEffect),
                ("StardewModdingAPI.Mobile.Facade.SoundEffectVorbis", t => $"se={typeof(SoundEffect).IsAssignableFrom(t)}"),
                ("StardewModdingAPI.Mobile.Audio.CustomAudioCueModificationManager", _ => "ok"),
                ("StardewModdingAPI.Mobile.Audio.CueDefExtends", _ => "ok"),
                ("StardewModdingAPI.Mobile.Facade.OggStream", _ => "ok")
            ], () => File.Open(smapiPath, FileMode.Open, FileAccess.Read, FileShare.Read), lines, token);

            var summary = $"A7.6b native load probe complete: SV {svOk}/{svTotal} (fail {svFail}), SMAPI {smOk}/{smTotal} (fail {smFail}), blocked={alc.BlockedCount}";
            lines.Add(summary);
            record(summary);
            return reportPath;
        }
        catch (Exception ex)
        {
            lines.Add($"A7.6b FAILED: {ex.GetType().Name}: {ex.Message}");
            if (!string.IsNullOrWhiteSpace(ex.StackTrace))
            {
                foreach (var frame in ex.StackTrace.Split('\n').Take(10))
                    lines.Add("  at " + frame.Trim());
            }
            throw;
        }
        finally
        {
            try
            {
                if (lines.Count > MaxLines)
                    lines.RemoveRange(MaxLines, lines.Count - MaxLines);
                File.WriteAllLines(reportPath, lines, new UTF8Encoding(false));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            try { alc?.Unload(); } catch { }
            try { scratch?.Delete(recursive: true); } catch { }
        }
    }

    private static string InspectOggStreamSoundEffect(Type type)
    {
        var isSoundEffect = typeof(SoundEffect).IsAssignableFrom(type);
        var pooled = type.GetMethod("GetPooledInstance",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [typeof(bool)], null);
        var decl = pooled?.DeclaringType?.Name ?? "<null>";
        var baseDecl = pooled?.GetBaseDefinition().DeclaringType?.Name ?? "<null>";
        return $"se={isSoundEffect}; GetPooled={decl}->{baseDecl}";
    }

    private static (int Total, int Loaded, int Failed) ScanCoreAndTypes(
        Assembly assembly, string label, (string TypeName, Func<Type, string> Check)[] coreChecks,
        Func<Stream> openMetadata, List<string> lines, CancellationToken token)
    {
        foreach (var (typeName, check) in coreChecks)
        {
            try
            {
                var type = assembly.GetType(typeName, throwOnError: true)!;
                lines.Add($"core {label} {typeName}: {check(type)}");
            }
            catch (Exception ex)
            {
                var detail = ex is ReflectionTypeLoadException rtle && rtle.LoaderExceptions.Length > 0
                    ? rtle.LoaderExceptions[0]?.Message ?? ex.Message
                    : ex.Message;
                lines.Add($"core {label} {typeName} FAILED: {ex.GetType().Name}: {detail}");
            }
        }

        try
        {
            var all = assembly.GetTypes();
            lines.Add($"scan {label}: {all.Length}/{all.Length} types loaded (0 failed)");
            return (all.Length, all.Length, 0);
        }
        catch (ReflectionTypeLoadException ex)
        {
            var types = ex.Types ?? [];
            int loaded = types.Count(t => t is not null);
            int failed = types.Length - loaded;
            lines.Add($"scan {label}: {loaded}/{types.Length} types loaded ({failed} failed)");
            var distinct = ex.LoaderExceptions
                .Where(e => e is not null)
                .Select(e => $"{e!.GetType().Name}: {e.Message.Replace('\r', ' ').Replace('\n', ' ')}")
                .Distinct(StringComparer.Ordinal)
                .OrderBy(s => s, StringComparer.Ordinal)
                .Take(25)
                .ToArray();
            lines.Add($"scan {label} distinct LoaderExceptions ({distinct.Length} shown):");
            foreach (var item in distinct)
                lines.Add("  " + item);
            return (types.Length, loaded, failed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            lines.Add($"scan {label}: GetTypes() threw {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}; falling back to metadata per-type scan");
            return ScanTypesViaMetadata(assembly, label, openMetadata, lines, token);
        }
    }

    private static (int Total, int Loaded, int Failed) ScanTypesViaMetadata(
        Assembly assembly, string label, Func<Stream> openMetadata, List<string> lines, CancellationToken token)
    {
        var defs = new List<(int Token, string ClrName)>();
        using (var stream = openMetadata())
        using (var peReader = new PEReader(stream, PEStreamOptions.LeaveOpen))
        {
            var mr = peReader.GetMetadataReader(MetadataReaderOptions.None);
            foreach (var handle in mr.TypeDefinitions)
            {
                var td = mr.GetTypeDefinition(handle);
                if (td.GetDeclaringType().IsNil && mr.GetString(td.Name) == "<Module>")
                    continue;
                defs.Add((MetadataTokens.GetToken(handle), BuildClrName(mr, handle)));
            }
        }

        var module = assembly.ManifestModule;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int loaded = 0, failed = 0;
        var errors = new Dictionary<string, (int Count, List<string> Samples)>(StringComparer.Ordinal);

        foreach (var (typeToken, clrName) in defs)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                Type? resolved = null;
                try
                {
                    resolved = module.ResolveType(typeToken);
                }
                catch (ArgumentException)
                {
                }
                catch (NotSupportedException)
                {
                }

                _ = resolved ?? assembly.GetType(clrName, throwOnError: true);
                loaded++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                failed++;
                var key = $"{ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}";
                if (!errors.TryGetValue(key, out var entry))
                {
                    entry = (0, new List<string>());
                    errors[key] = entry;
                }
                if (entry.Samples.Count < 5)
                    entry.Samples.Add(clrName);
                errors[key] = (entry.Count + 1, entry.Samples);
            }
        }

        lines.Add($"scan {label}: {loaded}/{defs.Count} types loaded ({failed} failed) via metadata per-type fallback in {sw.ElapsedMilliseconds}ms");
        if (errors.Count > 0)
        {
            var top = errors
                .OrderByDescending(e => e.Value.Count)
                .ThenBy(e => e.Key, StringComparer.Ordinal)
                .Take(25)
                .ToArray();
            lines.Add($"scan {label} distinct load errors ({errors.Count} total, {top.Length} shown):");
            foreach (var entry in top)
                lines.Add($"  [{entry.Value.Count}x] {entry.Key} (e.g. {string.Join(", ", entry.Value.Samples)})");
        }

        return (defs.Count, loaded, failed);
    }

    private static string BuildClrName(MetadataReader mr, TypeDefinitionHandle handle)
    {
        var names = new Stack<string>();
        string rootNs = string.Empty;
        var current = handle;
        while (!current.IsNil)
        {
            var td = mr.GetTypeDefinition(current);
            names.Push(mr.GetString(td.Name));
            var parent = td.GetDeclaringType();
            if (parent.IsNil)
                rootNs = mr.GetString(td.Namespace);
            current = parent;
        }

        var joined = string.Join("+", names);
        return string.IsNullOrEmpty(rootNs) ? joined : rootNs + "." + joined;
    }

    private sealed class NativeProbeLoadContext : AssemblyLoadContext
    {
        private static readonly HashSet<string> AllowedSmapiPrivate = new(StringComparer.OrdinalIgnoreCase)
        {
            "StardewModdingAPI", "SMAPI.Toolkit", "SMAPI.Toolkit.CoreInterfaces",
            "DeepCloner", "HtmlAgilityPack", "Markdig", "NVorbis",
            "Pathoschild.Http.Client", "Pintail", "TMXTile", "TextCopy", "VdfConverter",
            "Mono.Cecil.Mdb", "Mono.Cecil.Pdb", "Mono.Cecil.Rocks"
        };

        private static readonly HashSet<string> SmapiFallbackNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "System.Net.Http.Formatting", "System.CodeDom", "System.Management"
        };

        private readonly string _gameDir;
        private readonly string _smapiDir;
        private readonly string _scratchDir;
        private readonly List<string> _lines;
        private readonly Dictionary<string, Assembly> _hostRedirects;
        private readonly Dictionary<string, Assembly> _loaded = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _notes = new(StringComparer.Ordinal);
        private Assembly? _stardewValley;

        public int BlockedCount { get; private set; }

        public NativeProbeLoadContext(string preparedDir, string scratchDir, List<string> lines)
            : base("SVL.A7.NativeLoadProbe", isCollectible: true)
        {
            _gameDir = Path.Combine(preparedDir, "game");
            _smapiDir = Path.Combine(preparedDir, "smapi");
            _scratchDir = scratchDir;
            _lines = lines;
            _hostRedirects = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase)
            {
                ["0Harmony"] = typeof(HarmonyLib.Harmony).Assembly,
                ["MonoMod.Core"] = typeof(PlatformTriple).Assembly,
                ["MonoMod.Utils"] = typeof(DynamicMethodDefinition).Assembly,
                ["MonoGame.Framework"] = typeof(Game).Assembly,
                ["Mono.Cecil"] = typeof(Mono.Cecil.AssemblyDefinition).Assembly,
                ["Newtonsoft.Json"] = typeof(JsonConvert).Assembly,
                ["Newtonsoft.Json.Bson"] = typeof(BsonDataReader).Assembly,
                ["Microsoft.Extensions.DependencyInjection.Abstractions"] = typeof(IServiceScope).Assembly
            };
        }

        public Assembly LoadStardewValley(byte[] image)
        {
            if (_stardewValley is null)
            {
                using var stream = new MemoryStream(image, writable: false);
                _stardewValley = LoadFromStream(stream);
                _loaded["StardewValley"] = _stardewValley;
            }
            return _stardewValley;
        }

        public Assembly LoadFromPathIfRegular(string path)
        {
            var full = Path.GetFullPath(path);
            if (!File.Exists(full) || File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint))
                throw new FileNotFoundException("Private assembly missing or reparse point: " + full);
            return LoadFromAssemblyPath(full);
        }

        private void NoteOnce(string text)
        {
            if (_notes.Add(text))
                _lines.Add(text);
        }

        protected override Assembly? Load(AssemblyName request)
        {
            var name = request.Name;
            if (string.IsNullOrWhiteSpace(name)) return null;

            if (_hostRedirects.TryGetValue(name, out var host))
            {
                var hv = host.GetName().Version;
                if (request.Version != hv)
                    NoteOnce($"redirect {name} {request.Version} -> host {hv}");
                return host;
            }

            if (name.Equals("StardewValley", StringComparison.OrdinalIgnoreCase))
            {
                if (request.Version is not null && _stardewValley is not null &&
                    request.Version != _stardewValley.GetName().Version)
                    NoteOnce($"redirect StardewValley {request.Version} -> {_stardewValley.GetName().Version}");
                return _stardewValley;
            }

            if (_loaded.TryGetValue(name, out var cached))
                return cached;

            if (name.Equals("StardewValley.GameData", StringComparison.OrdinalIgnoreCase))
            {
                var asm = LoadFromPathIfRegular(Path.Combine(_gameDir, "StardewValley.GameData.dll"));
                if (request.Version is not null && request.Version != asm.GetName().Version)
                    NoteOnce($"redirect StardewValley.GameData {request.Version} -> {asm.GetName().Version}");
                _loaded[name] = asm;
                return asm;
            }

            var scratchCandidate = Path.Combine(_scratchDir, name + ".dll");
            if (File.Exists(scratchCandidate) && !File.GetAttributes(scratchCandidate).HasFlag(FileAttributes.ReparsePoint))
            {
                var asm = LoadFromAssemblyPath(scratchCandidate);
                _loaded[name] = asm;
                return asm;
            }

            if (AllowedSmapiPrivate.Contains(name))
            {
                var smapiCandidate = Path.Combine(_smapiDir, name + ".dll");
                if (File.Exists(smapiCandidate) && !File.GetAttributes(smapiCandidate).HasFlag(FileAttributes.ReparsePoint))
                {
                    var asm = LoadFromAssemblyPath(smapiCandidate);
                    _loaded[name] = asm;
                    return asm;
                }
            }

            if (SmapiFallbackNames.Contains(name))
            {
                try
                {
                    return Default.LoadFromAssemblyName(request);
                }
                catch (FileNotFoundException)
                {
                    var smapiCandidate = Path.Combine(_smapiDir, name + ".dll");
                    if (File.Exists(smapiCandidate) && !File.GetAttributes(smapiCandidate).HasFlag(FileAttributes.ReparsePoint))
                    {
                        var asm = LoadFromAssemblyPath(smapiCandidate);
                        NoteOnce($"smapi-fallback {name} ({asm.GetName().Version})");
                        _loaded[name] = asm;
                        return asm;
                    }
                }
            }

            if (AndroidSmapiIsolatedAssemblyContext.IsProtected(name) ||
                name.StartsWith("MonoMod.", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            BlockedCount++;
            NoteOnce($"blocked {request.FullName}");
            return null;
        }
    }
}
#endif
