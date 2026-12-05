using MLQT.McpServer.Dtos;
using MLQT.McpServer.Tools;

namespace MLQT.McpServer.Tests;

public class ViewToolsTests
{
    private const string Package = """
        within;
        package P "P"
          connector Flange "a flange"
            Real s;
            flow Real f;
          end Flange;

          partial model Base "base"
            Real b;
          end Base;

          model Comp "a component model"
            extends P.Base;
            parameter Real k = 2 "gain";
            input Real u "the input";
            Flange flange "mechanical";
            Real internal;
          protected
            Real hidden;
          end Comp;

          function add "adds two reals"
            input Real a;
            input Real b;
            output Real c;
          algorithm
            c := a + b;
            annotation (Documentation(info="<html><p>Add two reals</p></html>",
              revisions="<html>2026 - created</html>"));
          end add;

          model Bad
            NonExistent.Thing t;
            extends Missing.Base;
          end Bad;
        end P;
        """;

    // An Integrator-like hierarchy: a partial base Gain declares the parameter k and the connectors u/y,
    // inherited by concrete blocks. Amplifier modifies k via its extends clause; Overridden redeclares k.
    private const string InheritancePackage = """
        within;
        package I "i"
          connector RealInput "in"
            input Real signal;
          end RealInput;
          connector RealOutput "out"
            output Real signal;
          end RealOutput;
          partial block Gain "gain block"
            parameter Real k = 1 "gain";
            RealInput u "the input";
            RealOutput y "the output";
          end Gain;
          block Integrator "integrator"
            extends Gain;
          end Integrator;
          block Amplifier "amplifier"
            extends Gain(k = 10);
          end Amplifier;
          block Overridden "overridden"
            extends Gain;
            parameter Real k = 99 "own gain";
          end Overridden;
        end I;
        """;

    private static ViewTools Load(TestHost h) => LoadContent(h, Package);

