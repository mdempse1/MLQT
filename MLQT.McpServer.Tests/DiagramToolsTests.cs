using MLQT.McpServer.Dtos;
using MLQT.McpServer.Tools;

namespace MLQT.McpServer.Tests;

public class DiagramToolsTests
{
    private const string Package = """
        within;
        package D "d"
          model M
            Real plain;
            Real placed annotation (Placement(transformation(extent={{-10,-10},{10,10}})));
            Real described "has desc" annotation (Dialog(group="x"));
            Real port annotation (Placement(visible=true,
              transformation(extent={{-8,-8},{8,8}}, rotation=90, origin={-100,0}),
              iconTransformation(extent={{-120,-20},{-80,20}})));
            Real iconOnly annotation (Placement(iconTransformation(extent={{80,-20},{120,20}})));
          equation
            connect(plain, placed);
          end M;
        end D;
        """;

    private static (DiagramTools tools, TestHost host) Load(TestHost h)
    {
        var dir = h.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = Package });
        h.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();
        return (new DiagramTools(h.Libraries, h.Resources, h.Session), h);
    }

    private static string Source(TestHost h) => h.Libraries.GetModelById("D.M")!.Definition.ModelicaCode!;

    [Fact]
    public void GetLayout_ReadsExtentAndConnections()
    {
        using var host = new TestHost();
        var (tools, _) = Load(host);

        var layout = ToolAssert.Ok<DiagramLayoutResult>(tools.GetDiagramLayout("D.M"));
        var placed = layout.Components.Single(c => c.Name == "placed");
        Assert.Equal(new[] { -10, -10, 10, 10 }, placed.Extent);
        Assert.Null(layout.Components.Single(c => c.Name == "plain").Extent);
        Assert.Contains(layout.Connections, c => c.PortA == "plain" && c.PortB == "placed");
    }

    [Fact]
    public void GetLayout_ReportsAConnectInALoop_AndTheLoop()
    {
        // An array of components is wired in a for loop. The layout read only an equation section's
        // direct children and reported this model as having no connections, while mlqt_get_class's connections view,
        // reading the same class, found it.
        using var host = new TestHost();
        var path = host.WriteMoFile("N.mo",
            "within;\nmodel N\n  Real a[3], b[3];\nequation\n  connect(a[1], b[1]);\n"
            + "  for i in 2:3 loop\n    connect(a[i], b[i]);\n  end for;\nend N;");
        host.Libraries.AddLibraryFromFileAsync(path).GetAwaiter().GetResult();
        var tools = new DiagramTools(host.Libraries, host.Resources, host.Session);

        var layout = ToolAssert.Ok<DiagramLayoutResult>(tools.GetDiagramLayout("N"));

        Assert.Equal(2, layout.Connections.Count);
        Assert.Null(layout.Connections[0].Within);
        Assert.Equal("a[i]", layout.Connections[1].PortA);
        Assert.Equal(new[] { "for i in 2:3" }, layout.Connections[1].Within);

        // ...and the components the loop wires are arrays: without their dimensions, `a[i]` named an
        // element of a component the layout gave as a scalar.
        Assert.Equal("[3]", layout.Components.Single(c => c.Name == "a").ArraySubscripts);
    }

    [Fact]
    public void GetLayout_AScalarComponentHasNoDimensions()
    {
        using var host = new TestHost();
        var (tools, _) = Load(host);

        var layout = ToolAssert.Ok<DiagramLayoutResult>(tools.GetDiagramLayout("D.M"));
        Assert.All(layout.Components, c => Assert.Null(c.ArraySubscripts));
    }

    [Fact]
    public async Task SetPlacement_AddsToComponentWithoutAnnotation()
    {
        using var host = new TestHost();
        var (tools, _) = Load(host);

        ToolAssert.Ok<StructureEditResult>(await tools.SetComponentPlacement("D.M", "plain", -20, -20, 20, 20));
        var src = Source(host);
        Assert.Contains("annotation (Placement(transformation(extent={{-20,-20},{20,20}})))", src);
        Assert.Contains("Real plain", src);
    }

    [Fact]
    public async Task SetPlacement_ReplacesExistingPlacement_WithRotation()
    {
        using var host = new TestHost();
        var (tools, _) = Load(host);

        ToolAssert.Ok<StructureEditResult>(await tools.SetComponentPlacement("D.M", "placed", 0, 0, 40, 40, rotation: 90));
        var src = Source(host);
        // Turned, it is written with its origin, or every other tool turns it about {0,0} (B528).
        Assert.Contains("Placement(transformation(extent={{-20,-20},{20,20}}, rotation=90, origin={20,20})", src);
        Assert.DoesNotContain("{-10,-10}", src); // old extent gone
    }

    [Theory]
    [InlineData(0, 0, 5, 10, 90, "transformation(extent={{-2.5,-5},{2.5,5}}, rotation=90, origin={2.5,5})")]
    [InlineData(10, -10, -10, 10, 180, "transformation(extent={{10,-10},{-10,10}}, rotation=180, origin={0,0})")]
    [InlineData(-60, -10, -40, 10, 0, "transformation(extent={{-60,-10},{-40,10}})")]
    public void ATransformation_TurnsTheBoxAboutItsCentre(
        int x1, int y1, int x2, int y2, int rotation, string expected)
    {
        // The box is the component before it is turned, turned about its centre - which is how Dymola
        // and OMEdit write one, and why a quarter turn swaps its width and height. A box with odd sides
        // keeps its halves rather than being rounded somewhere else; a reversed pair, Modelica's
        // mirror, stays reversed; an unturned box is written as it is.
        Assert.Equal(expected, DiagramTools.Transformation(x1, y1, x2, y2, rotation));
    }

    /// <summary>
    /// Moving a component on the diagram replaces where it sits on the diagram and nothing else
    /// (B321). The whole Placement used to be overwritten, so moving a class's own connector deleted
    /// its iconTransformation - which moved it on the class's icon, in every diagram that uses the
    /// class - along with its visible flag.
    /// </summary>
    [Fact]
    public async Task SetPlacement_ReplacesOnlyTheTransformation()
    {
        using var host = new TestHost();
        var (tools, _) = Load(host);

        ToolAssert.Ok<StructureEditResult>(await tools.SetComponentPlacement("D.M", "port", -60, -10, -40, 10));
        var src = Source(host);

        Assert.Contains("Placement(visible=true,", src);
        Assert.Contains("transformation(extent={{-60,-10},{-40,10}})", src);
        Assert.Contains("iconTransformation(extent={{-120,-20},{-80,20}})", src);
        // The old transformation's origin and rotation went with it: the new extent is absolute.
        Assert.DoesNotContain("origin={-100,0}", src);
        Assert.DoesNotContain("rotation=90", src);
    }

    [Fact]
    public async Task SetPlacement_AddsATransformationBesideAnIconTransformation()
    {
        using var host = new TestHost();
        var (tools, _) = Load(host);

        ToolAssert.Ok<StructureEditResult>(await tools.SetComponentPlacement("D.M", "iconOnly", 0, 0, 20, 20));

        Assert.Contains(
            "Placement(transformation(extent={{0,0},{20,20}}), iconTransformation(extent={{80,-20},{120,20}}))",
            Source(host));
    }

    [Fact]
    public async Task SetPlacement_AddsPlacementToExistingAnnotation()
    {
        using var host = new TestHost();
        var (tools, _) = Load(host);

        // 'described' already has a Dialog annotation but no Placement.
        ToolAssert.Ok<StructureEditResult>(await tools.SetComponentPlacement("D.M", "described", -5, -5, 5, 5));
        var src = Source(host);
        Assert.Contains("Placement(transformation(extent={{-5,-5},{5,5}}))", src);
        Assert.Contains("Dialog(group=\"x\")", src); // existing annotation content kept
    }

    [Fact]
    public async Task SetPlacement_MissingComponent_Errors()
    {
        using var host = new TestHost();
        var (tools, _) = Load(host);
        Assert.IsType<ToolError>(await tools.SetComponentPlacement("D.M", "nope", 0, 0, 1, 1));
    }
}
