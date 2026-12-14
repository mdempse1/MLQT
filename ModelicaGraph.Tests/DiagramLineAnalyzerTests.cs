using ModelicaGraph.Analysis;
using ModelicaGraph.Diagrams;
using ModelicaParser.DataTypes;
using ModelicaParser.StyleRules;
using Xunit;

namespace ModelicaGraph.Tests;

/// <summary>
/// The four <c>MLQT.Diagram.*</c> rules (B535) over real source: what each reports, where, under
/// which name, and what MLQT cannot see and so leaves alone.
/// </summary>
/// <remarks>
/// <c>Two</c>'s icon draws the middle half of its system and its pins sit on the left and right edges,
/// so placed at <c>{{x,y-10},{x+20,y+10}}</c> it draws <c>x..x+20</c> by <c>y-5..y+5</c>, with <c>p</c>
/// at <c>x-1..x+1</c> and <c>n</c> at <c>x+19..x+21</c>, a unit either side of <c>y</c>.
/// </remarks>
public class DiagramLineAnalyzerTests
{
    private const string Library = """
        package D
          connector Pin "A pin"
            Real v;
            flow Real i;
            annotation(Icon(graphics={Rectangle(extent={{-100,-100},{100,100}})}));
          end Pin;
          model Two "A two-pin component"
            Pin p annotation(Placement(transformation(extent={{-110,-10},{-90,10}})));
            Pin n annotation(Placement(transformation(extent={{90,-10},{110,10}})));
            annotation(Icon(graphics={Rectangle(extent={{-100,-50},{100,50}})}));
          end Two;
          model Orphan "A two-pin component whose base is not loaded"
            extends Missing.Base;
            Pin p annotation(Placement(transformation(extent={{-110,-10},{-90,10}})));
            Pin n annotation(Placement(transformation(extent={{90,-10},{110,10}})));
            annotation(Icon(graphics={Rectangle(extent={{-100,-50},{100,50}})}));
          end Orphan;
          model Loose "A component with one pin whose class is not loaded, and one with no Placement"
            Missing.Pin p;
            Pin m;
            annotation(Icon(graphics={Rectangle(extent={{-100,-50},{100,50}})}));
          end Loose;
          expandable connector Bus "A bus whose signals are not declared"
            annotation(Icon(graphics={Rectangle(extent={{-100,-100},{100,100}})}));
          end Bus;
          partial model Base "Two components joined by a line along y=40"
            Two b1 annotation(Placement(transformation(extent={{-80,30},{-60,50}})));
            Two b2 annotation(Placement(transformation(extent={{60,30},{80,50}})));
          equation
            connect(b1.n, b2.p) annotation(Line(points={{-59,40},{59,40}}));
          end Base;
        end D;
        """;

    // b at -50..-30 and c at 30..50, on y=0: b.n is at -30, c.p at 30. a sits between them.
    private const string Parts = """
          D.Two a annotation(Placement(transformation(extent={{-10,-10},{10,10}})));
          D.Two b annotation(Placement(transformation(extent={{-50,-10},{-30,10}})));
          D.Two c annotation(Placement(transformation(extent={{30,-10},{50,10}})));
        """;

    private static List<Finding> Check(string model, params string[] rules)
    {
        var graph = Load(model);
        var settings = new StyleCheckingSettings();
        foreach (var rule in rules.Length > 0 ? rules : [.. new DiagramLineAnalyzer().RuleIds])
            settings.RuleSeverities[rule] = RuleSeverity.Warning;
        return GraphAnalysisRunner.Run(
            new GraphAnalysisContext(graph, settings, [.. graph.ModelNodes.Where(m => m.Id == "Test")]),
            [new DiagramLineAnalyzer()]);
    }

    private static DirectedGraph Load(string model)
    {
        var graph = new DirectedGraph();
        var root = Path.Combine(Path.GetTempPath(), "DiagramLineLib");
        GraphBuilder.LoadModelicaFile(graph, Path.Combine(root, "D", "package.mo"), Library);
        GraphBuilder.LoadModelicaFile(graph, Path.Combine(root, "Test.mo"), model);
        return graph;
    }

