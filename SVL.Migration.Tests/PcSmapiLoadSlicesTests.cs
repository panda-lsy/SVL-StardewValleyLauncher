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
            var original = File.ReadAllBytes(path);
            using var input = new MemoryStream(original, writable: false);
            using var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(Path.Combine(Path.GetDirectoryName(path), "smapi-internal"));
            resolver.AddSearchDirectory(metadata);
            using var module = ModuleDefinition.ReadModule(input, new ReaderParameters { AssemblyResolver = resolver });
            const string type = "StardewModdingAPI.Framework.SCore";
            static MethodDefinition Update(ModuleDefinition m) => m.GetType(type).Methods.Single(x => x.Name == "OnPlayerInstanceUpdating");
            static int CallCount(ModuleDefinition m, string name) =>
                Update(m).Body.Instructions.Count(i => i.Operand is MethodReference method && method.Name == name);
            var events = CallCount(module, "OnLoadStageChanged");
            PcSmapiLoadPatch.Apply(module.GetType(type), typeof(PcSmapiLoadSlicesTests).GetMethod(nameof(Gate)));
            using var output = new MemoryStream();
            module.Write(output);
            output.Position = 0;
            using var result = ModuleDefinition.ReadModule(output);
            Assert.AreEqual(events, CallCount(result, "OnLoadStageChanged"));
            Assert.AreEqual(1, CallCount(result, "UpdateTitleScreenDuringLoadingMode"));
            var code = Update(result).Body.Instructions;
            var call = code.Single(i => i.Operand is MethodReference { Name: nameof(Gate) });
            Assert.IsTrue(code.Any(i => i.OpCode == OpCodes.Brtrue && i.Operand == call.Previous.Previous.Previous));
            Assert.AreEqual(OpCodes.Leave, call.Next.Next.OpCode);
            Assert.AreSame(code[^1], call.Next.Next.Operand);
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
