using MLQT.McpServer.Dtos;
using MLQT.McpServer.Helpers;
using MLQT.McpServer.Tools;
using Xunit;
using ModelicaGraph.Diagrams;
using Pt = ModelicaGraph.Diagrams.DiagramPoint;

namespace MLQT.McpServer.Tests;

/// <summary>
/// The route faults the layout view reports (B534, <c>Design/connection-routing.md</c> increment 1):
/// what is wrong with the lines a class's connections are drawn with, judged against the diagram the
/// image draws. It is how an agent measures a diagram, and the oracle the obstacle-avoiding router is
/// tested by - so it must find the faults today's router writes, and report nothing on a sound line.
/// </summary>
/// <remarks>
/// A 20x20 block with its connector at {{100,-10},{120,10}} of a {{-100,-100},{100,100}} icon has the
/// connector's centre one unit outside its box: <c>src</c> at x -60..-40 has <c>src.y</c> at {-39,0},
/// and <c>snk</c> at 20..40 has <c>snk.u</c> at {19,0}. Each test states the points it draws.
/// </remarks>
public class RouteFaultsTests
{
    private static readonly string Blocks = """
        within;
        package F "f"
          connector RealInput = input Real;
          connector RealOutput = output Real;

          block Src "src"
            RealOutput y annotation (Placement(transformation(extent={{100,-10},{120,10}})));
            annotation (Icon(graphics={Rectangle(extent={{-100,-100},{100,100}})}));
          end Src;

          block Snk "snk"
            RealInput u annotation (Placement(transformation(extent={{-120,-10},{-100,10}})));
            annotation (Icon(graphics={Rectangle(extent={{-100,-100},{100,100}})}));
          end Snk;

          block Two "two"
            RealInput u annotation (Placement(transformation(extent={{-120,-10},{-100,10}})));
            RealOutput y annotation (Placement(transformation(extent={{100,-10},{120,10}})));
            annotation (Icon(graphics={Rectangle(extent={{-100,-100},{100,100}})}));
          end Two;

          block Fb "an input inside the icon, near its bottom edge, as a Feedback block's u2 is"
            RealInput u2 annotation (Placement(transformation(extent={{-10,-90},{10,-70}})));
            annotation (Icon(graphics={Rectangle(extent={{-100,-100},{100,100}})}));
          end Fb;

          block Low "draws only the lower fifth of its icon, as a machine's terminal box does"
            RealInput u annotation (Placement(transformation(extent={{-120,-90},{-100,-70}})));
            annotation (Icon(graphics={Rectangle(extent={{-100,-100},{100,-40}}),
              Text(extent={{-100,100},{100,60}}, textString="%name")}));
          end Low;

          model Base "a src wired to a block in the middle"
            Src src annotation (Placement(transformation(extent={{-60,-10},{-40,10}})));
            Two t annotation (Placement(transformation(extent={{-20,-10},{0,10}})));
          equation
            connect(src.y, t.u) annotation (Line(points={{-39,0},{-21,0}}));
          end Base;
        end F;
        """.Replace("\r\n", "\n");

    // The library above plus one model, M, holding the given declarations and equations.
    private static TestHost Load(string body)
    {
        var host = new TestHost();
        var dir = host.WriteLibraryDir(new Dictionary<string, string>
        {
            ["package.mo"] = Blocks,
            ["package.order"] = "RealInput\nRealOutput\nSrc\nSnk\nTwo\nFb\nLow\nBase\nM\n",
            ["M.mo"] = "within F;\nmodel M\n" + body.Replace("\r\n", "\n") + "\nend M;\n",
        });
        host.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();
        return host;
    }

    private const string Pair = """
          Src src annotation (Placement(transformation(extent={{-60,-10},{-40,10}})));
          Snk snk annotation (Placement(transformation(extent={{20,-10},{40,10}})));
        """;

    private static IReadOnlyList<RouteFault> Faults(TestHost host, string classId = "F.M")
        => RouteFaults.Find(host.Libraries, classId, host.Libraries.GetModelById(classId)!.Definition.ModelicaCode!);

    private static IReadOnlyList<RouteFault> Faults(string body)
    {
        using var host = Load(body);
        return Faults(host);
    }

