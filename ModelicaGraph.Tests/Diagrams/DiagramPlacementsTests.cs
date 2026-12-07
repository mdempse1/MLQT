using ModelicaGraph.DataTypes;
using ModelicaGraph.Diagrams;
using Xunit;
using static ModelicaGraph.Tests.Diagrams.DiagramTestLibrary;

namespace ModelicaGraph.Tests.Diagrams;

/// <summary>
/// <see cref="DiagramPlacements"/>: where a component sits on a class's diagram or icon, read from
/// its Placement, inherited from a base, and mapped where an extends clause draws the base.
/// </summary>
/// <remarks>
/// It moved here from the MCP server for B535, and its tests stayed behind: judged by this suite
/// alone, the December 2026 mutation audit found 20% of what it reached checked. These hold it to its
/// own documentation.
/// </remarks>
public class DiagramPlacementsTests
{
    private static ComponentPlacement Single(string declarations, DiagramLayer layer = DiagramLayer.Diagram)
        => Assert.Single(DiagramPlacements.Of($"model M\n{declarations}\nend M;\n", layer)).Value;

    // --- reading one Placement ------------------------------------------------------------------

    [Fact]
    public void AnExtentIsRelativeToItsOrigin_AndTurnsAboutIt()
    {
        // MSL's optional connector: a 40x40 box on the bottom edge, not at the centre (MLS §18.6.1.1).
        var placement = Single(
            "  P.Pin reset annotation(Placement(transformation(extent={{-20,-20},{20,20}}, rotation=90, origin={60,-120})));");

        Assert.Equal([40d, -140, 80, -100], placement.Extent);
        Assert.Equal(90, placement.Rotation);
        Assert.Equal([60d, -120], placement.RotationCentre);
    }

    [Fact]
    public void WithNoOrigin_TheExtentIsAbsolute_AndTurnsAboutTheCoordinateOrigin()
    {
        // B528: about {0,0}, never the extent's own centre.
        var placement = Single(
            "  P.Pin a annotation(Placement(transformation(extent={{-10,-40},{10,-20}}, rotation=90)));");

        Assert.Equal([-10d, -40, 10, -20], placement.Extent);
        Assert.Equal(90, placement.Rotation);
        Assert.Equal([0d, 0], placement.RotationCentre);
        Assert.Equal([20d, -10, 40, 10], placement.Box);
    }

    [Fact]
    public void NoRotation_IsNought()
    {
        Assert.Equal(0, Single("  P.Pin a annotation(Placement(transformation(extent={{0,0},{10,10}})));").Rotation);
    }

    [Fact]
    public void ANumberWithAnExponentOrATrailingPoint_IsRead()
    {
        // Tools write a coordinate's rounding error with an exponent; a digits-and-point pattern dropped
        // the whole placement.
        var placement = Single(
            "  P.Pin a annotation(Placement(transformation(extent={{-1.5e1,-1.77636e-15},{10.,2E1}})));");

        Assert.Equal([-15d, -1.77636e-15, 10, 20], placement.Extent);
    }

    [Fact]
    public void OnTheDiagram_TheIconTransformationIsNotRead_EvenWrittenFirst()
    {
        var placement = Single(
            "  P.Pin u annotation(Placement(iconTransformation(extent={{0,0},{80,80}}, rotation=180), transformation(extent={{-140,-20},{-100,20}})));");

        Assert.Equal([-140d, -20, -100, 20], placement.Extent);
        Assert.Equal(0, placement.Rotation);
    }

    [Fact]
    public void OnTheIcon_TheIconTransformationIsRead()
    {
        var placement = Single(
            "  P.Pin u annotation(Placement(transformation(extent={{-140,-20},{-100,20}}), iconTransformation(extent={{0,0},{80,80}}, rotation=180)));",
            DiagramLayer.Icon);

        Assert.Equal([0d, 0, 80, 80], placement.Extent);
        Assert.Equal(180, placement.Rotation);
    }

    [Fact]
    public void OnTheIcon_WithNoIconTransformation_TheTransformationServes()
    {
        // How most of MSL is written.
        var placement = Single(
            "  P.Pin u annotation(Placement(transformation(extent={{-140,-20},{-100,20}}, rotation=90)));",
            DiagramLayer.Icon);

        Assert.Equal([-140d, -20, -100, 20], placement.Extent);
        Assert.Equal(90, placement.Rotation);
    }

