using System.Globalization;
using System.Text.RegularExpressions;
using MLQT.McpServer.Dtos;
using MLQT.McpServer.Helpers;
using MLQT.McpServer.Tools;
using Xunit;

namespace MLQT.McpServer.Tests;

/// <summary>
/// Connectors drawn outside their component's extent are part of the component (B534): a line may
/// end on one, but runs neither through one nor between them and the icon.
/// </summary>
/// <remarks>
/// <para>An agent's first diagram with the router fed a block whose five inputs stand wholly outside
/// its icon, as Modelica commonly places them, and two inputs on its bottom edge. The router took the
/// component to be its icon, so the line to a bottom input ran down between the inputs' triangles and
/// the icon, across every one of them, and the report did not see it.</para>
///
/// <para><c>ers</c> below is placed at x 0..40, y -20..20, and its inputs at -140..-100 of its icon are
/// drawn at x -8..0; their centres, where a line ends, are at x -4. Its bottom input is drawn at
/// x 16..24, y -28..-20.</para>
/// </remarks>
public class ProtrudingConnectorRoutingTests
{
    private const string Package = """
        within;
        package P "p"
          connector RealInput = input Real;
          connector RealOutput = output Real;
          block Src "src"
            RealOutput y annotation (Placement(transformation(extent={{100,-10},{120,10}})));
            annotation (Icon(graphics={Rectangle(extent={{-100,-100},{100,100}})}));
          end Src;
          block Ers "inputs wholly outside the icon on the left, one on the bottom"
            RealInput u1 annotation (Placement(transformation(extent={{-140,40},{-100,80}})));
            RealInput u2 annotation (Placement(transformation(extent={{-140,-20},{-100,20}})));
            RealInput u3 annotation (Placement(transformation(extent={{-140,-80},{-100,-40}})));
            RealInput b annotation (Placement(transformation(extent={{-20,-20},{20,20}}, rotation=90, origin={0,-120})));
            annotation (Icon(graphics={Rectangle(extent={{-100,-100},{100,100}})}));
          end Ers;
          model Sys
            Src s1 annotation (Placement(transformation(extent={{-80,30},{-60,50}})));
            Src s2 annotation (Placement(transformation(extent={{-80,-10},{-60,10}})));
            Src s3 annotation (Placement(transformation(extent={{-80,-50},{-60,-30}})));
            Ers ers annotation (Placement(transformation(extent={{0,-20},{40,20}})));
          equation
            LINES
          end Sys;
        end P;
        """;

    // The boxes ers's left inputs and its bottom input are drawn in, [x1,y1,x2,y2].
    private static readonly double[][] Inputs = [[-8, 8, 0, 16], [-8, -4, 0, 4], [-8, -16, 0, -8], [16, -28, 24, -20]];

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
    public void ALineRunBetweenTheInputsAndTheIcon_RunsThroughTheComponent()
    {
        using var host = new TestHost();
        // Over the top, then down at x -4, across all three inputs, to the bottom input. The icon is at
        // x 0..40, so judged by it alone the line ran clear.
        Load(host, "connect(s2.y, ers.b) annotation (Line(points={{-59,0},{-30,0},{-30,30},{-4,30},{-4,-34},{20,-34},{20,-24}}));");

        var fault = Assert.Single(Faults(host));
        Assert.Equal(RouteFaults.ThroughComponent, fault.Kind);
        Assert.Equal("ers", fault.Other);
        Assert.Contains("{-4,30} to {-4,-34}", fault.Detail);
    }

    [Fact]
    public void ALineThroughTheEmptyCornerBetweenAnInputAndTheIcon_IsClearOfIt()
    {
        using var host = new TestHost();
        // Along y -24, below the icon and left of the bottom input: inside one box round them all, but
        // nothing is drawn there - DFFREG's clock line in MSL runs so.
        Load(host, "connect(s3.y, ers.b) annotation (Line(points={{-59,-40},{-20,-40},{-20,-24},{10,-24},{10,-34},{20,-34},{20,-24}}));");

        Assert.Empty(Faults(host));
    }

    [Fact]
    public void ALineMayReachItsOwnInput_ByMoreThanItsLastSegment()
    {
        using var host = new TestHost();
        // Into u2 at its centre and a tenth on, as hand-drawn lines in MSL do: the segment before the
        // last runs inside the input, which is the line's own.
        Load(host, "connect(s2.y, ers.u2) annotation (Line(points={{-59,0},{-4,0},{-4,0.1}}));");

        Assert.Empty(Faults(host));
    }

