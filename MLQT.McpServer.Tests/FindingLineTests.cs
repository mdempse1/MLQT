using MLQT.McpServer.Dtos;
using MLQT.McpServer.Tools;
using MLQT.Services.Checking;
using ModelicaParser.Helpers;

namespace MLQT.McpServer.Tests;

/// <summary>
/// The two line numbers <c>mlqt_list_findings</c> returns. An agent given a file path and a line will
/// edit that line, so the pair has to be counted from the same place — which for a class nested down
/// a <c>package.mo</c> is not where the class's own source starts.
/// </summary>
public class FindingLineTests
{
    private static StyleTools Style(TestHost h)
        => new(h.Libraries, h.CodeReview, h.Repositories, h.CustomDictionary, h.DictionaryManager, h.Session);

    /// <summary>
    /// A package whose second class starts well down the file, so the class-relative line and the
    /// file line cannot be confused with each other.
    /// </summary>
    private const string PackageWithANestedClass = """
        within;
        package P "p"
          model First "described"
            Real a;
            Real b;
            Real c;
          end First;

          model Second
          end Second;
        end P;
        """;

    private const string PackageThatDoesNotParse =
        "within;\npackage P \"p\"\n  model Broken\n    Real x = ;\n  end Broken;\nend P;";

    private static TestHost Library(string packageMo, string order)
    {
        var host = new TestHost();
        var dir = host.WriteLibraryDir(new Dictionary<string, string>
        {
            ["package.mo"] = packageMo,
            ["package.order"] = order,
        });
        host.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();
        return host;
    }

    private static TestHost BrokenLibrary() => Library(PackageThatDoesNotParse, "Broken\n");

    [Fact]
    public void TheLineGoesWithTheFilePath_AndTheModelLineWithTheClass()
    {
        using var host = Library(PackageWithANestedClass, "First\nSecond\n");
        var style = Style(host);
        style.CheckLibrary(settings: new StyleSettingsInput { ClassHasDescription = true })
            .GetAwaiter().GetResult();

        var findings = ToolAssert.Ok<FindingsResult>(style.ListFindings());
        var second = Assert.Single(findings.Items, i => i.ModelId == "P.Second");

        // "  model Second" is line 9 of package.mo and line 1 of the class's own source.
        Assert.Equal(9, second.Line);
        Assert.Equal(1, second.ModelLine);
        Assert.EndsWith("package.mo", second.FilePath);
    }

    /// <summary>
    /// A class whose offending parameter sits below a multi-line annotation, so any rewrite of the
    /// text moves it.
    /// </summary>
    private const string PackageWithAnAnnotationAboveTheFinding = """
        within;
        package P "p"
          model M "m"
            parameter Real gain = 1 "the gain"
              annotation (Dialog(group="Tuning",
                tab="Advanced"));
            parameter Real undescribed = 2;
          end M;
        end P;
        """;

    [Fact]
    public void TheModelLineIndexesGetClassSource_AnnotationsOrNot()
    {
        // The third relationship, and the one B218 broke: an agent reads a class through
        // mlqt_get_class's source view and then reads findings against it. mlqt_get_class's source view used to re-render
        // the class when it stripped annotations, so modelLine indexed a text nobody had. With annotations
        // shown it indexes the text directly; with them cut it indexes it through removedLines, which is
        // what the answer's note tells the agent to do.
        using var host = Library(PackageWithAnAnnotationAboveTheFinding, "M\n");
        Style(host).CheckLibrary(settings: new StyleSettingsInput { ParameterHasDescription = true })
            .GetAwaiter().GetResult();

        var findings = ToolAssert.Ok<FindingsResult>(Style(host).ListFindings());
        var finding = Assert.Single(findings.Items, i => i.ModelId == "P.M" && i.Category != "parse");

        var query = new ClassQueryTools(host.Libraries);
        var shown = ToolAssert.Ok<ClassSourceResult>(query.GetClassSource("P.M", includeAnnotations: true));
        Assert.Null(shown.RemovedLines);
        Assert.Contains("undescribed", Lines(shown.Source)[finding.ModelLine - 1]);

        var cut = ToolAssert.Ok<ClassSourceResult>(query.GetClassSource("P.M", includeAnnotations: false));
        Assert.NotNull(cut.RemovedLines);
        Assert.Contains("modelLine", cut.Note);
        var removedBefore = RemovedLines(cut.RemovedLines!).Count(l => l < finding.ModelLine);
        Assert.True(removedBefore > 0, "the fixture must cut a line above the finding for this to mean anything");
        Assert.Contains("undescribed", Lines(cut.Source)[finding.ModelLine - removedBefore - 1]);
    }

