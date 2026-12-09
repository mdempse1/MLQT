using MLQT.McpServer.Dtos;
using MLQT.McpServer.Tools;

namespace MLQT.McpServer.Tests;

/// <summary>
/// <c>mlqt_edit_class</c>: the replace operation, the element operations it hands to the tools that do
/// them, and the promise that a failed operation leaves the file as it was.
/// </summary>
public class EditClassToolsTests
{
    private const string Package = """
        within;
        package P "p"
          block Lag "a first order lag"
            parameter Real T = 0.1 "time constant";
            input Real u;
            output Real y;
          equation
            T*der(y) = u - y;
          end Lag;
          model M "m"
            parameter Real k = 1 "gain";
            Real a;
          equation
            a = k;
          end M;
        end P;
        """;

    private static EditClassTools Load(TestHost h, string? source = null)
    {
        // A raw string literal carries the .cs file's own line endings, which differ between checkouts;
        // the tests that care about line endings build the ones they want from this.
        var dir = h.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = source ?? Lf(Package) });
        h.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();
        return Tools(h);
    }

    private static string Lf(string text) => text.Replace("\r\n", "\n");

    private static EditClassTools Tools(TestHost h) =>
        new(h.Libraries, h.Repositories, h.CustomDictionary, h.DictionaryManager, h.Resources, h.Session);

    private static string Source(TestHost h, string id) => h.Libraries.GetModelById(id)!.Definition.ModelicaCode!;

    private static string FileText(TestHost h, string id) =>
        File.ReadAllText(h.Libraries.CombinedGraph.GetNode<ModelicaGraph.DataTypes.FileNode>(
            h.Libraries.GetModelById(id)!.ContainingFileId!)!.FilePath);

    // Every write goes through ModelicaFileEncoding, which ends a file with a newline, so a file restored
    // by a rollback is the text as the funnel writes it - which for a real .mo file is the text itself.
    private static string Written(string before) => ModelicaParser.Helpers.ModelicaFileEncoding.EnsureFinalNewline(before);

    private static ClassEditOperation Replace(string old, string @new) => new() { Op = "replace", Old = old, New = @new };

    [Fact]
    public async Task Replace_ChangesTheOneOccurrence_AndKeepsTheRest()
    {
        using var host = new TestHost();
        var res = ToolAssert.Ok<EditClassResult>(await Load(host).EditClass("P.Lag",
            [Replace("T*der(y) = u - y;", "T*der(y) = k*u - y;"),
             Replace("parameter Real T = 0.1 \"time constant\";",
                     "parameter Real T = 0.25 \"time constant\";\n    parameter Real k = 1 \"gain applied to the input\";")]));

        Assert.Equal(2, res.OperationsApplied);
        Assert.False(res.PreviewOnly);
        var src = Source(host, "P.Lag");
        Assert.Contains("T*der(y) = k*u - y;", src);
        Assert.Contains("parameter Real T = 0.25", src);
        Assert.Contains("parameter Real k = 1 \"gain applied to the input\";", src);
        Assert.Contains("a = k;", Source(host, "P.M")); // the other class in the file is untouched
    }

    [Fact]
    public async Task Replace_MatchesWhicheverLineEndingsTheCallerUsed()
    {
        // An agent's text has line feeds; the file may have carriage returns too. Both must match the
        // same source, or a correct patch fails depending on how the library was checked out.
        using var host = new TestHost();
        var crlf = Package.Replace("\r\n", "\n").Replace("\n", "\r\n");
        var tools = Load(host, crlf);

        ToolAssert.Ok<EditClassResult>(await tools.EditClass("P.Lag",
            [Replace("    output Real y;\n  equation", "    output Real y;\n    Real e;\n  equation")]));

        var text = FileText(host, "P.Lag");
        Assert.Contains("Real e;\r\n", text);
        Assert.DoesNotMatch("(?<!\r)\n", text); // no bare line feed slipped in
    }

    [Fact]
    public async Task Replace_RefusesTextThatIsNotThere_AndSaysHowToCopyIt()
    {
        using var host = new TestHost();
        var before = FileText2(host);
        // Not there even ignoring white space - the class says `u - y`, which spacing alone once made a miss.
        var err = Assert.IsType<ToolError>(await Tools(host).EditClass("P.Lag", [Replace("T*der(y)=u+y;", "x")]));

        Assert.Contains("not in 'P.Lag'", err.Error);
        Assert.Contains("includeAnnotations=true", err.Error);
        Assert.Contains("Nothing was changed", err.Error);
        Assert.Equal(before, FileText(host, "P.Lag"));

        string FileText2(TestHost h) { Load(h); return FileText(h, "P.Lag"); }
    }

    /// <summary>
    /// An exception no operation expected - thrown here by the reload after the file was written - is
    /// answered with what it was and which operation, and the file is put back. It reached the agent as
    /// "An error occurred invoking 'mlqt_edit_class'" alone (a 2026-12 session's report).
    /// </summary>
    [Fact]
    public async Task AnUnexpectedException_IsReported_AndTheFileIsPutBack()
    {
        using var host = new TestHost();
        Load(host);
        var before = FileText(host, "P.Lag");
        var throwing = ThrowingReload.Wrap(host.Libraries);
        var tools = new EditClassTools(throwing, host.Repositories, host.CustomDictionary, host.DictionaryManager, host.Resources, host.Session);

        var err = Assert.IsType<ToolError>(await tools.EditClass("P.Lag",
            [Replace("T*der(y) = u - y;", "T*der(y) = 2*u - y;")]));

        Assert.Contains("Operation 0 (replace) failed inside MLQT", err.Error);
        Assert.Contains("InvalidOperationException", err.Error);
        Assert.Contains("the reload broke", err.Error);
        Assert.Contains("Nothing was changed", err.Error);
        Assert.Equal(Written(before), FileText(host, "P.Lag"));
    }

    /// <summary>The session's libraries, but the first reload of a file throws.</summary>
    public class ThrowingReload : System.Reflection.DispatchProxy
    {
        private MLQT.Services.Interfaces.ILibraryDataService _inner = null!;
        private bool _thrown;

        public static MLQT.Services.Interfaces.ILibraryDataService Wrap(MLQT.Services.Interfaces.ILibraryDataService inner)
        {
            var proxy = Create<MLQT.Services.Interfaces.ILibraryDataService, ThrowingReload>();
            ((ThrowingReload)(object)proxy)._inner = inner;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(MLQT.Services.Interfaces.ILibraryDataService.ReloadFileAsync) && !_thrown)
            {
                _thrown = true;
                throw new InvalidOperationException("the reload broke");
            }
            try
            {
                return method.Invoke(_inner, args);
            }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
        }
    }

    [Fact]
    public async Task Replace_RefusesTextThatOccursMoreThanOnce()
    {
        using var host = new TestHost();
        var err = Assert.IsType<ToolError>(await Load(host).EditClass("P.Lag", [Replace("Real", "Integer")]));
        Assert.Contains("occurs 3 times", err.Error);
        Assert.Contains("all=true", err.Error);
    }

    /// <summary>
    /// A replace of text an earlier operation in the same call changed says so (B533). The call is all
    /// or none, and set_component_placement rewrites the Lines of the component it moves, so a replace of
    /// one of them later in the call failed with only "not in the class" - text the agent could see there.
    /// </summary>
    [Fact]
    public async Task AReplace_OfTextAnEarlierOperationChanged_SaysWhichOne()
    {
        using var host = new TestHost();
        var err = Assert.IsType<ToolError>(await Load(host).EditClass("P.Lag",
            [Replace("u - y;", "u - 2*y;"), Replace("T*der(y) = u - y;", "T*der(y) = u;")]));

        Assert.Contains("Operation 1 (replace) failed", err.Error);
        Assert.Contains("an earlier operation (replace) changed it", err.Error);
        Assert.Contains("Put the replace before it", err.Error);
        Assert.Contains("Nothing was changed", err.Error);

        // Text that was never there gets no such guess; nor does a first operation.
        var never = Assert.IsType<ToolError>(await Tools(host).EditClass("P.Lag",
            [Replace("u - y;", "u - 2*y;"), Replace("y = 3*u;", "y = u;")]));
        Assert.DoesNotContain("earlier operation", never.Error);
        Assert.DoesNotContain("earlier operation", Assert.IsType<ToolError>(
            await Tools(host).EditClass("P.Lag", [Replace("T*der(y)=u+y;", "x")])).Error);
    }

    [Fact]
    public void AReplaceAfterAPlacement_IsToldThePlacementReroutesItsLines()
    {
        var ops = new List<ClassEditOperation>
        {
            new() { Op = "set_component_placement", Name = "gain" },
            Replace("Line(points={{0,0},{10,0}})", "Line(points={{0,0},{20,0}})"),
        };
        const string error = "The text to replace is not in 'P.M', even ignoring differences in white space.";

        var hint = EditClassTools.RewrittenEarlier(1, ops, "connect(a.y, b.u) annotation (Line(points={{0,0},{10,0}}));", error);

        Assert.Contains("(set_component_placement)", hint);
        Assert.Contains("re-routes the connection lines of the component it moves", hint);
        // Occurring twice is not something an earlier operation did.
        Assert.Empty(EditClassTools.RewrittenEarlier(1, ops, "Line(points={{0,0},{10,0}})", "The text to replace occurs 2 times"));
    }

    // ---- all=true: every occurrence ------------------------------------------------------------
    //
    // A name used throughout a class was renamed with a shell sed in the Dymola scenario, because
    // replace refused text that occurs twice.

    private static ClassEditOperation ReplaceAll(string old, string @new) =>
        new() { Op = "replace", Old = old, New = @new, All = true };

    [Fact]
    public async Task ReplaceAll_ChangesEveryOccurrence_AndSaysHowMany()
    {
        using var host = new TestHost();
        var res = ToolAssert.Ok<EditClassResult>(await Load(host).EditClass("P.Lag", [ReplaceAll("T", "Tau")]));

        var src = Source(host, "P.Lag");
        Assert.Contains("parameter Real Tau = 0.1", src);
        Assert.Contains("Tau*der(y) = u - y;", src);
        Assert.DoesNotContain("T*der", src);
        Assert.Equal("Operation 0: Replaced 2 occurrences.", Assert.Single(res.Notes));
        Assert.Contains("parameter Real k = 1", Source(host, "P.M"));   // only the class named
    }

    [Fact]
    public async Task ReplaceAll_OfTextThatOccursOnce_IsAnOrdinaryReplace()
    {
        using var host = new TestHost();
        var res = ToolAssert.Ok<EditClassResult>(await Load(host).EditClass("P.Lag", [ReplaceAll("u - y", "u - 2*y")]));

        Assert.Contains("T*der(y) = u - 2*y;", Source(host, "P.Lag"));
        Assert.Equal("Operation 0: Replaced 1 occurrence.", Assert.Single(res.Notes));
    }

    [Fact]
    public async Task ReplaceAll_StillRefusesTextThatIsNotThere()
    {
        using var host = new TestHost();
        var err = Assert.IsType<ToolError>(await Load(host).EditClass("P.Lag", [ReplaceAll("Boolean", "Integer")]));

        Assert.Contains("not in 'P.Lag'", err.Error);
    }

    [Fact]
    public async Task ReplaceAll_IsParseChecked_AndWritesNothingThatWouldNotParse()
    {
        using var host = new TestHost();
        var tools = Load(host);
        var before = FileText(host, "P.Lag");

        var err = Assert.IsType<ToolError>(await tools.EditClass("P.Lag", [ReplaceAll("Real", "Real(")]));

        Assert.Contains("Nothing was changed", err.Error);
        Assert.Equal(before, FileText(host, "P.Lag"));
    }

    [Fact]
    public async Task ReplaceAll_StillRefusesToRenameTheClass()
    {
        using var host = new TestHost();
        var err = Assert.IsType<ToolError>(await Load(host).EditClass("P.Lag", [ReplaceAll("Lag", "Delay")]));

        Assert.Contains("mlqt_refactor_class's rename", err.Error);
    }

    [Fact]
    public async Task Replace_RefusesToRenameTheClass()
    {
        using var host = new TestHost();
        var err = Assert.IsType<ToolError>(await Load(host).EditClass("P.Lag",
            [Replace("block Lag \"a first order lag\"", "block Delay \"a first order lag\""),]));
        Assert.Contains("mlqt_refactor_class's rename", err.Error);
        Assert.Contains("block Lag", Source(host, "P.Lag"));
    }

    [Fact]
    public async Task Replace_RefusesAResultThatDoesNotParse()
    {
        using var host = new TestHost();
        var tools = Load(host);
        var before = FileText(host, "P.Lag");

        var err = Assert.IsType<ToolError>(await tools.EditClass("P.Lag", [Replace("u - y;", "u - ;")]));

        Assert.Contains("unparseable", err.Error);
        Assert.Equal(before, FileText(host, "P.Lag"));
    }

    [Fact]
    public async Task ElementOperations_AreDoneByTheToolsOfTheSameName()
    {
        using var host = new TestHost();
        var res = ToolAssert.Ok<EditClassResult>(await Load(host).EditClass("P.M",
        [
            new() { Op = "add_component", Type = "Real", Name = "b", Modifier = "= 2", Description = "bee" },
            new() { Op = "set_component_modifier", Name = "k", Modifier = "3" },
            new() { Op = "add_equation", Equation = "b = 2*a" },
            new() { Op = "set_class_description", Description = "the model" },
            new() { Op = "mlqt_set_component_description", Name = "a", Description = "the a" },
        ]));

        Assert.Equal(5, res.OperationsApplied);
        var src = Source(host, "P.M");
        Assert.Contains("model M \"the model\"", src);
        Assert.Contains("Real b = 2 \"bee\";", src);
        Assert.Contains("parameter Real k = 3", src);
        Assert.Contains("b = 2*a;", src);
        Assert.Contains("Real a \"the a\";", src);
    }

    [Fact]
    public async Task AFailedOperation_LeavesTheFileAsItWas()
    {
        using var host = new TestHost();
        var tools = Load(host);
        var before = FileText(host, "P.M");

        var err = Assert.IsType<ToolError>(await tools.EditClass("P.M",
        [
            Replace("a = k;", "a = 2*k;"),
            new() { Op = "remove_component", Name = "nothere" },
        ]));

        Assert.Contains("Operation 1 (remove_component) failed", err.Error);
        Assert.Equal(Written(before), FileText(host, "P.M"));
        Assert.Contains("a = k;", Source(host, "P.M"));
    }

    [Fact]
    public async Task Preview_ReturnsTheFile_AndKeepsNothing()
    {
        using var host = new TestHost();
        var tools = Load(host);
        var before = FileText(host, "P.M");

        var res = ToolAssert.Ok<EditClassResult>(await tools.EditClass("P.M", [Replace("a = k;", "a = 2*k;")], preview: true));

        Assert.True(res.PreviewOnly);
        Assert.Contains("a = 2*k;", res.NewFileContent);
        Assert.Equal(Written(before), FileText(host, "P.M"));
    }

    [Fact]
    public async Task AMissingField_IsReportedBeforeAnythingIsWritten_NamingWhatTheOpTakes()
    {
        using var host = new TestHost();
        var tools = Load(host);
        var before = FileText(host, "P.M");

        var err = Assert.IsType<ToolError>(await tools.EditClass("P.M",
        [
            Replace("a = k;", "a = 2*k;"),
            new() { Op = "add_connection", PortA = "x.y" },
        ]));

        Assert.Contains("Operation 1 (add_connection) needs portB", err.Error);
        Assert.Contains("It takes: portA, portB", err.Error);
        Assert.Equal(before, FileText(host, "P.M"));
    }

    [Fact]
    public async Task AnUnknownOperation_IsRefused_ListingTheValidOnes()
    {
        using var host = new TestHost();
        var err = Assert.IsType<ToolError>(await Load(host).EditClass("P.M", [new() { Op = "rename" }]));
        Assert.Contains("unknown op 'rename'", err.Error);
        Assert.Contains("replace", err.Error);
    }

    // route_connections needs nothing: given no fields it mends every line that breaks a rule.
    public static TheoryData<string> AllOperations =>
        [.. EditClassTools.Operations.Where(o => !o.Value.All(f => f.EndsWith('?'))).Select(o => o.Key)];

    [Theory]
    [MemberData(nameof(AllOperations))]
    public async Task EveryOperation_GivenNoFields_SaysWhichItNeeds(string op)
    {
        using var host = new TestHost();
        var err = Assert.IsType<ToolError>(await Load(host).EditClass("P.M", [new() { Op = op }]));
        Assert.Contains($"Operation 0 ({op}) needs ", err.Error);
        Assert.Contains("It takes: " + string.Join(", ", EditClassTools.Operations[op]), err.Error);
    }

    [Fact]
    public async Task DocumentationSuppressionAndSpellingOperations_AreDoneByTheirTools()
    {
        using var host = new TestHost();
        var res = ToolAssert.Ok<EditClassResult>(await Load(host).EditClass("P.M",
        [
            new() { Op = "set_class_documentation", Info = "<html><p>The modell.</p></html>" },
            new() { Op = "correct_spelling", Word = "modell", NewWord = "model" },
            new() { Op = "accept_spelling", Word = "Zorbit", Reason = "a name" },
            new() { Op = "suppress_rule", RuleId = "MLQT.Doc.ParameterDescription", Component = "k", Reason = "test" },
        ], preview: true));

        Assert.Equal(4, res.OperationsApplied);
        var text = res.NewFileContent!;
        Assert.Contains("<p>The model.</p>", text);
        Assert.Contains("spelling=\"Zorbit\"", text);
        Assert.Contains("MLQT.Doc.ParameterDescription", text);
    }

    // An extends clause, an import and an algorithm statement are replace edits since B503 step 4; their
    // own operations were never called in any recorded run.
    [Theory]
    [InlineData("add_extends")]
    [InlineData("add_import")]
    [InlineData("add_statement")]
    public async Task TheRetiredTextInsertions_AreUnknownOperations(string op)
    {
        using var host = new TestHost();
        var err = Assert.IsType<ToolError>(await Load(host).EditClass("P.M", [new() { Op = op }]));
        Assert.Contains($"unknown op '{op}'", err.Error);
    }

    [Fact]
    public async Task ConnectionAndPlacementOperations_AreDoneByTheirTools()
    {
        const string wired = """
            within;
            package W "w"
              connector Pin "a pin"
                Real v;
                flow Real i;
              end Pin;
              model Part "a part"
                Pin p;
                Pin n;
              equation
                p.i + n.i = 0;
              end Part;
              model Sys "a system"
                Part a;
                Part b;
              equation
                connect(a.n, b.p);
              end Sys;
            end W;
            """;
        using var host = new TestHost();
        var res = ToolAssert.Ok<EditClassResult>(await Load(host, Lf(wired)).EditClass("W.Sys",
        [
            new() { Op = "remove_connection", PortA = "a.n", PortB = "b.p" },
            new() { Op = "add_connection", PortA = "b.n", PortB = "a.p" },
            new() { Op = "set_component_placement", Name = "a", X1 = -40, Y1 = -10, X2 = -20, Y2 = 10 },
        ], preview: true));

        var text = res.NewFileContent!;
        Assert.DoesNotContain("connect(a.n, b.p)", text);
        Assert.Contains("connect(b.n, a.p)", text);
        Assert.Contains("extent={{-40,-10},{-20,10}}", text.Replace(" ", ""));
    }

    /// <summary>
    /// Wiring a bus is one add_connection per signal, and each said the bus was expandable, so the answer
    /// carried the same note once per signal. It is said once for each bus a call connects to.
    /// </summary>
    [Fact]
    public async Task SignalsConnectedToOneExpandableBus_AreNotedOncePerCall_AndEachBusOnce()
    {
        const string bus = """
            within;
            package B "b"
              connector RealOutput = output Real;
              block Source "src"
                RealOutput y1;
                RealOutput y2;
                RealOutput y3;
              end Source;
              expandable connector Bus
              end Bus;
              model Sys "a system"
                Bus bus;
                Bus otherBus;
                Source source1;
              end Sys;
            end B;
            """;
        using var host = new TestHost();
        var tools = Load(host, Lf(bus));

        var res = ToolAssert.Ok<EditClassResult>(await tools.EditClass("B.Sys",
        [
            new() { Op = "add_connection", PortA = "bus.speed", PortB = "source1.y1" },
            new() { Op = "add_connection", PortA = "bus.torque", PortB = "source1.y2" },
            new() { Op = "add_connection", PortA = "otherBus.power", PortB = "source1.y3" },
        ]));

        Assert.Equal(2, res.Notes.Count(n => n.Contains("expandable connector", StringComparison.Ordinal)));
        Assert.Contains(res.Notes, n => n.StartsWith("Operation 0:", StringComparison.Ordinal) && n.Contains("'bus' is an expandable"));
        Assert.Contains(res.Notes, n => n.StartsWith("Operation 2:", StringComparison.Ordinal) && n.Contains("'otherBus' is an expandable"));
        Assert.Contains("connect(bus.torque, source1.y2);", Source(host, "B.Sys"));

        // The next call is told again: the note is about this answer's connections.
        var again = ToolAssert.Ok<EditClassResult>(await tools.EditClass("B.Sys",
            [new() { Op = "add_connection", PortA = "bus.gear", PortB = "source1.y3" }]));
        Assert.Contains(again.Notes, n => n.Contains("'bus' is an expandable"));
    }

    [Fact]
    public async Task AReadOnlyOrMissingClass_IsRefusedBeforeTheOperationsAreRead()
    {
        using var host = new TestHost();
        var err = Assert.IsType<ToolError>(await Load(host).EditClass("P.Nope", [Replace("a", "b")]));
        Assert.Contains("P.Nope", err.Error);

        var empty = Assert.IsType<ToolError>(await Tools(host).EditClass("P.M", []));
        Assert.Contains("non-empty", empty.Error);
    }

    [Fact]
    public async Task Replace_WithNothingToChange_IsRefused()
    {
        using var host = new TestHost();
        var err = Assert.IsType<ToolError>(await Load(host).EditClass("P.M", [Replace("a = k;", "a = k;")]));
        Assert.Contains("the same", err.Error);
    }

    [Fact]
    public void EveryOperationIsHandledByTheDispatch()
    {
        // The list the errors quote and the switch that does the work are two lists of one thing; an
        // operation in the first and not the second is accepted and then fails as unknown.
        var source = File.ReadAllText(Path.Combine(ToolCountTests.RepositoryRoot(), "MLQT.McpServer", "Tools", "EditClassTools.cs"));
        var dispatch = source[source.IndexOf("private Task<object> Dispatch", StringComparison.Ordinal)..];
        Assert.All(EditClassTools.Operations.Keys, op => Assert.Contains($"\"{op}\" =>", dispatch));
    }
}