    [Fact]
    public void AStraightLineBetweenItsConnectors_HasNoFault()
    {
        Assert.Empty(Faults(Pair + """
            equation
              connect(src.y, snk.u) annotation (Line(points={{-39,0},{19,0}}));
            """));
    }

    [Fact]
    public void ALineDrawnFromTheSecondPortToTheFirst_HasNoFault()
    {
        // A Line need not run from the connect's first port to its second.
        Assert.Empty(Faults(Pair + """
            equation
              connect(src.y, snk.u) annotation (Line(points={{19,0},{-39,0}}));
            """));
    }

    [Fact]
    public void ALineThroughAComponent_NamesIt()
    {
        var faults = Faults(Pair + """
              Snk mid annotation (Placement(transformation(extent={{-20,-10},{0,10}})));
            equation
              connect(src.y, snk.u) annotation (Line(points={{-39,0},{19,0}}));
            """);

        var fault = Assert.Single(faults);
        Assert.Equal(RouteFaults.ThroughComponent, fault.Kind);
        Assert.Equal("mid", fault.Other);
        Assert.Equal("src.y", fault.PortA);
        Assert.Contains("{-39,0} to {19,0}", fault.Detail);
    }

    [Fact]
    public void ALineAlongAComponentsEdge_IsNotThroughIt()
    {
        // y=10 is mid's top edge: running along it is close, not through.
        Assert.Empty(Faults(Pair + """
              Snk mid annotation (Placement(transformation(extent={{-20,-10},{0,10}})));
            equation
              connect(src.y, snk.u) annotation (Line(points={{-39,0},{-30,0},{-30,10},{10,10},{10,0},{19,0}}));
            """));
    }

    [Fact]
    public void ALineLeavingItsConnectorBackIntoItsOwnComponent_RunsThroughIt()
    {
        // src.y faces right; going left from it crosses src itself.
        var faults = Faults(Pair + """
            equation
              connect(src.y, snk.u) annotation (Line(points={{-39,0},{-50,0},{-50,30},{10,30},{10,0},{19,0}}));
            """);

        Assert.NotEmpty(faults);
        Assert.All(faults, f =>
        {
            Assert.Equal(RouteFaults.ThroughComponent, f.Kind);
            Assert.Equal("src", f.Other);
        });
    }

    [Fact]
    public void AConnectorInsideItsComponent_MayBeLeftTheWayItFaces()
    {
        // A connector placed inside its block's box - a Feedback block's lower input is - is left
        // downward, out through the bottom edge, and that is not through the block. Into the block,
        // upward, it is.
        const string body = """
              Src src annotation (Placement(transformation(extent={{-60,-50},{-40,-30}})));
              Fb fb annotation (Placement(transformation(extent={{-10,-10},{10,10}})));
            """;
        using (var host = Load(body + "equation\n  connect(src.y, fb.u2);\n"))
        {
            var code = host.Libraries.GetModelById("F.M")!.Definition.ModelicaCode!;
            var router = new DiagramGeometry.Router(host.Libraries, "F.M", code);
            var u2 = router.Port("fb.u2")!.Value;

            // Inside fb's box, facing down.
            Assert.Equal(new Pt(0, -8), u2.Point);
            Assert.Equal((0d, -1d), (u2.Facing.Dx, u2.Facing.Dy));
            Assert.Equal(new Pt(-39, -40), router.Port("src.y")!.Value.Point);
        }

        Assert.Empty(Faults(body + """
            equation
              connect(src.y, fb.u2) annotation (Line(points={{-39,-40},{0,-40},{0,-8}}));
            """));

        var into = Assert.Single(Faults(body + """
            equation
              connect(src.y, fb.u2) annotation (Line(points={{-39,-40},{-20,-40},{-20,20},{0,20},{0,-8}}));
            """));
        Assert.Equal(RouteFaults.ThroughComponent, into.Kind);
        Assert.Equal("fb", into.Other);
    }