    [Fact]
    public async Task ARoutedLine_GoesRoundTheInputs_AndEachEndsOnItsOwnFromOutside()
    {
        using var host = new TestHost();
        var tools = Load(host,
            "connect(s1.y, ers.u1);", "connect(s2.y, ers.u2);", "connect(s3.y, ers.u3);", "connect(s2.y, ers.b);");

        ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("P.Sys", null, null, null));

        Assert.Empty(Faults(host));
        foreach (var (connect, points) in Lines(Source(host)))
            for (var i = 0; i + 1 < points.Count; i++)
                foreach (var box in Inputs)
                {
                    // A segment may run inside an input only where it ends there: the lead into it.
                    var (p, q) = (points[i], points[i + 1]);
                    var endsIn = (i == 0 && Inside(p, box)) || (i == points.Count - 2 && Inside(q, box));
                    Assert.False(Crosses(p, q, box) && !endsIn,
                        $"{connect}: the segment {p} to {q} runs through the input drawn at [{string.Join(",", box)}]");
                }
    }

    [Fact]
    public async Task AConnectorOnTheTopEdgeOfWhatIsDrawn_IsReachedFromAbove()
    {
        // MSL's TerminalBox draws only the lower part of its icon, y -100..-40, and puts its plugSupply
        // on top of that at (0,-40). Taken from the icon's centre the plug faces down, into the box and
        // the machine below it, and in two MSL examples no route was found. It faces out of the edge of
        // the drawing it stands on.
        const string package = """
            within;
            package T "t"
              connector Pin
                Real v;
                flow Real i;
                annotation (Icon(graphics={Rectangle(extent={{-100,100},{100,-100}})}));
              end Pin;
              model Src "src"
                Pin p annotation (Placement(transformation(extent={{100,-10},{120,10}})));
                annotation (Icon(graphics={Rectangle(extent={{-100,-100},{100,100}})}));
              end Src;
              model TBox "draws only its lower part, its plug on top of it"
                Pin plug annotation (Placement(transformation(extent={{-10,-50},{10,-30}})));
                annotation (Icon(graphics={Rectangle(extent={{-60,-100},{60,-40}})}));
              end TBox;
              model Sys
                Src src annotation (Placement(transformation(extent={{-40,20},{-20,40}})));
                TBox tb annotation (Placement(transformation(extent={{0,-40},{40,0}})));
              equation
                connect(src.p, tb.plug);
              end Sys;
            end T;
            """;
        using var host = new TestHost();
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = package.ReplaceLineEndings("\n") });
        await host.Libraries.AddLibraryFromDirectoryAsync(dir);
        var tools = new DiagramTools(host.Libraries, host.Resources, host.Session);

        ToolAssert.Ok<StructureEditResult>(await tools.RouteConnections("T.Sys", null, null, null));

        // The plug is drawn at (20,-28), on top of the box drawn at y -40..-28.
        var source = host.Libraries.GetModelById("T.Sys")!.Definition.ModelicaCode!;
        var (_, points) = Assert.Single(Lines(source));
        var (end, before) = (points[^1], points[^2]);
        Assert.Equal((20.0, -28.0), end);
        Assert.True(before.X == end.X && before.Y > end.Y, $"the line reaches the plug from {before}, not from above");
        Assert.Empty(RouteFaults.Find(host.Libraries, "T.Sys", source));
    }

    private static IEnumerable<(string Connect, List<(double X, double Y)> Points)> Lines(string source)
    {
        foreach (Match m in Regex.Matches(source, @"(connect\([^)]*\)) annotation \(Line\(points=\{(.*?)\}\)"))
            yield return (m.Groups[1].Value, [.. Regex.Matches(m.Groups[2].Value, @"\{(-?[\d.eE+-]+),(-?[\d.eE+-]+)\}")
                .Select(p => (double.Parse(p.Groups[1].Value, CultureInfo.InvariantCulture), double.Parse(p.Groups[2].Value, CultureInfo.InvariantCulture)))]);
    }

    private static bool Inside((double X, double Y) p, double[] b)
        => p.X > b[0] + 1e-6 && p.X < b[2] - 1e-6 && p.Y > b[1] + 1e-6 && p.Y < b[3] - 1e-6;

    // Whether an axis-aligned segment passes through the open box.
    private static bool Crosses((double X, double Y) p, (double X, double Y) q, double[] b)
    {
        var (x1, x2, y1, y2) = (Math.Min(p.X, q.X), Math.Max(p.X, q.X), Math.Min(p.Y, q.Y), Math.Max(p.Y, q.Y));
        return x2 > b[0] + 1e-6 && x1 < b[2] - 1e-6 && y2 > b[1] + 1e-6 && y1 < b[3] - 1e-6;
    }
}
