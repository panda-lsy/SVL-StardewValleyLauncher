using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class ModDependencyGraphTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "svl-dependency-fixture", "Mods");
    private static RescueMod Mod(string id, params string[] required) =>
        new(Path.Combine(Root, id), id, "", id, "1.0", true, "", "",
            required.Select(name => new RescueDependency(name, "")).ToArray());

    [TestMethod]
    public void DistinguishesCyclesFromDownstreamAndExplainsMissingOrDisabled()
    {
        var a = Mod("A", "b");
        var b = Mod("B", "A");
        var graph = new ModDependencyGraph(Root, [a,b,Mod("C","A"),Mod("D","C"),Mod("E","Self"),
            Mod("Self","Self"), Mod("Broken","gone"),Mod("User","Broken"),Mod("X") with { Enabled=false }, Mod("Y","x")]);
        Assert.AreEqual(2, graph.CycleCount);
        Assert.AreEqual(9, graph.Blocked);
        Assert.AreEqual(2, graph.Issues().Count(i => i.Title.StartsWith("循环依赖")));
        string Describe(string name) => graph.Describe(Array.FindIndex(graph.Labels, s => s.StartsWith(name + " ·")));
        StringAssert.Contains(Describe("D"), "D → C → A → 循环依赖");
        StringAssert.Contains(Describe("User"), "User → Broken → gone（缺失）");
        StringAssert.Contains(Describe("Y"), "已停用");
    }

    [TestMethod]
    public void RemovalOfParentIncludesChildrenAndSkipsThoseAlsoRemoved()
    {
        var parent = Path.Combine(Root, "Family");
        var child = Mod("Child") with { Path = Path.Combine(parent, "Child") };
        var a = Mod("A", "Child");
        var b = Mod("B", "A", "Child");
        var hidden = Mod("Hidden", "Child") with { Path = Path.Combine(Root, ".Off", "Hidden") };
        var graph = new ModDependencyGraph(Root, [child, a, b, hidden, Mod("Other")]);
        Assert.AreEqual(4, graph.Count);
        StringAssert.Contains(graph.RemovalWarning([parent]), "其他 2 个");
        StringAssert.Contains(graph.RemovalWarning([parent, a.Path]), "其他 1 个");
        Assert.AreEqual("", graph.RemovalWarning([parent, a.Path, b.Path]));
        Assert.AreEqual("", graph.RemovalWarning([Path.Combine(Root, "Fam")]));
    }

    [TestMethod]
    public void LongBrokenChainUsesBoundedIterativeExplanations()
    {
        var mods = Enumerable.Range(1, 4000).Select(i => Mod($"M{i}", $"M{i-1}")).ToArray();
        var graph = new ModDependencyGraph(Root, mods);
        Assert.AreEqual(mods.Length, graph.Blocked);
        Assert.AreEqual(0, graph.CycleCount);
        var issue = graph.Issues().Single();
        StringAssert.Contains(issue.Title, "3999");
        var detail = graph.Describe(Array.FindIndex(graph.Labels, s => s.StartsWith("M4000 ")));
        StringAssert.Contains(detail, "M0（缺失）");
        Assert.IsTrue(detail.Length < 500);
    }
}
