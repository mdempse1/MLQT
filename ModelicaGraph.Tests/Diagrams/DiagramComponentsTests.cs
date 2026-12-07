using ModelicaGraph.DataTypes;
using ModelicaGraph.Diagrams;
using ModelicaParser.Icons;
using Xunit;
using static ModelicaGraph.Tests.Diagrams.DiagramTestLibrary;

namespace ModelicaGraph.Tests.Diagrams;

/// <summary>
/// <see cref="DiagramComponents"/>: each component as the diagram draws it - its type's icon, or a
/// connector's diagram layer, the connectors its icon shows, which of them this instance switched off -
/// and the Diagram layer and coordinate system a class has with its bases'.
/// </summary>
/// <remarks>
/// Moved here from the MCP server for B535 with its tests left behind there; the December 2026
/// mutation audit found 37% of what this suite reached checked.
/// </remarks>
public class DiagramComponentsTests
{
    private static List<DiagramComponent> Components(DirectedGraph graph, string classId, DiagramTypeCache? types = null)
    {
        var placements = DiagramPlacements.Of(graph, classId, CodeOf(graph, classId), DiagramLayer.Diagram, types);
        return DiagramComponents.Of(graph, graph.GetNode<ModelNode>(classId)!, placements, types);
    }

    private static DiagramComponent Component(DirectedGraph graph, string classId, string name)
        => Assert.Single(Components(graph, classId), c => c.Name == name);

    private const string Uses = """
        model U
          P.Pin pin annotation(Placement(transformation(extent={{-100,0},{-80,20}})));
          P.Plain plain annotation(Placement(transformation(extent={{-100,-20},{-80,0}})));
          P.Two two annotation(Placement(transformation(extent={{-10,-10},{10,10}}, rotation=90, origin={40,0})));
          P.Two on(use_q=true) annotation(Placement(transformation(extent={{60,-10},{80,10}})));
          P.Two dunno(use_q=someFlag) annotation(Placement(transformation(extent={{60,20},{80,40}})));
          P.Alias alias annotation(Placement(transformation(extent={{60,-40},{80,-20}})));
          P.Badge badge annotation(Placement(transformation(extent={{60,-70},{80,-50}})));
          P.Lost lost annotation(Placement(transformation(extent={{30,60},{50,80}})));
          P.One one annotation(Placement(transformation(extent={{-60,60},{-40,80}})));
          P.Framed framed annotation(Placement(transformation(extent={{-100,-50},{-80,-30}})));
          Missing.Thing ghost annotation(Placement(transformation(extent={{0,60},{20,80}})));
          parameter Real k = 1;
          P.Pin unplaced;
        end U;
        """;

    // --- which components, and where ------------------------------------------------------------

    [Fact]
    public void OnlyComponentsWithAPlacement_AreDrawn()
    {
        var names = Components(Load(Uses), "U").Select(c => c.Name).Order();

        Assert.Equal(["alias", "badge", "dunno", "framed", "ghost", "lost", "on", "one", "pin", "plain", "two"], names);
    }

    [Fact]
    public void AComponent_IsDrawnAtItsPlacement()
    {
        var two = Component(Load(Uses), "U", "two");

        Assert.Equal([30d, -10, 50, 10], two.Extent);
        Assert.Equal(90, two.Rotation);
        Assert.Equal([40d, 0], two.RotationCentre!);
        Assert.Equal("P.Two", two.TypeName);
    }

    [Fact]
    public void InheritedAndProtectedComponents_AreOnTheClassesOwnDiagram()
    {
        // Most MSL blocks declare no connector of their own; BusUsage keeps its bus protected (B315).
        var graph = Load("model V\n  extends P.Base;\nend V;\n");

        Assert.Equal(["e", "f", "g"], Components(graph, "V").Select(c => c.Name).Order());
    }

    [Fact]
    public void Members_IncludesProtectedAndInheritedComponents_AndNothingElse()
    {
        var graph = Load("model V\n  extends P.Base;\n  model Nested end Nested;\nend V;\n");

        var names = DiagramComponents.Members(graph, graph.GetNode<ModelNode>("V")!).Select(m => m.Element.Name).Order();

        Assert.Equal(["e", "f", "g", "k"], names);
    }

