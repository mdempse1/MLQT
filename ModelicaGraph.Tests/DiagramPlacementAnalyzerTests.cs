using ModelicaGraph.Analysis;
using ModelicaParser.DataTypes;
using ModelicaParser.StyleRules;
using Xunit;

namespace ModelicaGraph.Tests;

/// <summary>
/// <c>MLQT.Diagram.ComponentOutsideDiagram</c> and <c>MLQT.Diagram.ComponentOverlap</c> over real
/// source: what each reports, at which component, and what is left alone.
/// </summary>
public class DiagramPlacementAnalyzerTests
{
    private const string Library = """
        package P
          connector Pin "A pin"
            Real v;
            flow Real i;
          end Pin;
          model Two "A two-pin component"
            Pin p annotation(Placement(transformation(extent={{-110,-10},{-90,10}})));
            Pin n annotation(Placement(transformation(extent={{90,-10},{110,10}})));
          end Two;
          partial model Base "Places one component at the origin"
            Two b annotation(Placement(transformation(extent={{-10,-10},{10,10}})));
            Two b2 annotation(Placement(transformation(extent={{-10,-10},{10,10}})));
          end Base;
        end P;
        """;

    private static List<Finding> Check(string model, params string[] rules)
    {
        var graph = new DirectedGraph();
        var root = Path.Combine(Path.GetTempPath(), "DiagramPlacementLib");
        GraphBuilder.LoadModelicaFile(graph, Path.Combine(root, "P", "package.mo"), Library);
        GraphBuilder.LoadModelicaFile(graph, Path.Combine(root, "Test.mo"), model);
        var settings = new StyleCheckingSettings();
        foreach (var rule in rules.Length > 0 ? rules : [RuleIds.ComponentOutsideDiagram, RuleIds.ComponentOverlap])
            settings.RuleSeverities[rule] = RuleSeverity.Warning;
        return GraphAnalysisRunner.Run(
            new GraphAnalysisContext(graph, settings, [.. graph.ModelNodes.Where(m => m.Id == "Test")]));
    }

    [Fact]
    public void BothRules_AreOffByDefault()
    {
        var graph = new DirectedGraph();
        GraphBuilder.LoadModelicaFile(graph, Path.Combine(Path.GetTempPath(), "Off", "Test.mo"), """
            model Test
              Real a annotation(Placement(transformation(extent={{200,200},{220,220}})));
            end Test;
            """);
        var findings = GraphAnalysisRunner.Run(new GraphAnalysisContext(graph, new StyleCheckingSettings(), [.. graph.ModelNodes]));
        Assert.DoesNotContain(findings, f => f.RuleId.StartsWith("MLQT.Diagram.Component", StringComparison.Ordinal));
    }

    [Fact]
    public void AComponentBeyondTheCoordinateSystem_IsReported_AtItsDeclaration()
    {
        var findings = Check("""
            model Test
              P.Two inside annotation(Placement(transformation(extent={{-100,-10},{-80,10}})));
              P.Two outside annotation(Placement(transformation(extent={{100,-10},{120,10}})));
            end Test;
            """, RuleIds.ComponentOutsideDiagram);

        var finding = Assert.Single(findings);
        Assert.Equal("outside", finding.ElementPath);
        Assert.Equal(3, finding.LineNumber);
        Assert.Contains("{{100,-10},{120,10}}", finding.Message);
        Assert.Contains("{{-100,-100},{100,100}}", finding.Message);
    }

    [Fact]
    public void TheClassesOwnCoordinateSystem_IsTheOneJudged()
    {
        var findings = Check("""
            model Test
              P.Two a annotation(Placement(transformation(extent={{130,-10},{150,10}})));
              annotation(Diagram(coordinateSystem(extent={{-200,-200},{200,200}})));
            end Test;
            """, RuleIds.ComponentOutsideDiagram);

        Assert.Empty(findings);
    }

    [Fact]
    public void AConnectorOfTheClass_IsNotJudged_AndARotationIsTurned()
    {
        var findings = Check("""
            model Test
              P.Pin u annotation(Placement(transformation(extent={{-140,-20},{-100,20}})));
              P.Two turned annotation(Placement(transformation(extent={{-10,-10},{10,10}}, rotation=90, origin={0,95})));
            end Test;
            """, RuleIds.ComponentOutsideDiagram);

        // Turned about {0,95}, the extent is 85..105 tall: over the top by five units.
        Assert.Equal("turned", Assert.Single(findings).ElementPath);
    }

