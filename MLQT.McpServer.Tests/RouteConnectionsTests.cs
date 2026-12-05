using MLQT.McpServer.Dtos;
using MLQT.McpServer.Helpers;
using MLQT.McpServer.Tools;
using Xunit;
using Pt = MLQT.McpServer.Helpers.DiagramGeometry.Pt;

namespace MLQT.McpServer.Tests;

/// <summary>
/// <c>mlqt_edit_class</c>'s <c>route_connections</c> and <c>set_connection_points</c> (B534,
/// <c>Design/connection-routing.md</c> §7, increment 4): the two ways an agent changes a line without a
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
        Assert.NotNull(RouteFaults.Overlap(LineOf(Source(host), "connect(s2.y, c.u)"), LineOf(Source(host), "connect(s2.y, b.u)")));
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
}