    [Fact]
    public void AnEndAwayFromItsConnector_IsOffIt()
    {
        var faults = Faults(Pair + """
            equation
              connect(src.y, snk.u) annotation (Line(points={{-39,0},{10,0}}));
            """);

        var fault = Assert.Single(faults);
        Assert.Equal(RouteFaults.EndOffConnector, fault.Kind);
        Assert.Equal("snk.u", fault.Other);
        Assert.Contains("drawn at {{18,-1},{20,1}}", fault.Detail);
    }

    [Fact]
    public void AnEndWithinAUnitOfItsConnector_IsOnIt()
    {
        // Routes are written in whole units and a connector is often at half of one.
        Assert.Empty(Faults(Pair + """
            equation
              connect(src.y, snk.u) annotation (Line(points={{-38.5,0},{18,0}}));
            """));
    }

    [Fact]
    public void ADiagonalSegment_IsReported_UnlessTheLineIsSmoothed()
    {
        Assert.Equal(2, Faults(Pair + """
            equation
              connect(src.y, snk.u) annotation (Line(points={{-39,0},{-20,30},{19,0}}));
            """).Count(f => f.Kind == RouteFaults.Diagonal));

        Assert.DoesNotContain(Faults(Pair + """
            equation
              connect(src.y, snk.u) annotation (Line(points={{-39,0},{-20,30},{19,0}}, smooth=Smooth.Bezier));
            """), f => f.Kind == RouteFaults.Diagonal);
    }

    [Fact]
    public void LinesOfTwoConnectionsOnTopOfEachOther_AreReportedOnce()
    {
        var faults = Faults("""
              Src a annotation (Placement(transformation(extent={{-60,20},{-40,40}})));
              Src b annotation (Placement(transformation(extent={{-60,-40},{-40,-20}})));
              Snk p annotation (Placement(transformation(extent={{20,20},{40,40}})));
              Snk q annotation (Placement(transformation(extent={{20,-40},{40,-20}})));
            equation
              connect(a.y, p.u) annotation (Line(points={{-39,30},{-20,30},{-20,0},{0,0},{0,30},{19,30}}));
              connect(b.y, q.u) annotation (Line(points={{-39,-30},{-10,-30},{-10,0},{10,0},{10,-30},{19,-30}}));
            """);

        var fault = Assert.Single(faults);
        Assert.Equal(RouteFaults.OnAnotherLine, fault.Kind);
        Assert.Equal("b.y", fault.PortA);
        Assert.Equal("connect(a.y, p.u)", fault.Other);
        Assert.Contains("from {-10,0} to {0,0}", fault.Detail);
    }

    [Fact]
    public void AFanOutsLinesSharingATrunk_AreOneConnection()
    {
        // Two connects from one connector are one net: drawing them along one trunk is how a fan-out
        // is drawn, not a fault. The second names the shared connector second, so the two are joined
        // through it rather than by their first ports being alike.
        Assert.Empty(Faults("""
              Src a annotation (Placement(transformation(extent={{-60,-10},{-40,10}})));
              Snk p annotation (Placement(transformation(extent={{20,20},{40,40}})));
              Snk q annotation (Placement(transformation(extent={{20,-40},{40,-20}})));
            equation
              connect(a.y, p.u) annotation (Line(points={{-39,0},{0,0},{0,30},{19,30}}));
              connect(q.u, a.y) annotation (Line(points={{-39,0},{0,0},{0,-30},{19,-30}}));
            """));
    }

    [Fact]
    public void LinesThatOnlyCross_DoNotOverlap()
    {
        Assert.DoesNotContain(Faults("""
              Src a annotation (Placement(transformation(extent={{-60,20},{-40,40}})));
              Src b annotation (Placement(transformation(extent={{-60,-40},{-40,-20}})));
              Snk p annotation (Placement(transformation(extent={{20,-40},{40,-20}})));
              Snk q annotation (Placement(transformation(extent={{20,20},{40,40}})));
            equation
              connect(a.y, p.u) annotation (Line(points={{-39,30},{-10,30},{-10,-30},{19,-30}}));
              connect(b.y, q.u) annotation (Line(points={{-39,-30},{-20,-30},{-20,10},{0,10},{0,30},{19,30}}));
            """), f => f.Kind == RouteFaults.OnAnotherLine);
    }

