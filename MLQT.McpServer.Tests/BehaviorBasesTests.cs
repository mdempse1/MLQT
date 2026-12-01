using MLQT.McpServer.Dtos;
using MLQT.McpServer.Tools;

namespace MLQT.McpServer.Tests;

/// <summary>
/// mlqt_get_class's behavior view with each base's own behavior, nearest first, under its class id - so
/// one call gives everything a class does, as the documentation view gives everything written about it.
/// It used to name the bases with behavior and leave the agent to ask for each.
/// </summary>
public class BehaviorBasesTests
{
    private const string Package = """
        within;
        package P "p"
          partial model Icon "an icon only"
            annotation (Icon(graphics = {Rectangle(extent = {{-100, -100}, {100, 100}})}));
          end Icon;
          connector Pin "a pin"
            Real v;
            flow Real i;
          end Pin;
          partial model TwoPin "two pins"
            extends Icon;
            Pin p;
            Pin n;
            Real v;
          equation
            // the voltage across
            v = p.v - n.v;
            0 = p.i + n.i;
          end TwoPin;
          partial model Wired "connections only"
            extends TwoPin;
            Pin mid;
          equation
            connect(p, mid);
          end Wired;
          partial model Counted "an algorithm"
            Integer count;
          algorithm
            count := 1;
          end Counted;
          model Leaf "the class asked about"
            extends Wired;
            extends Counted;
            Real r;
          equation
            v = r*p.i;
          end Leaf;
          model Sibling "another class on the same bases"
            extends Wired;
          end Sibling;
          model Plain "no bases"
            Real x;
          equation
            x = 1;
          end Plain;
          model Orphan "extends what is not loaded"
            extends TwoPin;
            extends NotLoaded.Base;
          end Orphan;
        end P;
        """;

