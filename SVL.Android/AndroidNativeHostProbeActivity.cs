using global::Android.App;
using global::Android.Content.PM;
using global::Android.OS;
using global::Android.Views;
using global::Android.Widget;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input.Touch;
using SVL.Core.Platform.Services;

namespace SVL.Android;

// A6 uses a synthetic game. The opt-in Debug A7 buttons separately inspect assemblies
// or initialize SMAPI paths; neither launches Game1, SCore or a user mod.
[Activity(Label = "SVL · Android 宿主诊断", Process = ":nativeprobe",
    Theme = "@android:style/Theme.NoTitleBar.Fullscreen", Exported = false, MainLauncher = false,
    ScreenOrientation = ScreenOrientation.SensorLandscape,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden)]
public sealed class AndroidNativeHostProbeActivity : AndroidGameActivity
{
    private NativeProbeGame? _game;
    private TextView? _status;
    private string? _report;
    private readonly object _gate = new();
    private int _events;
    private bool _resumed;
    private bool _started;
    private readonly CancellationTokenSource _lifetime = new();
    private AndroidGameContentSource? _content;
    private SvlAndroidNativeTitleScope? _titleScope;

    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        _report = Path.Combine(CacheDir!.AbsolutePath, "android-native-host-probe.txt");
        File.WriteAllText(_report, "");
        Record("create");
        LauncherActivity.EnableImmersiveLandscape(Window);
        var root = new FrameLayout(this);
        _status = new TextView(this) { Text = "A6 独立宿主：正在初始化", TextSize = 16 };
        _status.SetTextColor(global::Android.Graphics.Color.White);
        var header = new LinearLayout(this) { Orientation = Orientation.Vertical };
        header.SetBackgroundColor(global::Android.Graphics.Color.Argb(220, 28, 36, 48));
        var bar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var scroll = new HorizontalScrollView(this);
        scroll.AddView(bar);
        header.AddView(scroll);
        header.AddView(_status);
        var audio = new Button(this) { Text = "测试音频" };
        audio.Click += (_, _) => _game?.RequestAudio();
        bar.AddView(audio);
        var music = new Button(this) { Text = "流式音乐" };
        music.Click += (_, _) => _game?.RequestMusic();
        bar.AddView(music);
        var loop = new Button(this) { Text = "完整循环" };
        loop.Click += (_, _) => _game?.RequestMusic(fullLoop: true);
        bar.AddView(loop);
        var cue = new Button(this) { Text = "XACT Cue" };
        cue.Click += (_, _) => _game?.RequestCue();
        bar.AddView(cue);
        var namedMusic = new Button(this) { Text = "音乐 Cue" };
        namedMusic.Click += (_, _) => _game?.RequestCue(music: true);
        bar.AddView(namedMusic);
        var dynamicCue = new Button(this) { Text = "动态 Cue" };
        dynamicCue.Click += (_, _) => _game?.RequestDynamicCue();
        bar.AddView(dynamicCue);
        var package = Intent?.GetStringExtra("svl.native.package");
        var build = Intent?.GetLongExtra("svl.native.build", -1) ?? -1;
        var fingerprint = Intent?.GetStringExtra("svl.native.fingerprint");
#if SVL_A7_HARMONY_PROBE
        var harmonyProbe = new Button(this) { Text = "A7 Hook" };
        harmonyProbe.Click += (_, _) =>
        {
            harmonyProbe.Enabled = false;
            RunSyntheticHarmonyProbe();
        };
        bar.AddView(harmonyProbe);
#endif
#if SVL_A7_NATIVE_LOAD_PROBE
        var nativeLoadProbe = new Button(this) { Text = "A7.6 加载" };
        var early = new Button(this) { Text = "SMAPI 预初始化" };
        early.Click += async (_, _) =>
        {
            early.Enabled = nativeLoadProbe.Enabled = false;
            try
            {
                var token = _lifetime.Token;
                Record("A7.6d 正在核对分包与 SMAPI 私有路径…");
                await Task.Run(() => VerifyBootstrap(package, build, fingerprint, token), token);
                token.ThrowIfCancellationRequested();
                Record("A7.6d 路径初始化、Activity 绑定与释放通过。未启动游戏或加载 Mod。");
            }
            catch (System.OperationCanceledException) { }
            catch (Exception ex)
            {
                Record("A7.6d 预初始化失败：" + (ex is InvalidDataException or NotSupportedException
                    ? ex.Message : ex.GetBaseException().GetType().Name));
            }
            finally
            {
                if (!IsDestroyed) early.Enabled = nativeLoadProbe.Enabled = true;
            }
        };
        bar.AddView(early, 0);
        nativeLoadProbe.Click += async (_, _) =>
        {
            early.Enabled = nativeLoadProbe.Enabled = false;
            try
            {
                var content = _content;
                if (content is null)
                {
                    Record("A7.6b content not mounted yet");
                    return;
                }
                var reportPath = Path.Combine(CacheDir!.AbsolutePath, "android-native-load-probe.txt");
                await Task.Run(() => SvlAndroidNativeLoadProbe.Run(
                    package, build, fingerprint, reportPath, Record, _lifetime.Token),
                    _lifetime.Token);
            }
            catch (System.OperationCanceledException) { }
            catch (Exception ex) { Record("A7.6b native load probe failure " + ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                if (!IsDestroyed) early.Enabled = nativeLoadProbe.Enabled = true;
            }
        };
        bar.AddView(nativeLoadProbe);
#endif
        var close = new Button(this) { Text = "结束诊断" };
        close.Click += (_, _) => Finish();
        bar.AddView(close);
        root.AddView(header, new FrameLayout.LayoutParams(-1, -2, GravityFlags.Top));
        SetContentView(root);
        root.Post(async () =>
        {
            if (IsFinishing || IsDestroyed || _started) return;
            try
            {
                _started = true;
                var token = _lifetime.Token;
                var content = await Task.Run(() => AndroidSmapiPreparation.OpenProbeContent(package, build, fingerprint, token), token);
                if (IsFinishing || IsDestroyed || token.IsCancellationRequested) { content.Dispose(); return; }
                _content = content;
                SvlAndroidNativeContentManager.Activate(content);
                _titleScope = new SvlAndroidNativeTitleScope(content);
                using (var raw = TitleContainer.OpenStream("Content/XACT/FarmerSounds.xgs"))
                {
                    Span<byte> magic = stackalloc byte[4];
                    raw.ReadExactly(magic);
                    if (!magic.SequenceEqual("XGSF"u8) || raw.CanWrite)
                        throw new InvalidDataException("Native TitleContainer XGS mismatch.");
                }
                using (var raw = TitleContainer.OpenStream("Content/Maps/Farm.xnb"))
                {
                    if (raw.ReadByte() != 'X' || raw.ReadByte() != 'N' || raw.ReadByte() != 'B')
                        throw new InvalidDataException("Native TitleContainer XNB mismatch.");
                }
                Record("APK TitleContainer XGS + XNB read-only mount verified");
                Record($"APK content mounted {content.RawAssetCount} assets");
                _game = new NativeProbeGame(Record, content);
                var view = _game.Services.GetService(typeof(View)) as View ??
                    throw new InvalidOperationException("MonoGame surface unavailable");
                root.AddView(view, 0, new FrameLayout.LayoutParams(-1, -1));
                view.RequestFocus();
                _game.Run();
                if (_resumed) SvlResumeGame();
                _ = ObserveAsync();
            }
            catch (System.OperationCanceledException) { }
            catch (Exception ex) { Record("failure " + ex.GetType().Name); }
        });
    }

#if SVL_A7_NATIVE_LOAD_PROBE
    private void VerifyBootstrap(string? package, long build, string? fingerprint, CancellationToken token)
    {
        var apks = AndroidSmapiPreparation.ResolveVerifiedApkPaths(package, build, fingerprint, token);
        var root = AndroidSmapiPreparation.RuntimeRoot(package!, build);
        var runtime = AndroidSmapiRuntime.InspectInstalled(root, apks, token)
            ?? throw new InvalidDataException("请先准备 Android SMAPI 4.3.2.1。");
        if (runtime.Version != new Version(4, 3, 2, 1) || runtime.BuildCode != 1762834431)
            throw new NotSupportedException("预初始化仅支持 Android SMAPI 4.3.2.1。");
        AndroidSmapiPreparation.ResolveVerifiedApkPaths(package, build, fingerprint, token);
        NativeSmapiBootstrap.Verify(Path.Combine(runtime.Directory, "smapi"), token, (assembly, _) =>
        {
            // Bind only SMAPI's Activity slot. Don't call the getter: its fallback
            // references the game's MainActivity, deliberately unavailable here.
            var tool = assembly.GetType("StardewModdingAPI.Mobile.SMAPIActivityTool", throwOnError: true)!;
            var field = tool.GetField("_activity", System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            if (field is null || field.FieldType != typeof(Activity) || field.GetValue(null) is not null)
                throw new InvalidDataException("SMAPI Activity 初始状态不符。");
            try
            {
                field.SetValue(null, this);
                if (!ReferenceEquals(field.GetValue(null), this))
                    throw new InvalidDataException("SMAPI Activity 绑定失败。");
                token.ThrowIfCancellationRequested();
            }
            finally { field.SetValue(null, null); }
            if (field.GetValue(null) is not null)
                throw new InvalidDataException("SMAPI Activity 未释放。");
        });
        AndroidSmapiPreparation.ResolveVerifiedApkPaths(package, build, fingerprint, token);
        if (AndroidSmapiRuntime.Inspect(root, runtime.ContentCount, token) != runtime)
            throw new InvalidDataException("预初始化期间运行文件发生变化。");
    }
#endif

#if SVL_A7_HARMONY_PROBE
    // This code is only compiled into an explicitly opted-in Debug preview.
    // It runs in :nativeprobe, patches an SVL-owned synthetic method only,
    // and never loads the game, SMAPI, or a user mod.
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining |
        System.Runtime.CompilerServices.MethodImplOptions.NoOptimization)]
    private static int SyntheticHookTarget(int value) => value + 1;

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining |
        System.Runtime.CompilerServices.MethodImplOptions.NoOptimization)]
    private static int SyntheticHookTargetAlt(int value) => value + 2;

    private static void SyntheticHookPostfix(ref int __result) => __result += 100;

