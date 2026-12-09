using System.Text.RegularExpressions;
using MLQT.McpServer.Dtos;
using MLQT.McpServer.Tools;

namespace MLQT.McpServer.Tests;

public class StructureEditToolsTests
{
    private const string Package = """
        within;
        package P "p"
          model A "a"
            Real x;
          end A;
          model M "m"
            parameter Real k = 1 "gain";
            Real a, b, c;
          end M;
        end P;
        """;

    private static StructureEditTools Load(TestHost h)
    {
        var dir = h.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = Package });
        h.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();
        return new StructureEditTools(h.Libraries, h.Resources, h.Session);
    }

    private static string Source(TestHost h, string id) => h.Libraries.GetModelById(id)!.Definition.ModelicaCode!;

    [Fact]
    public async Task AddComponent_InsertsIntoPublicSection()
    {
        using var host = new TestHost();
        var res = ToolAssert.Ok<StructureEditResult>(
            await Load(host).AddComponent("P.A", "Real", "y", modifier: "= 3", description: "the y"));

        Assert.True(res.Changed);
        var src = Source(host, "P.A");
        Assert.Contains("Real y = 3 \"the y\";", src);
        Assert.Contains("Real x;", src); // existing kept
    }

    [Fact]
    public async Task AddComponent_AnArray_IsNamedWithItsDimensions()
    {
        using var host = new TestHost();
        var tools = Load(host);
        ToolAssert.Ok<StructureEditResult>(await tools.AddComponent("P.A", "Real", "wheelShape[4]", modifier: "= fill(1, 4)"));
        ToolAssert.Ok<StructureEditResult>(await tools.AddComponent("P.A", "Real", "T [2, 3]"));

        var src = Source(host, "P.A");
        Assert.Contains("Real wheelShape[4] = fill(1, 4);", src);
        Assert.Contains("Real T[2, 3];", src);

        // The name alone is what a second declaration clashes with.
        var clash = ToolAssert.Error(await tools.AddComponent("P.A", "Real", "wheelShape[2]")).Error;
        Assert.Contains("already has a component named 'wheelShape'", clash);
    }

    [Theory]
    [InlineData("w[]")]
    [InlineData("w[4")]
    [InlineData("4w[4]")]
    [InlineData("w[[4]]")]
    public async Task AddComponent_AMalformedArrayName_IsRefused_SayingHowToWriteOne(string name)
    {
        using var host = new TestHost();
        var error = ToolAssert.Error(await Load(host).AddComponent("P.A", "Real", name)).Error;
        Assert.Contains("wheelShape[4]", error);
    }

    [Fact]
    public async Task AddComponent_Protected_CreatesProtectedSection()
    {
        using var host = new TestHost();
        // P.A has only public 'Real x;' — a protected component must create a new protected section.
        ToolAssert.Ok<StructureEditResult>(
            await Load(host).AddComponent("P.A", "Real", "helper", visibility: "protected"));
        var src = Source(host, "P.A");
        Assert.Contains("protected", src);
        Assert.Contains("Real helper;", src);
        // The protected section (and its element) come after the public 'Real x;'.
        Assert.True(src.IndexOf("Real x;", StringComparison.Ordinal) < src.IndexOf("protected", StringComparison.Ordinal));
        Assert.True(src.IndexOf("protected", StringComparison.Ordinal) < src.IndexOf("Real helper;", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AddComponent_Protected_AppendsToExistingSection()
    {
        const string pkg = """
            within;
            package Q "q"
              model A "a"
                Real x;
              protected
                Real p1;
              end A;
            end Q;
            """;
        using var host = new TestHost();
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = pkg });
        await host.Libraries.AddLibraryFromDirectoryAsync(dir);
        var tools = new StructureEditTools(host.Libraries, host.Resources, host.Session);

        ToolAssert.Ok<StructureEditResult>(await tools.AddComponent("Q.A", "Real", "p2", visibility: "protected"));
        var src = host.Libraries.GetModelById("Q.A")!.Definition.ModelicaCode!;
        // Only one protected keyword — p2 joined the existing section after p1.
        Assert.Single(Regex.Matches(src, @"\bprotected\b"));
        Assert.True(src.IndexOf("Real p1;", StringComparison.Ordinal) < src.IndexOf("Real p2;", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AddComponent_Prefix_ParameterAndReplaceable()
    {
        using var host = new TestHost();
        var tools = Load(host);
        ToolAssert.Ok<StructureEditResult>(
            await tools.AddComponent("P.A", "Real", "gain", modifier: "= 2", prefix: "parameter", description: "the gain"));
        Assert.Contains("parameter Real gain = 2 \"the gain\";", Source(host, "P.A"));

        ToolAssert.Ok<StructureEditResult>(
            await tools.AddComponent("P.A", "P.M", "blk", prefix: "replaceable parameter"));
        Assert.Contains("replaceable parameter P.M blk;", Source(host, "P.A"));
    }

    [Fact]
    public async Task AddComponent_Replaceable_WithConstrainingClause()
    {
        using var host = new TestHost();
        ToolAssert.Ok<StructureEditResult>(await Load(host).AddComponent(
            "P.A", "P.M", "medium", prefix: "replaceable", constrainedBy: "P.M", description: "the medium"));
        Assert.Contains("replaceable P.M medium constrainedby P.M \"the medium\";", Source(host, "P.A"));
    }

    [Fact]
    public async Task AddComponent_ConditionalComponent()
    {
        using var host = new TestHost();
        ToolAssert.Ok<StructureEditResult>(
            await Load(host).AddComponent("P.A", "Real", "port", condition: "useHeatPort"));
        Assert.Contains("Real port if useHeatPort;", Source(host, "P.A"));
    }

    [Fact]
    public async Task AddComponent_InvalidPrefix_Rejected()
    {
        using var host = new TestHost();
        var err = ToolAssert.Error(await Load(host).AddComponent("P.A", "Real", "y", prefix: "Modelica.Blocks.Sine"));
        Assert.Contains("not a valid component prefix", err.Error);
    }

    [Fact]
    public async Task AddComponent_ConstrainedByWithoutReplaceable_Rejected()
    {
        using var host = new TestHost();
        var err = ToolAssert.Error(
            await Load(host).AddComponent("P.A", "P.M", "m", prefix: "parameter", constrainedBy: "P.M"));
        Assert.Contains("replaceable", err.Error);
    }

    [Fact]
    public async Task AddComponent_InvalidVisibility_Rejected()
    {
        using var host = new TestHost();
        var err = ToolAssert.Error(await Load(host).AddComponent("P.A", "Real", "y", visibility: "private"));
        Assert.Contains("public", err.Error);
    }

    // --- Restricted-class legality checks for the add_* tools ---

    private const string KindsPackage = """
        within;
        package K "kinds"
          package Sub "a subpackage"
            constant Real g = 9.81;
          end Sub;
          connector Flange "an acausal connector"
            Real s;
            flow Real f;
          end Flange;
          connector Causal "a causal connector"
            input Real a;
            output Real b;
          end Causal;
          record Data "a record"
            Real value;
          end Data;
          function f "a function"
            input Real u;
            output Real y;
          algorithm
            y := u;
          end f;
          model M "a model"
            Real x;
          end M;
          block B "a block"
            Real x;
          end B;
        end K;
        """;

    private static StructureEditTools LoadKinds(TestHost h)
    {
        var dir = h.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = KindsPackage });
        h.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();
        return new StructureEditTools(h.Libraries, h.Resources, h.Session);
    }

    [Fact]
    public async Task AddEquation_ToPackage_Rejected()
    {
        using var host = new TestHost();
        var err = ToolAssert.Error(await LoadKinds(host).AddEquation("K.Sub", "g = 9.81"));
        Assert.Contains("package cannot contain an equation", err.Error);
    }

    [Fact]
    public async Task AddEquation_ToConnector_Rejected()
    {
        using var host = new TestHost();
        var err = ToolAssert.Error(await LoadKinds(host).AddEquation("K.Flange", "s = 0"));
        Assert.Contains("cannot contain an equation", err.Error);
    }

    [Fact]
    public async Task AddEquation_ToModel_Allowed()
    {
        using var host = new TestHost();
        ToolAssert.Ok<StructureEditResult>(await LoadKinds(host).AddEquation("K.M", "x = 1"));
    }

    [Fact]
    public async Task AddConnection_ToPackage_Rejected()
    {
        using var host = new TestHost();
        var err = ToolAssert.Error(await LoadKinds(host).AddConnection("K.Sub", "a", "b"));
        Assert.Contains("cannot contain a connection", err.Error);
    }

    [Fact]
    public async Task AddComponent_ToPackage_RequiresConstant()
    {
        using var host = new TestHost();
        var tools = LoadKinds(host);
        // A plain component is refused...
        var err = ToolAssert.Error(await tools.AddComponent("K.Sub", "Real", "h", modifier: "= 1"));
        Assert.Contains("must be a constant", err.Error);
        // ...but a constant is allowed.
        ToolAssert.Ok<StructureEditResult>(
            await tools.AddComponent("K.Sub", "Real", "h", modifier: "= 1", prefix: "constant"));
        Assert.Contains("constant Real h = 1;", host.Libraries.GetModelById("K.Sub")!.Definition.ModelicaCode!);
    }

    [Fact]
    public async Task AddComponent_ToConnectorAndRecord_Allowed()
    {
        using var host = new TestHost();
        var tools = LoadKinds(host);
        ToolAssert.Ok<StructureEditResult>(await tools.AddComponent("K.Flange", "Real", "e", prefix: "flow"));
        ToolAssert.Ok<StructureEditResult>(await tools.AddComponent("K.Data", "Real", "extra"));
    }

    // --- Semantic restricted-class rules (causality / visibility of components) ---

    [Fact]
    public async Task AddComponent_ToFunction_PublicMustBeCausal()
    {
        using var host = new TestHost();
        var tools = LoadKinds(host);
        // A plain public component is refused...
        var err = ToolAssert.Error(await tools.AddComponent("K.f", "Real", "z"));
        Assert.Contains("input or an output", err.Error);
        // ...an input/output is fine...
        ToolAssert.Ok<StructureEditResult>(await tools.AddComponent("K.f", "Real", "z", prefix: "output"));
        // ...and a protected local is fine.
        ToolAssert.Ok<StructureEditResult>(await tools.AddComponent("K.f", "Real", "tmp", visibility: "protected"));
    }

    [Fact]
    public async Task AddComponent_ToRecord_NoProtectedOrConnectorPrefix()
    {
        using var host = new TestHost();
        var tools = LoadKinds(host);
        var protErr = ToolAssert.Error(await tools.AddComponent("K.Data", "Real", "p", visibility: "protected"));
        Assert.Contains("no protected section", protErr.Error);
        var flowErr = ToolAssert.Error(await tools.AddComponent("K.Data", "Real", "q", prefix: "flow"));
        Assert.Contains("flow", flowErr.Error);
    }

    [Fact]
    public async Task AddComponent_ToBlock_AcausalConnectorRejected()
    {
        using var host = new TestHost();
        // K.Flange is acausal (has 'Real s;' / 'flow Real f;') — illegal as a connector in a block.
        var err = ToolAssert.Error(await LoadKinds(host).AddComponent("K.B", "K.Flange", "port"));
        Assert.Contains("must be causal", err.Error);
    }

    [Fact]
    public async Task AddComponent_ToBlock_CausalConnectorAndPlainVariableAllowed()
    {
        using var host = new TestHost();
        var tools = LoadKinds(host);
        // A causal connector is fine...
        ToolAssert.Ok<StructureEditResult>(await tools.AddComponent("K.B", "K.Causal", "port"));
        // ...and a plain (non-connector) variable is unrestricted in a block.
        ToolAssert.Ok<StructureEditResult>(await tools.AddComponent("K.B", "Real", "gain"));
    }

    [Fact]
    public async Task AddComponent_ToBlock_UnresolvedConnectorType_NotBlocked()
    {
        using var host = new TestHost();
        // The type is unknown (MSL not loaded), so the causality rule cannot be applied — the component is
        // still added, with a note about the unresolved type rather than a spurious causality refusal.
        var res = ToolAssert.Ok<StructureEditResult>(
            await LoadKinds(host).AddComponent("K.B", "Modelica.Blocks.Interfaces.RealInput", "u"));
        Assert.Contains("does not resolve", res.Note);
    }

    [Fact]
    public async Task AddComponent_DuplicateName_Rejected()
    {
        using var host = new TestHost();
        var err = ToolAssert.Error(await Load(host).AddComponent("P.A", "Real", "x"));
        Assert.Contains("already has a component", err.Error);
    }

    [Fact]
    public async Task AddComponent_UnresolvedType_Notes()
    {
        using var host = new TestHost();
        var res = ToolAssert.Ok<StructureEditResult>(
            await Load(host).AddComponent("P.A", "Nonexistent.Thing", "w"));
        Assert.Contains("does not resolve", res.Note);
    }

    [Fact]
    public async Task AddComponent_WithComment_AddsCommentLine()
    {
        using var host = new TestHost();
        ToolAssert.Ok<StructureEditResult>(
            await Load(host).AddComponent("P.A", "Real", "y", description: "out", comment: "the output signal"));
        var src = Source(host, "P.A");
        Assert.Contains("// the output signal", src);
        Assert.Contains("Real y \"out\";", src);
    }

    [Fact]
    public async Task AddComponent_ParenModifier()
    {
        using var host = new TestHost();
        ToolAssert.Ok<StructureEditResult>(
            await Load(host).AddComponent("P.A", "P.M", "m1", modifier: "(k = 2)"));
        Assert.Contains("P.M m1(k = 2);", Source(host, "P.A"));
    }

    [Fact]
    public async Task AddComponent_ModifierList_WrappedInParens()
    {
        using var host = new TestHost();
        var tools = Load(host);

        // A single bare modifier is wrapped: k=2 -> m2(k=2)
        ToolAssert.Ok<StructureEditResult>(await tools.AddComponent("P.A", "P.M", "m2", modifier: "k=2"));
        Assert.Contains("P.M m2(k=2);", Source(host, "P.A"));

        // A comma-separated list is wrapped: k=2, r=34 -> m3(k=2, r=34)
        ToolAssert.Ok<StructureEditResult>(await tools.AddComponent("P.A", "P.M", "m3", modifier: "k=2, r=34"));
        Assert.Contains("P.M m3(k=2, r=34);", Source(host, "P.A"));

        // A lone value is still a binding.
        ToolAssert.Ok<StructureEditResult>(await tools.AddComponent("P.A", "Real", "v", modifier: "5"));
        Assert.Contains("Real v = 5;", Source(host, "P.A"));
    }

    [Fact]
    public async Task SetComponentModifier_List_WrapsInParens()
    {
        using var host = new TestHost();
        // M has 'parameter Real k = 1' — set a modifier list on it via a component that has a modifier slot.
        await Load(host).AddComponent("P.A", "P.M", "inst");
        ToolAssert.Ok<StructureEditResult>(
            await new StructureEditTools(host.Libraries, host.Resources, host.Session)
                .SetComponentModifier("P.A", "inst", "k=2, r=34"));
        Assert.Contains("P.M inst(k=2, r=34);", Source(host, "P.A"));
    }

    [Fact]
    public async Task RemoveComponent_SoleOnLine()
    {
        using var host = new TestHost();
        ToolAssert.Ok<StructureEditResult>(await Load(host).RemoveComponent("P.A", "x"));
        var src = Source(host, "P.A");
        Assert.DoesNotContain("Real x", src);
        Assert.Contains("end A;", src);
    }

    [Fact]
    public async Task RemoveComponent_FromSharedClause()
    {
        using var host = new TestHost();
        ToolAssert.Ok<StructureEditResult>(await Load(host).RemoveComponent("P.M", "b"));
        var src = Source(host, "P.M");
        Assert.Contains("Real a, c;", src);
        Assert.Contains("parameter Real k", src); // untouched
    }

    [Fact]
    public async Task RemoveComponent_FirstInSharedClause()
    {
        using var host = new TestHost();
        ToolAssert.Ok<StructureEditResult>(await Load(host).RemoveComponent("P.M", "a"));
        Assert.Contains("Real b, c;", Source(host, "P.M"));
    }

    [Fact]
    public async Task RemoveComponent_Missing_Rejected()
    {
        using var host = new TestHost();
        Assert.IsType<ToolError>(await Load(host).RemoveComponent("P.A", "nope"));
    }

    [Fact]
    public async Task SetComponentModifier_AddsAndReplacesAndClears()
    {
        using var host = new TestHost();
        var tools = Load(host);

        // x has no modifier -> add one.
        ToolAssert.Ok<StructureEditResult>(await tools.SetComponentModifier("P.A", "x", "= 5"));
        Assert.Contains("Real x = 5;", Source(host, "P.A"));

        // k has '= 1' -> replace.
        ToolAssert.Ok<StructureEditResult>(await tools.SetComponentModifier("P.M", "k", "= 9"));
        Assert.Contains("parameter Real k = 9", Source(host, "P.M"));

        // clear k's modifier.
        ToolAssert.Ok<StructureEditResult>(await tools.SetComponentModifier("P.M", "k", ""));
        Assert.Contains("parameter Real k \"gain\";", Source(host, "P.M"));
    }

    [Fact]
    public async Task AddEquation_CreatesSectionThenAppends()
    {
        using var host = new TestHost();
        var tools = Load(host);

        // A has no equation section — creates one.
        ToolAssert.Ok<StructureEditResult>(await tools.AddEquation("P.A", "x = 1"));
        var src = Source(host, "P.A");
        Assert.Contains("equation", src);
        Assert.Contains("x = 1;", src);

        // Second equation appends to the same section.
        ToolAssert.Ok<StructureEditResult>(await tools.AddEquation("P.A", "x = 2*time"));
        src = Source(host, "P.A");
        Assert.Contains("x = 1;", src);
        Assert.Contains("x = 2*time;", src);
        Assert.Single(Regex.Matches(src, @"\bequation\b")); // still one section
    }

    [Fact]
    public async Task ListAndRemoveConnection()
    {
        using var host = new TestHost();
        var path = host.WriteMoFile("C.mo",
            "within;\nmodel C\n  Real u, y;\nequation\n  connect(u, y);\n  u = 1;\nend C;");
        host.Libraries.AddLibraryFromFileAsync(path).GetAwaiter().GetResult();
        var tools = new StructureEditTools(host.Libraries, host.Resources, host.Session);

        var list = ToolAssert.Ok<ConnectionsResult>(tools.ListConnections("C"));
        Assert.Contains(list.Connections, c => c.PortA == "u" && c.PortB == "y");

        // Order-insensitive removal.
        ToolAssert.Ok<StructureEditResult>(await tools.RemoveConnection("C", "y", "u"));
        var src = host.Libraries.GetModelById("C")!.Definition.ModelicaCode!;
        Assert.DoesNotContain("connect(", src);
        Assert.Contains("u = 1;", src); // other equation kept
    }

    [Fact]
    public void ListConnections_SaysWhichBranchANestedConnectIsIn()
    {
        using var host = new TestHost();
        var path = host.WriteMoFile("C.mo",
            "within;\nmodel C\n  Real u, y, z;\nequation\n  connect(u, y);\n"
            + "  if useZ then\n    connect(u, z);\n  end if;\nend C;");
        host.Libraries.AddLibraryFromFileAsync(path).GetAwaiter().GetResult();
        var tools = new StructureEditTools(host.Libraries, host.Resources, host.Session);

        var list = ToolAssert.Ok<ConnectionsResult>(tools.ListConnections("C"));

        Assert.Null(list.Connections.Single(c => c.PortB == "y").Within);
        Assert.Equal(new[] { "if useZ" }, list.Connections.Single(c => c.PortB == "z").Within);
    }

    [Fact]
    public void ListConnections_UnknownClass_IsAnError()
    {
        using var host = new TestHost();
        var error = Assert.IsType<ToolError>(Load(host).ListConnections("P.NoSuchClass"));
        Assert.Contains("P.NoSuchClass", error.Error);
    }

    [Fact]
    public void ListConnections_ShortClass_IsAnError()
    {
        using var host = new TestHost();
        var path = host.WriteMoFile("S.mo", "within;\ntype S = Real(unit = \"m\");");
        host.Libraries.AddLibraryFromFileAsync(path).GetAwaiter().GetResult();
        var tools = new StructureEditTools(host.Libraries, host.Resources, host.Session);

        var error = Assert.IsType<ToolError>(tools.ListConnections("S"));
        Assert.Contains("short class definition", error.Error);
    }

    [Fact]
    public void ListConnections_ClassThatFailedToParse_IsAnError()
    {
        using var host = new TestHost();
        var path = host.WriteMoFile("Broken.mo", "within;\nmodel Broken (((\n");
        host.Libraries.AddLibraryFromFileAsync(path).GetAwaiter().GetResult();
        var tools = new StructureEditTools(host.Libraries, host.Resources, host.Session);
        Assert.True(host.Libraries.GetModelById("Broken")?.IsParseFailurePlaceholder);

        var error = Assert.IsType<ToolError>(tools.ListConnections("Broken"));
        Assert.Contains("failed to parse", error.Error);
    }

    [Fact]
    public async Task RemoveConnection_Missing_Rejected()
    {
        using var host = new TestHost();
        Assert.IsType<ToolError>(await Load(host).RemoveConnection("P.A", "a", "b"));
    }

    // A library with signal connectors (RealInput/RealOutput), a physical Pin, and a model wiring blocks.
    private const string ConnPackage = """
        within;
        package C "c"
          connector RealInput = input Real;
          connector RealOutput = output Real;
          connector Pin "physical"
            Real v;
            flow Real i;
          end Pin;
          block Source "src"
            RealOutput y;
          end Source;
          block Sink "snk"
            RealInput u;
          end Sink;
          model Ground
            Pin p;
          end Ground;
          model Sys
            Source source1;
            Sink sink1;
            Ground g1;
          end Sys;
          connector PositivePin = Pin;
          model Probe
            PositivePin p;
          end Probe;
          model AliasSys
            Ground g1;
            Probe probe1;
          end AliasSys;
          model ArraySys
            Ground g[2];
            Probe probe1;
          end ArraySys;
          model ChoosableSys
            replaceable Ground g1;
            Source source1;
          end ChoosableSys;
          expandable connector Bus
          end Bus;
          model BusSys
            Bus bus;
            Source source1;
          end BusSys;
          expandable connector SubBus
          end SubBus;
          expandable connector ControlBus
            SubBus engineBus;
          end ControlBus;
          model SubBusSys
            ControlBus controlBus;
            Source source1;
          end SubBusSys;
          block Table
            parameter Integer n = 2;
            RealOutput y[n];
          end Table;
          model TableSys
            Table table;
            Sink sink1;
          end TableSys;
          connector Flange
            Real phi;
            flow Real tau;
          end Flange;
          connector FlangeWithBearing
            parameter Boolean includeBearingConnector = false;
            Flange flange;
          end FlangeWithBearing;
          model Engine
            FlangeWithBearing transmissionFlange;
          end Engine;
          model Shaft
            Flange flange_a;
          end Shaft;
          model EngineSys
            Engine engine;
            Shaft shaft;
          end EngineSys;
          model OwnSubsystem "its own shafts and bus, as a new subsystem declares them"
            FlangeWithBearing engineFlange;
            ControlBus controlBus;
            Shaft shaft;
            Source source1;
          end OwnSubsystem;
          partial model DrivelineBase "a subsystem interface"
            FlangeWithBearing wheelHub_1;
          end DrivelineBase;
          model Driveline "inherits its shafts, as every VehicleInterfaces subsystem does"
            extends DrivelineBase;
            Shaft shaft;
          end Driveline;
        end C;
        """;

    private static StructureEditTools LoadConn(TestHost h)
    {
        var dir = h.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = ConnPackage });
        h.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();
        return new StructureEditTools(h.Libraries, h.Resources, h.Session);
    }

    // Parse the points of the (single) connection Line in a class body.
    private static List<(int X, int Y)> LinePoints(string src)
    {
        var line = Regex.Match(src, @"Line\(points=\{(.*?)\}\)");
        Assert.True(line.Success, "no Line annotation found");
        return Regex.Matches(line.Groups[1].Value, @"\{(-?\d+),(-?\d+)\}")
            .Select(m => (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value))).ToList();
    }

    private static void AssertOrthogonal(IReadOnlyList<(int X, int Y)> pts)
    {
        for (var i = 1; i < pts.Count; i++)
            Assert.True(pts[i].X == pts[i - 1].X || pts[i].Y == pts[i - 1].Y,
                $"segment {pts[i - 1]}->{pts[i]} is diagonal");
    }

    [Fact]
    public async Task Connection_DrawsAndRefreshesLine_WhenComponentsPositioned()
    {
        using var host = new TestHost();
        var edit = LoadConn(host);
        var diagram = new DiagramTools(host.Libraries, host.Resources, host.Session);

        // Connect before positioning: no line can be drawn yet.
        ToolAssert.Ok<StructureEditResult>(await edit.AddConnection("C.Sys", "source1.y", "sink1.u"));
        Assert.DoesNotContain("Line(", host.Libraries.GetModelById("C.Sys")!.Definition.ModelicaCode!);

        // Positioning the first component alone still can't draw the line (the other has no placement)...
        ToolAssert.Ok<StructureEditResult>(await diagram.SetComponentPlacement("C.Sys", "source1", -10, -10, 10, 10));
        Assert.DoesNotContain("Line(", host.Libraries.GetModelById("C.Sys")!.Definition.ModelicaCode!);

        // ...positioning the second draws it: from the output (right edge, x=10) to the input (left edge,
        // x=40), a straight signal-coloured line between the connector positions.
        ToolAssert.Ok<StructureEditResult>(await diagram.SetComponentPlacement("C.Sys", "sink1", 40, -10, 60, 10));
        var src = host.Libraries.GetModelById("C.Sys")!.Definition.ModelicaCode!;
        Assert.Contains("connect(source1.y, sink1.u) annotation (Line(points={{10,0},{40,0}}, color={0,0,127}))", src);

        // Moving source1 below sink1 refreshes the line to a clean orthogonal route that starts at the
        // output connector and ends at the input connector.
        ToolAssert.Ok<StructureEditResult>(await diagram.SetComponentPlacement("C.Sys", "source1", -10, -110, 10, -90));
        var pts = LinePoints(host.Libraries.GetModelById("C.Sys")!.Definition.ModelicaCode!);
        Assert.Equal((10, -100), pts[0]);   // output connector (right edge of the moved component)
        Assert.Equal((40, 0), pts[^1]);     // input connector (left edge of sink1)
        AssertOrthogonal(pts);
    }

    [Fact]
    public async Task Connection_UsesConnectorPlacementAndEdgeDirection()
    {
        // Plant's connector 'c' is positioned on the TOP edge of its icon (y=+100). The line must end at
        // that mapped position (top edge of the placed component), not the component centre or a causal edge.
        const string pkg = """
            within;
            package P "p"
              connector RealInput = input Real;
              connector RealOutput = output Real;
              block Src RealOutput y; end Src;
              block Plant
                RealInput c annotation (Placement(transformation(extent={{-10,90},{10,110}})));
              end Plant;
              model Sys
                Src src1;
                Plant p1;
              end Sys;
            end P;
            """;
        using var host = new TestHost();
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = pkg });
        await host.Libraries.AddLibraryFromDirectoryAsync(dir);
        var edit = new StructureEditTools(host.Libraries, host.Resources, host.Session);
        var diagram = new DiagramTools(host.Libraries, host.Resources, host.Session);

        await diagram.SetComponentPlacement("P.Sys", "src1", -30, -10, -10, 10);
        await diagram.SetComponentPlacement("P.Sys", "p1", -10, -10, 10, 10);
        ToolAssert.Ok<StructureEditResult>(await edit.AddConnection("P.Sys", "src1.y", "p1.c"));

        var pts = LinePoints(host.Libraries.GetModelById("P.Sys")!.Definition.ModelicaCode!);
        Assert.Equal((-10, 0), pts[0]);  // Src output on its right edge
        Assert.Equal((0, 10), pts[^1]);  // Plant input mapped from icon top edge to the component's top
        AssertOrthogonal(pts);
    }

    [Fact]
    public async Task AddConnection_BothPositioned_DrawsLineImmediately()
    {
        using var host = new TestHost();
        var edit = LoadConn(host);
        var diagram = new DiagramTools(host.Libraries, host.Resources, host.Session);
        await diagram.SetComponentPlacement("C.Sys", "source1", -10, -10, 10, 10);
        await diagram.SetComponentPlacement("C.Sys", "sink1", 40, -10, 60, 10);

        ToolAssert.Ok<StructureEditResult>(await edit.AddConnection("C.Sys", "source1.y", "sink1.u"));
        Assert.Contains("annotation (Line(points={{10,0},{40,0}}, color={0,0,127}))",
            host.Libraries.GetModelById("C.Sys")!.Definition.ModelicaCode!);
    }

    [Fact]
    public async Task Connection_FollowsAMove_KeepingTheRouteTheAuthorDrew()
    {
        // Moving a component brings the end of its line with it and keeps the rest: this line's
        // diagonal is the author's, so it is not replaced by the router's default route.
        const string pkg = """
            within;
            package C "c"
              connector RealInput = input Real;
              connector RealOutput = output Real;
              block Source RealOutput y; end Source;
              block Sink RealInput u; end Sink;
              model Sys
                Source source1 annotation (Placement(transformation(extent={{-10,-10},{10,10}})));
                Sink sink1 annotation (Placement(transformation(extent={{40,-10},{60,10}})));
              equation
                connect(source1.y, sink1.u) annotation (Line(points={{10,0},{25,20},{40,0}}, color={0,0,127}));
              end Sys;
            end C;
            """;
        using var host = new TestHost();
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = pkg });
        await host.Libraries.AddLibraryFromDirectoryAsync(dir);
        var diagram = new DiagramTools(host.Libraries, host.Resources, host.Session);

        await diagram.SetComponentPlacement("C.Sys", "source1", -10, -110, 10, -90);
        Assert.Contains("Line(points={{10,-100},{25,20},{40,0}}, color={0,0,127})",
            host.Libraries.GetModelById("C.Sys")!.Definition.ModelicaCode!);
    }

    [Fact]
    public async Task AddConnection_OutputToInput_Allowed()
    {
        using var host = new TestHost();
        var res = ToolAssert.Ok<StructureEditResult>(
            await LoadConn(host).AddConnection("C.Sys", "source1.y", "sink1.u"));
        Assert.True(res.Changed);
        Assert.Contains("connect(source1.y, sink1.u);", host.Libraries.GetModelById("C.Sys")!.Definition.ModelicaCode!);
    }

    [Fact]
    public async Task AddConnection_AliasConnectorToItsBase_Allowed()
    {
        // connector PositivePin = Pin: the tool's own signature read it as "alias:Pin", which nothing
        // equals, and refused this. It now shares ConnectorSignature with MLQT.Connection.Incompatible.
        using var host = new TestHost();
        var res = ToolAssert.Ok<StructureEditResult>(
            await LoadConn(host).AddConnection("C.AliasSys", "g1.p", "probe1.p"));
        Assert.True(res.Changed);
    }

    [Fact]
    public async Task AddConnection_AnArrayElementsPort_IsResolved_AndAccepted()
    {
        // The tool's own walk took "g[1]" for a component name and refused this; it now resolves a
        // port as MLQT.Connection.Incompatible does, subscripts dropped.
        using var host = new TestHost();
        var res = ToolAssert.Ok<StructureEditResult>(
            await LoadConn(host).AddConnection("C.ArraySys", "g[1].p", "probe1.p"));
        Assert.True(res.Changed);
        Assert.Null(res.Note);
    }

    [Fact]
    public async Task AddConnection_AReplaceablePort_IsLeftToTheRedeclaration_WithANote()
    {
        // What a redeclaration decides is not refused, as the rule does not report it.
        using var host = new TestHost();
        var res = ToolAssert.Ok<StructureEditResult>(
            await LoadConn(host).AddConnection("C.ChoosableSys", "g1.p", "source1.y"));
        Assert.True(res.Changed);
        Assert.Contains("replaceable", res.Note);
    }

    private const string Redeclared = """
        within;
        package R "r"
          connector Port "port"
            Real v;
          end Port;
          partial model DriverBase "driver"
            Port out "out";
          end DriverBase;
          model MinimalDriver "no step"
            extends DriverBase;
          end MinimalDriver;
          model SteppedDriver "step"
            extends DriverBase;
            Port stepped "step";
          end SteppedDriver;
          model Sink "sink"
            Port inp "in";
          end Sink;
          model Experiment "base"
            replaceable MinimalDriver driver constrainedby DriverBase "driver";
            Sink sink "sink";
          end Experiment;
          model ViaExtends "redeclared in the extends clause"
            extends Experiment(redeclare SteppedDriver driver);
          end ViaExtends;
          model Holder "redeclared in an instance modifier"
            Experiment own(redeclare SteppedDriver driver) "held";
          end Holder;
          model Plain "nothing replaceable"
            MinimalDriver driver "driver";
            Sink sink "sink";
          end Plain;
        end R;
        """;

    /// <summary>
    /// A member of a replaceable component's redeclaration is not refused because the default lacks
    /// it (B531): the redeclaration can be written in an extends clause or an instance modifier, where
    /// the walk does not look, and MLQT.Connection.Incompatible leaves such a port alone.
    /// </summary>
    [Fact]
    public async Task AddConnection_AMemberOfARedeclaredComponent_IsLeftToTheRedeclaration()
    {
        using var host = new TestHost();
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = Redeclared });
        await host.Libraries.AddLibraryFromDirectoryAsync(dir);
        var tools = new StructureEditTools(host.Libraries, host.Resources, host.Session);

        var res = ToolAssert.Ok<StructureEditResult>(await tools.AddConnection("R.ViaExtends", "driver.stepped", "sink.inp"));
        Assert.True(res.Changed);
        Assert.Contains("'driver' is replaceable", res.Note);
        Assert.Contains("connect(driver.stepped, sink.inp);", Source(host, "R.ViaExtends"));

        // Where nothing is replaceable, a member the class does not have is still refused.
        var plain = ToolAssert.Error(await tools.AddConnection("R.Plain", "driver.stepped", "sink.inp"));
        Assert.Contains("'stepped' is not a component of 'R.MinimalDriver'", plain.Error);

        // A connector of a component inside a component is no connect argument at all (MLS 9.3), redeclared
        // or not: this case once tested the instance modifier's redeclaration, and wrote an illegal connect.
        var nested = ToolAssert.Error(await tools.AddConnection("R.Holder", "own.driver.stepped", "own.sink.inp"));
        Assert.Contains("reaches past 'own.driver'", nested.Error);
    }

    [Fact]
    public async Task AddConnection_ASignalAnExpandableBusDoesNotYetDeclare_IsAccepted()
    {
        // Connecting is how a signal on an expandable connector is declared, and
        // MLQT.Connection.Incompatible accepts it (AnExpandableConnector_TakesAnything). The tool
        // refused it as "'speed' is not a component of 'C.Bus'".
        using var host = new TestHost();
        var res = ToolAssert.Ok<StructureEditResult>(
            await LoadConn(host).AddConnection("C.BusSys", "bus.speed", "source1.y"));
        Assert.True(res.Changed);
        Assert.Contains("expandable", res.Note);
    }

    [Fact]
    public async Task AddConnection_ASignalOnASubBusOfAnExpandableBus_IsAccepted()
    {
        // controlBus.engineBus.speed, as VehicleInterfaces wires it: the sub-bus is declared, and is
        // itself expandable, so connecting is what declares 'speed' - and the note says so, rather
        // than that the declared 'engineBus' is the one being declared.
        using var host = new TestHost();
        var res = ToolAssert.Ok<StructureEditResult>(
            await LoadConn(host).AddConnection("C.SubBusSys", "controlBus.engineBus.speed", "source1.y"));
        Assert.True(res.Changed);
        Assert.Contains("'controlBus.engineBus' is an expandable connector ('C.SubBus'), so a signal it does not declare ('speed'", res.Note);
        Assert.Contains("connect(controlBus.engineBus.speed, source1.y);",
            host.Libraries.GetModelById("C.SubBusSys")!.Definition.ModelicaCode!);
    }

    [Fact]
    public async Task AddConnection_AnElementOfAnArrayConnector_IsResolved_AndAccepted()
    {
        // table.y[1]: the subscript is on the connector rather than the component (g[1].p).
        using var host = new TestHost();
        var res = ToolAssert.Ok<StructureEditResult>(
            await LoadConn(host).AddConnection("C.TableSys", "table.y[1]", "sink1.u"));
        Assert.True(res.Changed);
        Assert.Null(res.Note);
    }

    [Fact]
    public async Task AddConnection_AVectorToAScalar_IsRefused_AndNothingIsWritten()
    {
        // table.y is RealOutput y[n] with n = 2; sink1.u is one RealInput. Their connector classes
        // match, which is all the tool compared, so it wrote a connect no tool would translate.
        using var host = new TestHost();
        var tools = LoadConn(host);
        var before = host.Libraries.GetModelById("C.TableSys")!.Definition.ModelicaCode;

        var err = ToolAssert.Error(await tools.AddConnection("C.TableSys", "table.y", "sink1.u")).Error;

        Assert.StartsWith(
            "Incompatible dimensions: connect(table.y, sink1.u) joins ports of different dimensions, which cannot " +
            "be connected: table.y is an array [2] and sink1.u is a scalar.", err);
        Assert.Contains("for i in 1:n loop", err);
        Assert.Equal(before, host.Libraries.GetModelById("C.TableSys")!.Definition.ModelicaCode);
    }

    [Fact]
    public async Task AddConnection_ATypeAliasesDimensions_AreFollowed()
    {
        // `RealInput3 u` reads as a scalar where it is declared: the [3] is on the alias's type.
        const string pkg = """
            within;
            package V "v"
              connector RealOutput = output Real;
              type Vector3 = Real[3];
              connector RealInput3 = input Vector3;
              block Source RealOutput y; end Source;
              block Sources RealOutput y[3]; end Sources;
              block Sink RealInput3 u; end Sink;
              model Sys
                Source one;
                Sources three;
                Sink sink;
              end Sys;
            end V;
            """;
        using var host = new TestHost();
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = pkg });
        await host.Libraries.AddLibraryFromDirectoryAsync(dir);
        var tools = new StructureEditTools(host.Libraries, host.Resources, host.Session);

        Assert.Contains("one.y is a scalar and sink.u is an array [3]",
            ToolAssert.Error(await tools.AddConnection("V.Sys", "one.y", "sink.u")).Error);
        ToolAssert.Ok<StructureEditResult>(await tools.AddConnection("V.Sys", "one.y", "sink.u[2]"));
        ToolAssert.Ok<StructureEditResult>(await tools.AddConnection("V.Sys", "three.y", "sink.u"));
    }

    [Theory]
    [InlineData("C.EngineSys", "engine.transmissionFlange.flange", "shaft.flange_a", "engine.transmissionFlange")]
    [InlineData("C.SubBusSys", "source1.y", "controlBus.engineBus.speed", null)]   // the class's own bus: allowed
    public async Task AddConnection_ThroughAComponentsConnector_IsRefused_AsDeepReferenceReportsIt(
        string classId, string portA, string portB, string? reachedPast)
    {
        // engine.transmissionFlange.flange is m.c.d - a connector inside a component's connector - which
        // MLS 9.3 does not allow and MLQT.Connection.DeepReference reports. The tool wrote it, so a check
        // run afterwards was the first to object; aero.controlBus.driverBus.x was written that way, and
        // Dymola refused it (a 2026-11 session).
        using var host = new TestHost();
        var result = await LoadConn(host).AddConnection(classId, portA, portB);

        if (reachedPast is null)
        {
            ToolAssert.Ok<StructureEditResult>(result);
            return;
        }
        var err = ToolAssert.Error(result);
        Assert.Contains($"reaches past '{reachedPast}'", err.Error);
        Assert.Contains("Declare a connector in 'C.EngineSys'", err.Error);
    }

    [Theory]
    [InlineData("C.OwnSubsystem", "shaft.flange_a", "engineFlange.flange")]   // the class's own shaft
    [InlineData("C.Driveline", "shaft.flange_a", "wheelHub_1.flange")]        // an inherited one
    [InlineData("C.OwnSubsystem", "source1.y", "controlBus.engineBus.speed")] // a signal on its own bus
    public async Task AddConnection_ToTheClassesOwnNestedConnectors_IsAccepted(string classId, string portA, string portB)
    {
        // A subsystem wires its inside to its own shafts and bus this way - VehicleInterfaces' every
        // one does - and a test reported these refused, so each was written by hand.
        using var host = new TestHost();
        var res = ToolAssert.Ok<StructureEditResult>(await LoadConn(host).AddConnection(classId, portA, portB));
        Assert.True(res.Changed);
        Assert.Contains($"connect({portA}, {portB});", host.Libraries.GetModelById(classId)!.Definition.ModelicaCode!);
    }

    [Fact]
    public async Task AddConnection_AConnectorInsideAConnector_ToTheWrongKind_IsRefused()
    {
        // Resolving the nested port is what lets a wrong one be refused, rather than waved through.
        using var host = new TestHost();
        var err = ToolAssert.Error(
            await LoadConn(host).AddConnection("C.OwnSubsystem", "engineFlange.flange", "engineFlange"));
        Assert.Contains("Incompatible connectors", err.Error);
    }

    [Fact]
    public async Task AddConnection_SignalToPhysical_Refused()
    {
        using var host = new TestHost();
        var err = ToolAssert.Error(
            await LoadConn(host).AddConnection("C.Sys", "source1.y", "g1.p"));
        Assert.Contains("Incompatible connectors", err.Error);
        Assert.DoesNotContain("connect(", host.Libraries.GetModelById("C.Sys")!.Definition.ModelicaCode!);
    }

    [Fact]
    public async Task AddConnection_MissingPort_Refused()
    {
        using var host = new TestHost();
        var err = ToolAssert.Error(await LoadConn(host).AddConnection("C.Sys", "source1.nope", "sink1.u"));
        Assert.Contains("nope", err.Error);
    }

    // B457: a class body holding nothing but its annotation. The grammar's optional leading
    // `annotation ';'` matches before the empty element list, so the annotation read as a leading one,
    // the locator found no trailing annotation to stop at, and the first element went after it.
    private const string AnnotationOnly = """
        within;
        package B "b"
          model M
            annotation (Icon());
          end M;
        end B;
        """;

    private static async Task<StructureEditTools> LoadAnnotationOnly(TestHost host)
    {
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = AnnotationOnly });
        await host.Libraries.AddLibraryFromDirectoryAsync(dir);
        return new StructureEditTools(host.Libraries, host.Resources, host.Session);
    }

    [Fact]
    public async Task AddComponent_ToAClassHoldingOnlyItsAnnotation_GoesBeforeTheAnnotation()
    {
        using var host = new TestHost();
        var tools = await LoadAnnotationOnly(host);

        ToolAssert.Ok<StructureEditResult>(await tools.AddComponent("B.M", "Real", "x"));

        var src = Source(host, "B.M");
        Assert.True(src.IndexOf("Real x;", StringComparison.Ordinal)
                    < src.IndexOf("annotation (Icon())", StringComparison.Ordinal), src);
    }

    [Fact]
    public async Task AddEquation_ToAClassHoldingOnlyItsAnnotation_GoesBeforeTheAnnotation()
    {
        using var host = new TestHost();
        var tools = await LoadAnnotationOnly(host);

        ToolAssert.Ok<StructureEditResult>(await tools.AddEquation("B.M", "der(x) = 1"));

        var src = Source(host, "B.M");
        Assert.True(src.IndexOf("der(x) = 1;", StringComparison.Ordinal)
                    < src.IndexOf("annotation (Icon())", StringComparison.Ordinal), src);
    }

    // Regression: a class with a trailing class annotation and no equation section. The new equation
    // section must be inserted BEFORE the annotation (the grammar requires it to be last), otherwise the
    // result does not parse. Also verifies the unresolved-type note is actionable (mentions loading a library).
    [Fact]
    public async Task AddConnection_NoEquationSection_BeforeTrailingAnnotation_Parses()
    {
        const string pkg =
            """
            within;
            package MyLib "test library"
              model Class1 "test class"
              Modelica.Blocks.Continuous.Integrator int(k=2) "an integrator";
              Modelica.Blocks.Interfaces.RealInput u;
            annotation (Documentation(info="does something"));
             end Class1;
            end MyLib;
            """;
        using var host = new TestHost();
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = pkg });
        await host.Libraries.AddLibraryFromDirectoryAsync(dir);
        var tools = new StructureEditTools(host.Libraries, host.Resources, host.Session);

        // MSL is not loaded, so the port types cannot be resolved — the connection is still added.
        var res = ToolAssert.Ok<StructureEditResult>(await tools.AddConnection("MyLib.Class1", "u", "int.u"));
        Assert.True(res.Changed);

        var src = host.Libraries.GetModelById("MyLib.Class1")!.Definition.ModelicaCode!;
        Assert.Contains("equation", src);
        Assert.Contains("connect(u, int.u);", src);
        // The equation section precedes the class annotation (which stays last).
        Assert.True(src.IndexOf("connect(u, int.u);", StringComparison.Ordinal)
                    < src.IndexOf("annotation (Documentation", StringComparison.Ordinal));
        // The note tells the LLM what to do: load the library that defines the unresolved type.
        Assert.NotNull(res.Note);
        Assert.Contains("load its library", res.Note);
        Assert.Contains("Modelica.Blocks.Continuous.Integrator", res.Note);
    }

    [Fact]
    public async Task BuildOnEmptyModel_ComponentsThenConnection()
    {
        using var host = new TestHost();
        // C.Sys is non-empty; add an empty model would need its own class. Use the empty model path:
        var path = host.WriteMoFile("E.mo", "within;\nmodel E \"empty\"\nend E;");
        host.Libraries.AddLibraryFromFileAsync(path).GetAwaiter().GetResult();
        var tools = new StructureEditTools(host.Libraries, host.Resources, host.Session);

        // Add two components to a completely empty class, then an equation — exercises section creation
        // when 'end' initially shares its line with inserted content.
        ToolAssert.Ok<StructureEditResult>(await tools.AddComponent("E", "Real", "x"));
        ToolAssert.Ok<StructureEditResult>(await tools.AddComponent("E", "Real", "y"));
        ToolAssert.Ok<StructureEditResult>(await tools.AddEquation("E", "y = 2*x"));

        var src = host.Libraries.GetModelById("E")!.Definition.ModelicaCode!;
        Assert.Contains("Real x;", src);
        Assert.Contains("Real y;", src);
        Assert.Contains("equation", src);
        Assert.Contains("y = 2*x;", src);
    }

    [Fact]
    public async Task AddComponent_Preview_DoesNotWrite()
    {
        using var host = new TestHost();
        var res = ToolAssert.Ok<StructureEditResult>(
            await Load(host).AddComponent("P.A", "Real", "y", preview: true));
        Assert.True(res.PreviewOnly);
        Assert.Contains("Real y", res.NewFileContent!);
        Assert.DoesNotContain("Real y", Source(host, "P.A")); // graph unchanged
    }
}