    // --- what each wears ------------------------------------------------------------------------

    [Fact]
    public void AConnector_WearsItsDiagramLayer_NotItsIcon()
    {
        var pin = Component(Load(Uses), "U", "pin");

        Assert.IsType<EllipsePrimitive>(Assert.Single(pin.Icon!.Graphics));
    }

    [Fact]
    public void AConnectorWithNoDiagramLayer_WearsItsIcon()
    {
        var plain = Component(Load(Uses), "U", "plain");

        Assert.IsType<PolygonPrimitive>(Assert.Single(plain.Icon!.Graphics));
    }

    [Fact]
    public void AConnectorWhoseDiagramLayerDrawsNothing_WearsItsIcon()
    {
        // A Diagram annotation that only states a coordinate system is no drawing to stand in for one.
        var framed = Component(Load(Uses), "U", "framed");

        Assert.IsType<PolygonPrimitive>(Assert.Single(framed.Icon!.Graphics));
    }

    [Fact]
    public void AModel_WearsItsIcon()
    {
        var two = Component(Load(Uses), "U", "two");

        Assert.IsType<RectanglePrimitive>(Assert.Single(two.Icon!.Graphics));
    }

    [Fact]
    public void AShortClassWithNoIconOfItsOwn_WearsItsBases()
    {
        // `model Alias = Two` is Two, as an extends clause would make it; the icon extractor follows
        // only extends clauses, and such a class was drawn blank.
        var alias = Component(Load(Uses), "U", "alias");

        Assert.IsType<RectanglePrimitive>(Assert.Single(alias.Icon!.Graphics));
        Assert.Equal("P.Alias", alias.TypeName);
    }

    [Fact]
    public void AShortClassWithAnIconOfItsOwn_WearsIt_NotItsBases()
    {
        var badge = Component(Load(Uses), "U", "badge");

        Assert.Contains(badge.Icon!.Graphics, g => g is PolygonPrimitive);
        Assert.DoesNotContain(badge.Icon!.Graphics, g => g is RectanglePrimitive);
    }

    [Fact]
    public void AShortClassOfAClassNotLoaded_IsDrawnWithNothingToWear()
    {
        var lost = Component(Load(Uses), "U", "lost");

        Assert.False(lost.Icon is { HasGraphics: true });
        Assert.Equal("P.Lost", lost.TypeName);
    }

    [Fact]
    public void AComponentWhoseTypeIsNotLoaded_IsDrawnWithNoIcon_UnderItsWrittenName()
    {
        // The renderer draws an outline for it: "cannot resolve" must not look like "not there".
        var ghost = Component(Load(Uses), "U", "ghost");

        Assert.Null(ghost.Icon);
        Assert.Null(ghost.Children);
        Assert.Equal("Missing.Thing", ghost.TypeName);
        Assert.Equal([0d, 60, 20, 80], ghost.Extent);
    }

    [Fact]
    public void ARedeclaredComponent_IsDrawnAsTheClassItWasRedeclaredTo()
    {
        var graph = Load("model V\n  extends P.Base(redeclare P.Concrete e);\nend V;\n");

        var e = Component(graph, "V", "e");

        Assert.Equal("P.Concrete", e.TypeName);
        Assert.Contains(e.Icon!.Graphics, g => g is EllipsePrimitive);
        // Concrete declares no connector: the ones on its icon are the ones it inherits from Two.
        Assert.Equal(["n", "p"], e.Children!.Select(c => c.Name).Order());
    }

    // --- the connectors on a component's icon ---------------------------------------------------

    [Fact]
    public void AComponentsIcon_ShowsItsTypesPublicConnectors_AtTheirIconPlacements()
    {
        // p at its transformation, n at its iconTransformation; not the model Two holds, which its
        // icon does not draw, its protected pin, which its users do not see, or the pin it never placed.
        var two = Component(Load(Uses), "U", "two");

        var children = two.Children!.ToDictionary(c => c.Name);
        Assert.Equal(["n", "p"], children.Keys.Order());
        Assert.Equal([-110d, -10, -90, 10], children["p"].Extent);
        Assert.Equal([90d, 40, 110, 60], children["n"].Extent);
        Assert.Equal("Pin", children["p"].TypeName);
    }

