using System.Globalization;
using System.Text.RegularExpressions;
using MLQT.McpServer.Dtos;
using MLQT.McpServer.Helpers;
using MLQT.McpServer.Tools;
using ModelicaGraph.Diagrams;
using Xunit;

namespace MLQT.McpServer.Tests;

/// <summary>
/// The signals of a bus are different connections (B534): each line to an expandable connector takes
/// a path of its own and arrives at a point of its own, a grid step from the next, and only lines to
/// the same signal run together.
/// </summary>
/// <remarks>
/// <para>An agent's diagram had three outputs of one block wired to three signals of a bus, and the
/// router drew them as one trunk into the bus: every member of a connector component was on the
/// component's net, which is right for a plug's pins and wrong for a bus, whose signals a library
/// draws each on its own path.</para>
///
/// <para><c>bus</c> below is drawn at x 80..100, y -6..6, so its left side has room for points at
/// y -4..4. <c>src</c>'s outputs are at (-18,12), (-18,0) and (-18,-12).</para>
/// </remarks>
public class BusSignalRoutingTests
{
    private const string Package = """
        within;
        package P "p"
          connector RealInput = input Real;
          connector RealOutput = output Real;
          connector Pins "two pins, not expandable"
            Real v1;
            flow Real i1;
            Real v2;
            flow Real i2;
          end Pins;
          expandable connector Bus "a bus"
            annotation (Icon(graphics={Rectangle(extent={{-100,60},{100,-60}})}));
          end Bus;
          block Src "src"
            RealOutput y1 annotation (Placement(transformation(extent={{100,50},{120,70}})));
            RealOutput y2 annotation (Placement(transformation(extent={{100,-10},{120,10}})));
            RealOutput y3 annotation (Placement(transformation(extent={{100,-70},{120,-50}})));
            annotation (Icon(graphics={Rectangle(extent={{-100,-100},{100,100}})}));
          end Src;
          block Snk "snk"
            RealInput u annotation (Placement(transformation(extent={{-140,-20},{-100,20}})));
            annotation (Icon(graphics={Rectangle(extent={{-100,-100},{100,100}})}));
          end Snk;
          model Sys
            Src src annotation (Placement(transformation(extent={{-60,-20},{-20,20}})));
            Snk snk annotation (Placement(transformation(extent={{20,-60},{40,-40}})));
            Bus bus annotation (Placement(transformation(extent={{80,-10},{100,10}})));
            Pins pins annotation (Placement(transformation(extent={{-90,60},{-70,80}})));
          equation
            LINES
          end Sys;
        end P;
        """;

    private static DiagramTools Load(TestHost host, params string[] lines)
    {
        var package = Package.ReplaceLineEndings("\n").Replace("LINES", string.Join("\n    ", lines));
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = package });
        host.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();
        return new DiagramTools(host.Libraries, host.Resources, host.Session);
    }

    private static string Source(TestHost host) => host.Libraries.GetModelById("P.Sys")!.Definition.ModelicaCode!;

    private static IReadOnlyList<RouteFault> Faults(TestHost host) => RouteFaults.Find(host.Libraries, "P.Sys", Source(host));

    [Fact]
    public void EachSignalOfABus_IsANetOfItsOwn_WhileAPlugsPinsAreOne()
    {
        using var host = new TestHost();
        Load(host, "connect(src.y1, bus.a);", "connect(src.y2, bus.b);", "connect(bus.a, snk.u);",
            "connect(src.y3, pins.v1);", "connect(snk.u, pins.v2);");
        var locator = new ConnectorLocator(host.Libraries.CombinedGraph, "P.Sys", Source(host));

        Assert.NotEqual(locator.NetOf("bus.a"), locator.NetOf("bus.b"));
        Assert.NotEqual(locator.NetOf("bus.a"), locator.NetOf("bus"));
        Assert.Equal(locator.NetOf("src.y1"), locator.NetOf("snk.u")); // through the one signal
        Assert.Equal(locator.NetOf("pins.v1"), locator.NetOf("pins.v2"));
        Assert.True(locator.IsExpandable("bus"));
        Assert.False(locator.IsExpandable("pins"));
    }

    [Fact]
    public async Task LinesToDifferentSignals_EachArriveAtAPointOfTheirOwn_AGridStepApart_InOrder()
    {
        using var host = new TestHost();
        var tools = Load(host, "connect(src.y1, bus.a);", "connect(src.y2, bus.b);", "connect(src.y3, bus.c);");

        ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("P.Sys", null, null, null));

        Assert.Empty(Faults(host));
        var ends = Lines(Source(host)).ToDictionary(l => l.Connect, l => l.Points[^1]);
        // On the bus's left edge, the three points nearest the other ends, top to bottom as they are.
        Assert.Equal((80.0, 2.0), ends["connect(src.y1, bus.a)"]);
        Assert.Equal((80.0, 0.0), ends["connect(src.y2, bus.b)"]);
        Assert.Equal((80.0, -2.0), ends["connect(src.y3, bus.c)"]);
    }

    [Fact]
    public void HandDrawnLinesToDifferentSignals_RunningTogether_AreOnAnotherLine()
    {
        using var host = new TestHost();
        Load(host,
            "connect(src.y1, bus.a) annotation (Line(points={{-18,12},{60,12},{60,0},{90,0}}));",
            "connect(src.y2, bus.b) annotation (Line(points={{-18,0},{90,0}}));");

        Assert.Contains(Faults(host), f => f.Kind == RouteFaults.OnAnotherLine);
    }

    [Fact]
    public void HandDrawnLinesToTheSameSignal_MayRunTogether()
    {
        using var host = new TestHost();
        Load(host,
            "connect(src.y1, bus.a) annotation (Line(points={{-18,12},{60,12},{60,0},{90,0}}));",
            "connect(bus.a, snk.u) annotation (Line(points={{90,0},{60,0},{60,-30},{10,-30},{10,-50},{18,-50}}));");

        Assert.Empty(Faults(host));
    }

    private static IEnumerable<(string Connect, List<(double X, double Y)> Points)> Lines(string source)
    {
        foreach (Match m in Regex.Matches(source, @"(connect\([^)]*\)) annotation \(Line\(points=\{(.*?)\}\)"))
            yield return (m.Groups[1].Value, [.. Regex.Matches(m.Groups[2].Value, @"\{(-?[\d.eE+-]+),(-?[\d.eE+-]+)\}")
                .Select(p => (double.Parse(p.Groups[1].Value, CultureInfo.InvariantCulture), double.Parse(p.Groups[2].Value, CultureInfo.InvariantCulture)))]);
    }
}