    [Fact]
    public void AComponentWhoseClassIsNotLoaded_OrAPredefinedInput_IsNotJudged()
    {
        // Either may be a port of the class - a RealInput of a library left unloaded, or `input Real u`
        // - so neither is "outside": leaving a library out must add no finding.
        var findings = Check("""
            model Test
              Missing.Interfaces.RealInput u annotation(Placement(transformation(extent={{-140,-20},{-100,20}})));
              input Real v annotation(Placement(transformation(extent={{-140,30},{-100,70}})));
              P.Two outside annotation(Placement(transformation(extent={{100,-10},{120,10}})));
            end Test;
            """, RuleIds.ComponentOutsideDiagram);

        Assert.Equal("outside", Assert.Single(findings).ElementPath);
    }

    [Fact]
    public void TwoOwnComponentsOverEachOther_AreReportedOnce_AtTheSecond()
    {
        var findings = Check("""
            model Test
              P.Two first annotation(Placement(transformation(extent={{-50,-10},{-30,10}})));
              P.Two second annotation(Placement(transformation(extent={{-40,-5},{-20,15}})));
              P.Two apart annotation(Placement(transformation(extent={{30,-10},{50,10}})));
              P.Two touching annotation(Placement(transformation(extent={{50.5,-10},{70,10}})));
            end Test;
            """, RuleIds.ComponentOverlap);

        var finding = Assert.Single(findings);
        Assert.Equal("second", finding.ElementPath);
        Assert.Equal("first", finding.Discriminator);
        Assert.Equal(3, finding.LineNumber);
    }

    [Fact]
    public void AComponentOverAnInheritedOne_IsReported_ButTwoTheBasePlaces_AreNot()
    {
        var findings = Check("""
            model Test
              extends P.Base;
              P.Two mine annotation(Placement(transformation(extent={{0,0},{20,20}})));
            end Test;
            """, RuleIds.ComponentOverlap);

        Assert.Equal(["b", "b2"], findings.Select(f => f.Discriminator!).Order().ToArray());
        Assert.All(findings, f => Assert.Equal("mine", f.ElementPath));
        Assert.All(findings, f => Assert.Contains("which a base class places", f.Message));
    }

    [Fact]
    public void AComponentDroppedWhollyOnALargerOne_IsAnOverlap()
    {
        // One component inside another is not a frame round a group: it is one dropped on the other.
        var findings = Check("""
            model Test
              P.Two big annotation(Placement(transformation(extent={{-60,-60},{60,60}})));
              P.Two small annotation(Placement(transformation(extent={{-10,-10},{10,10}})));
            end Test;
            """, RuleIds.ComponentOverlap);

        var finding = Assert.Single(findings);
        Assert.Equal("small", finding.ElementPath);
        Assert.Equal("big", finding.Discriminator);
    }

    [Fact]
    public void ABoxPlacedRoundAComponentAlreadyThere_IsAFrame()
    {
        // Declared after the one it holds, as MSL's InverseBlockConstraints is round the block it inverts.
        var findings = Check("""
            model Test
              P.Two small annotation(Placement(transformation(extent={{-10,-10},{10,10}})));
              P.Two big annotation(Placement(transformation(extent={{-60,-60},{60,60}})));
            end Test;
            """, RuleIds.ComponentOverlap);

        Assert.Empty(findings);
    }

    [Fact]
    public void AFrameRoundAGroup_AndTwoConditionalAlternatives_AreNotOverlaps()
    {
        var findings = Check("""
            model Test
              parameter Boolean useA = true;
              P.Two frame annotation(Placement(transformation(extent={{-60,-60},{60,60}})));
              P.Two inner annotation(Placement(transformation(extent={{-40,-10},{-20,10}})));
              P.Two inner2 annotation(Placement(transformation(extent={{20,-10},{40,10}})));
              P.Two a if useA annotation(Placement(transformation(extent={{70,70},{90,90}})));
              P.Two b if not useA annotation(Placement(transformation(extent={{70,70},{90,90}})));
            end Test;
            """, RuleIds.ComponentOverlap);

        Assert.Empty(findings);
    }

    [Fact]
    public void TwoComponentsStackedOnOnePlace_AreAnOverlap()
    {
        var findings = Check("""
            model Test
              P.Two a annotation(Placement(transformation(extent={{-10,-10},{10,10}})));
              P.Two b annotation(Placement(transformation(extent={{-10,-10},{10,10}})));
            end Test;
            """, RuleIds.ComponentOverlap);

        Assert.Equal("b", Assert.Single(findings).ElementPath);
    }
}