    [Fact]
    public void AConnectorOnAnIcon_WearsItsIconLayer()
    {
        // An icon, not a diagram: the connector's icon layer, where on someone's diagram it wears its
        // diagram layer.
        var p = Component(Load(Uses), "U", "two").Children!.Single(c => c.Name == "p");

        Assert.IsType<RectanglePrimitive>(Assert.Single(p.Icon!.Graphics));
    }

    [Fact]
    public void AConditionalConnectorSwitchedOff_IsNotDrawn_ButIsKeptWhereItWouldBe()
    {
        // B277: off by default, so not on the icon; kept for a connection that ends on it.
        var two = Component(Load(Uses), "U", "two");

        Assert.DoesNotContain(two.Children!, c => c.Name == "q");
        var q = Assert.Single(two.SwitchedOff!);
        Assert.Equal("q", q.Name);
        Assert.Null(q.Icon);
        Assert.Equal([-10d, 90, 10, 110], q.Extent);
    }

    [Fact]
    public void AnIconWhoseEveryConnectorIsSwitchedOff_ShowsNone()
    {
        // None is null, not an empty list, as for a type that has no connectors at all.
        var one = Component(Load(Uses), "U", "one");

        Assert.Null(one.Children);
        Assert.Equal("q", Assert.Single(one.SwitchedOff!).Name);
    }

    [Fact]
    public void AConditionalConnectorTheInstanceSwitchesOn_IsDrawn()
    {
        var on = Component(Load(Uses), "U", "on");

        Assert.Contains(on.Children!, c => c.Name == "q" && c.Icon is not null);
        Assert.Null(on.SwitchedOff);
    }

    [Fact]
    public void AConditionalConnectorThatCannotBeDecided_IsDrawn()
    {
        // Showing a port that is off is a smaller lie than hiding one that is on.
        var dunno = Component(Load(Uses), "U", "dunno");

        Assert.Contains(dunno.Children!, c => c.Name == "q");
        Assert.Null(dunno.SwitchedOff);
    }

    [Fact]
    public void AnInstancesParameterValues_AreItsModificationThenItsTypesDefault()
    {
        var graph = Load(Uses);

        Assert.Equal("true", Component(graph, "U", "on").ValueOf!("use_q"));
        Assert.Equal("false", Component(graph, "U", "two").ValueOf!("use_q"));
    }

    [Fact]
    public void ADottedValue_NamesAConstant_OnlyWhenWhatPrecedesItsLastDotIsAClass()
    {
        // B317: a label may show P.Types.Mode.A by its last segment, but not another component's y.
        var two = Component(Load(Uses), "U", "two");

        Assert.True(two.NamesAConstant!("P.Types.Mode.A"));
        Assert.False(two.NamesAConstant!("pulse.y"));
        Assert.False(two.NamesAConstant!("plain"));
    }

    [Fact]
    public void ADottedValue_IsLookedUpInTheComponentsTypeToo()
    {
        // A type's default is written in the type: Inner is a class seen from P.Two, not from U.
        Assert.True(Component(Load(Uses), "U", "two").NamesAConstant!("Inner.x"));
    }

    [Fact]
    public void AnInheritedComponentsValues_AreLookedUpWithTheImportsOfTheClassThatDeclaredIt()
    {
        // M is P.Types only under WithAlias's import; V, which inherits t, imports nothing.
        var graph = Load("model V\n  extends P.WithAlias;\nend V;\n");

        Assert.True(Component(graph, "V", "t").NamesAConstant!("M.Mode.A"));
    }

