using MLQT.McpServer.Dtos;
using MLQT.McpServer.Helpers;
using MLQT.McpServer.Tools;
using Xunit;
using ModelicaGraph.Diagrams;
using Pt = ModelicaGraph.Diagrams.DiagramPoint;

namespace MLQT.McpServer.Tests;

/// <summary>
/// Routing in a class whose base already draws components and lines (B534): what the base draws is
/// fixed - in the way of every line the class routes, never moved or rewritten - and only the class's
/// own connects are routed. A fault only the class can mend is the class's to hear of: its own line along
/// a base's, or a base's line through a component of its own.
/// </summary>
public class InheritedDiagramRoutingTests
{
    // Base draws bsrc to bsnk round the top and down through the middle at y=-30 between x=-15 and 15,
    // and has a wall at the origin. Sys adds its own components; LINES is its connects, as each test
    // writes them, and EXTENDS its extends clause.
    private const string Package = """
        within;
        package H "h"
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
          partial model Base "what every Sys draws"
            Source bsrc annotation (Placement(transformation(extent={{-80,30},{-60,50}})));
            Sink bsnk annotation (Placement(transformation(extent={{60,30},{80,50}})));
            Source wall annotation (Placement(transformation(extent={{-10,-10},{10,10}})));
          equation
            connect(bsrc.y, bsnk.u) annotation (Line(points={{-59,40},{-15,40},{-15,-30},{15,-30},{15,40},{59,40}}, color={0,0,127}));
          end Base;
          model Sys
            EXTENDS
            Source src annotation (Placement(transformation(extent={{-80,-10},{-60,10}})));
            Sink snk annotation (Placement(transformation(extent={{60,-10},{80,10}})));
            Source o annotation (Placement(transformation(extent={{-40,-40},{-20,-20}})));
            Sink p annotation (Placement(transformation(extent={{20,-40},{40,-20}})));
            Source free annotation (Placement(transformation(extent={{-90,-90},{-70,-70}})));
          equation
            LINES
          end Sys;
        end H;
        """;

    private static readonly IReadOnlyList<Pt> BaseLine =
        [new(-59, 40), new(-15, 40), new(-15, -30), new(15, -30), new(15, 40), new(59, 40)];

    private static DiagramTools Load(TestHost host, params string[] lines) => LoadWith(host, "extends Base;", lines);

