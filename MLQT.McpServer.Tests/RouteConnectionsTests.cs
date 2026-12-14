using MLQT.McpServer.Dtos;
using MLQT.McpServer.Helpers;
using MLQT.McpServer.Tools;
using Xunit;
using ModelicaGraph.Diagrams;
using Pt = ModelicaGraph.Diagrams.DiagramPoint;

namespace MLQT.McpServer.Tests;

/// <summary>
/// <c>mlqt_edit_class</c>'s <c>route_connections</c> and <c>set_connection_points</c> (B534;
/// <c>MLQT.McpServer/CLAUDE.md</c>, <em>How the router works</em>): the two ways an agent changes a line without a
/// text replace. Given nothing, route_connections mends only what breaks a rule (decision 2); a line it
/// does not route is left byte for byte as written.
/// </summary>
public class RouteConnectionsTests
{
    // src feeds a straight across blk, which sits in the way; s2 feeds b by a sound dogleg. LINES is
    // the class's connects, as each test writes them.
    private const string Package = """
        within;
        package R "r"
          connector RealInput = input Real;
          connector RealOutput = output Real;
          block Source "src"
            RealOutput y annotation (Placement(transformation(extent={{100,-10},{120,10}})));
            annotation (Icon(graphics={Rectangle(extent={{-100,-100},{100,100}})}));
          end Source;
          block Sink "snk"
            RealInput u annotation (Placement(transformation(extent={{-120,-10},{-100,10}})));
            annotation (Icon(graphics={Rectangle(extent={{-100,-100},{100,100}})}));
          end Sink;
          model Sys
            parameter Integer n = 2;
            Source src annotation (Placement(transformation(extent={{-60,-10},{-40,10}})));
            Source blk annotation (Placement(transformation(extent={{-10,-10},{10,10}})));
            Sink a annotation (Placement(transformation(extent={{40,-10},{60,10}})));
            Sink b annotation (Placement(transformation(extent={{40,-50},{60,-30}})));
            Source s2 annotation (Placement(transformation(extent={{-60,-60},{-40,-40}})));
            Sink c annotation (Placement(transformation(extent={{40,30},{60,50}})));
          equation
            LINES
          end Sys;
        end R;
        """;

    private const string Through = "connect(src.y, a.u) annotation (Line(points={{-39,0},{39,0}}, color={0,0,127}, thickness=0.5));";
    private const string Sound = "connect(s2.y, b.u) annotation (Line(points={{-39,-50},{0,-50},{0,-40},{39,-40}}, color={0,0,127}));";