    private static string[] Lines(string source) => ModelicaParserHelper.NormalizeLineEndings(source).Split('\n');

    /// <summary>Every line a removedLines value such as "4-6, 9" names.</summary>
    internal static IEnumerable<int> RemovedLines(string ranges) =>
        ranges.Split(", ").SelectMany(r =>
        {
            var ends = r.Split('-').Select(int.Parse).ToArray();
            return Enumerable.Range(ends[0], ends[^1] - ends[0] + 1);
        });

    [Fact]
    public void AParseErrorIsCountedTheSameWayAsAStyleFinding()
    {
        // The two used to disagree: a style finding's line came from the class and a parse error's
        // straight from the parser, which reads whole files. One array, one field, two conventions.
        using var host = BrokenLibrary();

        var findings = ToolAssert.Ok<FindingsResult>(Style(host).ListFindings());
        var parse = findings.Items.FirstOrDefault(i => i.Category == "parse");

        Assert.NotNull(parse);
        Assert.True(parse!.Line >= parse.ModelLine,
            "the file line cannot be above the class's own first line");
        Assert.NotNull(parse.FilePath);
    }

    [Fact]
    public void ACheckDoesNotAddASecondCopyOfEveryParseError()
    {
        // A check records parse errors on the review list as well as leaving them on the graph, and
        // mlqt_list_findings used to report both — so calling mlqt_check added a second copy of every
        // parse error, differing from the first only in which line it named. The graph is the answer.
        using var host = BrokenLibrary();
        var style = Style(host);

        style.CheckLibrary(settings: new StyleSettingsInput { ClassHasDescription = true })
            .GetAwaiter().GetResult();

        var reported = ToolAssert.Ok<FindingsResult>(style.ListFindings())
            .Items.Count(i => i.Category == "parse");
        var onTheGraph = ParserErrorReporter.ToFindings(host.Libraries.GetAllModels()).Count;

        Assert.True(onTheGraph > 0, "the fixture must actually fail to parse for this to mean anything");
        Assert.Equal(onTheGraph, reported);
    }

    [Fact]
    public void AParseErrorStaysOwnedByOneClass()
    {
        // Checking a package replaces its stored source with a rendering that leaves out the children
        // stored in their own files. Parsing that rendering used to record its diagnostics as the
        // package's parser errors, on top of the ones the load had already attributed to the nested
        // class the broken text is actually in - one problem, two owners, reported twice by every
        // surface that walks the graph.
        using var host = BrokenLibrary();
        var style = Style(host);

        var before = OwnersOfParseErrors(host);
        style.CheckLibrary(settings: new StyleSettingsInput { ClassHasDescription = true })
            .GetAwaiter().GetResult();

        Assert.NotEmpty(before);
        Assert.Equal(before, OwnersOfParseErrors(host));
    }

    private static List<string> OwnersOfParseErrors(TestHost host) =>
        host.Libraries.GetAllModels()
            .Where(m => m.Definition.ParserErrors.Count > 0)
            .Select(m => m.Id)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();

    [Fact]
    public void ExcludingParseErrorsExcludesThemAfterACheckToo()
    {
        // They used to come back anyway, through the review list a check had written them to.
        using var host = BrokenLibrary();
        var style = Style(host);
        style.CheckLibrary(settings: new StyleSettingsInput { ClassHasDescription = true })
            .GetAwaiter().GetResult();

        var findings = ToolAssert.Ok<FindingsResult>(style.ListFindings(includeParseErrors: false));

        Assert.DoesNotContain(findings.Items, i => i.Category == "parse");
        Assert.DoesNotContain(findings.Items, i => i.Source == "Parser");
    }

    [Fact]
    public void AClassWithNoFileStillReportsItsOwnLine()
    {
        // A standalone file: the class starts at line 1, so the two lines coincide. Worth pinning —
        // it is the case where a mapping bug would be invisible.
        using var host = new TestHost();
        var style = Style(host);
        host.Libraries.AddLibraryFromFileAsync(
            host.WriteMoFile("B.mo", "model B\n Real p;\nequation\n p=1;\nend B;")).GetAwaiter().GetResult();
        style.CheckClass("B", new StyleSettingsInput { ClassHasDescription = true });

        var item = Assert.Single(
            ToolAssert.Ok<FindingsResult>(style.ListFindings()).Items, i => i.ModelId == "B");

        Assert.Equal(item.ModelLine, item.Line);
    }
}
