using MLQT.McpServer.Dtos;
using MLQT.McpServer.Tools;
using ModelicaParser.Helpers;

namespace MLQT.McpServer.Tests;

/// <summary>
/// <c>mlqt_edit_class</c>'s set_class_annotation, and the replace error that points to it. An agent
/// added <c>annotation(experiment(...));</c> before <c>end</c> of a class that already had an annotation,
/// was refused because the class would not parse, and had no operation that merged into the annotation
/// there was. The merge itself is <c>ClassAnnotationWriterTests</c>'; these hold the operation to it.
/// </summary>
public class SetClassAnnotationTests
{
    private const string Package = """
        within;
        package P "p"
          model M "m"
            Real x;
          equation
            x = 1;
            annotation (Icon(graphics={Rectangle(extent={{-100,-100},{100,100}})}));
          end M;
          model N "n"
            Real y;
          equation
            y = 2;
          end N;
        end P;
        """;

    private static EditClassTools Load(TestHost h)
    {
        var dir = h.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = Package.Replace("\r\n", "\n") });
        h.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();
        return new(h.Libraries, h.Repositories, h.CustomDictionary, h.DictionaryManager, h.Resources, h.Session);
    }

    private static string Source(TestHost h, string id) => h.Libraries.GetModelById(id)!.Definition.ModelicaCode!;

    private static CompositionAnnotations.Parts Parts(string code)
        => CompositionAnnotations.Of(ModelicaParserHelper.Parse(code).class_definition()[0]
            .class_specifier().long_class_specifier().composition());

    private static ClassEditOperation Set(string? annotation, params string[] remove)
        => new() { Op = "set_class_annotation", Annotation = annotation, Remove = remove.Length == 0 ? null : remove };

    [Fact]
    public async Task AnExperiment_JoinsTheAnnotationTheClassHas()
    {
        using var host = new TestHost();
        var res = ToolAssert.Ok<EditClassResult>(await Load(host).EditClass("P.M",
            [Set("experiment(StopTime=10, Tolerance=1e-6)")]));

        var parts = Parts(Source(host, "P.M"));
        var annotation = Assert.Single(parts.ClassLevel).class_modification().GetText();
        Assert.Contains("experiment(StopTime=10,Tolerance=1e-6)", annotation);
        Assert.Contains("Icon(graphics=", annotation);
        Assert.Contains(res.Notes, n => n.Contains("Class annotation: experiment added.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AClassWithNone_GetsOne_AndAFollowingOperationMergesIntoIt()
    {
        using var host = new TestHost();
        ToolAssert.Ok<EditClassResult>(await Load(host).EditClass("P.N",
            [Set("annotation(experiment(StopTime=1));"), Set("experiment(Interval=0.1)")]));

        var annotation = Assert.Single(Parts(Source(host, "P.N")).ClassLevel).class_modification().GetText();
        Assert.Equal("(experiment(StopTime=1,Interval=0.1))", annotation);
    }

    [Fact]
    public async Task Remove_TakesAnArgumentOut()
    {
        using var host = new TestHost();
        ToolAssert.Ok<EditClassResult>(await Load(host).EditClass("P.M", [Set(null, "Icon")]));

        Assert.Empty(Parts(Source(host, "P.M")).ClassLevel);
    }

    [Fact]
    public async Task NeitherAnnotationNorRemove_IsRefused_BeforeAnythingIsOpened()
    {
        using var host = new TestHost();
        var error = Assert.IsType<ToolError>(await Load(host).EditClass("P.M", [Set(" ", " ")]));

        Assert.Contains("needs annotation or remove", error.Error);
    }

    [Fact]
    public async Task Mlqt_IsLeftToTheWritersOfItsOwn()
    {
        using var host = new TestHost();
        var tools = Load(host);
        var before = Source(host, "P.M");

        var given = Assert.IsType<ToolError>(await tools.EditClass("P.M", [Set("__MLQT(suppress=\"X\")")]));
        var removed = Assert.IsType<ToolError>(await tools.EditClass("P.M", [Set(null, "__MLQT.suppress")]));

        Assert.Contains("suppress_rule", given.Error);
        Assert.Contains("suppress_rule", removed.Error);
        Assert.Equal(before, Source(host, "P.M"));
    }

    [Fact]
    public async Task TextThatDoesNotParse_IsRefused_AndNothingChanges()
    {
        using var host = new TestHost();
        var tools = Load(host);
        var before = Source(host, "P.M");

        var error = Assert.IsType<ToolError>(await tools.EditClass("P.M", [Set("experiment(StopTime=)")]));

        Assert.Contains("the annotation text does not parse", error.Error);
        Assert.Equal(before, Source(host, "P.M"));
    }

    [Fact]
    public async Task AReplaceThatAddsASecondClassAnnotation_IsToldOfSetClassAnnotation()
    {
        // What the agent did: a class annotation of its own before `end`, beside the one there was.
        using var host = new TestHost();
        var error = Assert.IsType<ToolError>(await Load(host).EditClass("P.M",
            [new ClassEditOperation { Op = "replace", Old = "end M;", New = "annotation (experiment(StopTime=10));\n  end M;" }]));

        Assert.Contains("unparseable", error.Error);
        Assert.Contains("set_class_annotation", error.Error);
    }

    [Theory]
    [InlineData("model M\n  Real x;\nend M;", "Real x;", "Real x annotation(Dialog());")]   // no class annotation to clash with
    [InlineData("model M\n  Real x;\n  annotation(Icon());\nend M;", "Real x;", "Real x;")]   // no annotation added
    [InlineData("model M = N;", "N", "N annotation(Icon())")]                                // no body
    public void TheHint_IsGivenOnlyForASecondClassAnnotation(string code, string old, string @new)
        => Assert.Equal(string.Empty, EditClassTools.SecondAnnotationHint(code, old, @new));
}