    private static ClassFacadeTools Load(TestHost host)
    {
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = Package.ReplaceLineEndings("\n") });
        host.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();
        return new ClassFacadeTools(host.Libraries, host.Resources, host.Impact, host.Session);
    }

    private static ClassBehaviorResult Behavior(ClassFacadeTools tools, string id)
    {
        var result = tools.GetClass([id], ["behavior"]).GetAwaiter().GetResult();
        var views = Assert.Single(Assert.IsType<GetClassResult>(result).Classes);
        return Assert.IsType<ClassBehaviorResult>(views.Behavior);
    }

    [Fact]
    public void TheBases_AreGivenNearestFirst_EachWithItsOwnBehavior_AndBasesWithNoneAreLeftOut()
    {
        using var host = new TestHost();
        var behavior = Behavior(Load(host), "P.Leaf");

        // The class's own behavior is its own, nothing merged in.
        Assert.Equal(["v = r*p.i"], behavior.Equations.Select(e => e.Text));
        Assert.Empty(behavior.Statements);

        // Wired and Counted are extended directly, TwoPin through Wired; Icon declares no behavior.
        Assert.Equal(["P.Wired", "P.Counted", "P.TwoPin"], behavior.BasesWithBehavior.Select(b => b.ClassId));

        var wired = behavior.BasesWithBehavior[0];
        Assert.Equal(("p", "mid"), (Assert.Single(wired.Connections!).PortA, wired.Connections![0].PortB));
        Assert.Null(wired.Equations);       // a kind a base has none of is left out
        Assert.Null(wired.Statements);

        Assert.Equal(["count := 1"], behavior.BasesWithBehavior[1].Statements!.Select(s => s.Text));

        var twoPin = behavior.BasesWithBehavior[2];
        Assert.Equal(["v = p.v - n.v", "0 = p.i + n.i"], twoPin.Equations!.Select(e => e.Text));
        Assert.Contains(twoPin.Equations![0].LeadingComments, c => c.Contains("the voltage across"));

        Assert.Null(behavior.MoreBases);
        Assert.Null(behavior.UnloadedBases);
    }

    [Fact]
    public void ABaseReachedThroughSeveralPaths_IsGivenOnce()
    {
        const string diamond = """
            within;
            package D "d"
              partial model Root "root"
                Real x;
              equation
                x = 1;
              end Root;
              partial model Left "left"
                extends Root;
              end Left;
              partial model Right "right"
                extends Root;
              end Right;
              model Leaf "leaf"
                extends Left;
                extends Right;
              end Leaf;
            end D;
            """;
        using var host = new TestHost();
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = diamond.ReplaceLineEndings("\n") });
        host.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();

        var behavior = ToolAssert.Ok<ClassBehaviorResult>(new ViewTools(host.Libraries).GetClassBehavior("D.Leaf"));

        Assert.Equal("D.Root", Assert.Single(behavior.BasesWithBehavior).ClassId);
    }

    [Fact]
    public void ABaseThatIsNotLoaded_IsNamed_SoTheChainDoesNotReadAsComplete()
    {
        using var host = new TestHost();
        var behavior = Behavior(Load(host), "P.Orphan");

        Assert.Equal(["NotLoaded.Base, extended by P.Orphan"], behavior.UnloadedBases);
        Assert.Equal("P.TwoPin", Assert.Single(behavior.BasesWithBehavior).ClassId);
    }

    [Fact]
    public void AClassWithNoBases_HasAnEmptyList()
    {
        using var host = new TestHost();
        var behavior = Behavior(Load(host), "P.Plain");

        Assert.Equal(["x = 1"], behavior.Equations.Select(e => e.Text));
        Assert.Empty(behavior.BasesWithBehavior);
        Assert.Null(behavior.MoreBases);
    }

    [Fact]
    public void InACallForSeveralClasses_EachBaseIsGivenOnce()
    {
        using var host = new TestHost();
        var result = Assert.IsType<GetClassResult>(Load(host).GetClass(["P.Leaf", "P.Sibling"], ["behavior"])
            .GetAwaiter().GetResult());
        var first = Assert.IsType<ClassBehaviorResult>(result.Classes[0].Behavior);
        var second = Assert.IsType<ClassBehaviorResult>(result.Classes[1].Behavior);

        Assert.All(first.BasesWithBehavior, b => Assert.Null(b.GivenWith));
        Assert.Equal(["P.Wired", "P.TwoPin"], second.BasesWithBehavior.Select(b => b.ClassId));
        Assert.All(second.BasesWithBehavior, b =>
            Assert.Equal(("P.Leaf", null, null, null), (b.GivenWith, b.Equations, b.Connections, b.Statements)));
    }

    [Fact]
    public void ALongChain_IsCutAtTheCap_AndTheRestAreNamed()
    {
        // Five bases of about 5,000 characters of equations each: two fit under the cap, the nearest
        // first, and the rest are named.
        var name = new string('x', 4_990);
        var bases = string.Join("\n", Enumerable.Range(1, 5).Select(i =>
            $"  partial model B{i} \"b{i}\"\n    Real {name}{i};\n" + (i < 5 ? $"    extends B{i + 1};\n" : "") +
            $"  equation\n    {name}{i} = {i};\n  end B{i};"));
        var package = $"within;\npackage Q \"q\"\n{bases}\n  model Leaf \"leaf\"\n    extends B1;\n  end Leaf;\nend Q;\n";
        using var host = new TestHost();
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = package });
        host.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();

        var behavior = ToolAssert.Ok<ClassBehaviorResult>(new ViewTools(host.Libraries).GetClassBehavior("Q.Leaf"));

        Assert.Equal(["Q.B1", "Q.B2"], behavior.BasesWithBehavior.Select(b => b.ClassId));
        Assert.Equal(["Q.B3", "Q.B4", "Q.B5"], behavior.MoreBases);
        Assert.True(behavior.BasesWithBehavior.Sum(b => b.Equations!.Sum(e => e.Text.Length))
                    <= ViewTools.MaxBaseBehaviorCharacters);
    }

    [Fact]
    public void ANearestBaseOverTheCapAlone_IsGivenWhole()
    {
        var equations = string.Concat(Enumerable.Range(0, 1_000).Select(i => $"    y[{i + 1}] = {i}*time + 1000000;\n"));
        var package = "within;\npackage R \"r\"\n  partial model Big \"big\"\n    Real y[1000];\n  equation\n" +
                      equations + "  end Big;\n  model Leaf \"leaf\"\n    extends Big;\n  end Leaf;\nend R;\n";
        using var host = new TestHost();
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = package });
        host.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();

        var behavior = ToolAssert.Ok<ClassBehaviorResult>(new ViewTools(host.Libraries).GetClassBehavior("R.Leaf"));

        var only = Assert.Single(behavior.BasesWithBehavior);
        Assert.Equal(1_000, only.Equations!.Count);
        Assert.True(only.Equations.Sum(e => e.Text.Length) > ViewTools.MaxBaseBehaviorCharacters);
        Assert.Null(behavior.MoreBases);
    }
}