    private static DiagramTools Load(TestHost host, params string[] lines)
    {
        var package = Package.ReplaceLineEndings("\n").Replace("LINES", string.Join("\n    ", lines));
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = package });
        host.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();
        return new DiagramTools(host.Libraries, host.Resources, host.Session);
    }

    private static string Source(TestHost host) => host.Libraries.GetModelById("R.Sys")!.Definition.ModelicaCode!;

    private static IReadOnlyList<RouteFault> Faults(TestHost host) => RouteFaults.Find(host.Libraries, "R.Sys", Source(host));

    [Fact]
    public async Task GivenNothing_ALineThroughAComponent_IsRoutedAgain_AndASoundOneIsNotTouched()
    {
        using var host = new TestHost();
        var tools = Load(host, Through, Sound);
        Assert.Contains(Faults(host), f => f.Kind == RouteFaults.ThroughComponent && f.Other == "blk");

        var res = ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("R.Sys", null, null, null));

        var src = Source(host);
        Assert.DoesNotContain("{{-39,0},{39,0}}", src);
        Assert.Contains("color={0,0,127}, thickness=0.5", src); // only the points change
        Assert.Contains(Sound, src);
        Assert.Empty(Faults(host));
        Assert.Equal("Routed again: connect(src.y, a.u).", res.Note);
    }

    [Fact]
    public async Task GivenNothing_WhenNoLineBreaksARule_NothingIsWritten()
    {
        using var host = new TestHost();
        var tools = Load(host, Sound);

        var res = ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("R.Sys", null, null, null));

        Assert.False(res.Changed);
        Assert.Contains("none was routed again", res.Note);
        Assert.Contains(Sound, Source(host));
    }

    /// <summary>
    /// A line whose end is off its connector is not the plain call's to mend (decision 2), but the answer
    /// names it and how to route it: an agent left about twenty such lines believing every line had been
    /// seen to (a 2026-12 session's report).
    /// </summary>
    [Fact]
    public async Task GivenNothing_ALineWithAnEndOffItsConnector_IsLeft_AndNamed()
    {
        const string offEnd = "connect(s2.y, c.u) annotation (Line(points={{-39,-50},{-20,-50},{-20,20},{30,20}}, color={0,0,127}));";
        using var host = new TestHost();
        var tools = Load(host, offEnd);
        Assert.Contains(Faults(host), f => f.Kind == RouteFaults.EndOffConnector);

        var res = ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("R.Sys", null, null, null));

        Assert.False(res.Changed);
        Assert.Contains(offEnd, Source(host));
        Assert.Contains("1 with an end off its connector or a diagonal segment (connect(s2.y, c.u))", res.Note);
        Assert.Contains("Route one with portA and portB", res.Note);

        // Named, it is routed.
        ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("R.Sys", "s2.y", "c.u", null));
        Assert.DoesNotContain(Faults(host), f => f.Kind == RouteFaults.EndOffConnector);
    }

    [Fact]
    public async Task GivenNothing_ALineRoutedForAnotherFault_IsNotNamedAsLeft()
    {
        // Through blk and ending nine units short of a.u: routed for the first, which mends the second.
        using var host = new TestHost();
        var tools = Load(host, "connect(src.y, a.u) annotation (Line(points={{-39,0},{30,0}}, color={0,0,127}));");
        Assert.Contains(Faults(host), f => f.Kind == RouteFaults.EndOffConnector);
        Assert.Contains(Faults(host), f => f.Kind == RouteFaults.ThroughComponent);

        var res = ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("R.Sys", null, null, null));

        Assert.True(res.Changed);
        Assert.Empty(Faults(host));
        Assert.DoesNotContain("Left as drawn", res.Note ?? "");
    }

    [Fact]
    public async Task GivenNothing_AConnectWithNoLine_OrALineWithNoPoints_IsDrawn()
    {
        using var host = new TestHost();
        var tools = Load(host, "connect(src.y, a.u);", "connect(s2.y, b.u) annotation (Line(color={255,0,0}));");

        ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("R.Sys", null, null, null));

        var src = Source(host);
        Assert.Contains("connect(src.y, a.u) annotation (Line(points=", src);
        Assert.Contains("connect(s2.y, b.u) annotation (Line(points=", src);
        Assert.Contains("color={255,0,0}", src);
        Assert.Empty(Faults(host));
    }

    [Fact]
    public async Task ANamedConnection_IsRoutedAgain_ThoughItBreaksNoRule()
    {
        using var host = new TestHost();
        var tools = Load(host, Sound);

        var res = ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("R.Sys", "b.u", "s2.y", null));

        // The dogleg at x=0 becomes the router's own: one bend fewer is not possible, so the points change
        // only if the router would draw it otherwise - and the answer says which.
        Assert.True(res.Changed ? res.Note!.StartsWith("Routed again: connect(s2.y, b.u)", StringComparison.Ordinal)
                                : res.Note!.Contains("already drawn", StringComparison.Ordinal));
        Assert.Empty(Faults(host));
    }

    [Fact]
    public async Task ANamedComponent_HasEveryLineEndingOnItRoutedAgain_AndNoOther()
    {
        using var host = new TestHost();
        var tools = Load(host, Through, Sound);

        var res = ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("R.Sys", null, null, "a"));

        Assert.Equal("Routed again: connect(src.y, a.u).", res.Note);
        Assert.Contains(Sound, Source(host));
    }

    [Fact]
    public async Task AFanOut_IsRoutedShortestFirst_AlongOneTrunk()
    {
        using var host = new TestHost();
        var tools = Load(host, "connect(s2.y, c.u);", "connect(s2.y, b.u);");

        ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("R.Sys", null, null, null));

        // b is the nearer, so its line is the trunk c's runs along.
        Assert.NotNull(DiagramLineFaults.Overlap(LineOf(Source(host), "connect(s2.y, c.u)"), LineOf(Source(host), "connect(s2.y, b.u)")));
        Assert.Empty(Faults(host));
    }

    [Fact]
    public void LinesBeingRoutedAgainTogether_AreNotInEachOthersWay_UntilEachIsRouted()
    {
        using var host = new TestHost();
        Load(host, Through, Sound);
        var router = new DiagramGeometry.Router(host.Libraries, "R.Sys", Source(host));
        int Others() => router.SearchFor("s2.y", "b.u")!.Value.Wires.Count;

        Assert.Equal(1, Others()); // src-a's written line
        router.Release([("a.u", "src.y")]);
        Assert.Equal(0, Others());
        router.Route("src.y", "a.u");
        Assert.Equal(1, Others()); // its new line
    }

    // The points written on a connect's Line.
    private static IReadOnlyList<Pt> LineOf(string source, string connect)
    {
        var at = source.IndexOf(connect, StringComparison.Ordinal);
        var points = System.Text.RegularExpressions.Regex.Match(source[at..], @"points=\{(.*?)\}\)").Groups[1].Value;
        return [.. System.Text.RegularExpressions.Regex.Matches(points, @"\{(-?[\d.]+),(-?[\d.]+)\}")
            .Select(m => new Pt(double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
                                double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture)))];
    }

    [Fact]
    public async Task LinesTheAuthorDrewSpecially_AreLeftAsWritten_AndTheAnswerSaysWhy()
    {
        using var host = new TestHost();
        var tools = Load(host,
            "connect(src.y, a.u) annotation (Line(points={{-39,0},{0,0},{39,0}}, smooth=Smooth.Bezier));",
            "for i in 1:n loop\n      connect(s2.y, c.u);\n    end for;");
        var before = Source(host);

        var smoothed = ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("R.Sys", "src.y", "a.u", null));
        var nested = ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("R.Sys", null, null, "c"));

        Assert.Contains("it is smoothed", smoothed.Note);
        Assert.Contains("inside a for, if or when", nested.Note);
        Assert.Equal(before, Source(host));
    }

    [Fact]
    public async Task WhatIsNotThere_IsRefused()
    {
        using var host = new TestHost();
        var tools = Load(host, Sound);

        Assert.Contains("no connect(src.y, b.u)", ToolAssert.Error(await tools.RouteConnections("R.Sys", "src.y", "b.u", null)).Error);
        Assert.Contains("no component named 'zz'", ToolAssert.Error(await tools.RouteConnections("R.Sys", null, null, "zz")).Error);
        Assert.Contains("no connect with an end on 'blk'", ToolAssert.Error(await tools.RouteConnections("R.Sys", null, null, "blk")).Error);
        Assert.Contains("not both", ToolAssert.Error(await tools.RouteConnections("R.Sys", "s2.y", "b.u", "b")).Error);
        Assert.Contains("both portA and portB", ToolAssert.Error(await tools.RouteConnections("R.Sys", "s2.y", null, null)).Error);
    }

    [Fact]
    public async Task SetConnectionPoints_WritesThemAsGiven_KeepingTheRestOfTheLine()
    {
        using var host = new TestHost();
        var tools = Load(host, Sound);

        var res = ToolAssert.Ok<StructureEditResult>(await tools.SetConnectionPoints("R.Sys", "s2.y", "b.u",
            [[-39, -50], [20.5, -50], [20.5, -40], [39, -40]]));

        Assert.Contains("connect(s2.y, b.u) annotation (Line(points={{-39,-50},{20.5,-50},{20.5,-40},{39,-40}}, color={0,0,127}));", Source(host));
        Assert.Null(res.Note);
    }

    [Fact]
    public async Task SetConnectionPoints_OnAConnectWithNoLine_AddsOne()
    {
        using var host = new TestHost();
        var tools = Load(host, "connect(s2.y, b.u);");

        ToolAssert.Ok<StructureEditResult>(await tools.SetConnectionPoints("R.Sys", "b.u", "s2.y",
            [[-39, -50], [0, -50], [0, -40], [39, -40]]));

        Assert.Contains("connect(s2.y, b.u) annotation (Line(points={{-39,-50},{0,-50},{0,-40},{39,-40}}", Source(host));
    }

    [Fact]
    public async Task SetConnectionPoints_ThatBreakARule_AreWritten_AndTheAnswerSaysWhatIsWrong()
    {
        using var host = new TestHost();
        var tools = Load(host, Sound);

        var res = ToolAssert.Ok<StructureEditResult>(await tools.SetConnectionPoints("R.Sys", "s2.y", "b.u",
            [[-39, -50], [30, -45], [39, -40]]));

        Assert.True(res.Changed);
        Assert.Contains("neither horizontal nor vertical", res.Note);
    }

    [Fact]
    public async Task SetConnectionPoints_Refuses_WhatCannotBeALine()
    {
        using var host = new TestHost();
        var tools = Load(host, Sound);

        Assert.Contains("at least two", ToolAssert.Error(await tools.SetConnectionPoints("R.Sys", "s2.y", "b.u", [[0, 0]])).Error);
        Assert.Contains("two numbers", ToolAssert.Error(await tools.SetConnectionPoints("R.Sys", "s2.y", "b.u", [[0, 0], [1, 2, 3]])).Error);
        Assert.Contains("no connect(s2.y, a.u)", ToolAssert.Error(await tools.SetConnectionPoints("R.Sys", "s2.y", "a.u", [[0, 0], [1, 0]])).Error);

        var same = ToolAssert.Ok<StructureEditResult>(await tools.SetConnectionPoints("R.Sys", "s2.y", "b.u",
            [[-39, -50], [0, -50], [0, -40], [39, -40]]));
        Assert.False(same.Changed);
        Assert.Contains(Sound, Source(host));
    }

    [Fact]
    public async Task SetConnectionPoints_WithANullOrShortPoint_IsRefused_NotThrown()
    {
        // A null point matched the check, and FirstOrDefault then handed back that null as "none
        // found": the call threw a NullReferenceException out of the tool.
        using var host = new TestHost();
        var tools = Load(host, Sound);

        Assert.Contains("one is null", ToolAssert.Error(await tools.SetConnectionPoints("R.Sys", "s2.y", "b.u", [[0, 0], null!])).Error);
        Assert.Contains("one is [1]", ToolAssert.Error(await tools.SetConnectionPoints("R.Sys", "s2.y", "b.u", [[0, 0], [1]])).Error);
        Assert.Contains("two numbers", ToolAssert.Error(await tools.SetConnectionPoints("R.Sys", "s2.y", "b.u", [[0, double.NaN], [1, 0]])).Error);
        Assert.Contains(Sound, Source(host));
    }

    [Fact]
    public async Task SetConnectionPoints_OnALineNotWrittenAsLine_IsRefused_RatherThanCalledUnchanged()
    {
        using var host = new TestHost();
        var tools = Load(host, "connect(s2.y, b.u) annotation (Line=wire);");

        var error = ToolAssert.Error(await tools.SetConnectionPoints("R.Sys", "s2.y", "b.u", [[-39, -50], [39, -50]]));

        Assert.Contains("not written as Line(...)", error.Error);
    }

    [Fact]
    public async Task SetConnectionPoints_OnAConnectWrittenTwice_SetsBothLines()
    {
        using var host = new TestHost();
        var tools = Load(host, Sound, Sound);

        ToolAssert.Ok<StructureEditResult>(await tools.SetConnectionPoints("R.Sys", "s2.y", "b.u",
            [[-39, -50], [20, -50], [20, -40], [39, -40]]));

        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(Source(host), @"\{20,-50\}").Count);
    }

    [Fact]
    public async Task SetConnectionPoints_OnANestedConnect_SetsItAndSaysWhatItIs()
    {
        using var host = new TestHost();
        var tools = Load(host, "for i in 1:n loop\n      connect(s2.y, c.u);\n    end for;");

        var res = ToolAssert.Ok<StructureEditResult>(await tools.SetConnectionPoints("R.Sys", "s2.y", "c.u",
            [[-39, -50], [0, -50], [0, 40], [39, 40]]));

        Assert.True(res.Changed);
        Assert.Contains("inside a for, if or when", res.Note);
    }

    [Fact]
    public async Task RouteConnections_NamingANestedConnect_DoesNotSayTheRouterDrewIt()
    {
        // It left the connect alone, so "the router draws it as it is already drawn" was untrue.
        using var host = new TestHost();
        var tools = Load(host, "for i in 1:n loop\n      connect(s2.y, c.u);\n    end for;");

        var res = ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("R.Sys", "s2.y", "c.u", null));

        Assert.False(res.Changed);
        Assert.DoesNotContain("already drawn", res.Note);
        Assert.Contains("inside a for, if or when", res.Note);
    }

    [Fact]
    public void ARoute_IsWrittenAsFound_NotRoundedToWholeUnits()
    {
        // A connector off the whole units (-8.75 on a scaled icon) or a segment centred between two such
        // things was rounded - 2.5 to 2, the banker's way - onto a line it had been kept off.
        const string code = "model M\nequation\n  connect(a.y, b.u);\nend M;\n";
        IReadOnlyList<Pt> route = [new(-8.75, 0), new(2.5, 0), new(2.5, 10), new(20, 10)];

        var written = ConnectionLineAnnotator.Annotate(code, (_, _) => route, (_, _) => null);

        Assert.Contains("points={{-8.75,0},{2.5,0},{2.5,10},{20,10}}", written);
    }

    [Fact]
    public void ALineWithTheSamePointsWrittenDifferently_IsNotRewritten()
    {
        // Compared as text, {-10, 0} with a space was not the route {-10,0}, so an unmoved line was
        // rewritten and reported as routed again.
        const string code = "model M\nequation\n  connect(a.y, b.u) annotation (Line(points={{-10, 0}, {10.0, 0}}, color={0,0,127}));\nend M;\n";

        var written = ConnectionLineAnnotator.Annotate(code, (_, _) => [new Pt(-10, 0), new Pt(10, 0)], (_, _) => null);

        Assert.Equal(code, written);
    }

    [Fact]
    public void AReleasedConnect_ThatCannotBeRouted_IsBackInTheOthersWay()
    {
        // d is not placed, so its connect is not routed; its written line, which the picture draws, was
        // left released and the other lines were routed through it.
        using var host = new TestHost();
        Load(host, "connect(src.y, d.u) annotation (Line(points={{-39,0},{0,0}}));", Sound);
        var router = new DiagramGeometry.Router(host.Libraries, "R.Sys", Source(host));

        var routes = router.RouteTogether([("src.y", "d.u")]);

        Assert.Null(routes[0]);
        Assert.Contains(router.SearchFor("s2.y", "b.u")!.Value.Wires,
            w => w.Points.SequenceEqual([new Pt(-39, 0), new Pt(0, 0)]));
    }

    [Fact]
    public async Task TheImage_DrawsTheLinesRouteConnectionsWrites_ThoughANestedConnectIsDrawnBesideThem()
    {
        // The image routed a nested connect - which no tool writes a line for - together with the
        // others, so it could draw them otherwise than route_connections then wrote them.
        using var host = new TestHost();
        var tools = Load(host, "connect(src.y, a.u);", "connect(s2.y, b.u);", "for i in 1:n loop\n      connect(blk.y, c.u);\n    end for;");
        string Svg() => DiagramImage.RenderSvg(host.Libraries, host.Libraries.GetModelById("R.Sys")!, 800)!;
        var before = Svg();

        ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("R.Sys", null, null, null));

        Assert.Contains("connect(src.y, a.u) annotation (Line(points=", Source(host));
        Assert.Equal(before, Svg());
    }

    [Fact]
    public void APortTheRouterCanOnlyPutAtItsComponentsCentre_DoesNotLiftTheComponent()
    {
        // blk has no connector q, so its end is guessed at blk's centre with no facing. That lifted the
        // whole of blk for the line, which then bent and ran on inside it; the fault report excuses only
        // the segment at that end.
        using var host = new TestHost();
        Load(host, "connect(src.y, blk.q);");
        var router = new DiagramGeometry.Router(host.Libraries, "R.Sys", Source(host));

        var end = router.SearchFor("src.y", "blk.q")!.Value.B;

        Assert.True(end.Facing.IsNone);
        Assert.False(end.Lift);
        var route = router.Route("src.y", "blk.q")!;
        Assert.Empty(router.FellBack);
        Assert.DoesNotContain(Enumerable.Range(0, route.Count - 2),
            k => DiagramLineFaults.Crosses(route[k], route[k + 1], [-10, -10, 10, 10]));
    }

    [Fact]
    public async Task MovingAComponentOntoAnotherConnectionsLine_LeavesTheLine_AndSaysSo()
    {
        // blk has no connections; moved onto s2-b's line, the move changes only blk's own lines, so the
        // line through it stays - and the answer said nothing of it.
        using var host = new TestHost();
        var tools = Load(host, Sound);

        var res = ToolAssert.Ok<StructureEditResult>(await tools.SetComponentPlacement("R.Sys", "blk", -20, -55, 0, -35));

        Assert.Contains(Sound, Source(host));
        Assert.Contains("'blk' now sits on the line of connect(s2.y, b.u)", res.Note);
        Assert.Contains("route_connections", res.Note);
    }

    [Fact]
    public async Task AComponentDrawnInTheLowerPartOfItsBox_IsNoFrame_SoTheRouterGoesRoundIt()
    {
        // m draws only the lower part of its Placement box, and tiny sits in the empty upper part. The
        // router judged frames on the box and what m draws together, which holds tiny, so it called m a
        // frame and ran a line through what m draws; the report, judging on what m draws, called that a
        // line through m - and route_connections drew it there again every time.
        const string package = """
            within;
            package F "f"
              connector RealInput = input Real;
              connector RealOutput = output Real;
              block Source "src"
                RealOutput y annotation (Placement(transformation(extent={{100,-10},{120,10}})));
                annotation (Icon(graphics={Rectangle(extent={{-100,-100},{100,100}})}));
              end Source;
              block Sink "snk"
                RealInput u annotation (Placement(transformation(extent={{-120,-10},{-100,10}})));
                annotation (Icon(graphics={Rectangle(extent={{-100,-100},{100,100}})}));
              end Sink;
              block Machine "draws its lower part only"
                annotation (Icon(graphics={Rectangle(extent={{-100,-100},{100,-40}})}));
              end Machine;
              model Sys
                Source src annotation (Placement(transformation(extent={{-80,-30},{-60,-10}})));
                Machine m annotation (Placement(transformation(extent={{-30,-30},{30,30}})));
                Source tiny annotation (Placement(transformation(extent={{-5,15},{5,25}})));
                Sink a annotation (Placement(transformation(extent={{60,-30},{80,-10}})));
              equation
                connect(src.y, a.u);
              end Sys;
            end F;
            """;
        using var host = new TestHost();
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = package.ReplaceLineEndings("\n") });
        await host.Libraries.AddLibraryFromDirectoryAsync(dir);
        var tools = new DiagramTools(host.Libraries, host.Resources, host.Session);

        ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("F.Sys", null, null, null));

        var code = host.Libraries.GetModelById("F.Sys")!.Definition.ModelicaCode!;
        Assert.Contains("connect(src.y, a.u) annotation (Line(points=", code);
        Assert.Empty(RouteFaults.Find(host.Libraries, "F.Sys", code));
    }
}
