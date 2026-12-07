using MLQT.McpServer.Dtos;
using MLQT.McpServer.Tools;

namespace MLQT.McpServer.Tests;

/// <summary>
/// <c>mlqt_check</c> checks only the user's own Modelica source. Given no target it covers the user's
/// libraries and leaves out those loaded for reference and the read-only ones; it took every library
/// loaded, so its style, spelling and references checks reported on a reference library's readable
/// classes, which the desktop app and the CLI never do. Named, a reference or read-only library, or a
/// class of one, is refused with how to check it instead (decided 2026-12-06).
/// </summary>
public class ReferenceLibraryCheckScopeTests
{
    // The user's: a misspelt description and a type that resolves to nothing.
    private static readonly string Ours = """
        within;
        package P "p"
          model A "a gain blok"
            parameter Real k = 1 "gain";
          end A;
          model B "uses a"
            A a1(k = 2);
            NoSuch.Thing broken;
          end B;
        end P;
        """.Replace("\r\n", "\n");

    // The vendor's, with the same faults, so leaving it out is what the assertions see.
    private static readonly string Vendors = """
        within;
        package V "v"
          model C "a vendr blok"
            Missing.Type m;
          end C;
        end V;
        """.Replace("\r\n", "\n");

    private static AnalysisFacadeTools Tools(TestHost h) =>
        new(h.Libraries, h.Repositories, h.Resources, h.CodeReview, h.CustomDictionary,
            h.DictionaryManager, h.Impact, h.Session);