    private static string Model(string components, string equations) => $$"""
        model Test
        {{components}}
        equation
        {{equations}}
        end Test;
        """;

    [Fact]
    public void ALineThroughAComponent_IsReportedOnTheConnect_NamingTheComponent()
    {
        var finding = Assert.Single(Check(Model(Parts, "  connect(b.n, c.p) annotation(Line(points={{-30,0},{30,0}}));")));

        Assert.Equal(RuleIds.LineThroughComponent, finding.RuleId);
        Assert.Equal("Test", finding.ModelId);
        Assert.Equal("b.n, c.p", finding.ElementPath);
        Assert.Equal("a", finding.Discriminator);
        Assert.Equal(6, finding.LineNumber);
        Assert.Contains("runs through 'a'", finding.Message);
        Assert.Equal(RuleSeverity.Warning, finding.Severity);
    }

    [Fact]
    public void ALineRoundTheComponent_IsNotReported()
    {
        Assert.Empty(Check(Model(Parts,
            "  connect(b.n, c.p) annotation(Line(points={{-30,0},{-20,0},{-20,20},{20,20},{20,0},{30,0}}));")));
    }

    // 'a' is drawn at {{-10,-5},{10,5}}, its icon's extent. A line within a unit of its edge runs along
    // the edge - Buildings draws a volume's port line 0.2 inside the volume - and one further in, through.
    [Theory]
    [InlineData(4.5, false)]
    [InlineData(-4.2, false)]
    [InlineData(3.5, true)]
    public void ALineWithinAUnitOfAComponentsEdge_RunsAlongIt_NotThroughIt(double y, bool through)
    {
        var at = y.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var findings = Check(Model(Parts,
            $"  connect(b.n, c.p) annotation(Line(points={{{{-30,0}},{{-20,0}},{{-20,{at}}},{{20,{at}}},{{20,0}},{{30,0}}}}));"));

        Assert.Equal(through, findings.Any(f => f.RuleId == RuleIds.LineThroughComponent && f.Discriminator == "a"));
    }

    [Fact]
    public void ALineAlongAnotherConnectionsLine_IsReported_NamingTheOther()
    {
        var finding = Assert.Single(Check(Model(Parts,
            """
              connect(b.n, c.p) annotation(Line(points={{-30,0},{-20,0},{-20,20},{20,20},{20,0},{30,0}}));
              connect(b.p, c.n) annotation(Line(points={{-50,0},{-60,0},{-60,20},{60,20},{60,0},{50,0}}));
            """), RuleIds.LineAlongAnotherLine));

        Assert.Equal("b.p, c.n", finding.ElementPath);
        Assert.Null(finding.Discriminator);
        Assert.Contains("connect(b.n, c.p)", finding.Message);
        Assert.Equal(7, finding.LineNumber);
    }