    [Fact]
    public void ARotationOutsideTheTransformation_IsNotItsRotation()
    {
        // The transformation's arguments are matched by depth: its nested extent braces do not end it,
        // and what follows its closing parenthesis is not part of it.
        var placement = Single(
            "  P.Pin u annotation(Placement(transformation(extent={{-10,-10},{10,10}}, origin={5,5}), iconTransformation(extent={{0,0},{1,1}}, rotation=270, origin={7,7})));");

        Assert.Equal([-5d, -5, 15, 15], placement.Extent);
        Assert.Equal(0, placement.Rotation);
        Assert.Equal([5d, 5], placement.RotationCentre);
    }

    [Fact]
    public void AKeywordNotOpeningAnArgumentList_IsPassedOver()
    {
        // `transformation =` is not `transformation(`: the search goes on to the one that is.
        var placement = Single(
            "  P.Pin u annotation(__Vendor(transformation=1, origin={50,50}), Placement(transformation (extent={{0,0},{10,10}})));");

        Assert.Equal([0d, 0, 10, 10], placement.Extent);
        Assert.Equal([0d, 0], placement.RotationCentre);
    }

    [Fact]
    public void AKeywordWithALetterOrUnderscoreBeforeIt_IsAnotherName()
    {
        // `mytransformation(` and `__Tool_transformation(` end in the keyword and are not it.
        var placement = Single(
            "  P.Pin u annotation(__Tool_transformation(extent={{50,50},{60,60}}), Placement(mytransformation(extent={{70,70},{80,80}}), transformation(extent={{0,0},{10,10}})));");

        Assert.Equal([0d, 0, 10, 10], placement.Extent);
    }

    [Fact]
    public void APlacementWithNoTransformation_IsReadWhole()
    {
        var placement = Single("  P.Pin u annotation(Placement(extent={{1,2},{3,4}}));");

        Assert.Equal([1d, 2, 3, 4], placement.Extent);
    }

    [Fact]
    public void AComponentWithNoExtent_OrNoAnnotation_IsNotPlaced()
    {
        var placements = DiagramPlacements.Of(
            "model M\n  P.Pin a annotation(Placement(visible=true));\n  P.Pin b;\n  P.Pin c annotation(Placement(transformation(extent={{0,0},{1,1}})));\nend M;\n");

        Assert.Equal(["c"], placements.Keys);
    }

    [Fact]
    public void AConstrainedReplaceableComponent_IsPlacedByTheAnnotationAfterItsConstraint()
    {
        // The annotation follows constrainedby, outside the declaration; looking in the declaration left
        // every such component off the diagram.
        var placement = Single(
            "  replaceable P.Pin a constrainedby P.Pin \"a pin\" annotation(Placement(transformation(extent={{0,0},{10,10}})));");

        Assert.Equal([0d, 0, 10, 10], placement.Extent);
    }

    [Fact]
    public void TheOneArgumentForm_IsTheDiagramLayer()
    {
        const string code = "model M\n  P.Pin u annotation(Placement(transformation(extent={{-140,-20},{-100,20}}), iconTransformation(extent={{0,0},{80,80}})));\nend M;\n";

        Assert.Equal([-140d, -20, -100, 20], DiagramPlacements.Of(code)["u"].Extent);
    }

    // --- what a class inherits ------------------------------------------------------------------

    private static Dictionary<string, ComponentPlacement> Of(
        DirectedGraph graph, string classId, DiagramLayer layer = DiagramLayer.Diagram, DiagramTypeCache? types = null)
        => DiagramPlacements.Of(graph, classId, CodeOf(graph, classId), layer, types);

    [Fact]
    public void AnInheritedComponent_IsPlacedWhereItsBaseWroteIt()
    {
        var graph = Load("model U\n  extends P.Base;\nend U;\n");

        var placements = Of(graph, "U");

        Assert.Equal([-100d, -10, -80, 10], placements["e"].Extent);
        Assert.Equal([80d, -10, 100, 10], placements["f"].Extent);
    }

    [Fact]
    public void AnInheritedComponentWithNoPlacement_IsNotPlaced()
    {
        // Base's parameter k is a component with no Placement: Modelica does not draw it either.
        var graph = Load("model U\n  extends P.Base;\nend U;\n");

        Assert.Equal(["e", "f", "g"], Of(graph, "U").Keys.Order());
    }