    [Fact]
    public void ARunsCache_DrawsTheSame()
    {
        var graph = Load(Uses);
        var types = new DiagramTypeCache();

        var uncached = Components(graph, "U").ToDictionary(c => c.Name);
        foreach (var round in new[] { Components(graph, "U", types), Components(graph, "U", types) })
        {
            foreach (var c in round)
            {
                var expected = uncached[c.Name];
                Assert.Equal(expected.Extent, c.Extent);
                Assert.Equal(expected.TypeName, c.TypeName);
                Assert.Equal(expected.Icon?.Graphics.Count, c.Icon?.Graphics.Count);
                Assert.Equal(expected.Children?.Select(x => x.Name), c.Children?.Select(x => x.Name));
                Assert.Equal(expected.SwitchedOff?.Select(x => x.Name), c.SwitchedOff?.Select(x => x.Name));
            }
        }
    }

    // --- one component --------------------------------------------------------------------------

    [Fact]
    public void ComponentOn_BuildsOneComponent_AsTheDiagramDoes()
    {
        var graph = Load(Uses);
        var placements = DiagramPlacements.Of(graph, "U", CodeOf(graph, "U"));

        var two = DiagramComponents.ComponentOn(graph, "U", placements, "two")!;

        Assert.Equal("P.Two", two.TypeName);
        Assert.Equal(["n", "p"], two.Children!.Select(c => c.Name).Order());
    }

    [Fact]
    public void ComponentOn_TakesTheMembersTheCallerAlreadyHas()
    {
        var graph = Load(Uses);
        var placements = DiagramPlacements.Of(graph, "U", CodeOf(graph, "U"));
        var members = DiagramComponents.Members(graph, graph.GetNode<ModelNode>("U")!).ToList();

        Assert.Equal("P.Pin", DiagramComponents.ComponentOn(graph, "U", placements, "pin", members)!.TypeName);
    }

    [Fact]
    public void ComponentOn_IsNull_ForAComponentWithNoPlacement()
    {
        var graph = Load(Uses);
        var placements = DiagramPlacements.Of(graph, "U", CodeOf(graph, "U"));

        Assert.Null(DiagramComponents.ComponentOn(graph, "U", placements, "unplaced"));
    }

    [Fact]
    public void ComponentOn_FramesAComponentTheGraphDoesNotKnowYet_ByItsPlacementAlone()
    {
        // Declared in text mid-edit: placed, but neither the class's members nor the graph hold it.
        var graph = Load(Uses);
        var placements = DiagramPlacements.Of(
            graph, "U", "model U\n  P.Pin fresh annotation(Placement(transformation(extent={{1,2},{3,4}}, rotation=180)));\nend U;\n");

        var fresh = DiagramComponents.ComponentOn(graph, "U", placements, "fresh")!;
        var elsewhere = DiagramComponents.ComponentOn(graph, "NotLoaded", placements, "fresh")!;

        foreach (var c in new[] { fresh, elsewhere })
        {
            Assert.Equal([1d, 2, 3, 4], c.Extent);
            Assert.Equal(180, c.Rotation);
            Assert.Null(c.Icon);
            Assert.Null(c.TypeName);
            Assert.Null(c.Children);
        }
    }

    // --- the Diagram layer and its coordinate system --------------------------------------------

    private static ModelNode Node(DirectedGraph graph, string id) => graph.GetNode<ModelNode>(id)!;

    [Fact]
    public void InheritedDiagram_IsNull_WhenNeitherTheClassNorABaseHasOne()
    {
        var graph = Load();

        Assert.Null(DiagramComponents.InheritedDiagram(graph, Node(graph, "P.Concrete")));
    }

    [Fact]
    public void InheritedDiagram_DrawsTheBasesGraphicsBeneathTheClassesOwn()
    {
        var graph = Load("model V\n  extends P.Base;\n  annotation(Diagram(graphics={Rectangle(extent={{0,0},{10,10}})}));\nend V;\n");

        var graphics = DiagramComponents.InheritedDiagram(graph, Node(graph, "V"))!.Graphics;

        Assert.Collection(graphics,
            g => Assert.IsType<LinePrimitive>(g),
            g => Assert.IsType<RectanglePrimitive>(g));
    }

    [Fact]
    public void InheritedDiagram_IsTheBasesAlone_WhenTheClassDrawsNothing()
    {
        var graph = Load("model V\n  extends P.Base;\nend V;\n");

        Assert.IsType<LinePrimitive>(Assert.Single(DiagramComponents.InheritedDiagram(graph, Node(graph, "V"))!.Graphics));
    }