    [Fact]
    public void ALineAlongSeveralOthers_IsOneFinding_NamingThemAll()
    {
        // b.p - c.n runs along y=20 with the two lines written before it, which are not joined to it or
        // to each other: one finding for it, not one per line.
        var parts = """
              D.Two a annotation(Placement(transformation(extent={{-10,-10},{10,10}})));
              D.Two b annotation(Placement(transformation(extent={{-50,-10},{-30,10}})));
              D.Two c annotation(Placement(transformation(extent={{30,-10},{50,10}})));
              D.Two d annotation(Placement(transformation(extent={{-50,50},{-30,70}})));
              D.Two e annotation(Placement(transformation(extent={{30,50},{50,70}})));
            """;
        var findings = Check(Model(parts,
            """
              connect(b.n, c.p) annotation(Line(points={{-30,0},{-20,0},{-20,20},{20,20},{20,0},{30,0}}));
              connect(d.n, e.p) annotation(Line(points={{-30,60},{-24,60},{-24,20},{24,20},{24,60},{30,60}}));
              connect(b.p, c.n) annotation(Line(points={{-50,0},{-60,0},{-60,20},{60,20},{60,0},{50,0}}));
            """), RuleIds.LineAlongAnotherLine);

        var along = Assert.Single(findings, f => f.ElementPath == "b.p, c.n");
        Assert.Contains("connect(b.n, c.p)", along.Message);
        Assert.Contains("connect(d.n, e.p)", along.Message);
        // An overlap is the later connect's, so the first line written has none: one of two is enough
        // to move.
        Assert.Equal(["b.p, c.n", "d.n, e.p"], findings.Select(f => f.ElementPath!).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AnEndOffItsConnector_IsReported_NamingThePort()
    {
        var finding = Assert.Single(Check(Model(Parts,
            "  connect(b.n, c.p) annotation(Line(points={{-25,0},{-20,0},{-20,20},{20,20},{20,0},{30,0}}));")));

        Assert.Equal(RuleIds.LineEndOffConnector, finding.RuleId);
        Assert.Equal("b.n", finding.Discriminator);
    }

    [Fact]
    public void AnEndWithinAUnitOfItsConnector_IsOnIt()
    {
        Assert.Empty(Check(Model(Parts,
            "  connect(b.n, c.p) annotation(Line(points={{-28,0},{-20,0},{-20,20},{20,20},{20,0},{30,0}}));")));
    }

    [Fact]
    public void ADiagonalSegment_IsReported_OnceForTheConnect()
    {
        var finding = Assert.Single(Check(Model(Parts,
            "  connect(b.n, c.p) annotation(Line(points={{-30,0},{-20,20},{20,20},{30,0}}));"),
            RuleIds.DiagonalLine));

        Assert.Null(finding.Discriminator);
        Assert.Contains("{-30,0} to {-20,20}", finding.Message);
        Assert.Contains("{20,20} to {30,0}", finding.Message);
    }

    [Fact]
    public void AConnectWithNoLine_IsNotAFinding()
    {
        Assert.Empty(Check(Model(Parts, "  connect(b.n, c.p);")));
    }

    [Fact]
    public void ANestedConnect_IsNotJudged()
    {
        Assert.Empty(Check(Model(Parts,
            "  for i in 1:1 loop\n    connect(b.n, c.p) annotation(Line(points={{-30,0},{30,7}}));\n  end for;")));
    }

    [Fact]
    public void AComponentThatIsNotLoaded_IsNeitherInTheWayNorJudgedAtItsEnds()
    {
        var parts = """
              Missing.Thing a annotation(Placement(transformation(extent={{-10,-10},{10,10}})));
              D.Two b annotation(Placement(transformation(extent={{-50,-10},{-30,10}})));
              Missing.Thing x annotation(Placement(transformation(extent={{30,-10},{50,10}})));
            """;

        Assert.Empty(Check(Model(parts, "  connect(b.n, x.p) annotation(Line(points={{-30,0},{45,0}}));")));
    }

    [Fact]
    public void AReplaceableComponentsConnector_IsNotJudgedForWhereTheLineEnds()
    {
        var parts = """
              D.Two b annotation(Placement(transformation(extent={{-50,-10},{-30,10}})));
              replaceable D.Two r annotation(Placement(transformation(extent={{30,-10},{50,10}})));
            """;

        Assert.Empty(Check(Model(parts, "  connect(b.n, r.p) annotation(Line(points={{-30,0},{25,0}}));"),
            RuleIds.LineEndOffConnector));
        // The same line to a component that is not replaceable is.
        Assert.Single(Check(Model(Parts, "  connect(b.n, c.p) annotation(Line(points={{-30,0},{-20,0},{-20,20},{25,20},{25,0}}));"),
            RuleIds.LineEndOffConnector));
    }

    // A Line need not run in connect order. With one end not judged, the known end alone says which
    // way the line runs: taken in connect order, b.n was tested against the point on r and reported.
    [Fact]
    public void ALineDrawnAgainstConnectOrder_WithOneEndNotJudged_IsJudgedAtItsKnownEnd()
    {
        var parts = """
              D.Two b annotation(Placement(transformation(extent={{-50,-10},{-30,10}})));
              replaceable D.Two r annotation(Placement(transformation(extent={{30,-10},{50,10}})));
            """;

        Assert.Empty(Check(Model(parts, "  connect(r.p, b.n) annotation(Line(points={{-30,0},{25,0}}));")));
        // Its known end off b.n is still reported, whichever way the line runs.
        var finding = Assert.Single(Check(Model(parts, "  connect(r.p, b.n) annotation(Line(points={{-25,0},{25,0}}));")));
        Assert.Equal(RuleIds.LineEndOffConnector, finding.RuleId);
        Assert.Equal("b.n", finding.Discriminator);
    }

    // A smoothed line's inner points are Bézier control points: the curve need not pass through a box
    // its control polygon crosses, nor lie along a line its polygon does. Only its ends are judged.
    [Fact]
    public void ASmoothedLine_IsJudgedOnlyAtItsEnds()
    {
        Assert.Empty(Check(Model(Parts,
            """
              connect(b.n, c.p) annotation(Line(points={{-30,0},{-20,20},{20,20},{30,0}}, smooth=Smooth.Bezier));
              connect(b.p, c.n) annotation(Line(points={{-50,0},{-60,0},{-60,20},{60,20},{60,0},{50,0}}));
            """)));
        Assert.Empty(Check(Model(Parts,
            "  connect(b.n, c.p) annotation(Line(points={{-30,0},{30,0}}, smooth=Smooth.Bezier));")));
        var finding = Assert.Single(Check(Model(Parts,
            "  connect(b.n, c.p) annotation(Line(points={{-25,0},{30,0}}, smooth=Smooth.Bezier));")));
        Assert.Equal(RuleIds.LineEndOffConnector, finding.RuleId);
    }

    // Found by checking Buildings with MSL left out: 3,501 findings it did not give with MSL loaded.
    [Fact]
    public void AComponentWhoseBaseIsNotLoaded_IsNeitherInTheWayNorJudgedAtItsEnds()
    {
        var parts = """
              D.Orphan a annotation(Placement(transformation(extent={{-10,-10},{10,10}})));
              D.Two b annotation(Placement(transformation(extent={{-50,-10},{-30,10}})));
              D.Orphan o annotation(Placement(transformation(extent={{30,-10},{50,10}})));
            """;

        // Through a, and ending five units short of o.p: neither is judged.
        Assert.Empty(Check(Model(parts, "  connect(b.n, o.p) annotation(Line(points={{-30,0},{25,0}}));")));
    }

    [Fact]
    public void AnEndOnAConnectorWhoseClassIsNotLoaded_IsNotJudged_AndOneMerelyUnplacedIs()
    {
        var parts = """
              D.Two b annotation(Placement(transformation(extent={{-50,-10},{-30,10}})));
              D.Loose l annotation(Placement(transformation(extent={{30,-10},{50,10}})));
            """;

        // l.p's class is not loaded and l.q is not declared: where either is drawn is unknown.
        Assert.Empty(Check(Model(parts, "  connect(b.n, l.p) annotation(Line(points={{-30,0},{0,0}}));")));
        Assert.Empty(Check(Model(parts, "  connect(b.n, l.q) annotation(Line(points={{-30,0},{0,0}}));")));
        // l.m is loaded and only has no Placement, so it lands anywhere on l, and this line stops short of l.
        var finding = Assert.Single(Check(Model(parts, "  connect(b.n, l.m) annotation(Line(points={{-30,0},{0,0}}));")));
        Assert.Equal(RuleIds.LineEndOffConnector, finding.RuleId);
    }

    // Where l.p is drawn is unknown, so the line may reach it by any segment, as it may a connector whose
    // place is known. Excusing only the last, a line into its component and back - which reaches its
    // own known connector without a finding - was reported with the connector's library unloaded only.
    [Fact]
    public void ALineToAConnectorWhoseClassIsNotLoaded_MayRunInsideItsComponent_ByAnySegment()
    {
        var parts = """
              D.Two b annotation(Placement(transformation(extent={{-50,-10},{-30,10}})));
              D.Loose l annotation(Placement(transformation(extent={{30,-10},{50,10}})));
            """;

        Assert.Empty(Check(Model(parts, "  connect(b.n, l.p) annotation(Line(points={{-30,0},{45,0},{45,2},{40,2}}));"),
            RuleIds.LineThroughComponent));
    }

    // A signal of an expandable bus is seldom declared; it lands anywhere on the bus, as it did before
    // the check for an unknown port, which first made every undeclared signal "cannot tell".
    [Fact]
    public void AnEndOnAnUndeclaredBusSignal_IsJudgedAgainstTheBus()
    {
        var parts = """
              D.Two b annotation(Placement(transformation(extent={{-50,-10},{-30,10}})));
              D.Bus bus annotation(Placement(transformation(extent={{30,-10},{50,10}})));
            """;

        var finding = Assert.Single(Check(Model(parts, "  connect(b.n, bus.x) annotation(Line(points={{-30,0},{10,0}}));")));
        Assert.Equal(RuleIds.LineEndOffConnector, finding.RuleId);
        Assert.Empty(Check(Model(parts, "  connect(b.n, bus.x) annotation(Line(points={{-30,0},{35,0}}));")));
    }

    // Two signals of one bus, each its own net. Lines gathering into the bus over its last units are a
    // house style read as signals going into the bus (a 2026-12 session's report: 21 findings in one
    // project's experiments), accepted where BusLinesMayGather is set; the same two lines sharing a run
    // anywhere else are still one line to the eye, whatever it is set to.
    private const string TwoSignals = """
          D.Two b annotation(Placement(transformation(extent={{-50,-10},{-30,10}})));
          D.Two d annotation(Placement(transformation(extent={{-50,30},{-30,50}})));
          D.Bus bus annotation(Placement(transformation(extent={{30,-10},{50,10}})));
        """;

    private const string GatheredIntoTheBus = """
          connect(b.n, bus.x) annotation(Line(points={{-30,0},{30,0}}));
          connect(d.n, bus.y) annotation(Line(points={{-30,40},{10,40},{10,0},{30,0}}));
        """;

    private const string SharingARunAwayFromTheBus = """
          connect(b.n, bus.x) annotation(Line(points={{-30,0},{-10,0},{-10,20},{20,20},{20,0},{32,0}}));
          connect(d.n, bus.y) annotation(Line(points={{-30,40},{-5,40},{-5,20},{15,20},{15,-5},{32,-5}}));
        """;

    private static List<Finding> CheckGathering(string model, bool busLinesMayGather)
    {
        var graph = Load(model);
        var settings = new StyleCheckingSettings { BusLinesMayGather = busLinesMayGather };
        settings.RuleSeverities[RuleIds.LineAlongAnotherLine] = RuleSeverity.Warning;
        return GraphAnalysisRunner.Run(
            new GraphAnalysisContext(graph, settings, [.. graph.ModelNodes.Where(m => m.Id == "Test")]),
            [new DiagramLineAnalyzer()]);
    }

    [Fact]
    public void LinesOfTwoSignals_GatheredIntoTheirBus_AreAlongEachOther_ByDefault()
    {
        Assert.False(new StyleCheckingSettings().BusLinesMayGather);
        var finding = Assert.Single(CheckGathering(Model(TwoSignals, GatheredIntoTheBus), busLinesMayGather: false));
        Assert.Equal("bus.y, d.n", finding.ElementPath);
    }

    [Fact]
    public void LinesOfTwoSignals_GatheredIntoTheirBus_AreAccepted_WhereTheSettingSaysSo()
    {
        Assert.Empty(CheckGathering(Model(TwoSignals, GatheredIntoTheBus), busLinesMayGather: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LinesOfTwoSignals_SharingARunAwayFromTheirBus_AreAlongEachOther_WhateverTheSetting(bool busLinesMayGather)
    {
        var finding = Assert.Single(CheckGathering(Model(TwoSignals, SharingARunAwayFromTheBus), busLinesMayGather));
        Assert.Equal("bus.y, d.n", finding.ElementPath);
    }

    [Fact]
    public void TheSetting_ChangesWhatACheckReports()
    {
        Assert.True(new StyleCheckingSettings { BusLinesMayGather = true }.ChecksDifferFrom(new StyleCheckingSettings()));
    }

    [Fact]
    public void AComponentOfAReplaceableClass_IsNotJudgedForWhereTheLineEnds()
    {
        var parts = """
              replaceable model M = D.Two;
              D.Two b annotation(Placement(transformation(extent={{-50,-10},{-30,10}})));
              M r annotation(Placement(transformation(extent={{30,-10},{50,10}})));
            """;

        Assert.Empty(Check(Model(parts, "  connect(b.n, r.p) annotation(Line(points={{-30,0},{25,0}}));"),
            RuleIds.LineEndOffConnector));
    }

    // m, not loaded, sits inside f: drawn, it may lie wholly inside f and make f a frame, so a line
    // through f is "cannot tell" - otherwise leaving m's library out could add a finding.
    [Fact]
    public void AComponentWithOneMLQTCannotSeeInsideIt_MayBeAFrame_AndIsNotJudged()
    {
        var parts = """
              D.Two b annotation(Placement(transformation(extent={{-50,-10},{-30,10}})));
              D.Two c annotation(Placement(transformation(extent={{30,-10},{50,10}})));
              D.Two f annotation(Placement(transformation(extent={{-20,-20},{20,20}})));
            """;
        var line = "  connect(b.n, c.p) annotation(Line(points={{-30,0},{30,0}}));";

        Assert.Single(Check(Model(parts, line), RuleIds.LineThroughComponent));
        Assert.Empty(Check(Model(parts + "\n      Missing.Thing m annotation(Placement(transformation(extent={{-5,-5},{5,5}})));", line),
            RuleIds.LineThroughComponent));
    }

    [Fact]
    public void ABasesLineThroughAComponentTheClassDeclares_IsTheComponents_AtItsDeclaration()
    {
        var finding = Assert.Single(Check("""
            model Test
              extends D.Base;
              D.Two w annotation(Placement(transformation(extent={{-10,30},{10,50}})));
            end Test;
            """));

        Assert.Equal(RuleIds.LineThroughComponent, finding.RuleId);
        Assert.Equal("w", finding.ElementPath);
        Assert.Equal("b1.n, b2.p", finding.Discriminator);
        Assert.Equal(3, finding.LineNumber);
        Assert.Contains("inherited from 'D.Base'", finding.Message);
    }

    [Fact]
    public void AWaiverOnTheComponent_WaivesTheBasesLineThroughIt()
    {
        Assert.Empty(Check("""
            model Test
              extends D.Base;
              D.Two w annotation(Placement(transformation(extent={{-10,30},{10,50}})),
                __MLQT(suppress="MLQT.Diagram.LineThroughComponent"));
            end Test;
            """));
    }

    [Fact]
    public void AWaiverOnTheClass_WaivesItsLines()
    {
        Assert.Empty(Check("""
            model Test
              D.Two a annotation(Placement(transformation(extent={{-10,-10},{10,10}})));
              D.Two b annotation(Placement(transformation(extent={{-50,-10},{-30,10}})));
              D.Two c annotation(Placement(transformation(extent={{30,-10},{50,10}})));
            equation
              connect(b.n, c.p) annotation(Line(points={{-30,0},{30,0}}));
              annotation(__MLQT(suppress="MLQT.Diagram.LineThroughComponent"));
            end Test;
            """));
    }

    [Fact]
    public void TheFindingsName_DoesNotChangeWithHowTheConnectIsWritten()
    {
        var plain = Assert.Single(Check(Model(Parts, "  connect(b.n, c.p) annotation(Line(points={{-30,0},{30,0}}));")));
        var respaced = Assert.Single(Check(Model(Parts, "  connect( c.p ,b.n ) annotation(Line(points={{30,0},{-30,0}}));")));

        Assert.Equal(plain.ElementPath, respaced.ElementPath);
        Assert.Equal(plain.Discriminator, respaced.Discriminator);
        Assert.Equal(plain.Fingerprint, respaced.Fingerprint);
    }

    [Fact]
    public void EachRule_IsOffUntilItIsTurnedOn()
    {
        var graph = Load(Model(Parts, "  connect(b.n, c.p) annotation(Line(points={{-30,0},{30,7}}));"));
        var context = new GraphAnalysisContext(graph, new StyleCheckingSettings(), [.. graph.ModelNodes.Where(m => m.Id == "Test")]);

        Assert.Empty(GraphAnalysisRunner.Run(context, [new DiagramLineAnalyzer()]));
        Assert.Contains(GraphAnalysisRunner.BuiltIn, a => a is DiagramLineAnalyzer);
        Assert.All(new DiagramLineAnalyzer().RuleIds, id => Assert.False(RuleCatalog.IsEnabledByDefault(id)));
    }

    [Fact]
    public void OnlyTheRulesTurnedOn_AreReported()
    {
        // Through a, off c.p by seven, and diagonal: three faults, one rule on.
        var findings = Check(Model(Parts, "  connect(b.n, c.p) annotation(Line(points={{-30,0},{30,7}}));"), RuleIds.DiagonalLine);

        Assert.Equal(RuleIds.DiagonalLine, Assert.Single(findings).RuleId);
    }

    [Fact]
    public void ARunsCache_ChangesNoFault_ForClassesSharingItsComponentsAndBases()
    {
        // Two classes placing the same parts and extending the same base, judged with one cache across
        // both - so the second is answered from what the first read - and each without one.
        var graph = new DirectedGraph();
        var root = Path.Combine(Path.GetTempPath(), "DiagramLineCacheLib");
        GraphBuilder.LoadModelicaFile(graph, Path.Combine(root, "D", "package.mo"), Library);
        GraphBuilder.LoadModelicaFile(graph, Path.Combine(root, "A.mo"), """
            model A
              extends D.Base;
              D.Two w annotation(Placement(transformation(extent={{-10,30},{10,50}})));
              D.Two b annotation(Placement(transformation(extent={{-50,-10},{-30,10}})));
              D.Two c annotation(Placement(transformation(extent={{30,-10},{50,10}})));
            equation
              connect(b.n, c.p) annotation(Line(points={{-30,0},{30,7}}));
            end A;
            """);
        GraphBuilder.LoadModelicaFile(graph, Path.Combine(root, "B.mo"), """
            model B
              extends D.Base;
              D.Two a annotation(Placement(transformation(extent={{-10,-10},{10,10}})));
              D.Two b annotation(Placement(transformation(extent={{-50,-10},{-30,10}})));
              D.Two c annotation(Placement(transformation(extent={{30,-10},{50,10}})));
            equation
              connect(b.n, c.p) annotation(Line(points={{-30,0},{30,0}}));
              connect(b.p, c.n) annotation(Line(points={{-50,0},{-60,0},{-60,40},{60,40},{60,0},{50,0}}));
            end B;
            """);

        var types = new DiagramTypeCache();
        foreach (var id in new[] { "A", "B" })
        {
            var code = graph.GetNode<ModelicaGraph.DataTypes.ModelNode>(id)!.Definition.ModelicaCode!;
            var cached = DiagramLineFaults.Find(graph, id, code, types);
            var fresh = DiagramLineFaults.Find(graph, id, code);

            Assert.NotEmpty(fresh);
            Assert.Equal(fresh, cached);
        }
    }

    [Fact]
    public void TheReport_GivesEachFaultItsLineAndWhoDrawsIt()
    {
        var graph = Load(Model(Parts, "  connect(b.n, c.p) annotation(Line(points={{-30,0},{30,0}}));"));
        var code = graph.GetNode<ModelicaGraph.DataTypes.ModelNode>("Test")!.Definition.ModelicaCode!;

        var fault = Assert.Single(DiagramLineFaults.Find(graph, "Test", code));
        Assert.Equal(6, fault.Line);
        Assert.Null(fault.InheritedFrom);
    }
}
