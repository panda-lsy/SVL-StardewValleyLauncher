#if SVL_A7_NATIVE_LOAD_PROBE
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using HarmonyLib;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Audio;
using Microsoft.Xna.Framework.Graphics;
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
    private const int MaxLines = 800;

    internal static string Run(string? packageName, long build, string? fingerprint,
        string reportPath, Action<string> record, CancellationToken token)
    {
        var lines = new List<string>();
        DirectoryInfo? scratch = null;
        NativeProbeLoadContext? alc = null;
        try
        {
            lines.Add($"A7.6c start {DateTime.UtcNow:O}");
            lines.Add($"runtime={RuntimeInformation.FrameworkDescription}; compiled={System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled}");
            SvlAndroidMonoModSystem.EnsureInstalled(line => lines.Add(line));

            var apkPaths = AndroidSmapiPreparation.ResolveVerifiedApkPaths(packageName, build, fingerprint, token);
            var runtimeRoot = AndroidSmapiPreparation.RuntimeRoot(packageName!, build);
            var prepared = AndroidSmapiRuntime.InspectInstalled(runtimeRoot, apkPaths, token)
                ?? throw new InvalidOperationException("No prepared native SMAPI runtime found.");
            AndroidSmapiPreparation.ResolveVerifiedApkPaths(packageName, build, fingerprint, token);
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
            var game1Type = svAsm.GetType("StardewValley.Game1", throwOnError: false);

            var (smTotal, smOk, smFail) = ScanCoreAndTypes(smapiAsm, "StardewModdingAPI",
            [
                ("StardewModdingAPI.Framework.SCore", _ => "ok"),
                ("StardewModdingAPI.Framework.SGameRunner", t => $"game={typeof(Game).IsAssignableFrom(t)}"),
                ("StardewModdingAPI.Framework.SGame", t => $"game1={game1Type is not null && game1Type.IsAssignableFrom(t)}"),
                ("StardewModdingAPI.Mobile.Facade.OggStreamSoundEffect", InspectOggStreamSoundEffect),
                ("StardewModdingAPI.Mobile.Facade.SoundEffectVorbis", t => $"se={typeof(SoundEffect).IsAssignableFrom(t)}"),
                ("StardewModdingAPI.Mobile.Audio.CustomAudioCueModificationManager", _ => "ok"),
                ("StardewModdingAPI.Mobile.Audio.CueDefExtends", _ => "ok"),
                ("StardewModdingAPI.Mobile.Facade.OggStream", _ => "ok")
            ], () => File.Open(smapiPath, FileMode.Open, FileAccess.Read, FileShare.Read), lines, token);

            var (cTotal, cOk, cWarn, cFail, hResolved, hDynamic, hMissing) = RunContractAudit(svAsm, smapiAsm, lines, token);

            var summary = $"A7.6c native load probe complete: SV {svOk}/{svTotal} (fail {svFail}), SMAPI {smOk}/{smTotal} (fail {smFail}), blocked={alc.BlockedCount} (unique {alc.BlockedUniqueCount}), contracts={cOk}/{cTotal} (warn {cWarn}, fail {cFail}), harmony={hResolved} resolved / {hDynamic} dynamic / {hMissing} missing";
            lines.Add(summary);
            record(summary);
            return reportPath;
        }
        catch (Exception ex)
        {
            lines.Add($"A7.6c FAILED: {ex.GetType().Name}: {ex.Message}");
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

    private static (int Total, int Ok, int Warn, int Fail, int HResolved, int HDynamic, int HMissing) RunContractAudit(
        Assembly svAsm, Assembly smapiAsm, List<string> lines, CancellationToken token)
    {
        const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        const BindingFlags DeclaredAny = Any | BindingFlags.DeclaredOnly;
        int total = 0, ok = 0, warn = 0, fail = 0;

        void Check(string name, bool passed, string detail, bool warnOnly = false)
        {
            total++;
            if (passed)
            {
                ok++;
                return;
            }
            if (warnOnly)
            {
                warn++;
                lines.Add($"contract WARN {name}: {detail}");
            }
            else
            {
                fail++;
                lines.Add($"contract FAIL {name}: {detail}");
            }
        }

        // (a) Host MonoGame visibility and reflection contracts
        var isXAct = typeof(SoundEffectInstance).GetField("_isXAct", Any);
        bool isXActOk = isXAct is not null && isXAct.FieldType == typeof(bool) && isXAct.IsPublic;
        lines.Add($"contract host _isXAct: present={isXAct is not null}, public={isXAct?.IsPublic == true}, type={isXAct?.FieldType.FullName ?? "<null>"}");
        Check("MonoGame.SoundEffectInstance._isXAct", isXActOk, "missing, wrong type, or non-public");

        var mgAsm = typeof(SpriteBatch).Assembly;
        var sbType = mgAsm.GetType("Microsoft.Xna.Framework.Graphics.SpriteBatcher", throwOnError: false);
        Check("MonoGame.SpriteBatcher", sbType is not null, "type missing");
        if (sbType is not null)
        {
            foreach (var fn in new[] { "_batchItemCount", "_batchItemList", "_device", "_vertexArray" })
                Check($"MonoGame.SpriteBatcher.{fn}", sbType.GetField(fn, Any) is not null, "field missing");
            foreach (var mn in new[] { "DrawBatch", "FlushVertexArray" })
                Check($"MonoGame.SpriteBatcher.{mn}", sbType.GetMethod(mn, Any) is not null, "method missing");
        }

        var sbiType = mgAsm.GetType("Microsoft.Xna.Framework.Graphics.SpriteBatchItem", throwOnError: false);
        Check("MonoGame.SpriteBatchItem", sbiType is not null, "type missing");
        if (sbiType is not null)
        {
            foreach (var fn in new[] { "Texture", "vertexTL", "vertexTR", "vertexBL", "vertexBR" })
                Check($"MonoGame.SpriteBatchItem.{fn}", sbiType.GetField(fn, Any) is not null, "field missing");
        }

        Check("MonoGame.GraphicsDevice._graphicsMetrics",
            typeof(GraphicsDevice).GetField("_graphicsMetrics", Any) is not null, "field missing");

        var texType = typeof(Texture2D);
        foreach (var pn in new[] { "TexelWidth", "TexelHeight", "ActualWidth", "ActualHeight" })
            Check($"MonoGame.Texture2D.{pn}", texType.GetProperty(pn, Any) is not null, "property missing");
        Check("MonoGame.Texture2D.width",
            texType.GetField("width", Any) is not null || texType.GetProperty("width", Any) is not null, "width member missing");
        Check("MonoGame.Texture2D.height",
            texType.GetField("height", Any) is not null || texType.GetProperty("height", Any) is not null, "height member missing");
        Check("MonoGame.Texture2D.GetData",
            texType.GetMethods(Any).Any(m => m.Name == "GetData"), "GetData missing");

        foreach (var vc in new[] { "Vector2TypeConverter", "Vector3TypeConverter", "Vector4TypeConverter" })
        {
            var full = "Microsoft.Xna.Framework.Design." + vc;
            Check($"MonoGame.{vc}", typeof(Vector2).Assembly.GetType(full, throwOnError: false) is not null, "converter missing");
        }

        var cmType = typeof(Microsoft.Xna.Framework.Content.ContentManager);
        var loadedGetter = cmType.GetProperty("LoadedAssets", Any)?.GetMethod;
        Check("MonoGame.ContentManager.LoadedAssets",
            loadedGetter is not null && (loadedGetter.IsPublic || loadedGetter.IsFamily || loadedGetter.IsFamilyOrAssembly),
            "getter missing or inaccessible");
        var readAssetOk = cmType.GetMethods(Any).Any(m =>
            m.Name == "ReadAsset" && (m.IsPublic || m.IsFamily || m.IsFamilyOrAssembly));
        Check("MonoGame.ContentManager.ReadAsset", readAssetOk, "ReadAsset missing or inaccessible");

        // (b) MiniMonoModHotfix target presence (warn only)
        var hotfixReadOperand = typeof(Harmony).Assembly.GetType("HarmonyLib.MethodBodyReader", throwOnError: false)
            ?.GetMethod("ReadOperand", Any);
        lines.Add($"hotfix-target HarmonyLib.MethodBodyReader.ReadOperand: present={hotfixReadOperand is not null}");
        Check("MiniMonoModHotfix.ReadOperand", hotfixReadOperand is not null, "target missing", warnOnly: true);

        var hotfixResolveToken = typeof(DynamicMethodDefinition).Assembly
            .GetType("MonoMod.Utils.DynamicMethodDefinition+<>c__DisplayClass3_0", throwOnError: false)
            ?.GetMethod("<_CopyMethodToDefinition>g__ResolveTokenAs|1", Any);
        lines.Add($"hotfix-target MonoMod.Utils.ResolveTokenAs: present={hotfixResolveToken is not null}");
        Check("MiniMonoModHotfix.ResolveTokenAs", hotfixResolveToken is not null, "target missing", warnOnly: true);

        var hotfixRuntimeCache = typeof(object).Assembly.GetType("System.RuntimeType", throwOnError: false)
            ?.GetProperty("Cache", Any);
        lines.Add($"hotfix-target System.RuntimeType.Cache: present={hotfixRuntimeCache is not null}");
        Check("MiniMonoModHotfix.RuntimeTypeCache", hotfixRuntimeCache is not null, "target missing", warnOnly: true);

        // (c) Key SV & SMAPI member enumeration and entry contracts
        foreach (var name in new[]
        {
            "StardewValley.GameRunner", "StardewValley.Game1", "StardewValley.InstanceGame",
            "StardewValley.LocalizedContentManager", "StardewValley.KeyboardDispatcher",
            "StardewValley.Mobile.MobileDisplay"
        })
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var t = svAsm.GetType(name, throwOnError: true)!;
                _ = t.GetMembers(DeclaredAny);
                Check($"Members.SV.{name}", true, "ok");
            }
            catch (Exception ex)
            {
                Check($"Members.SV.{name}", false, $"{ex.GetType().Name}: {FirstLine(ex.Message)}");
            }
        }

        try
        {
            token.ThrowIfCancellationRequested();
            var ma = svAsm.GetType("StardewValley.MainActivity", throwOnError: true)!;
            var maMembers = ma.GetMembers(DeclaredAny);
            lines.Add($"contract MainActivity members: count={maMembers.Length}");
            Check("Members.SV.MainActivity", true, "ok", warnOnly: true);
        }
        catch (Exception ex)
        {
            Check("Members.SV.MainActivity", false, $"{ex.GetType().Name}: {FirstLine(ex.Message)}", warnOnly: true);
        }

        foreach (var name in new[]
        {
            "StardewModdingAPI.Program", "StardewModdingAPI.EarlyConstants", "StardewModdingAPI.Constants",
            "StardewModdingAPI.Framework.SCore", "StardewModdingAPI.Framework.SGameRunner",
            "StardewModdingAPI.Framework.SGame", "StardewModdingAPI.Framework.ContentCoordinator",
            "StardewModdingAPI.Framework.ContentManagers.BaseContentManager",
            "StardewModdingAPI.Framework.ContentManagers.GameContentManager",
            "StardewModdingAPI.Mobile.SMAPIActivityTool", "StardewModdingAPI.Mobile.AndroidPatcher",
            "StardewModdingAPI.Mobile.AndroidMainThread", "StardewModdingAPI.Mobile.AndroidContentLoaderManager",
            "StardewModdingAPI.Mobile.AndroidSaveLoaderManager", "StardewModdingAPI.Mobile.Facade.OggStreamSoundEffect",
            "StardewModdingAPI.Mobile.Facade.SoundEffectVorbis", "StardewModdingAPI.Mobile.Audio.CustomAudioCueModificationManager",
            "StardewModdingAPI.Mobile.Audio.CueDefExtends", "StardewModdingAPI.Mobile.Facade.OggStream",
            "MonoMod.Utils.MiniMonoModHotfix"
        })
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var t = smapiAsm.GetType(name, throwOnError: true)!;
                _ = t.GetMembers(DeclaredAny);
                Check($"Members.SMAPI.{name}", true, "ok");
            }
            catch (Exception ex)
            {
                Check($"Members.SMAPI.{name}", false, $"{ex.GetType().Name}: {FirstLine(ex.Message)}");
            }
        }

        var scoreType = smapiAsm.GetType("StardewModdingAPI.Framework.SCore", throwOnError: false);
        Check("Entry.SCore.Ctor",
            scoreType?.GetConstructor(Any, null, [typeof(string), typeof(bool), typeof(bool?)], null) is not null,
            "missing SCore(string, bool, bool?)");
        Check("Entry.SCore.RunInteractively",
            scoreType?.GetMethod("RunInteractively", Any, null, Type.EmptyTypes, null) is not null,
            "missing RunInteractively()");

        var actField = smapiAsm.GetType("StardewModdingAPI.Mobile.SMAPIActivityTool", throwOnError: false)
            ?.GetField("_activity", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        Check("Entry.SMAPIActivityTool._activity",
            actField is not null && typeof(global::Android.App.Activity).IsAssignableFrom(actField.FieldType),
            $"missing or unexpected type {actField?.FieldType.FullName}");

        var extDirField = smapiAsm.GetType("StardewModdingAPI.EarlyConstants", throwOnError: false)
            ?.GetField("<ExternalFilesDir>k__BackingField", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        Check("Entry.EarlyConstants.ExternalFilesDirField",
            extDirField is not null && extDirField.FieldType == typeof(string),
            $"missing or unexpected type {extDirField?.FieldType.FullName}");

        // (d) Read-only [HarmonyPatch] target resolution (never invokes HarmonyPrepare/TargetMethod/Patch)
        var (hResolved, hDynamic, hMissing) = AuditHarmonyAttributes(smapiAsm, lines, token);

        // (e) Manual patch critical targets (read-only)
        var farmChooser = svAsm.GetType("StardewValley.Menus.MobileFarmChooser", throwOnError: false);
        var charSource = svAsm.GetType("StardewValley.Menus.CharacterCustomization+Source", throwOnError: false);
        Check("Manual.MobileFarmChooser.optionButtonClick",
            farmChooser?.GetMethod("optionButtonClick", Any) is not null, "method missing");
        Check("Manual.MobileFarmChooser.Ctor7",
            farmChooser is not null && charSource is not null &&
            farmChooser.GetConstructor(Any, null,
                [typeof(int), typeof(int), typeof(int), typeof(int), charSource, typeof(bool), typeof(bool)], null) is not null,
            "7-param ctor missing");

        var letterMenu = svAsm.GetType("StardewValley.Menus.LetterViewerMenu", throwOnError: false);
        Check("Manual.LetterViewerMenu.CtorString",
            letterMenu?.GetConstructor(Any, null, [typeof(string)], null) is not null, "ctor(string) missing");
        Check("Manual.LetterViewerMenu.CtorInt",
            letterMenu?.GetConstructor(Any, null, [typeof(int)], null) is not null, "ctor(int) missing");
        Check("Manual.LetterViewerMenu.CtorStringStringBool",
            letterMenu?.GetConstructor(Any, null, [typeof(string), typeof(string), typeof(bool)], null) is not null,
            "ctor(string,string,bool) missing");
        var onPageChange = letterMenu?.GetMethod("OnPageChange", Any);
        lines.Add($"contract LetterViewerMenu.OnPageChange={onPageChange is not null}");
        Check("Manual.LetterViewerMenu.OnPageChange", onPageChange is not null, "OnPageChange=False", warnOnly: true);

        var genericGetData = texType.GetMethods(Any)
            .Any(m => m.Name == "GetData" && m.IsGenericMethodDefinition &&
                      m.GetGenericArguments().Length == 1 && m.GetParameters().Length == 1);
        Check("Manual.Texture2D.GetData<T>(T[])", genericGetData, "1-arg generic GetData missing");

        lines.Add($"contract summary: total={total}, ok={ok}, warn={warn}, fail={fail}");
        return (total, ok, warn, fail, hResolved, hDynamic, hMissing);
    }

    private static (int Resolved, int Dynamic, int Missing) AuditHarmonyAttributes(
        Assembly smapiAsm, List<string> lines, CancellationToken token)
    {
        const BindingFlags DeclaredAny = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        int resolved = 0, dynamic = 0, missing = 0;

        foreach (var type in smapiAsm.GetTypes().OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                bool hasTypeHarmony = type.GetCustomAttributes(inherit: false)
                    .Any(a => a.GetType().FullName?.StartsWith("HarmonyLib.HarmonyPatch", StringComparison.Ordinal) == true);
                var declaredMethods = type.GetMethods(DeclaredAny);
                bool hasDynamicMethodAttr = declaredMethods.Any(m => m.GetCustomAttributes(inherit: false)
                    .Any(a => a.GetType().FullName is "HarmonyLib.HarmonyTargetMethod" or "HarmonyLib.HarmonyTargetMethods"));
                var typeAnnotations = HarmonyMethodExtensions.GetFromType(type);

                var patchMethods = declaredMethods.Where(m =>
                {
                    var attrs = m.GetCustomAttributes(inherit: false);
                    bool hasAttr = attrs.Any(a => a.GetType().FullName is
                        "HarmonyLib.HarmonyPatch" or "HarmonyLib.HarmonyPrefix" or
                        "HarmonyLib.HarmonyPostfix" or "HarmonyLib.HarmonyTranspiler" or
                        "HarmonyLib.HarmonyFinalizer" or "HarmonyLib.HarmonyReversePatch");
                    if (hasAttr) return true;
                    return typeAnnotations.Count > 0 && m.IsStatic &&
                           m.Name is "Prefix" or "Postfix" or "Transpiler" or "Finalizer";
                }).ToArray();

                if (!hasTypeHarmony && patchMethods.Length == 0 && !hasDynamicMethodAttr)
                    continue;

                if (hasDynamicMethodAttr)
                {
                    dynamic++;
                    lines.Add($"harmony {type.Name}: dynamic target-method");
                    continue;
                }

                if (patchMethods.Length == 0)
                {
                    if (typeAnnotations.All(a => a.declaringType is null))
                    {
                        dynamic++;
                        lines.Add($"harmony {type.Name}: dynamic/manual");
                    }
                    else
                    {
                        foreach (var ta in typeAnnotations)
                            AuditSingleHarmonyTarget(type.Name, "(type)", ta, ref resolved, ref dynamic, ref missing, lines);
                    }
                    continue;
                }

                foreach (var pm in patchMethods)
                {
                    var methodAnns = HarmonyMethodExtensions.GetFromMethod(pm);
                    var combined = new List<HarmonyMethod>(typeAnnotations.Count + methodAnns.Count);
                    combined.AddRange(typeAnnotations);
                    combined.AddRange(methodAnns);
                    var merged = HarmonyMethod.Merge(combined);
                    AuditSingleHarmonyTarget(type.Name, pm.Name, merged, ref resolved, ref dynamic, ref missing, lines);
                }
            }
            catch (Exception ex)
            {
                missing++;
                lines.Add($"harmony {type.Name} ERROR: {ex.GetType().Name}: {FirstLine(ex.Message)}");
            }
        }

        lines.Add($"harmony summary: resolved={resolved}, dynamic={dynamic}, missing={missing}");
        return (resolved, dynamic, missing);
    }

    private static void AuditSingleHarmonyTarget(string owner, string patchMethod, HarmonyMethod merged,
        ref int resolved, ref int dynamic, ref int missing, List<string> lines)
    {
        var dt = merged.declaringType;
        if (dt is null)
        {
            dynamic++;
            lines.Add($"harmony {owner}.{patchMethod}: dynamic/manual");
            return;
        }

        var mt = merged.methodType;
        MethodBase? target = null;
        string targetDesc;
        bool ambiguous = false;

        if (mt == MethodType.Constructor)
        {
            targetDesc = $"{dt.FullName}..ctor({FormatArgTypes(merged.argumentTypes)})";
            target = AccessTools.DeclaredConstructor(dt, merged.argumentTypes);
        }
        else if (mt == MethodType.StaticConstructor)
        {
            targetDesc = $"{dt.FullName}..cctor()";
            target = AccessTools.DeclaredConstructor(dt, null, searchForStatic: true);
        }
        else if (mt == MethodType.Getter && !string.IsNullOrEmpty(merged.methodName))
        {
            targetDesc = $"{dt.FullName}.get_{merged.methodName}";
            target = AccessTools.PropertyGetter(dt, merged.methodName);
        }
        else if (mt == MethodType.Setter && !string.IsNullOrEmpty(merged.methodName))
        {
            targetDesc = $"{dt.FullName}.set_{merged.methodName}";
            target = AccessTools.PropertySetter(dt, merged.methodName);
        }
        else if (!string.IsNullOrEmpty(merged.methodName))
        {
            targetDesc = $"{dt.FullName}.{merged.methodName}({FormatArgTypes(merged.argumentTypes)})";
            if (merged.argumentTypes is null)
            {
                const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
                ambiguous = dt.GetMethods(All).Count(x => x.Name == merged.methodName) > 1;
            }
            target = AccessTools.DeclaredMethod(dt, merged.methodName, merged.argumentTypes)
                     ?? AccessTools.Method(dt, merged.methodName, merged.argumentTypes);
        }
        else
        {
            dynamic++;
            lines.Add($"harmony {owner}.{patchMethod}: dynamic/unspecified-method ({dt.FullName})");
            return;
        }

        if (target is not null)
        {
            resolved++;
            lines.Add($"harmony {owner}.{patchMethod} -> {targetDesc}: OK");
        }
        else
        {
            missing++;
            var ambNote = ambiguous ? " AMBIGUOUS" : string.Empty;
            lines.Add($"harmony {owner}.{patchMethod} -> {targetDesc}: MISSING{ambNote}");
        }
    }

    private static string FormatArgTypes(Type[]? types) =>
        types is null ? "*" : string.Join(",", types.Select(t => t.Name));

    private static string FirstLine(string message) =>
        message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? message;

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
        public int BlockedUniqueCount { get; private set; }
        private readonly HashSet<string> _blockedNames = new(StringComparer.Ordinal);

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
            if (_blockedNames.Add(request.FullName))
            {
                BlockedUniqueCount++;
                NoteOnce($"blocked {request.FullName}");
            }
            return null;
        }
    }
}
#endif