    private static ViewTools LoadContent(TestHost h, string content)
    {
        var dir = h.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = content });
        h.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();
        return new ViewTools(h.Libraries);
    }

    // A parameter carrying both a type modification and a binding — one parameter declaration in eight
    // in the Modelica Standard Library, and the shape that used to come back as "(min=0)=1".
    private const string ConstrainedPackage = """
        within;
        package C "c"
          model Sized "a sized thing"
            parameter Real length(min = 0) = 1 "the length";
            parameter Real plain = 2 "no constraint";
            Real x(unit = "m") "constrained, unbound";
          end Sized;
        end C;
        """;

    [Fact]
    public void Interface_AParametersDefaultIsAValue_NotItsTypeConstraint()
    {
        // An agent reads `default` to answer "what is this set to?" and to write a modification. Handing
        // it "(min=0)=1" answers neither question and does not parse if written back.
        using var host = new TestHost();
        var view = ToolAssert.Ok<ClassInterfaceView>(
            LoadContent(host, ConstrainedPackage).GetClassInterface("C.Sized"));

        var length = view.Parameters.Single(p => p.Name == "length");
        Assert.Equal("1", length.Default);
        Assert.Equal("(min = 0)", length.TypeModification);

        var plain = view.Parameters.Single(p => p.Name == "plain");
        Assert.Equal("2", plain.Default);
        Assert.Null(plain.TypeModification);
    }

    // Arrays in every part of an interface: a vector port inherited from a base, a parameter sized by
    // another, a matrix written on the type and the name at once, and a function's array arguments.
    private const string ArrayPackage = """
        within;
        package A "a"
          connector RealInput = input Real "a signal in";
          partial block MIMO "many in"
            parameter Integer nin = 1 "how many inputs";
            RealInput u[nin] "the inputs";
          end MIMO;
          block Mixer "mixes"
            extends MIMO(nin = 3);
            parameter Real gains[nin] = ones(nin) "a gain each";
            parameter Real k = 1 "a scalar";
            output Real y "the sum";
            Real[2] table[3] "a matrix";
          equation
            y = gains * u;
          end Mixer;
          function scale "scales"
            input Real x[:] "the vector";
            input Real factor "a scalar";
            output Real result[size(x, 1)] "the scaled vector";
          algorithm
            result := factor * x;
          end scale;
        end A;
        """;

    // Everything a class takes from its bases that a user of it configures: replaceable classes,
    // redeclared ones, redeclared components, and the chain of bases itself.
    private const string TemplatePackage = """
        within;
        package T "t"
          package Media "media"
            package Partial "any medium"
            end Partial;
            package Water "water"
              extends Partial;
            end Water;
          end Media;
          package Laws "friction laws"
            model Partial "any law"
            end Partial;
            model Linear "linear"
              extends Partial;
            end Linear;
          end Laws;
          connector Port "a port"
            Real p;
            flow Real m_flow;
          end Port;
          partial model TwoPort "two ports and a medium"
            replaceable package Medium = Media.Partial "the medium";
            Port a;
            Port b;
          end TwoPort;
          model Pipe "a pipe"
            extends TwoPort;
            replaceable model Friction = Laws.Linear "the friction law";
            parameter Real L = 1 "length";
          end Pipe;
          model WaterPipe "a pipe of water"
            extends Pipe(redeclare package Medium = Media.Water);
          end WaterPipe;
          model OwnWater "a pipe that fixes its medium itself"
            extends Pipe;
            redeclare package Medium = Media.Water "water, fixed";
          end OwnWater;
          model Engine "any engine"
          end Engine;
          model Diesel "a diesel"
            extends Engine;
          end Diesel;
          partial model Template "a vehicle template"
            replaceable Engine engine "the engine";
          end Template;
          model Car "a car"
            extends Template(redeclare Diesel engine);
          end Car;
          model Lost "on a base that is not loaded"
            extends Pipe;
            extends Missing.Base;
          end Lost;
        end T;
        """;

    [Fact]
    public void Interface_ListsTheReplaceableClasses_InheritedOnesIncluded()
    {
        // A pipe's parameters are typed Medium.AbsolutePressure and its flow model FlowModel: without the
        // replaceable classes themselves the interface named types it never explained, and the one
        // thing a user of the class configures by redeclaration was missing from it.
        using var host = new TestHost();
        var view = ToolAssert.Ok<ClassInterfaceView>(LoadContent(host, TemplatePackage).GetClassInterface("T.Pipe"));

        var medium = view.ReplaceableClasses!.Single(c => c.Name == "Medium");
        Assert.Equal(
            new ReplaceableClassView("Medium", "package", "Media.Partial", null, "the medium", "T.TwoPort"),
            medium);
        var friction = view.ReplaceableClasses!.Single(c => c.Name == "Friction");
        Assert.Equal(("model", "Laws.Linear", null as string), (friction.ClassType, friction.Type, friction.InheritedFrom));

        // Only the classes a user configures: Pipe's package has others, which are not its interface.
        Assert.Equal(2, view.ReplaceableClasses!.Count);
    }

    [Fact]
    public void Interface_SaysWhatARedeclarationOnTheWayMadeAReplaceableClass()
    {
        using var host = new TestHost();
        var tools = LoadContent(host, TemplatePackage);

        // In an extends clause: the inherited Medium is still listed, and says what it now is.
        var byClause = ToolAssert.Ok<ClassInterfaceView>(tools.GetClassInterface("T.WaterPipe"))
            .ReplaceableClasses!.Single(c => c.Name == "Medium");
        Assert.Equal("T.TwoPort", byClause.InheritedFrom);
        Assert.Equal("T.Media.Water", byClause.RedeclaredTo);

        // In the class's own body: the redeclaration is the member, and it cannot be replaced again.
        var own = ToolAssert.Ok<ClassInterfaceView>(tools.GetClassInterface("T.OwnWater"))
            .ReplaceableClasses!.Single(c => c.Name == "Medium");
        Assert.Null(own.InheritedFrom);
        Assert.Equal("Media.Water", own.Type);
        Assert.False(own.Replaceable);
        Assert.Null(own.RedeclaredTo);

        // Nothing redeclares Pipe's.
        Assert.Null(ToolAssert.Ok<ClassInterfaceView>(tools.GetClassInterface("T.Pipe"))
            .ReplaceableClasses!.Single(c => c.Name == "Medium").RedeclaredTo);
    }

    [Fact]
    public void Interface_SaysWhatARedeclarationOnTheWayMadeAnInheritedComponent()
    {
        using var host = new TestHost();
        var tools = LoadContent(host, TemplatePackage);

        var engine = ToolAssert.Ok<ClassInterfaceView>(tools.GetClassInterface("T.Car"))
            .PublicComponents.Single(m => m.Name == "engine");
        Assert.Equal("Engine", engine.Type);              // as the template declared it
        Assert.Equal("T.Diesel", engine.RedeclaredTo);     // what it is in a Car
        Assert.Equal("T.Template", engine.InheritedFrom);

        Assert.Null(ToolAssert.Ok<ClassInterfaceView>(tools.GetClassInterface("T.Template"))
            .PublicComponents.Single(m => m.Name == "engine").RedeclaredTo);
    }

    [Fact]
    public void Interface_ListsEveryBase_NotOnlyTheClausesItWrites()
    {
        using var host = new TestHost();
        var tools = LoadContent(host, TemplatePackage);

        var waterPipe = ToolAssert.Ok<ClassInterfaceView>(tools.GetClassInterface("T.WaterPipe"));
        Assert.Equal(["Pipe"], waterPipe.Extends);                 // as written
        Assert.Equal(["T.Pipe", "T.TwoPort"], waterPipe.Bases);     // all of them, nearest first
        Assert.Null(waterPipe.UnloadedBases);

        // A base that does not resolve is named, so the chain does not read as complete.
        var lost = ToolAssert.Ok<ClassInterfaceView>(tools.GetClassInterface("T.Lost"));
        Assert.Equal(["T.Pipe", "T.TwoPort"], lost.Bases);
        Assert.Equal(["Missing.Base, extended by T.Lost"], lost.UnloadedBases);

        // A class with none has none.
        Assert.Null(ToolAssert.Ok<ClassInterfaceView>(tools.GetClassInterface("T.TwoPort")).Bases);
    }

    [Fact]
    public void Interface_IncludeInheritedFalse_LeavesOutInheritedReplaceableClasses_ButStillNamesTheBases()
    {
        using var host = new TestHost();
        var view = ToolAssert.Ok<ClassInterfaceView>(
            LoadContent(host, TemplatePackage).GetClassInterface("T.Pipe", includeInherited: false));

        Assert.Equal(["Friction"], view.ReplaceableClasses!.Select(c => c.Name));
        Assert.Empty(view.Connectors);
        Assert.Equal(["T.TwoPort"], view.Bases);
    }

    [Fact]
    public void Interface_ReportsDimensions()
    {
        // An agent told only "u: RealInput" connects it as a scalar, and one told "gains: Real" sets it
        // to a number. The elements view has said `[nin]` since the dimensions were first read; the
        // interface view, which is the one an agent reads to USE a class, dropped them.
        using var host = new TestHost();
        var tools = LoadContent(host, ArrayPackage);
        var view = ToolAssert.Ok<ClassInterfaceView>(tools.GetClassInterface("A.Mixer"));

        var u = view.Connectors.Single(c => c.Name == "u");
        Assert.Equal("[nin]", u.ArraySubscripts);      // as written, in the base that declared it
        Assert.Equal("A.MIMO", u.InheritedFrom);
        Assert.Null(view.Connectors.Single(c => c.Name == "y").ArraySubscripts);

        Assert.Equal("[nin]", view.Parameters.Single(p => p.Name == "gains").ArraySubscripts);
        Assert.Null(view.Parameters.Single(p => p.Name == "k").ArraySubscripts);
        Assert.Null(view.Parameters.Single(p => p.Name == "nin").ArraySubscripts);

        Assert.Equal("[3, 2]", view.PublicComponents.Single(m => m.Name == "table").ArraySubscripts);

        var signature = ToolAssert.Ok<ClassInterfaceView>(tools.GetClassInterface("A.scale")).FunctionSignature!;
        Assert.Equal("[:]", signature.Inputs.Single(i => i.Name == "x").ArraySubscripts);
        Assert.Null(signature.Inputs.Single(i => i.Name == "factor").ArraySubscripts);
        Assert.Equal("[size(x, 1)]", Assert.Single(signature.Outputs).ArraySubscripts);
    }

    // What a static unit check reads off an instance: its dimensions, what it redeclares, and the
    // base and unit a nested type alias names.
    private const string RedeclaringPackage = """
        within;
        package R "r"
          type Torque = Real(unit = "N.m") "a torque";
          model Pipe "a pipe"
            replaceable package Medium = R "the medium";
            parameter Real L = 1;
          end Pipe;
          model User "uses a pipe"
            Pipe pipe(redeclare package Medium = R(x = 1), L = 2);
            Real[2] t[3];
          end User;
        end R;
        """;

    [Fact]
    public void ListElements_ReportsDimensionsAndRedeclarations()
    {
        using var host = new TestHost();
        var result = ToolAssert.Ok<ClassElementsResult>(
            LoadContent(host, RedeclaringPackage).ListClassElements("R.User"));

        var pipe = result.Elements.Single(e => e.Name == "pipe");
        var medium = Assert.Single(pipe.Redeclarations!);
        Assert.Equal("Medium", medium.Key);
        Assert.Equal(new RedeclarationView("package", "R", "(x = 1)", null), medium.Value);
        Assert.Null(pipe.ArraySubscripts);

        var t = result.Elements.Single(e => e.Name == "t");
        Assert.Equal("[3, 2]", t.ArraySubscripts);
        Assert.Null(t.Redeclarations);
    }

    [Fact]
    public void ListElements_ANestedShortClassNamesItsBase()
    {
        using var host = new TestHost();
        var result = ToolAssert.Ok<ClassElementsResult>(
            LoadContent(host, RedeclaringPackage).ListClassElements("R"));

        var torque = result.Elements.Single(e => e.Name == "Torque");
        Assert.Equal("class", torque.Kind);
        Assert.Equal("Real", torque.Type);
        Assert.Equal("(unit = \"N.m\")", torque.TypeModification);

        // A long nested class names no base.
        Assert.Null(result.Elements.Single(e => e.Name == "Pipe").Type);
    }

    [Fact]
    public void ListElements_ReportsTheBindingAndTheTypeModificationApart()
    {
        using var host = new TestHost();
        var result = ToolAssert.Ok<ClassElementsResult>(
            LoadContent(host, ConstrainedPackage).ListClassElements("C.Sized"));

        var length = result.Elements.Single(e => e.Name == "length");
        Assert.Equal("1", length.Default);
        Assert.Equal("(min = 0)", length.TypeModification);

        // Constrained but bound to nothing: it has no default at all, which is a different answer from
        // "its default is (unit=\"m\")".
        var x = result.Elements.Single(e => e.Name == "x");
        Assert.Null(x.Default);
        Assert.Equal("(unit = \"m\")", x.TypeModification);
    }

    [Fact]
    public void Interface_ParametersConnectorsExtendsDescription()
    {
        using var host = new TestHost();
        var view = ToolAssert.Ok<ClassInterfaceView>(Load(host).GetClassInterface("P.Comp"));

        Assert.Equal("a component model", view.Description);
        Assert.Contains("P.Base", view.Extends);

        var k = Assert.Single(view.Parameters);
        Assert.Equal("k", k.Name);
        Assert.Equal("2", k.Default);

        // 'u' is a causal signal connector; 'flange' is a physical connector (type resolves to a connector).
        var u = view.Connectors.Single(c => c.Name == "u");
        Assert.Equal("input", u.Causality);
        Assert.False(u.TypeIsConnector);

        var flange = view.Connectors.Single(c => c.Name == "flange");
        Assert.True(flange.TypeIsConnector);
        Assert.Null(flange.Causality);

        // 'internal' is a plain public component (neither parameter nor connector).
        Assert.Contains(view.PublicComponents, m => m.Name == "internal");
        Assert.Null(view.FunctionSignature);

        // 'b' is inherited from the P.Base base class.
        Assert.Contains(view.PublicComponents, m => m.Name == "b" && m.InheritedFrom == "P.Base");
    }

    [Fact]
    public void Interface_IncludesInheritedConnectorsAndParameters()
    {
        using var host = new TestHost();
        var view = ToolAssert.Ok<ClassInterfaceView>(LoadContent(host, InheritancePackage).GetClassInterface("I.Integrator"));

        // u, y and k are all declared in the base Gain, not in Integrator itself.
        var u = view.Connectors.Single(c => c.Name == "u");
        Assert.Equal("I.Gain", u.InheritedFrom);
        Assert.True(u.TypeIsConnector);
        Assert.Contains(view.Connectors, c => c.Name == "y" && c.InheritedFrom == "I.Gain");

        var k = view.Parameters.Single(p => p.Name == "k");
        Assert.Equal("I.Gain", k.InheritedFrom);
        Assert.Equal("1", k.Default);
    }

    [Fact]
    public void Interface_ExtendsModifierOverridesInheritedDefault()
    {
        using var host = new TestHost();
        // Amplifier: extends Gain(k = 10) -> the effective default for the inherited k is 10, not the base's 1.
        var view = ToolAssert.Ok<ClassInterfaceView>(LoadContent(host, InheritancePackage).GetClassInterface("I.Amplifier"));

        var k = view.Parameters.Single(p => p.Name == "k");
        Assert.Equal("10", k.Default);
        Assert.Equal("I.Gain", k.InheritedFrom);
        // ...and the 10 is written in Amplifier, which is where an expression there would resolve.
        Assert.Equal("I.Amplifier", k.ModifiedIn);
    }

    [Fact]
    public void Elements_SayWhichClasssModificationSetADefault()
    {
        using var host = new TestHost();
        var tools = LoadContent(host, InheritancePackage);

        var amplified = ToolAssert.Ok<ClassElementsResult>(tools.ListClassElements("I.Amplifier"))
            .Elements.Single(e => e.Name == "k");
        var own = ToolAssert.Ok<ClassElementsResult>(tools.ListClassElements("I.Integrator"))
            .Elements.Single(e => e.Name == "k");

        Assert.Equal("I.Amplifier", amplified.ModifiedIn);
        Assert.Null(own.ModifiedIn);   // the declaration's own binding
    }

    [Fact]
    public void Interface_IncludeInheritedFalse_OwnOnly()
    {
        using var host = new TestHost();
        var view = ToolAssert.Ok<ClassInterfaceView>(
            LoadContent(host, InheritancePackage).GetClassInterface("I.Overridden", includeInherited: false));

        Assert.Empty(view.Connectors);                        // u/y come from the base, now excluded
        var k = view.Parameters.Single(p => p.Name == "k");   // own parameter remains
        Assert.Equal("99", k.Default);
        Assert.Null(k.InheritedFrom);
    }

    [Fact]
    public void Interface_DerivedParameterShadowsInherited()
    {
        using var host = new TestHost();
        // Overridden redeclares 'k' (=99), shadowing the inherited Gain.k (=1): exactly one k, the own one.
        var view = ToolAssert.Ok<ClassInterfaceView>(LoadContent(host, InheritancePackage).GetClassInterface("I.Overridden"));
        var k = view.Parameters.Single(p => p.Name == "k");
        Assert.Null(k.InheritedFrom);
        Assert.Equal("99", k.Default);
    }

    [Fact]
    public void ListElements_SurfacesLeadingComments()
    {
        const string pkg = """
            within;
            package K "k"
              model M
                // gain used by the controller
                parameter Real k = 1;
                Real x;
              end M;
            end K;
            """;
        using var host = new TestHost();
        var res = ToolAssert.Ok<ClassElementsResult>(LoadContent(host, pkg).ListClassElements("K.M"));
        var k = res.Elements.Single(e => e.Name == "k");
        Assert.Contains("// gain used by the controller", k.LeadingComments);
        Assert.Empty(res.Elements.Single(e => e.Name == "x").LeadingComments);
    }

    [Fact]
    public void ListElements_IncludesInheritedWithOrigin()
    {
        using var host = new TestHost();
        var tools = LoadContent(host, InheritancePackage);

        var withInherited = ToolAssert.Ok<ClassElementsResult>(tools.ListClassElements("I.Overridden"));
        Assert.Contains(withInherited.Elements, e => e.Name == "u" && e.InheritedFrom == "I.Gain");

        var ownOnly = ToolAssert.Ok<ClassElementsResult>(tools.ListClassElements("I.Overridden", includeInherited: false));
        Assert.DoesNotContain(ownOnly.Elements, e => e.Name == "u");
        Assert.Contains(ownOnly.Elements, e => e.Name == "k" && e.InheritedFrom == null); // own parameter
    }

    [Fact]
    public void Interface_FunctionSignature()
    {
        using var host = new TestHost();
        var view = ToolAssert.Ok<ClassInterfaceView>(Load(host).GetClassInterface("P.add"));

        Assert.NotNull(view.FunctionSignature);
        Assert.Equal(new[] { "a", "b" }, view.FunctionSignature!.Inputs.Select(i => i.Name).ToArray());
        Assert.Equal(new[] { "c" }, view.FunctionSignature.Outputs.Select(o => o.Name).ToArray());
        // Function args are not also reported as connectors/parameters.
        Assert.Empty(view.Connectors);
        Assert.Empty(view.Parameters);
    }

    [Fact]
    public void ListElements_PublicByDefault_ProtectedOnRequest()
    {
        using var host = new TestHost();
        var tools = Load(host);

        var pub = ToolAssert.Ok<ClassElementsResult>(tools.ListClassElements("P.Comp"));
        Assert.DoesNotContain(pub.Elements, e => e.Name == "hidden");
        Assert.Contains(pub.Elements, e => e.Kind == "extends" && e.Name == "P.Base");
        Assert.Contains(pub.Elements, e => e.Name == "k" && e.Variability == "parameter");

        var all = ToolAssert.Ok<ClassElementsResult>(tools.ListClassElements("P.Comp", includeProtected: true));
        var hidden = all.Elements.Single(e => e.Name == "hidden");
        Assert.Equal("protected", hidden.Visibility);
    }

    [Fact]
    public void Documentation_IsMarkdownByDefault_HtmlIsRaw()
    {
        using var host = new TestHost();
        var tools = Load(host);

        var markdown = ToolAssert.Ok<ClassDocumentationResult>(tools.GetClassDocumentation("P.add"));
        Assert.Equal("markdown", markdown.Format);
        Assert.Equal("adds two reals", markdown.Description);
        Assert.Equal("Add two reals", markdown.Info);

        var html = ToolAssert.Ok<ClassDocumentationResult>(tools.GetClassDocumentation("P.add", format: "html"));
        Assert.Contains("<html><p>Add two reals</p></html>", html.Info);
        Assert.Contains("created", html.Revisions);
    }

    [Fact]
    public void Validate_ReportsUnresolved_SkipsResolvedAndPredefined()
    {
        using var host = new TestHost();
        var tools = Load(host);

        // Comp references only resolvable/predefined types -> nothing unresolved.
        var comp = ToolAssert.Ok<ReferenceValidationResult>(tools.ValidateClassReferences("P.Comp"));
        Assert.Equal(0, comp.UnresolvedCount);

        // Bad references two non-existent classes.
        var bad = ToolAssert.Ok<ReferenceValidationResult>(tools.ValidateClassReferences("P.Bad"));
        Assert.Equal(2, bad.UnresolvedCount);
        Assert.Contains(bad.Unresolved, u => u.Name == "NonExistent.Thing" && u.Kind == "component-type");
        Assert.Contains(bad.Unresolved, u => u.Name == "Missing.Base" && u.Kind == "extends");
    }

    [Fact]
    public void Validate_InheritedNestedType_NotFlagged()
    {
        const string pkg = """
            within;
            package V "v"
              partial model Base
                type Voltage = Real;
                Voltage v;
              end Base;
              model Derived
                extends Base;
                Voltage v2;
                Nonexistent n;
              end Derived;
            end V;
            """;
        using var host = new TestHost();
        var view = LoadContent(host, pkg);

        var res = ToolAssert.Ok<ReferenceValidationResult>(view.ValidateClassReferences("V.Derived"));
        // 'Voltage' is inherited from Base (its nested type) -> not flagged; only 'Nonexistent' is unresolved.
        Assert.DoesNotContain(res.Unresolved, u => u.Name == "Voltage");
        Assert.Contains(res.Unresolved, u => u.Name == "Nonexistent");
    }

    [Fact]
    public void Behavior_OwnNotMerged_BasesGivenUnderTheirIds()
    {
        const string pkg = """
            within;
            package B "b"
              partial model Base
                Real e;
              equation
                e = 1;
              end Base;
              model Der
                extends Base;
                Real d;
              equation
                d = 2*time;
              end Der;
            end B;
            """;
        using var host = new TestHost();
        var view = LoadContent(host, pkg);

        var res = ToolAssert.Ok<ClassBehaviorResult>(view.GetClassBehavior("B.Der"));
        Assert.Contains(res.Equations, e => e.Text == "d = 2*time");
        Assert.DoesNotContain(res.Equations, e => e.Text.Contains("e = 1")); // inherited behavior NOT merged
        var b = Assert.Single(res.BasesWithBehavior);                       // given under the base instead
        Assert.Equal("B.Base", b.ClassId);
        Assert.Equal(["e = 1"], b.Equations!.Select(e => e.Text));
    }

    [Fact]
    public void Views_MissingClass_Error()
    {
        using var host = new TestHost();
        var tools = Load(host);
        Assert.IsType<ToolError>(tools.GetClassInterface("P.Nope"));
        Assert.IsType<ToolError>(tools.ListClassElements("P.Nope"));
        Assert.IsType<ToolError>(tools.GetClassDocumentation("P.Nope"));
        Assert.IsType<ToolError>(tools.ValidateClassReferences("P.Nope"));
    }
}