    [Fact]
    public void AConnectWithNoLine_BetweenPlacedComponents_HasNone()
    {
        var fault = Assert.Single(Faults(Pair + """
            equation
              connect(src.y, snk.u);
            """));
        Assert.Equal(RouteFaults.NoLine, fault.Kind);
    }

    [Fact]
    public void AConnectToAComponentNotPlaced_IsNotJudged()
    {
        // Nothing is drawn for it anywhere, so there is no line to be wrong.
        Assert.Empty(Faults("""
              Src src annotation (Placement(transformation(extent={{-60,-10},{-40,10}})));
              Snk snk;
            equation
              connect(src.y, snk.u);
            """));
    }

    [Fact]
    public void AConnectInALoop_IsNotJudged()
    {
        // One Line in a for loop is every index's: the author's to draw.
        Assert.Empty(Faults("""
              Src src[2] annotation (Placement(transformation(extent={{-60,-10},{-40,10}})));
              Snk snk[2] annotation (Placement(transformation(extent={{20,-10},{40,10}})));
              Snk mid annotation (Placement(transformation(extent={{-20,-10},{0,10}})));
            equation
              for i in 1:2 loop
                connect(src[i].y, snk[i].u) annotation (Line(points={{-39,0},{19,0}}));
              end for;
            """));
    }

    [Fact]
    public void ALineWhosePointsAreNotNumbers_IsLeftAlone()
    {
        Assert.Empty(Faults(Pair + """
              parameter Real pts[2, 2] = {{-39,0},{19,0}};
            equation
              connect(src.y, snk.u) annotation (Line(points=pts));
            """));
    }

    [Fact]
    public void TheRouteThatIgnoresComponents_ThroughOne_IsFound_AndTheRoutersIsClear()
    {
        // The probe of Design/connection-routing.md: a source above a feedback block, wired to the
        // block after it. Routed between its two connectors alone - the router before B534, and its
        // fallback now - the line comes down half way between them, through the feedback block. The
        // report has to find exactly that, or it cannot be the router's oracle; the router's own line
        // must give it nothing to find.
        const string body = """
              Src c annotation (Placement(transformation(extent={{-90,50},{-70,70}})));
              Two fb annotation (Placement(transformation(extent={{-60,-10},{-40,10}})));
              Snk pi annotation (Placement(transformation(extent={{-20,-10},{0,10}})));
            equation
              connect(c.y, pi.u);
            """;
        using var host = Load(body);
        var code = host.Libraries.GetModelById("F.M")!.Definition.ModelicaCode!;
        var router = new DiagramGeometry.Router(host.Libraries, "F.M", code);

        var ignoring = ConnectionLineAnnotator.Annotate(code,
            (a, b) => router.Port(a) is { } pa && router.Port(b) is { } pb
                ? DiagramGeometry.Route(pa.Point, pa.Facing, pb.Point, pb.Facing)
                : null,
            (_, _) => null);
        Assert.Contains(RouteFaults.Find(host.Libraries, "F.M", ignoring),
            f => f.Kind == RouteFaults.ThroughComponent && f.Other == "fb");

        var routed = ConnectionLineAnnotator.Annotate(host.Libraries, "F.M", code, _ => true);
        Assert.Contains("Line(points=", routed);
        Assert.Empty(RouteFaults.Find(host.Libraries, "F.M", routed));
    }

    /// <summary>
    /// The probe of the design note as a fixture: a chain with a source above it, a fan-out, and a
    /// feedback into an input inside a block below. Every connect routed by the annotator, as
    /// add_connection routes them one after another, leaves the report nothing to find.
    /// </summary>
    [Fact]
    public void TheProbe_RoutedConnectByConnect_HasNoFault()
    {
        const string body = """
              Src s annotation (Placement(transformation(extent={{-90,-10},{-70,10}})));
              Two a annotation (Placement(transformation(extent={{-50,-10},{-30,10}})));
              Two b annotation (Placement(transformation(extent={{-10,-10},{10,10}})));
              Snk k annotation (Placement(transformation(extent={{30,-10},{50,10}})));
              Fb f annotation (Placement(transformation(extent={{-50,-50},{-30,-30}})));
              Src c annotation (Placement(transformation(extent={{-90,40},{-70,60}})));
            equation
              connect(s.y, a.u);
              connect(a.y, b.u);
              connect(b.y, k.u);
              connect(b.y, f.u2);
              connect(c.y, k.u);
            """;
        using var host = Load(body);
        var code = host.Libraries.GetModelById("F.M")!.Definition.ModelicaCode!;
        foreach (var (portA, portB) in new[] { ("s.y", "a.u"), ("a.y", "b.u"), ("b.y", "k.u"), ("b.y", "f.u2"), ("c.y", "k.u") })
            code = ConnectionLineAnnotator.Annotate(host.Libraries, "F.M", code, ConnectionLineAnnotator.Joining(portA, portB));

        Assert.Equal(5, code.Split("Line(points=").Length - 1);
        Assert.Empty(RouteFaults.Find(host.Libraries, "F.M", code));
    }