    private static DiagramTools LoadWith(TestHost host, string extends, params string[] lines)
    {
        var package = Package.ReplaceLineEndings("\n")
            .Replace("EXTENDS", extends)
            .Replace("LINES", string.Join("\n    ", lines));
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = package });
        host.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();
        return new DiagramTools(host.Libraries, host.Resources, host.Session);
    }

    private static string Source(TestHost host, string id = "H.Sys") => host.Libraries.GetModelById(id)!.Definition.ModelicaCode!;

    private static IReadOnlyList<RouteFault> Faults(TestHost host) => RouteFaults.Find(host.Libraries, "H.Sys", Source(host));

    // The points written on a connect's Line.
    private static IReadOnlyList<Pt> LineOf(string source, string connect)
    {
        var at = source.IndexOf(connect, StringComparison.Ordinal);
        var points = System.Text.RegularExpressions.Regex.Match(source[at..], @"points=\{(.*?)\}\)").Groups[1].Value;
        return [.. System.Text.RegularExpressions.Regex.Matches(points, @"\{(-?[\d.]+),(-?[\d.]+)\}")
            .Select(m => new Pt(double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
                                double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture)))];
    }

    private static IEnumerable<(Pt P, Pt Q)> Segments(IReadOnlyList<Pt> route)
        => route.Zip(route.Skip(1));

    [Fact]
    public async Task AnInheritedComponent_IsGoneRound_AndTheBaseIsNeverRewritten()
    {
        using var host = new TestHost();
        var tools = Load(host, "connect(src.y, snk.u);");
        var baseBefore = Source(host, "H.Base");

        ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("H.Sys", null, null, null));

        var route = LineOf(Source(host), "connect(src.y, snk.u)");
        Assert.Equal(new Pt(-59, 0), route[0]);
        Assert.DoesNotContain(Segments(route), s => DiagramLineFaults.Crosses(s.P, s.Q, [-10, -10, 10, 10]));
        Assert.Empty(Faults(host));
        Assert.Equal(baseBefore, Source(host, "H.Base"));
    }

    [Fact]
    public async Task AnInheritedLine_IsNeverRunAlong()
    {
        // The straight way from o to p lies along the base's line at y=-30.
        using var host = new TestHost();
        var tools = Load(host, "connect(o.y, p.u);");

        ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("H.Sys", null, null, null));

        Assert.Null(DiagramLineFaults.Overlap(LineOf(Source(host), "connect(o.y, p.u)"), BaseLine));
        Assert.Empty(Faults(host));
    }

    [Fact]
    public async Task AnOwnLineDrawnAlongAnInheritedOne_IsReported_AndRouteConnectionsMovesTheOwnLine()
    {
        // The report compared the class's own lines with each other only, so a hand-drawn line on top of
        // the base's went unremarked.
        using var host = new TestHost();
        var tools = Load(host, "connect(o.y, p.u) annotation (Line(points={{-19,-30},{19,-30}}, color={0,0,127}));");
        var baseBefore = Source(host, "H.Base");

        var fault = Assert.Single(Faults(host));
        Assert.Equal(RouteFaults.OnAnotherLine, fault.Kind);
        Assert.Equal("connect(bsrc.y, bsnk.u)", fault.Other);
        Assert.Contains("inherited from 'H.Base'", fault.Detail);

        var res = ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("H.Sys", null, null, null));

        Assert.Equal("Routed again: connect(o.y, p.u).", res.Note);
        Assert.Empty(Faults(host));
        Assert.Equal(baseBefore, Source(host, "H.Base"));
    }

    [Fact]
    public async Task MovingAnOwnComponentOntoAnInheritedLine_SaysToMoveTheComponent()
    {
        // The base's line cannot be routed here; only the component can move off it.
        using var host = new TestHost();
        var tools = Load(host);

        var res = ToolAssert.Ok<StructureEditResult>(await tools.SetComponentPlacement("H.Sys", "free", -30, 30, -10, 50));

        Assert.Contains("'free' now sits on the inherited line of connect(bsrc.y, bsnk.u)", res.Note);
        Assert.DoesNotContain("route_connections", res.Note);
        var fault = Assert.Single(Faults(host));
        Assert.Equal((RouteFaults.ThroughComponent, "free"), (fault.Kind, fault.Other));

        var routed = ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("H.Sys", null, null, null));
        Assert.Contains("Not this class's to route: connect(bsrc.y, bsnk.u)", routed.Note);
    }

    [Fact]
    public async Task AnInheritedComponent_CannotBeMovedHere_AndTheAnswerSaysWhy()
    {
        using var host = new TestHost();
        var tools = Load(host);

        var error = ToolAssert.Error(await tools.SetComponentPlacement("H.Sys", "wall", 0, -60, 20, -40));

        Assert.Contains("'wall' is inherited from 'H.Base'", error.Error);
    }

    [Fact]
    public async Task RouteConnections_NamingAnInheritedComponent_RoutesTheClassesOwnConnectsToIt()
    {
        // It looked the name up in the class's own text, and refused a component the class inherits.
        using var host = new TestHost();
        var tools = Load(host, "connect(wall.y, snk.u);");

        var res = ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("H.Sys", null, null, "wall"));

        Assert.Equal("Routed again: connect(wall.y, snk.u).", res.Note);
        Assert.Contains("connect(wall.y, snk.u) annotation (Line(points={{11,0},", Source(host));
        Assert.Contains("no component named 'zz'", ToolAssert.Error(await tools.RouteConnections("H.Sys", null, null, "zz")).Error);
    }

    [Fact]
    public void AMappedBasesLines_AreInTheWayWhereItsDiagramMapPutsThem()
    {
        // DiagramMap draws the base at half size: its line is in the way there, not where the base's
        // own coordinates say.
        using var host = new TestHost();
        LoadWith(host, "extends Base annotation (DiagramMap(extent={{-50,-50},{50,50}}));");
        var router = new DiagramGeometry.Router(host.Libraries, "H.Sys", Source(host));

        var (portA, portB, baseId, points) = Assert.Single(router.InheritedLines());

        Assert.Equal(("bsrc.y", "bsnk.u", "H.Base"), (portA, portB, baseId));
        Assert.Equal(BaseLine.Select(p => new Pt(p.X / 2, p.Y / 2)), points);
        Assert.Contains(router.SearchFor("src.y", "snk.u")!.Value.Wires, w => w.Points.SequenceEqual(points));
    }
}