    [Fact]
    public void AProtectedComponent_IsOnTheClassesOwnDiagram_ButNotOnItsIcon()
    {
        // B315: protection hides a component from the class's users, and its icon is what they see.
        var graph = Load("model U\n  extends P.Base;\nend U;\n");

        Assert.Contains("g", Of(graph, "U").Keys);
        Assert.DoesNotContain("g", Of(graph, "U", DiagramLayer.Icon).Keys);
        Assert.Contains("e", Of(graph, "U", DiagramLayer.Icon).Keys);
    }

    [Fact]
    public void ADeclaration_ShadowsAnInheritedOneOfTheSameName()
    {
        var graph = Load("model U\n  extends P.Base;\n  P.Two f annotation(Placement(transformation(extent={{0,-50},{20,-30}})));\nend U;\n");

        Assert.Equal([0d, -50, 20, -30], Of(graph, "U")["f"].Extent);
    }

    [Fact]
    public void TheTextGiven_IsPositionedAgainst_NotTheStoredSource()
    {
        // A caller part-way through an edit positions against the text it is editing.
        var graph = Load("model U\n  extends P.Base;\nend U;\n");
        const string edited = "model U\n  extends P.Base;\n  P.Pin x annotation(Placement(transformation(extent={{1,1},{2,2}})));\nend U;\n";

        var placements = DiagramPlacements.Of(graph, "U", edited);

        Assert.Equal([1d, 1, 2, 2], placements["x"].Extent);
        Assert.Contains("e", placements.Keys);
    }

    [Fact]
    public void AClassTheGraphDoesNotHold_HasOnlyWhatItsTextDeclares()
    {
        var graph = Load();
        const string code = "model Ghost\n  extends P.Base;\n  P.Pin x annotation(Placement(transformation(extent={{1,1},{2,2}})));\nend Ghost;\n";

        Assert.Equal(["x"], DiagramPlacements.Of(graph, "Ghost", code).Keys);
    }

    [Fact]
    public void ABaseDrawnIntoARegion_HasItsComponentsMappedWithIt()
    {
        // B436: the base wrote these in its own coordinates, and its DiagramMap puts the whole base -
        // graphics and components - into the left half, at half the size.
        var graph = Load("model U\n  extends P.Base annotation(DiagramMap(extent={{-100,-50},{0,50}}));\nend U;\n");

        var placements = Of(graph, "U");

        Assert.Equal([-100d, -5, -90, 5], placements["e"].Extent);
        Assert.Equal([-10d, -5, 0, 5], placements["f"].Extent);
        Assert.Equal([-55d, 40, -45, 50], placements["g"].Extent);
    }

    [Fact]
    public void OnTheIcon_TheIconMapPlacesTheBase_AndTheDiagramMapDoesNot()
    {
        var graph = Load(
            "model U\n  extends P.Base annotation(DiagramMap(extent={{-100,-50},{0,50}}), IconMap(extent={{0,0},{100,100}}));\nend U;\n");

        Assert.Equal([0d, 45, 10, 55], Of(graph, "U", DiagramLayer.Icon)["e"].Extent);
    }

    [Fact]
    public void MapsCompose_DownTheExtendsChain()
    {
        var graph = Load(
            "model Mid\n  extends P.Base annotation(DiagramMap(extent={{-100,-50},{0,50}}));\nend Mid;\n",
            "model Top\n  extends Mid annotation(DiagramMap(extent={{0,0},{100,100}}));\nend Top;\n");

        // Base's e, into Mid at [-100,-5,-90,5], then Mid into Top's upper right quarter.
        Assert.Equal([0d, 47.5, 5, 52.5], Of(graph, "Top")["e"].Extent);
    }

    [Fact]
    public void BaseMaps_GivesTheIdentity_ForABaseWithNoMap()
    {
        var graph = Load("model U\n  extends P.Base;\nend U;\n");

        var maps = DiagramPlacements.BaseMaps(graph, graph.GetNode<ModelNode>("U")!, DiagramLayer.Diagram);

        Assert.True(maps["P.Base"].IsIdentity);
    }

    [Fact]
    public void BaseMaps_ReadsTheMapForTheLayerAsked()
    {
        var graph = Load("model U\n  extends P.Base annotation(IconMap(extent={{0,0},{100,100}}));\nend U;\n");
        var node = graph.GetNode<ModelNode>("U")!;

        Assert.True(DiagramPlacements.BaseMaps(graph, node, DiagramLayer.Diagram)["P.Base"].IsIdentity);
        Assert.False(DiagramPlacements.BaseMaps(graph, node, DiagramLayer.Icon)["P.Base"].IsIdentity);
    }