    private static async Task LoadReference(TestHost h)
    {
        var dir = h.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = Vendors });
        var library = await h.Libraries.AddLibraryFromDirectoryAsync(dir);
        library.IsReferenceOnly = true;
    }

    private static async Task LoadOurs(TestHost h)
    {
        var dir = h.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = Ours });
        await h.Libraries.AddLibraryFromDirectoryAsync(dir);
    }

    [Fact]
    public async Task NoTarget_ChecksOnlyTheUsersLibraries()
    {
        using var host = new TestHost();
        await LoadReference(host);
        await LoadOurs(host);

        var res = Assert.IsType<CheckFacadeResult>(
            await Tools(host).Check(checks: ["style", "spelling", "references"]));

        var style = ToolAssert.Ok<CheckResult>(res.Style!);
        Assert.Equal(3, style.ModelsChecked);   // P, P.A, P.B
        Assert.DoesNotContain(style.Findings, f => f.ModelName.StartsWith("V", StringComparison.Ordinal));

        var spelling = ToolAssert.Ok<SpellCheckResult>(res.Spelling!);
        Assert.Contains(spelling.Findings, f => f.ModelName == "P.A");
        Assert.DoesNotContain(spelling.Findings, f => f.ModelName.StartsWith("V", StringComparison.Ordinal));

        var references = ToolAssert.Ok<ReferenceValidationResult>(res.References!);
        Assert.Equal(["P.B:NoSuch.Thing"], references.Unresolved.Select(u => $"{u.ClassId}:{u.Name}"));
        Assert.Equal(3, references.ClassesChecked);
    }

    [Fact]
    public async Task Named_AReferenceLibraryIsRefused_ByEveryCheck()
    {
        // Checking needs the source of a library the user works on (decided 2026-12-06). Naming one
        // loaded for reference is refused, and the refusal says how to check it instead.
        using var host = new TestHost();
        await LoadReference(host);
        await LoadOurs(host);

        var res = Assert.IsType<CheckFacadeResult>(
            await Tools(host).Check(libraryId: "V", checks: ["style", "spelling", "references", "resources"]));

        foreach (var answer in new[] { res.Style, res.Spelling, res.References, res.Resources })
        {
            var error = Assert.IsType<ToolError>(answer).Error;
            Assert.Contains("Library 'V' is loaded for reference", error);
            Assert.Contains("load its source as a library of your own", error);
        }
    }

    [Fact]
    public async Task Named_AClassOfAReferenceLibraryIsRefused_ByEveryCheck()
    {
        using var host = new TestHost();
        await LoadReference(host);
        await LoadOurs(host);

        var res = Assert.IsType<CheckFacadeResult>(
            await Tools(host).Check(classId: "V.C", checks: ["style", "spelling", "references", "resources"]));

        foreach (var answer in new[] { res.Style, res.Spelling, res.References, res.Resources })
            Assert.Contains("Class 'V.C' is in library 'V', which is loaded for reference",
                Assert.IsType<ToolError>(answer).Error);

        // Nothing about it was recorded either.
        Assert.DoesNotContain(host.CodeReview.LogMessages, m => m.ModelName.StartsWith("V", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Named_AReadOnlyLibraryOrItsClassIsRefused_AsHavingNoSource()
    {
        using var host = new TestHost();
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = Vendors });
        var library = await host.Libraries.AddLibraryFromDirectoryAsync(dir);
        library.ReadOnlySource = ModelicaGraph.ReadOnlySourceKind.Supplied;
        await LoadOurs(host);

        var byLibrary = Assert.IsType<CheckFacadeResult>(await Tools(host).Check(libraryId: "V"));
        Assert.Contains("Library 'V' is read-only, with no Modelica source", Assert.IsType<ToolError>(byLibrary.Style).Error);

        var byClass = Assert.IsType<CheckFacadeResult>(await Tools(host).Check(classId: "V.C"));
        Assert.Contains("which is read-only, with no Modelica source", Assert.IsType<ToolError>(byClass.Style).Error);
    }

    [Fact]
    public async Task Named_AStubClassInTheUsersLibrary_IsRefused_AndTheUsersOwnClassIsChecked()
    {
        // A stub is MLQT's own reconstruction, wherever it sits; the class beside it is the user's.
        using var host = new TestHost();
        await LoadOurs(host);
        host.Libraries.GetModelById("P.A")!.IsExternalStub = true;

        var stub = Assert.IsType<CheckFacadeResult>(await Tools(host).Check(classId: "P.A"));
        Assert.Contains("Class 'P.A' has no Modelica source", Assert.IsType<ToolError>(stub.Style).Error);

        var ours = Assert.IsType<CheckFacadeResult>(await Tools(host).Check(classId: "P.B"));
        Assert.Equal(1, ToolAssert.Ok<CheckResult>(ours.Style!).ModelsChecked);

        // Not counted as checked in a library check either.
        var library = Assert.IsType<CheckFacadeResult>(await Tools(host).Check(libraryId: "P"));
        Assert.Equal(2, ToolAssert.Ok<CheckResult>(library.Style!).ModelsChecked);   // P, P.B
    }

    [Fact]
    public async Task NoTarget_WithOnlyAReferenceLibraryLoaded_SaysSoRatherThanPassing()
    {
        // "Found nothing" would read as a clean bill of health for code nobody checked.
        using var host = new TestHost();
        await LoadReference(host);

        var res = Assert.IsType<CheckFacadeResult>(
            await Tools(host).Check(checks: ["style", "spelling", "references", "resources"]));

        foreach (var answer in new[] { res.Style, res.Spelling, res.References, res.Resources })
            Assert.Contains("loaded for reference", Assert.IsType<ToolError>(answer).Error);
    }

    [Fact]
    public async Task Resources_AreThoseOfTheTargetOnly()
    {
        // The resources check listed every warning loaded, whatever it was given.
        using var host = new TestHost();
        foreach (var (name, model) in new[] { ("P", "A"), ("Q", "B") })
        {
            var dir = host.WriteLibraryDir(new Dictionary<string, string>
            {
                ["package.mo"] = $"within;\npackage {name} \"x\"\n  model {model} \"y\"\n    parameter String f = " +
                                 $"Modelica.Utilities.Files.loadResource(\"modelica://{name}/Resources/missing.txt\") \"data\";\n" +
                                 $"  end {model};\nend {name};\n",
            });
            await host.Libraries.AddLibraryFromDirectoryAsync(dir);
        }

        async Task<List<string>> Owners(string? classId = null, string? libraryId = null) =>
            ToolAssert.Ok<ResourceWarningsResult>(Assert.IsType<CheckFacadeResult>(
                    await Tools(host).Check(classId: classId, libraryId: libraryId, checks: ["resources"])).Resources!)
                .Warnings.Select(w => w.ModelId).Distinct().Order().ToList();

        Assert.Equal(["P.A", "Q.B"], await Owners());
        Assert.Equal(["Q.B"], await Owners(libraryId: "Q"));
        Assert.Equal(["P.A"], await Owners(classId: "P.A"));
        Assert.Contains("not in source text",
            Assert.IsType<ToolError>(Assert.IsType<CheckFacadeResult>(
                await Tools(host).Check(source: "model M end M;", checks: ["resources"])).Resources).Error);
    }

    [Fact]
    public async Task AReferenceLibrarysResources_AreNotAnalysed_ByTheServersResourceService()
    {
        // The service AddMlqtMcpServer builds leaves a reference library's resource references out
        // when it analyses (ReferenceOnlyScope), beneath the tool's own scoping. The test host built
        // the parameterless service, which leaves out stubs only, so nothing held the server to it.
        using var host = new TestHost();
        foreach (var (name, model, reference) in new[] { ("P", "A", false), ("Q", "B", true) })
        {
            var dir = host.WriteLibraryDir(new Dictionary<string, string>
            {
                ["package.mo"] = $"within;\npackage {name} \"x\"\n  model {model} \"y\"\n    parameter String f = " +
                                 $"Modelica.Utilities.Files.loadResource(\"modelica://{name}/Resources/missing.txt\") \"data\";\n" +
                                 $"  end {model};\nend {name};\n",
            });
            (await host.Libraries.AddLibraryFromDirectoryAsync(dir)).IsReferenceOnly = reference;
        }

        var res = ToolAssert.Ok<ResourceWarningsResult>(Assert.IsType<CheckFacadeResult>(
            await Tools(host).Check(checks: ["resources"])).Resources!);

        Assert.Equal(["P.A"], res.Warnings.Select(w => w.ModelId).Distinct());
        Assert.Contains(host.Resources.GetWarnings(), w => w.ModelId == "P.A");
        Assert.DoesNotContain(host.Resources.GetWarnings(), w => w.ModelId == "Q.B");
    }

    [Fact]
    public async Task ListFindings_LeavesOutAReferenceLibrarysParseErrors()
    {
        // The desktop app and the CLI list only the user's; mlqt_list_findings listed every library's.
        using var host = new TestHost();
        var broken = Vendors.Replace("Missing.Type m;", "Real m = ;");
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = broken });
        (await host.Libraries.AddLibraryFromDirectoryAsync(dir)).IsReferenceOnly = true;
        dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = Ours.Replace("NoSuch.Thing broken;", "Real broken = ;") });
        await host.Libraries.AddLibraryFromDirectoryAsync(dir);
        Assert.Contains(host.Libraries.GetAllModels(),   // the fixture must fail to parse in both
            m => m.Id.StartsWith("V", StringComparison.Ordinal) && m.Definition.ParserErrors.Count > 0);

        var listed = ToolAssert.Ok<FindingsResult>(new StyleTools(
            host.Libraries, host.CodeReview, host.Repositories,
            host.CustomDictionary, host.DictionaryManager, host.Session).ListFindings())
            .Items.Where(i => i.Category == "parse").ToList();

        Assert.Contains(listed, i => i.ModelId.StartsWith("P", StringComparison.Ordinal));
        Assert.DoesNotContain(listed, i => i.ModelId.StartsWith("V", StringComparison.Ordinal));
    }
}