#if SVL_A7_HARMONY_V243
    private static bool SyntheticPrefix(ref int __result)
    {
        __result = 999;
        return false;
    }

    private static IEnumerable<HarmonyLib.CodeInstruction> SyntheticTranspiler(
        IEnumerable<HarmonyLib.CodeInstruction> instructions,
        System.Reflection.Emit.ILGenerator il)
    {
        _ = il.DeclareLocal(typeof(int));
        foreach (var inst in instructions)
        {
            if (inst.opcode == System.Reflection.Emit.OpCodes.Ldc_I4_1)
                yield return new HarmonyLib.CodeInstruction(System.Reflection.Emit.OpCodes.Ldc_I4_5);
            else
                yield return inst;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining |
        System.Runtime.CompilerServices.MethodImplOptions.NoOptimization)]
    private static int SyntheticThrowTarget() => throw new InvalidOperationException("synthetic-boom");

    private static Exception? SyntheticFinalizer(Exception? __exception) => null;

    private sealed class SyntheticBox
    {
        private readonly int _offset = 10;

        [System.Runtime.CompilerServices.MethodImpl(
            System.Runtime.CompilerServices.MethodImplOptions.NoInlining |
            System.Runtime.CompilerServices.MethodImplOptions.NoOptimization)]
        public int Add(int v) => _offset + v;
    }

    private static void SyntheticInstancePostfix(SyntheticBox __instance, ref int __result)
    {
        if (__instance is null) throw new InvalidOperationException("null __instance");
        __result += 200;
    }
