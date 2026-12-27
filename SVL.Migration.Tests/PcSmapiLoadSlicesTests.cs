using Microsoft.VisualStudio.TestTools.UnitTesting;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SVL.Android;
using SVL.Core.Platform.Services;
using Step = SVL.Android.PcSmapiLoadSlices.Step;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class PcSmapiLoadSlicesTests
{
    public static int Gate(object loader, byte mode, ref bool notified) => throw new NotSupportedException();
    public static long Begin() => throw new NotSupportedException();
    public static void End(long start, int phase) => throw new NotSupportedException();
    public static object Copy(object bitmap, out int width, out int height) => throw new NotSupportedException();
    public static void Warm(object lookup) => throw new NotSupportedException();
    public static Stream OpenPng(string file) => throw new NotSupportedException();
    public static string ReadJsonText(string file) => throw new NotSupportedException();
    public static bool TrackMod(string phase) => throw new NotSupportedException();
    public static object BeginMod(string phase, string id) => throw new NotSupportedException();
    public static void EndMod(object token) => throw new NotSupportedException();
    public static object Reuse(Stream stream, out int width, out int height) => throw new NotSupportedException();
    public static void Remember(Stream stream, object data, int width, int height) => throw new NotSupportedException();

    [TestMethod]
    public async Task WarmIndex_OnlyServesTheExactPackOnceWithOriginalComparer()
    {
        using var warm = new PcPackLookupWarmup();
        var pack = new object();
        var failed = new object();
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Path/File"] = "Path/File" };
        warm.Enqueue(failed, _ => throw new IOException());
        warm.Enqueue(pack, depth => warm.TryTake(pack, depth, out _) ? throw new InvalidOperationException() : index);
        warm.Enqueue(pack, _ => throw new InvalidOperationException());
        warm.Enqueue(new object(), _ => { drained.TrySetResult(); return new(); });
        await drained.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(warm.TryTake(failed, SearchOption.AllDirectories, out _));
        Assert.IsFalse(warm.TryTake(pack, SearchOption.TopDirectoryOnly, out _));
        Assert.IsTrue(warm.TryTake(pack, SearchOption.AllDirectories, out var result));
        Assert.AreSame(index, result);
        Assert.AreEqual("Path/File", result!["path/file"]);
        Assert.IsFalse(warm.TryTake(pack, SearchOption.AllDirectories, out _));
        Assert.AreEqual("packIndexes=1/3; warmFailures=1", warm.Summary);
    }

    [TestMethod]
    public async Task WarmIndex_ForegroundNeverWaitsAndLateResultsAreDiscarded()
    {
        using var warm = new PcPackLookupWarmup();
        var pack = new object();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        warm.Enqueue(pack, _ =>
        {
            started.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(5));
            return new();
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try { Assert.IsFalse(warm.TryTake(pack, SearchOption.AllDirectories, out _)); }
        finally { release.Set(); }
        // Wait for the previous build to publish, but keep the service alive:
        // Dispose alone would make every TryTake fail, hiding stale publications.
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        warm.Enqueue(new object(), _ => { next.TrySetResult(); return new(); });
        await next.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(warm.TryTake(pack, SearchOption.AllDirectories, out _));
        Assert.AreEqual("packIndexes=0/2; warmFailures=0", warm.Summary);
    }

    [TestMethod]
    public async Task WarmIndex_TrimDropsCompletedAndQueuedWorkWithoutWaitingForIO()
    {
        using var warm = new PcPackLookupWarmup();
        var ready = new object();
        var active = new object();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int unexpected = 0;
        warm.Enqueue(ready, _ => new());
        warm.Enqueue(active, _ =>
        {
            started.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(5));
            return new();
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        warm.Enqueue(new object(), _ => { Interlocked.Increment(ref unexpected); return new(); });
        try
        {
            warm.Dispose();
            Assert.IsFalse(warm.TryTake(ready, SearchOption.AllDirectories, out _));
            warm.Enqueue(new object(), _ => { Interlocked.Increment(ref unexpected); return new(); });
        }
        finally { release.Set(); }
        await warm.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(warm.TryTake(active, SearchOption.AllDirectories, out _));
        Assert.AreEqual(0, unexpected);
        Assert.AreEqual("packIndexes=0/3; warmFailures=0", warm.Summary);
    }

    [TestMethod]
    public void WarmIndex_RequiresLargeModList()
    {
        var run = new PcSessionMetrics();
        for (int i = 0; i < 127; i++) run.RecordManifestHit();
        Assert.IsFalse(run.LargeModList);
        run.RecordManifestHit();
        Assert.IsTrue(run.LargeModList);
    }

    [TestMethod]
    public void OfficialEntry_RoundTripsWithGatedBackEdgeAndOriginalStageCallbacks()
    {
        var zip = Environment.GetEnvironmentVariable("SVL_TEST_PC_SMAPI_ZIP");
        if (!File.Exists(zip)) Assert.Inconclusive("Requires official 4.5.2 ZIP.");
        var metadata = Environment.GetEnvironmentVariable("SVL_TEST_PC_GAME_DIR");
        if (string.IsNullOrEmpty(metadata) || !File.Exists(Path.Combine(metadata, "MonoGame.Framework.dll")))
            Assert.Inconclusive("Set SVL_TEST_PC_GAME_DIR to the PC game directory for assembly metadata.");
        var root = Directory.CreateTempSubdirectory("svl-load-slice-");
        try
        {
            var game = root.CreateSubdirectory("game-steam-test");
            game.CreateSubdirectory("Content");
            File.WriteAllText(Path.Combine(game.FullName, "Stardew Valley.dll"), "fixture");
            var path = Path.Combine(PcSmapiInstance.Install(game.FullName, zip), PcSmapiInstance.Entry);
            var toolkit = File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(path), "smapi-internal", "SMAPI.Toolkit.dll"));
            Assert.IsNull(PcSmapiStartupPatch.AdaptToolkit([1, 2, 3], null, null, null));
            var adapted = PcSmapiStartupPatch.AdaptToolkit(toolkit, typeof(PcSmapiLoadSlicesTests).GetMethod(nameof(ReadJsonText)),
                Path.Combine(Path.GetDirectoryName(path), "smapi-internal"), metadata);
            Assert.IsNotNull(adapted);
            using (var check = ModuleDefinition.ReadModule(new MemoryStream(adapted)))
            {
                var read = check.GetType("StardewModdingAPI.Toolkit.Serialization.JsonHelper")
                    .Methods.Single(m => m.Name == "ReadJsonFileIfExists");
                Assert.AreEqual(1, MethodCalls(read, nameof(ReadJsonText)));
                Assert.AreEqual(1, MethodCalls(read, "Deserialize"));
                Assert.AreEqual(2, read.Body.ExceptionHandlers.Count);
            }
            var original = File.ReadAllBytes(path);
            using var input = new MemoryStream(original, writable: false);
            using var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(Path.Combine(Path.GetDirectoryName(path), "smapi-internal"));
            resolver.AddSearchDirectory(metadata);
            using var module = ModuleDefinition.ReadModule(input, new ReaderParameters { AssemblyResolver = resolver });
            const string type = "StardewModdingAPI.Framework.SCore";
            static MethodDefinition Update(ModuleDefinition m) => m.GetType(type).Methods.Single(x => x.Name == "OnPlayerInstanceUpdating");
            static int MethodCalls(MethodDefinition m, string name) =>
                m.Body.Instructions.Count(i => i.Operand is MethodReference method && method.Name == name);
            static int CallCount(ModuleDefinition m, string name) => MethodCalls(Update(m), name);
            var events = CallCount(module, "OnLoadStageChanged");
            static string[] OriginalCallbacks(ModuleDefinition m) => Update(m).Body.Instructions
                .Where(i => i.Operand is MethodReference { Name: "Raise" or "RaiseEmpty" or "Invoke" })
                .Select(i => ((MethodReference)i.Operand).FullName).ToArray();
            var callbacks = OriginalCallbacks(module);
            static MethodDefinition Raise(ModuleDefinition m) => m.GetType("StardewModdingAPI.Framework.Events.ManagedEvent`1")
                .Methods.Single(x => x.Name == "Raise" && x.Parameters.Count == 1 && x.Parameters[0].ParameterType is GenericParameter);
            var handlers = Raise(module).Body.ExceptionHandlers.Select(h => h.HandlerType).ToArray();
            PcSmapiLoadPatch.Apply(module.GetType(type), typeof(PcSmapiLoadSlicesTests).GetMethod(nameof(Gate)));
            PcSmapiStartupPatch.MeasureMods(module, typeof(PcSmapiLoadSlicesTests).GetMethod(nameof(TrackMod)),
                typeof(PcSmapiLoadSlicesTests).GetMethod(nameof(BeginMod)),
                typeof(PcSmapiLoadSlicesTests).GetMethod(nameof(EndMod)));
            PcSmapiStartupPatch.Apply(module, typeof(PcSmapiLoadSlicesTests).GetMethod(nameof(Begin)),
                typeof(PcSmapiLoadSlicesTests).GetMethod(nameof(End)), typeof(PcSmapiLoadSlicesTests).GetMethod(nameof(Copy)),
                typeof(PcSmapiLoadSlicesTests).GetMethod(nameof(Warm)),
                typeof(PcSmapiLoadSlicesTests).GetMethod(nameof(OpenPng)),
                typeof(PcSmapiLoadSlicesTests).GetMethod(nameof(Reuse)),
                typeof(PcSmapiLoadSlicesTests).GetMethod(nameof(Remember)));
            using var output = new MemoryStream();
            module.Write(output);
            output.Position = 0;
            using var result = ModuleDefinition.ReadModule(output);
            Assert.AreEqual(events, CallCount(result, "OnLoadStageChanged"));
            var init = result.GetType(type).Methods.Single(m => m.Name == "LoadMods");
            Assert.AreEqual(1, MethodCalls(init, "Entry"));
            var raise = Raise(result);
            Assert.AreEqual(1, MethodCalls(raise, "Invoke"));
            Assert.AreEqual(1, MethodCalls(raise, "GetHandlers"));
            Assert.AreEqual(1, MethodCalls(raise, nameof(TrackMod)));
            CollectionAssert.AreEqual(handlers, raise.Body.ExceptionHandlers.Select(h => h.HandlerType).ToArray());
            foreach (var timed in new[] { init, raise })
            {
                Assert.AreEqual(1, MethodCalls(timed, nameof(BeginMod)));
                Assert.AreEqual(1, MethodCalls(timed, nameof(EndMod)));
            }
            foreach (var method in result.GetType(type).Methods.Where(m => m.HasBody).Append(raise))
                foreach (var instruction in method.Body.Instructions.Where(i => i.OpCode.OperandType == OperandType.ShortInlineBrTarget))
                    Assert.IsNotNull(instruction.Operand, $"{method.Name} has invalid short branch at {instruction.Offset}");
            Assert.AreEqual(1, CallCount(result, "UpdateTitleScreenDuringLoadingMode"));
            var code = Update(result).Body.Instructions;
            var call = code.Single(i => i.Operand is MethodReference { Name: nameof(Gate) });
            Assert.IsTrue(code.Any(i => i.OpCode == OpCodes.Brtrue && i.Operand == call.Previous.Previous.Previous));
            Assert.AreEqual(OpCodes.Leave, call.Next.Next.OpCode);
            Assert.AreSame(code[^1], call.Next.Next.Operand);
            CollectionAssert.AreEqual(callbacks, OriginalCallbacks(result));
            Assert.AreEqual(8, CallCount(result, nameof(Begin)));
            var phases = code.Where(i => i.Operand is MethodReference { Name: nameof(End) })
                .Select(i => (PcSessionMetrics.Work)(int)i.Previous.Operand).ToArray();
            Assert.AreEqual(8, phases.Length);
            Assert.AreEqual(1, phases.Count(x => x == PcSessionMetrics.Work.GameLaunched));
            Assert.AreEqual(1, phases.Count(x => x == PcSessionMetrics.Work.GameUpdate));
            Assert.AreEqual(1, phases.Count(x => x == PcSessionMetrics.Work.TickEvents));
            Assert.AreEqual(1, phases.Count(x => x == PcSessionMetrics.Work.Ticked));
            Assert.AreEqual(2, phases.Count(x => x == PcSessionMetrics.Work.SecondTick));
            Assert.AreEqual(2, phases.Count(x => x == PcSessionMetrics.Work.Unvalidated));
            var warm = result.GetType(type).Methods.Single(m => m.Name == "TryLoadMod").Body.Instructions
                .Single(i => i.Operand is MethodReference { Name: nameof(Warm) });
            Assert.AreEqual(OpCodes.Ldloc_1, warm.Previous.OpCode);
            Assert.IsTrue(warm.Previous.Previous.Operand is MethodReference { Name: "Add", DeclaringType.Name: "ModRegistry" });
            var raw = result.GetType("StardewModdingAPI.Framework.ContentManagers.ModContentManager")
                .Methods.Single(m => m.Name == "LoadRawImageData");
            Assert.AreEqual(2, raw.Body.ExceptionHandlers.Count(e => e.HandlerType == ExceptionHandlerType.Finally));
            Assert.AreEqual("System.IO.Stream", raw.Body.Variables[4].VariableType.FullName);
            Assert.AreEqual(1, raw.Body.Instructions.Count(i => i.Operand is MethodReference { Name: nameof(OpenPng) }));
            var copy = raw.Body.Instructions.Single(i => i.Operand is MethodReference { Name: nameof(Copy) });
            var fallback = copy.Next.Next.Next.Next;
            Assert.AreEqual(OpCodes.Brfalse, fallback.OpCode);
            Assert.AreEqual("get_Pixels", ((MethodReference)((Instruction)fallback.Operand).Next.Operand).Name);
            var remember = raw.Body.Instructions.Single(i => i.Operand is MethodReference { Name: nameof(Remember) });
            var reuse = raw.Body.Instructions.Single(i => i.Operand is MethodReference { Name: nameof(Reuse) });
            Assert.AreEqual(1, raw.Body.ExceptionHandlers.Count(h => h.TryStart.Offset <= reuse.Offset && reuse.Offset < h.TryEnd.Offset));
            Assert.AreEqual(OpCodes.Leave, remember.Next.OpCode);
            var target = (Instruction)remember.Next.Operand;
            var hit = reuse.Next.Next.Next.Next.Next;
            Assert.AreEqual(OpCodes.Leave, hit.OpCode);
            Assert.AreSame(target, hit.Operand);
            Assert.AreEqual(OpCodes.Ldloc_0, target.OpCode);
            Assert.IsTrue(raw.Body.ExceptionHandlers.All(h => h.TryStart.Offset <= copy.Offset &&
                copy.Offset < h.TryEnd.Offset && target.Offset >= h.HandlerEnd.Offset));
            CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void WaitsForMainLoopBetweenExpensiveLoadStagesAndKeepsNotificationState()
    {
        var queue = new Queue<Action>();
        var slices = new PcSmapiLoadSlices(a => { queue.Enqueue(a); return true; });
        var loader = new object();
        bool seen = false;
        Assert.AreEqual(Step.Begin, slices.BeforeStep(loader, 6, ref seen, 0));
        Assert.AreEqual(Step.Continue, slices.BeforeStep(loader, 6, ref seen, 10));
        seen = true;
        Assert.AreEqual(Step.Yield, slices.BeforeStep(loader, 6, ref seen, 2710));
        seen = false;
        Assert.AreEqual(Step.Yield, slices.BeforeStep(loader, 6, ref seen, 2711));
        Assert.IsTrue(seen);
        Assert.AreEqual(1, queue.Count);
        queue.Dequeue()();
        Assert.AreEqual(Step.Continue, slices.BeforeStep(loader, 6, ref seen, 2800));
        Assert.AreEqual(Step.Yield, slices.BeforeStep(loader, 6, ref seen, 4400));
        seen = false;
        Assert.AreEqual(Step.Begin, slices.BeforeStep(new object(), 6, ref seen, 4401));
        Assert.IsFalse(seen);
    }

    [TestMethod]
    public void FinishedGameModeAndUnavailableLooperCannotStallLoading()
    {
        var slices = new PcSmapiLoadSlices(_ => false);
        var loader = new object();
        bool seen = false;
        Assert.AreEqual(Step.Begin, slices.BeforeStep(loader, 6, ref seen, 0));
        Assert.AreEqual(Step.Continue, slices.BeforeStep(loader, 6, ref seen, 500));
        Assert.AreEqual(Step.Continue, slices.BeforeStep(loader, 3, ref seen, 1000));
    }
}