    [Fact]
    public async Task AConnectionWithNoWayRound_IsDrawnAnyway_AndTheAnswerSaysSo()
    {
        // src walled in by a closed ring of components: along their edges is allowed, through is not.
        using var host = Load(Pair + """
              Snk left annotation (Placement(transformation(extent={{-70,-30},{-68,30}})));
              Snk right annotation (Placement(transformation(extent={{-32,-30},{-30,30}})));
              Snk top annotation (Placement(transformation(extent={{-70,28},{-30,30}})));
              Snk bottom annotation (Placement(transformation(extent={{-70,-30},{-30,-28}})));
            """);
        var edit = new StructureEditTools(host.Libraries, host.Resources, host.Session);

        var result = ToolAssert.Ok<StructureEditResult>(await edit.AddConnection("F.M", "src.y", "snk.u"));

        Assert.Contains("connect(src.y, snk.u) annotation (Line(points=", host.Libraries.GetModelById("F.M")!.Definition.ModelicaCode);
        Assert.Contains("No route round the other components was found for connect(src.y, snk.u)", result.Note);
    }

    [Fact]
    public void TheLayoutView_CarriesTheFaults()
    {
        using var host = Load(Pair + """
              Snk mid annotation (Placement(transformation(extent={{-20,-10},{0,10}})));
            equation
              connect(src.y, snk.u) annotation (Line(points={{-39,0},{19,0}}));
            """);
        var tools = new DiagramTools(host.Libraries, host.Resources, host.Session);

        var layout = ToolAssert.Ok<DiagramLayoutResult>(tools.GetDiagramLayout("F.M"));

        var fault = Assert.Single(layout.RouteFaults!);
        Assert.Equal(RouteFaults.ThroughComponent, fault.Kind);
    }

    // --- The geometry, on its own ------------------------------------------------------------------

    [Theory]
    [InlineData(-20, 0, 20, 0, true)]      // straight through
    [InlineData(-20, 10, 20, 10, false)]   // along the top edge
    [InlineData(-20, 11, 20, 11, false)]   // above it
    [InlineData(0, 0, 0, 5, true)]         // wholly inside
    [InlineData(-20, -20, 20, 20, true)]   // a diagonal through the middle
    [InlineData(-20, 0, 20, 40, false)]    // a diagonal clipping nothing (passes above the corner)
    [InlineData(10, -20, 10, 20, false)]   // along the right edge
    [InlineData(-20, 0, -10, 0, false)]    // stops at the left edge
    public void ASegmentCrossesABox_OnlyThroughItsInside(double x1, double y1, double x2, double y2, bool crosses)
        => Assert.Equal(crosses, DiagramLineFaults.Crosses(new Pt(x1, y1), new Pt(x2, y2), [-10, -10, 10, 10]));

    [Fact]
    public void LinesThatMeetAtAPoint_DoNotOverlap()
    {
        Assert.Null(DiagramLineFaults.Overlap([new Pt(0, 0), new Pt(10, 0)], [new Pt(10, 0), new Pt(20, 0)]));
        Assert.Null(DiagramLineFaults.Overlap([new Pt(0, 0), new Pt(10, 0)], [new Pt(5, -5), new Pt(5, 5)]));
        Assert.Equal((new Pt(0, 5), new Pt(0, 8)),
            DiagramLineFaults.Overlap([new Pt(0, 0), new Pt(0, 8)], [new Pt(0, 12), new Pt(0, 5)]));
    }