#endif

    private const int ProtRead = 1;
    private const int ProtWrite = 2;
    private const int ProtExec = 4;
    private const int MapPrivate = 0x02;
    private const int MapAnonymous = 0x20;

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "mmap", SetLastError = true)]
    private static extern nint NativeMmap(nint addr, nuint length, int prot, int flags, int fd, nint offset);

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "mprotect", SetLastError = true)]
    private static extern int NativeMprotect(nint addr, nuint length, int prot);

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "munmap", SetLastError = true)]
    private static extern int NativeMunmap(nint addr, nuint length);

    private void RunSyntheticHarmonyProbe()
    {
        const string id = "io.qzz.svl.a7.synthetic";
        Record("A7 synthetic Harmony hook start");
        if (System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture !=
            System.Runtime.InteropServices.Architecture.Arm64)
        {
            Record("A7 synthetic Harmony hook skipped: not ARM64");
            return;
        }
        try
        {
            ProbeDynamicMethod();
#if SVL_A7_HARMONY_V243
            const System.Reflection.BindingFlags staticFlags =
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var probeMethod = typeof(AndroidNativeHostProbeActivity).GetMethod(nameof(SyntheticHookTarget), staticFlags)!;
            SvlAndroidMonoModSystem.EnsureInstalled(probeMethod, Record);
            RunSyntheticHarmonyV243Suite(id);
            Record("A7 v243 synthetic Harmony full suite verified");
#else
            RunSyntheticHarmonyProbeCore(id);
            Record("A7 synthetic Harmony baseline + hook + unpatch verified");
#endif
        }
        catch (Exception ex)
        {
            Record("A7 synthetic Harmony failure " + ex);
            // The render host remains usable, but a failed patch must never
            // be treated as permission to proceed to a game entry point.
        }
    }

    private void ProbeDynamicMethod()
    {
        try
        {
#if SVL_A7_DISABLE_INTERPRETER
            const string interpFlag = "disabled";
#else
            const string interpFlag = "default";
#endif
            var modAsm = System.Environment.GetEnvironmentVariable("DOTNET_MODIFIABLE_ASSEMBLIES");
            Record("A7 runtime " + System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription +
                "; dynamic supported=" + System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported +
                "; dynamic compiled=" + System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled +
                "; interp=" + interpFlag +
                "; modifiable=" + (string.IsNullOrEmpty(modAsm) ? "<unset>" : modAsm) +
                "; page=" + System.Environment.SystemPageSize);
        }
        catch (Exception ex) { Record("A7 runtime probe failure " + ex.GetType().Name); }

        try
        {
            const System.Reflection.BindingFlags allInst = System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var dmType = typeof(System.Reflection.Emit.DynamicMethod);
            var hasUnderscoreMhandle = dmType.GetField("_mhandle", allInst) is not null;
            var hasMhandle = dmType.GetField("mhandle", allInst) is not null;
            var hasCreateDynMethod = dmType.GetMethod("CreateDynMethod", allInst) is not null;
            var runtimeLb = Type.GetType("System.Reflection.Emit.RuntimeLocalBuilder", throwOnError: false);
            Record("A7 metadata _mhandle=" + hasUnderscoreMhandle +
                "; mhandle=" + hasMhandle +
                "; CreateDynMethod=" + hasCreateDynMethod +
                "; LocalBuilder.Abstract=" + typeof(System.Reflection.Emit.LocalBuilder).IsAbstract +
                "; RuntimeLocalBuilder=" + (runtimeLb is null ? "missing" : "abstract=" + runtimeLb.IsAbstract));
        }
        catch (Exception ex) { Record("A7 metadata probe failure " + ex.GetType().Name); }

        nint fpDm = 0;
        try
        {
            const System.Reflection.BindingFlags allInst = System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var method = new System.Reflection.Emit.DynamicMethod("SvlSyntheticAdd", typeof(int), [typeof(int)]);
            var il = method.GetILGenerator();
            var local = il.DeclareLocal(typeof(int));
            il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
            il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_1);
            il.Emit(System.Reflection.Emit.OpCodes.Add);
            il.Emit(System.Reflection.Emit.OpCodes.Stloc, local);
            il.Emit(System.Reflection.Emit.OpCodes.Ldloc, local);
            il.Emit(System.Reflection.Emit.OpCodes.Ret);
            var add = (Func<int, int>)method.CreateDelegate(typeof(Func<int, int>));
            if (add(6) != 7) throw new InvalidOperationException("Dynamic method result mismatch.");
            var dmType = typeof(System.Reflection.Emit.DynamicMethod);
            var handleField = dmType.GetField("_mhandle", allInst) ?? dmType.GetField("mhandle", allInst);
            var handleState = "nofield";
            if (handleField is not null)
            {
                var raw = handleField.GetValue(method);
                if (raw is RuntimeMethodHandle rmh)
                {
                    if (rmh.Value == IntPtr.Zero) handleState = "zero";
                    else
                    {
                        fpDm = rmh.GetFunctionPointer();
                        handleState = fpDm == 0 ? "fp0" : "fpNonZero";
                    }
                }
                else
                {
                    handleState = raw is null ? "null" : raw.GetType().Name;
                }
            }
            Record("A7 standalone DynamicMethod verified; localType=" + local.GetType().Name + "; dmHandle=" + handleState);
        }
        catch (Exception ex) { Record("A7 standalone DynamicMethod failure " + ex); }

        try
        {
            const System.Reflection.BindingFlags flags =
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            if (SyntheticHookTarget(6) != 7 || SyntheticHookTargetAlt(6) != 8)
                throw new InvalidOperationException("Warmup mismatch.");
            var m1 = typeof(AndroidNativeHostProbeActivity).GetMethod(nameof(SyntheticHookTarget), flags)!;
            var m2 = typeof(AndroidNativeHostProbeActivity).GetMethod(nameof(SyntheticHookTargetAlt), flags)!;
            System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(m1.MethodHandle);
            System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(m2.MethodHandle);
            var fp1 = m1.MethodHandle.GetFunctionPointer();
            var fp2 = m2.MethodHandle.GetFunctionPointer();
            var delta = unchecked((long)fp2 - (long)fp1);
            var dmDiff = fpDm != 0 ? (fpDm != fp1).ToString() : "n/a";
            var perms = DescribeMapPermissions(fp1, fp2, fpDm);
            Record("A7 entry fp1NonZero=" + (fp1 != 0) +
                "; fp2NonZero=" + (fp2 != 0) +
                "; distinct=" + (fp1 != fp2) +
                "; delta=0x" + delta.ToString("x", System.Globalization.CultureInfo.InvariantCulture) +
                "; dmDistinct=" + dmDiff +
                "; maps=[" + perms + "]");
        }
        catch (Exception ex) { Record("A7 entry probe failure " + ex.GetType().Name); }

        try
        {
            var pageSize = (nuint)System.Environment.SystemPageSize;
            var rwxStatus = "unknown";
            var rwxAddr = NativeMmap(0, pageSize, ProtRead | ProtWrite | ProtExec, MapPrivate | MapAnonymous, -1, 0);
            if (rwxAddr == -1)
            {
                rwxStatus = "fail(errno=" + System.Runtime.InteropServices.Marshal.GetLastPInvokeError() + ")";
            }
            else
            {
                var unmapRc = NativeMunmap(rwxAddr, pageSize);
                rwxStatus = unmapRc == 0 ? "ok" : "ok(munmap=" + unmapRc + ")";
            }

            var rwStatus = "unknown";
            var rxStatus = "skipped";
            var backRwStatus = "skipped";
            var rwAddr = NativeMmap(0, pageSize, ProtRead | ProtWrite, MapPrivate | MapAnonymous, -1, 0);
            if (rwAddr == -1)
            {
                rwStatus = "fail(errno=" + System.Runtime.InteropServices.Marshal.GetLastPInvokeError() + ")";
            }
            else
            {
                rwStatus = "ok";
                try
                {
                    rxStatus = NativeMprotect(rwAddr, pageSize, ProtRead | ProtExec) == 0
                        ? "ok"
                        : "fail(errno=" + System.Runtime.InteropServices.Marshal.GetLastPInvokeError() + ")";
                    backRwStatus = NativeMprotect(rwAddr, pageSize, ProtRead | ProtWrite) == 0
                        ? "ok"
                        : "fail(errno=" + System.Runtime.InteropServices.Marshal.GetLastPInvokeError() + ")";
                }
                finally
                {
                    _ = NativeMunmap(rwAddr, pageSize);
                }
            }
            Record("A7 page mmapRWX=" + rwxStatus + "; mmapRW=" + rwStatus + "; mprotectRX=" + rxStatus + "; mprotectRW=" + backRwStatus);
        }
        catch (Exception ex) { Record("A7 page probe failure " + ex.GetType().Name); }
    }

    private static string DescribeMapPermissions(nint fp1, nint fp2, nint fpDm)
    {
        var targets = new (string Label, ulong Addr)[]
        {
            ("fp1", unchecked((ulong)(long)fp1)),
            ("fp2", unchecked((ulong)(long)fp2)),
            ("dm", unchecked((ulong)(long)fpDm))
        };
        var results = new string?[targets.Length];
        for (var i = 0; i < targets.Length; i++)
        {
            if (targets[i].Addr == 0) results[i] = targets[i].Label + ":0";
        }

        using var reader = new StreamReader("/proc/self/maps");
        var lines = 0;
        while (lines++ < 16384 && reader.ReadLine() is { } line)
        {
            var dash = line.IndexOf('-');
            if (dash <= 0) continue;
            var space = line.IndexOf(' ', dash + 1);
            if (space <= dash + 1 || space + 5 > line.Length) continue;
            if (!ulong.TryParse(line.AsSpan(0, dash), System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out var start) ||
                !ulong.TryParse(line.AsSpan(dash + 1, space - dash - 1), System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out var end))
                continue;

            var perm = line.Substring(space + 1, 4);
            var kind = ClassifyMapKind(line, space + 6);
            var allDone = true;
            for (var i = 0; i < targets.Length; i++)
            {
                if (results[i] is not null) continue;
                if (targets[i].Addr >= start && targets[i].Addr < end)
                    results[i] = $"{targets[i].Label}:{perm}/{kind}";
                else
                    allDone = false;
            }
            if (allDone) break;
        }

        for (var i = 0; i < results.Length; i++)
            results[i] ??= targets[i].Label + ":unmapped";
        return string.Join(",", results);
    }

    private static string ClassifyMapKind(string line, int searchFrom)
    {
        if (searchFrom >= line.Length) return "anon";
        // /proc/self/maps columns: addr perms offset dev inode [pathname]
        var idx = searchFrom;
        for (var field = 0; field < 3; field++)
        {
            while (idx < line.Length && line[idx] == ' ') idx++;
            while (idx < line.Length && line[idx] != ' ') idx++;
        }
        while (idx < line.Length && line[idx] == ' ') idx++;
        if (idx >= line.Length) return "anon";
        var pathSpan = line.AsSpan(idx).Trim();
        if (pathSpan.IsEmpty || pathSpan.StartsWith("[anon", StringComparison.Ordinal)) return "anon";
        if (pathSpan[0] == '[') return "special";
        if (pathSpan.EndsWith(".so", StringComparison.OrdinalIgnoreCase)) return "so";
        return "file";
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void RunSyntheticHarmonyProbeCore(string id)
    {
        const System.Reflection.BindingFlags flags =
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        var original = typeof(AndroidNativeHostProbeActivity).GetMethod(nameof(SyntheticHookTarget), flags)!;
        var postfix = typeof(AndroidNativeHostProbeActivity).GetMethod(nameof(SyntheticHookPostfix), flags)!;
        if (SyntheticHookTarget(6) != 7) throw new InvalidOperationException("Baseline mismatch.");
        Record("A7 baseline verified; constructing Harmony");
        var harmony = new HarmonyLib.Harmony(id);
        Record("A7 Harmony constructor verified; patching");
        Exception? primaryFailure = null;
        try
        {
            harmony.Patch(original, postfix: new HarmonyLib.HarmonyMethod(postfix));
            Record("A7 Patch returned");
            if (SyntheticHookTarget(6) != 107) throw new InvalidOperationException("Postfix mismatch.");
            Record("A7 postfix verified");
        }
        catch (Exception ex)
        {
            primaryFailure = ex;
            throw;
        }
        finally
        {
            try
            {
                harmony.Unpatch(original, HarmonyLib.HarmonyPatchType.All, id);
                Record("A7 Unpatch returned");
            }
            catch (Exception cleanup) when (primaryFailure is not null)
            {
                Record("A7 secondary cleanup failure " + cleanup);
            }
        }
        if (SyntheticHookTarget(6) != 7) throw new InvalidOperationException("Unpatch mismatch.");
    }

#if SVL_A7_HARMONY_V243
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void RunSyntheticHarmonyV243Suite(string id)
    {
        const System.Reflection.BindingFlags staticFlags =
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        var target = typeof(AndroidNativeHostProbeActivity).GetMethod(nameof(SyntheticHookTarget), staticFlags)!;
        var postfix = typeof(AndroidNativeHostProbeActivity).GetMethod(nameof(SyntheticHookPostfix), staticFlags)!;
        var prefix = typeof(AndroidNativeHostProbeActivity).GetMethod(nameof(SyntheticPrefix), staticFlags)!;
        var transpiler = typeof(AndroidNativeHostProbeActivity).GetMethod(nameof(SyntheticTranspiler), staticFlags)!;
        var throwTarget = typeof(AndroidNativeHostProbeActivity).GetMethod(nameof(SyntheticThrowTarget), staticFlags)!;
        var finalizer = typeof(AndroidNativeHostProbeActivity).GetMethod(nameof(SyntheticFinalizer), staticFlags)!;
        var instTarget = typeof(SyntheticBox).GetMethod(nameof(SyntheticBox.Add))!;
        var instPostfix = typeof(AndroidNativeHostProbeActivity).GetMethod(nameof(SyntheticInstancePostfix), staticFlags)!;

        if (SyntheticHookTarget(6) != 7) throw new InvalidOperationException("Baseline mismatch.");
        var harmony = new HarmonyLib.Harmony(id);

        try
        {
            harmony.Patch(target, postfix: new HarmonyLib.HarmonyMethod(postfix));
            if (SyntheticHookTarget(6) != 107) throw new InvalidOperationException("Postfix mismatch.");
        }
        finally { harmony.Unpatch(target, HarmonyLib.HarmonyPatchType.All, id); }
        if (SyntheticHookTarget(6) != 7) throw new InvalidOperationException("Postfix unpatch mismatch.");
        Record("A7 v243 Postfix 7->107->7 verified");

        try
        {
            harmony.Patch(target, prefix: new HarmonyLib.HarmonyMethod(prefix));
            if (SyntheticHookTarget(6) != 999) throw new InvalidOperationException("Prefix mismatch.");
        }
        finally { harmony.Unpatch(target, HarmonyLib.HarmonyPatchType.All, id); }
        if (SyntheticHookTarget(6) != 7) throw new InvalidOperationException("Prefix unpatch mismatch.");
        Record("A7 v243 Prefix 7->999->7 verified");

        try
        {
            harmony.Patch(target, transpiler: new HarmonyLib.HarmonyMethod(transpiler));
            if (SyntheticHookTarget(6) != 11) throw new InvalidOperationException("Transpiler mismatch.");
        }
        finally { harmony.Unpatch(target, HarmonyLib.HarmonyPatchType.All, id); }
        if (SyntheticHookTarget(6) != 7) throw new InvalidOperationException("Transpiler unpatch mismatch.");
        Record("A7 v243 Transpiler 7->11->7 verified");

        try
        {
            harmony.Patch(throwTarget, finalizer: new HarmonyLib.HarmonyMethod(finalizer));
            _ = SyntheticThrowTarget();
        }
        finally { harmony.Unpatch(throwTarget, HarmonyLib.HarmonyPatchType.All, id); }
        var restoredThrow = false;
        try { _ = SyntheticThrowTarget(); }
        catch (InvalidOperationException) { restoredThrow = true; }
        if (!restoredThrow) throw new InvalidOperationException("Finalizer unpatch mismatch.");
        Record("A7 v243 Finalizer swallow->rethrow verified");

        var box = new SyntheticBox();
        if (box.Add(6) != 16) throw new InvalidOperationException("Instance baseline mismatch.");
        try
        {
            harmony.Patch(instTarget, postfix: new HarmonyLib.HarmonyMethod(instPostfix));
            if (box.Add(6) != 216) throw new InvalidOperationException("Instance postfix mismatch.");
        }
        finally { harmony.Unpatch(instTarget, HarmonyLib.HarmonyPatchType.All, id); }
        if (box.Add(6) != 16) throw new InvalidOperationException("Instance unpatch mismatch.");
        Record("A7 v243 Instance 16->216->16 verified");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 100; i++)
        {
            try
            {
                harmony.Patch(target, postfix: new HarmonyLib.HarmonyMethod(postfix));
                if (SyntheticHookTarget(6) != 107) throw new InvalidOperationException($"Stress patch mismatch at {i}");
            }
            finally { harmony.Unpatch(target, HarmonyLib.HarmonyPatchType.All, id); }
            if (SyntheticHookTarget(6) != 7) throw new InvalidOperationException($"Stress unpatch mismatch at {i}");
        }
        sw.Stop();
        Record($"A7 v243 100x patch/unpatch stress verified in {sw.ElapsedMilliseconds}ms");
    }