    [Fact]
    public void BaseMaps_ReachesTheBasesOfBases()
    {
        var graph = Load("model U\n  extends P.Concrete;\nend U;\n");

        var maps = DiagramPlacements.BaseMaps(graph, graph.GetNode<ModelNode>("U")!, DiagramLayer.Diagram);

        Assert.Equal(["P.Concrete", "P.Two"], maps.Keys.Order());
    }

    [Fact]
    public void BaseMaps_KeepsTheFirstWayABaseReachedTwiceWasReached()
    {
        // Mid draws Base into a region and comes first; V's own clause for Base, with no map, does
        // not undo that.
        var graph = Load(
            "model Mid\n  extends P.Base annotation(DiagramMap(extent={{-100,-50},{0,50}}));\nend Mid;\n",
            "model V\n  extends Mid;\n  extends P.Base;\nend V;\n");

        var maps = DiagramPlacements.BaseMaps(graph, graph.GetNode<ModelNode>("V")!, DiagramLayer.Diagram);

        Assert.True(maps["Mid"].IsIdentity);
        Assert.False(maps["P.Base"].IsIdentity);
    }

    [Fact]
    public void ARedeclaredComponentWithNoPlacement_StaysWhereTheDeclarationItReplacesPutIt()
    {
        var graph = Load("model U\n  extends P.Base;\n  redeclare P.Concrete e;\nend U;\n");

        Assert.Equal([-100d, -10, -80, 10], Of(graph, "U")["e"].Extent);
    }

    [Fact]
    public void ARedeclaredComponentWithNoPlacement_IsMappedAsItsBaseIs()
    {
        var graph = Load(
            "model U\n  extends P.Base annotation(DiagramMap(extent={{-100,-50},{0,50}}));\n  redeclare P.Concrete e;\nend U;\n");

        Assert.Equal([-100d, -5, -90, 5], Of(graph, "U")["e"].Extent);
    }

    [Fact]
    public void ARedeclaredComponentWithAPlacementOfItsOwn_KeepsIt()
    {
        var graph = Load(
            "model U\n  extends P.Base;\n  redeclare P.Concrete e annotation(Placement(transformation(extent={{0,0},{20,20}})));\nend U;\n");

        Assert.Equal([0d, 0, 20, 20], Of(graph, "U")["e"].Extent);
    }

    [Fact]
    public void ARunsCache_GivesTheSameAnswer_AndKeepsIt()
    {
        var graph = Load(
            "model U\n  extends P.Base annotation(DiagramMap(extent={{-100,-50},{0,50}}));\n  redeclare P.Concrete e;\nend U;\n");
        var types = new DiagramTypeCache();

        var uncached = Of(graph, "U");
        var first = Of(graph, "U", types: types);
        var second = Of(graph, "U", types: types);

        foreach (var (name, placement) in uncached)
        {
            Assert.Equal(placement.Extent, first[name].Extent);
            Assert.Equal(placement.Extent, second[name].Extent);
        }
        Assert.Equal(uncached.Keys.Order(), first.Keys.Order());
    }

    // --- the grid -------------------------------------------------------------------------------

    [Theory]
    [InlineData("annotation(Diagram(coordinateSystem(extent={{-100,-100},{100,100}}, grid={2,4})));", 2d)]
    [InlineData("annotation(Diagram(coordinateSystem(grid={5,1})));", 1d)]
    [InlineData("annotation(Diagram (coordinateSystem (grid = {0.5, 0.5})));", 0.5d)]
    public void TheGrid_IsTheSmallerOfTheDiagramsTwoSteps(string annotation, double expected)
    {
        Assert.Equal(expected, DiagramPlacements.Grid($"model M\n  {annotation}\nend M;\n"));
    }

    [Theory]
    [InlineData("annotation(Diagram(coordinateSystem(extent={{-100,-100},{100,100}})));")]
    [InlineData("annotation(Diagram(coordinateSystem(grid={0,0})));")]
    [InlineData("annotation(Icon(coordinateSystem(grid={2,2})));")]
    [InlineData("annotation(Diagram(coordinateSystem(extent={{-100,-100},{100,100}}), graphics={Text(extent={{0,0},{1,1}}, textString=\"grid={5,5}\")}));")]
    [InlineData("")]
    public void NoGrid_WhenTheDiagramsCoordinateSystemStatesNoneAboveNought(string annotation)
    {
        // The last-but-one: a grid written in the Diagram's graphics, after its coordinateSystem, is
        // not the coordinate system's.
        Assert.Null(DiagramPlacements.Grid($"model M\n  {annotation}\nend M;\n"));
    }
}