    [Fact]
    public void InheritedDiagram_LeavesOutABaseWhosePrimitivesAreHidden()
    {
        // MLS 3.6 §18.6.3: primitivesVisible=false hides the base's graphics. There was a Diagram, so
        // the answer is an empty one, not none.
        var graph = Load("model V\n  extends P.Base annotation(DiagramMap(primitivesVisible=false));\nend V;\n");

        Assert.Empty(DiagramComponents.InheritedDiagram(graph, Node(graph, "V"))!.Graphics);
    }

    [Fact]
    public void InheritedDiagram_MapsABasesGraphicsIntoItsRegion()
    {
        var graph = Load("model V\n  extends P.Base annotation(DiagramMap(extent={{-100,-50},{0,50}}));\nend V;\n");

        var line = Assert.IsType<LinePrimitive>(Assert.Single(DiagramComponents.InheritedDiagram(graph, Node(graph, "V"))!.Graphics));

        // A primitive's points are relative to its origin, which the mapping moves.
        double[] At(double[] point) => [line.Origin[0] + point[0], line.Origin[1] + point[1]];
        Assert.Equal([-100d, 0], At(line.Points[0]));
        Assert.Equal([0d, 0], At(line.Points[^1]));
    }

    [Fact]
    public void InheritedDiagram_DrawsABaseReachedTwiceOnce()
    {
        var graph = Load(
            "model Mid\n  extends P.Base;\nend Mid;\n",
            "model V\n  extends Mid;\n  extends P.Base;\nend V;\n");

        Assert.Single(DiagramComponents.InheritedDiagram(graph, Node(graph, "V"))!.Graphics);
    }

    [Fact]
    public void SystemOf_IsTheClassesOwn_WhereItStatesOne()
    {
        var graph = Load();

        Assert.Equal([-200d, -100, 200, 100], DiagramComponents.SystemOf(graph, Node(graph, "P.Wide"), DiagramLayer.Diagram).CoordinateExtent);
        Assert.Equal([-100d, -100, 100, 100], DiagramComponents.SystemOf(graph, Node(graph, "P.Wide"), DiagramLayer.Icon).CoordinateExtent);
    }

    [Fact]
    public void SystemOf_IsInheritedFromTheFirstBase()
    {
        var graph = Load(
            "model V\n  extends P.Wide;\nend V;\n",
            "model W\n  extends P.Two;\n  extends P.Wide;\nend W;\n");

        Assert.Equal([-200d, -100, 200, 100], DiagramComponents.SystemOf(graph, Node(graph, "V"), DiagramLayer.Diagram).CoordinateExtent);
        Assert.Equal([-100d, -100, 100, 100], DiagramComponents.SystemOf(graph, Node(graph, "W"), DiagramLayer.Diagram).CoordinateExtent);
    }

    [Fact]
    public void SystemOf_PassesOverABaseDrawnIntoARegion()
    {
        // A base mapped into a region keeps its own system; the class's is the default.
        var graph = Load("model V\n  extends P.Wide annotation(DiagramMap(extent={{-100,-100},{100,100}}));\nend V;\n");

        Assert.Equal([-100d, -100, 100, 100], DiagramComponents.SystemOf(graph, Node(graph, "V"), DiagramLayer.Diagram).CoordinateExtent);
    }

    [Fact]
    public void LayerOf_IsTheClassesOwnAnnotationForTheLayer_OrNull()
    {
        var graph = Load();
        var pin = Node(graph, "P.Pin");

        Assert.IsType<EllipsePrimitive>(Assert.Single(DiagramComponents.LayerOf(pin, DiagramLayer.Diagram)!.Icon!.Graphics));
        Assert.IsType<RectanglePrimitive>(Assert.Single(DiagramComponents.LayerOf(pin, DiagramLayer.Icon)!.Icon!.Graphics));
        Assert.Null(DiagramComponents.LayerOf(Node(graph, "P.Inner"), DiagramLayer.Diagram)?.Icon);
    }
}