    [Fact]
    public void Nets_JoinConnectsThroughASharedConnector_AndAnArraysElements()
    {
        var nets = new DiagramNets([("a.y", "b.u"), ("b.u", "c.u"), ("g[1].p", "d.n"), ("g[2].p", "e.n"), ("x.y", "z.u")]);

        Assert.Equal(nets.Of("a.y"), nets.Of("c.u"));
        Assert.Equal(nets.Of("d.n"), nets.Of("e.n"));
        Assert.Equal(nets.Of("g[1].p"), nets.Of("g [2].p"));
        Assert.NotEqual(nets.Of("a.y"), nets.Of("x.y"));
    }

    [Fact]
    public void APointWrittenWithAnExponent_IsAPointOfTheLine()
    {
        // MSL writes a rounding error as -1.77636e-15; read as digits-and-a-point, the point was
        // dropped and the line began at {-30,0}, off src.y.
        Assert.Empty(Faults(Pair + """
            equation
              connect(src.y, snk.u) annotation (Line(points={{-39,-1.77636e-15},{-30,0},{19,0}}));
            """));
    }

    [Fact]
    public void APlacementWrittenWithAnExponent_IsPlaced()
    {
        var fault = Assert.Single(Faults(Pair + """
              Snk mid annotation (Placement(transformation(extent={{-2e1,-10},{0,1E1}})));
            equation
              connect(src.y, snk.u) annotation (Line(points={{-39,0},{19,0}}));
            """));

        Assert.Equal("mid", fault.Other);
    }

    [Fact]
    public void AComponentIsWhatItsIconDraws_NotItsWholePlacement()
    {
        // mid's icon draws y -10..-4 of its {{-20,-10},{0,10}}; its name label is no obstacle.
        Assert.Empty(Faults(Pair + """
              Low mid annotation (Placement(transformation(extent={{-20,-10},{0,10}})));
            equation
              connect(src.y, snk.u) annotation (Line(points={{-39,0},{19,0}}));
            """));

        var fault = Assert.Single(Faults(Pair + """
              Low mid annotation (Placement(transformation(extent={{-20,-10},{0,10}})));
              Snk low annotation (Placement(transformation(extent={{20,-30},{40,-10}})));
            equation
              connect(src.y, low.u) annotation (Line(points={{-39,0},{-30,0},{-30,-7},{10,-7},{10,-20},{19,-20}}));
            """));
        Assert.Equal("mid", fault.Other);
        Assert.Contains("drawn at {{-20,-10},{0,-4}}", fault.Detail);
    }

    [Fact]
    public void AComponentDrawnRoundAnother_IsAFrame_NotAnObstacle()
    {
        Assert.Empty(Faults(Pair + """
              Snk frame annotation (Placement(transformation(extent={{-30,-30},{10,30}})));
              Snk inner annotation (Placement(transformation(extent={{-25,20},{-15,28}})));
            equation
              connect(src.y, snk.u) annotation (Line(points={{-39,0},{19,0}}));
            """));
    }

    [Fact]
    public void AComponentJoinedToTheLineByABasesConnect_IsNotAnObstacle()
    {
        // Base wires src.y to t.u, so a line from src.y through t is on a net t is on.
        Assert.Empty(Faults("""
              extends Base;
              Snk snk annotation (Placement(transformation(extent={{20,-10},{40,10}})));
            equation
              connect(src.y, snk.u) annotation (Line(points={{-39,0},{19,0}}));
            """));
    }

    [Theory]
    [InlineData(-10, -4, 10, -4, true)]     // at the middle: either edge is the nearer
    [InlineData(-11.5, 0, 10, 0, false)]    // three units nearer the left, heading right: across it
    [InlineData(-11.5, 0, -30, 0, true)]    // ... heading left: out
    public void AnEndSegmentLeavesByTheNearerEdge_WithAUnitsSlack(double x, double y, double nx, double ny, bool leaves)
        => Assert.Equal(leaves, DiagramLineFaults.LeavesByNearerEdge(new Pt(x, y), new Pt(nx, ny), [-21.8, -10, 1.8, 10]));
}