#endif
#endif

    private async Task ObserveAsync()
    {
        for (var i = 0; i < 60; i++)
        {
            await Task.Delay(500);
            if (IsFinishing || IsDestroyed) return;
            if (SvlRenderTask?.IsFaulted == true)
            {
                Record("render failure " + SvlRenderTask.Exception?.GetBaseException().GetType().Name);
                return;
            }
            if (_game?.HasDrawn == true) return;
            if (!_resumed) i--;
        }
        Record("timeout before first draw");
    }

    private void Record(string value)
    {
        lock (_gate)
        {
            if (_events++ >= 128) return;
            try { if (_report is not null) File.AppendAllText(_report, $"{DateTime.UtcNow:O} {value}\n"); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        global::Android.Util.Log.Info("SVL.NativeProbe", value);
        RunOnUiThread(() => { if (!IsDestroyed && _status is not null) _status.Text = "A6 独立宿主 · " + value; });
    }

    protected override void OnResume()
    {
        base.OnResume();
        _resumed = true;
        _game?.MarkResume();
        Record("resume");
    }

    public override bool OnKeyDown(global::Android.Views.Keycode keyCode, global::Android.Views.KeyEvent? e)
    {
        var codePoint = e?.UnicodeChar ?? 0;
        if (_resumed && codePoint >= 32 && codePoint <= char.MaxValue)
            _game?.QueueTextInput((char)codePoint);
        return base.OnKeyDown(keyCode, e);
    }

    protected override void OnPause()
    {
        _resumed = false;
        _game?.ClearTextInput();
        _game?.RequestStopMusic();
        Record("pause");
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        _lifetime.Cancel();
        Record("destroy");
        base.OnDestroy();
        _game = null;
        _titleScope?.Dispose();
        _titleScope = null;
        if (_content is { } content)
        {
            SvlAndroidNativeContentManager.Deactivate(content);
            content.Dispose();
        }
        _content = null;
        // The probe process owns only the synthetic diagnostic, not user game state.
        if (IsFinishing && OperatingSystem.IsAndroidVersionAtLeast(28) &&
            global::Android.App.Application.ProcessName?.EndsWith(":nativeprobe", StringComparison.Ordinal) == true)
            global::Android.OS.Process.KillProcess(global::Android.OS.Process.MyPid());
    }

    private sealed class NativeProbeGame : Game
    {
        private readonly GraphicsDeviceManager _graphics;
        private readonly Action<string> _record;
        private SvlAndroidNativeWaveProbe? _audio;
        private SvlAndroidNativeMusicProbe? _music;
        private int _musicRequested, _stopMusicRequested;
        private SvlAndroidNativeCueProbe? _cue;
        private int _cueRequested, _cueCount;
        private readonly AndroidGameContentSource _source;
        private Texture2D? _pixel;
        private Texture2D? _sample;
        private AndroidPackedTextureInfo? _sampleInfo;
        private bool _sampleDrawn;
        private SpriteBatch? _batch;
        private int _drawn, _audioRequested, _resumeRequested, _touchCount;
        private bool _touchDown;
        private readonly Queue<char> _textInput = new();
        internal void QueueTextInput(char character)
        {
            if (char.IsControl(character) || char.IsSurrogate(character)) return;
            lock (_textInput)
                if (_textInput.Count < 64) _textInput.Enqueue(character);
        }

        internal void ClearTextInput()
        {
            lock (_textInput) _textInput.Clear();
        }

        private void PumpTextInput()
        {
            char[] pending;
            lock (_textInput)
            {
                if (_textInput.Count == 0) return;
                pending = _textInput.ToArray();
                _textInput.Clear();
            }
            foreach (var character in pending)
                SvlAndroidNativeEventBridge.DispatchTextInput(Window, character);
        }
        private Vector2 _position = new(200, 200);
        internal bool HasDrawn => Volatile.Read(ref _drawn) != 0;
        internal NativeProbeGame(Action<string> record, AndroidGameContentSource source)
        {
            _record = record;
            _source = source;
            Content = new SvlAndroidNativeContentManager(Services, "Content");
            _graphics = new GraphicsDeviceManager(this)
            {
                IsFullScreen = true,
                SupportedOrientations = DisplayOrientation.LandscapeLeft | DisplayOrientation.LandscapeRight
            };
        }
        internal void RequestAudio() => Interlocked.Exchange(ref _audioRequested, 1);
        internal void RequestMusic(bool fullLoop = false) => Interlocked.Exchange(ref _musicRequested, fullLoop ? 2 : 1);
        internal void RequestCue(bool music = false) => Interlocked.Exchange(ref _cueRequested, music ? 2 : 1);
        internal void RequestDynamicCue() => Interlocked.Exchange(ref _cueRequested, 3);
        internal void RequestStopMusic()
        {
            Interlocked.Exchange(ref _musicRequested, 0);
            Interlocked.Exchange(ref _cueRequested, 0);
            Interlocked.Exchange(ref _stopMusicRequested, 1);
        }

        private void StopMusic()
        {
            var previous = _music;
            _music = null;
            previous?.Dispose();
        }
        private void StopCue()
        {
            var previous = _cue;
            _cue = null;
            previous?.Dispose();
        }
        internal void MarkResume() => Interlocked.Exchange(ref _resumeRequested, 1);
        protected override void Initialize()
        {
            base.Initialize();
            _record("graphics initialized");
            // Synthetic subscription check, not an IME or hardware keyboard test.
            int deliveries = 0;
            EventHandler<TextInputEventArgs> handler = (sender, args) =>
            {
                if (ReferenceEquals(sender, Window) && args.Character == 'A') deliveries++;
            };
            SvlAndroidNativeEventBridge.RegisterTextInput(Window, handler);
            SvlAndroidNativeEventBridge.RegisterTextInput(Window, handler);
            SvlAndroidNativeEventBridge.DispatchTextInput(Window, 'A');
            SvlAndroidNativeEventBridge.UnregisterTextInput(Window, handler);
            SvlAndroidNativeEventBridge.DispatchTextInput(Window, 'A');
            SvlAndroidNativeEventBridge.UnregisterTextInput(Window, handler);
            SvlAndroidNativeEventBridge.DispatchTextInput(Window, 'A');
            if (deliveries != 3) throw new InvalidOperationException("Native text event subscription mismatch.");
            _record("native text input synthetic add + dispatch + remove verified");
            SvlAndroidNativeEventBridge.RegisterExiting(this, (_, _) => _record("native Game.Exiting delivered"));
        }
        protected override void LoadContent()
        {
            _batch = new SpriteBatch(GraphicsDevice);
            _pixel = new Texture2D(GraphicsDevice, 1, 1);
            _pixel.SetData(new[] { Color.White });
            _record("synthetic texture ready");
            ProbeTextureTuck();
            foreach (var name in new[] { "Animals/BabyBlue Chicken", "Animals/White Chicken", "Animals/Chicken", "LooseSprites/Cursors" })
            {
                try
                {
                    var candidate = Content.Load<Texture2D>(name);
                    var info = new AndroidPackedTextureInfo(candidate.ActualWidth, candidate.ActualHeight,
                        candidate.Width, candidate.Height);
                    if (!info.HasContainedLogicalBounds ||
                        candidate.Bounds != new Rectangle(0, 0, info.LogicalWidth, info.LogicalHeight) ||
                        !ReferenceEquals(candidate, Content.Load<Texture2D>(name)))
                        throw new InvalidDataException("Native texture bounds/cache mismatch.");
                    var pixels = new Color[checked(info.Width * info.Height)];
                    candidate.GetData(pixels);
                    if (!pixels.Any(pixel => pixel.A != 0))
                        throw new InvalidDataException("Empty native texture readback.");
                    _record($"APK texture allocation readback {pixels.Length} pixels; logical Bounds + cache verified");
                    using (var copy = new Texture2D(GraphicsDevice, info.Width, info.Height))
                    {
                        copy.CopyFromTexture(candidate);
                        var copied = new Color[pixels.Length];
                        copy.GetData(copied);
                        if (!pixels.AsSpan().SequenceEqual(copied) || copy.Bounds != candidate.Bounds ||
                            copy.ActualWidth != candidate.ActualWidth || copy.ActualHeight != candidate.ActualHeight)
                            throw new InvalidDataException("Native texture copy mismatch.");
                        _record("APK texture CopyFromTexture pixel + logical bounds verified");
                    }
                    _sample = candidate;
                    _sampleInfo = info;
                    _record($"APK XNB physical texture decoded {name} {candidate.ActualWidth}x{candidate.ActualHeight}; logical {candidate.Width}x{candidate.Height}");
                    break;
                }
                catch (Exception ex) { _record("XNB candidate failed " + name + " " + ex.GetType().Name); }
            }
            if (_sample is null) _record("APK texture decode unavailable");
        }
        private void ProbeTextureTuck()
        {
            // Red outer texels and green inner texels: a one-texel inset must
            // select only green, while zero inset retains the red border.
            using var source = new Texture2D(GraphicsDevice, 4, 4);
            using var target = new RenderTarget2D(GraphicsDevice, 8, 8);
            var data = Enumerable.Repeat(Color.Red, 16).ToArray();
            data[5] = data[6] = data[9] = data[10] = Color.Lime;
            source.SetData(data);
            var saved = SpriteBatch.TextureTuckAmount;
            var previousTargets = GraphicsDevice.GetRenderTargets();
            try
            {
                foreach (var amount in new[] { 0f, 1f })
                {
                    SpriteBatch.TextureTuckAmount = amount;
                    GraphicsDevice.SetRenderTarget(target);
                    GraphicsDevice.Clear(Color.Black);
                    _batch!.Begin(samplerState: SamplerState.PointClamp, blendState: BlendState.Opaque);
                    _batch.Draw(source, new Rectangle(0, 0, 8, 8), new Rectangle(0, 0, 4, 4), Color.White);
                    _batch.End();
                    GraphicsDevice.SetRenderTargets(previousTargets);
                    var pixels = new Color[64];
                    target.GetData(pixels);
                    if (amount == 0f ? pixels[0] != Color.Red || pixels[27] != Color.Lime
                        : pixels.Any(pixel => pixel != Color.Lime))
                        throw new InvalidOperationException("TextureTuckAmount pixel readback mismatch: " + amount);
                }
                _record("TextureTuckAmount zero + one physical texel GPU readback verified");
            }
            finally
            {
                SpriteBatch.TextureTuckAmount = saved;
                GraphicsDevice.SetRenderTargets(previousTargets);
            }
        }

        protected override void Update(GameTime time)
        {
            PumpTextInput();
            try
            {
                if (Interlocked.Exchange(ref _stopMusicRequested, 0) != 0)
                {
                    if (_music is not null)
                    {
                        StopMusic();
                        _record("APK music stream cancelled on pause");
                    }
                    if (_cue is not null)
                    {
                        StopCue();
                        _record("APK XACT cue cancelled on pause");
                    }
                    _audio?.Dispose();
                }
                int musicRequest = Interlocked.Exchange(ref _musicRequested, 0);
                if (musicRequest != 0)
                {
                    StopMusic();
                    StopCue();
                    _audio?.Dispose();
                    _music = new SvlAndroidNativeMusicProbe(_source, _record, musicRequest == 2);
                    _music.Start();
                }
                if (_music is not null && !_music.Update()) StopMusic();
            }
            catch (Exception ex)
            {
                _record("APK music failure " + ex.GetType().Name);
                StopMusic();
            }
            try
            {
                int cueRequest = Interlocked.Exchange(ref _cueRequested, 0);
                if (cueRequest != 0)
                {
                    StopCue();
                    StopMusic();
                    _audio?.Dispose();
                    _cue = new SvlAndroidNativeCueProbe(_source, _record);
                    if (cueRequest == 3) _cue.StartDynamic();
                    else _cue.Start(cueRequest == 2 ? "musicboxsong" : _cueCount++ % 2 == 0 ? "coin" : "pickUpItem");
                }
                if (_cue is not null && !_cue.Update()) StopCue();
            }
            catch (Exception ex)
            {
                _record("APK XACT cue failure " + ex.GetType().Name);
                StopCue();
            }
            if (Interlocked.Exchange(ref _audioRequested, 0) != 0)
            {
                try
                {
                    StopMusic();
                    StopCue();
                    _audio ??= new SvlAndroidNativeWaveProbe(_source);
                    _record(_audio.Play());
                }
                catch (Exception ex) { _record("audio failure " + ex.GetType().Name); }
            }
            var touches = TouchPanel.GetState();
            if (touches.Count > 0)
            {
                _position = touches[0].Position;
                if (!_touchDown) _record("touch received " + ++_touchCount);
                _touchDown = true;
            }
            else _touchDown = false;
            base.Update(time);
        }
        protected override void Draw(GameTime time)
        {
            GraphicsDevice.Clear(Color.DarkSlateBlue);
            if (_batch is not null && _pixel is not null)
            {
                _batch.Begin(samplerState: SamplerState.PointClamp);
                _batch.Draw(_pixel, new Rectangle((int)_position.X - 24, (int)_position.Y - 24, 48, 48), Color.LimeGreen);
                if (_sample is { } sample)
                {
                    var width = Math.Min(384, sample.Width * 3);
                    var height = Math.Max(1, (int)((long)width * sample.Height / sample.Width));
                    int centerX = GraphicsDevice.Viewport.Width / 2;
                    int centerY = GraphicsDevice.Viewport.Height / 2;
                    if (_sampleInfo is { HasContainedLogicalBounds: true } info)
                    {
                        // Explicit physical rectangle on the left; ordinary Draw
                        // with implicit logical source on the right.
                        width = Math.Min(width, GraphicsDevice.Viewport.Width / 4);
                        height = Math.Max(1, (int)((long)width * info.Height / info.Width));
                        var logicalHeight = Math.Max(1, (int)((long)width * info.LogicalHeight / info.Width));
                        var logicalWidth = Math.Max(1, (int)((long)width * info.LogicalWidth / info.Width));
                        _batch.Draw(sample, new Rectangle(centerX - width - 24, centerY - height / 2,
                            width, height), new Rectangle(0, 0, info.Width, info.Height), Color.White);
                        _batch.Draw(sample, new Rectangle(centerX + 24, centerY - height / 2, logicalWidth, logicalHeight),
                            Color.White);
                    }
                    else
                        _batch.Draw(sample, new Rectangle(centerX - width / 2, centerY - height / 2,
                            width, height), Color.White);
                }
                _batch.End();
                if (_sample is not null && !_sampleDrawn)
                {
                    _sampleDrawn = true;
                    _record(_sampleInfo?.HasContainedLogicalBounds == true
                        ? "APK texture explicit physical + implicit logical draw submitted"
                        : "APK texture draw submitted (logical region unavailable)");
                }
            }
            if (Interlocked.Exchange(ref _drawn, 1) == 0) _record("first synthetic draw");
            if (Interlocked.Exchange(ref _resumeRequested, 0) != 0) _record("draw after resume");
            base.Draw(time);
        }
        protected override void UnloadContent()
        {
            StopMusic();
            StopCue();
            _audio?.Dispose();
            _pixel?.Dispose();
            _batch?.Dispose();
            base.UnloadContent();
        }
    }
}
