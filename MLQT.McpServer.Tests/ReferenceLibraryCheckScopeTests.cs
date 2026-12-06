using MLQT.McpServer.Dtos;
using MLQT.McpServer.Tools;

namespace MLQT.McpServer.Tests;

/// <summary>
/// <c>mlqt_check</c> given no target checks the user's own libraries: not one loaded for reference,
/// which no other surface checks either. It took every library loaded, so its style, spelling and
/// references checks reported on a reference library's readable classes, which the desktop app and
/// the CLI never do. Named, a reference library is still checked - the caller asked for it.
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
    public async Task Named_AReferenceLibraryIsStillChecked()
    {
        using var host = new TestHost();
        await LoadReference(host);
        await LoadOurs(host);

        var res = Assert.IsType<CheckFacadeResult>(
            await Tools(host).Check(libraryId: "V", checks: ["style", "spelling", "references"]));

        Assert.Equal(2, ToolAssert.Ok<CheckResult>(res.Style!).ModelsChecked);   // V, V.C
        Assert.Contains(ToolAssert.Ok<SpellCheckResult>(res.Spelling!).Findings, f => f.ModelName == "V.C");
        Assert.Equal(["V.C:Missing.Type"],
            ToolAssert.Ok<ReferenceValidationResult>(res.References!).Unresolved.Select(u => $"{u.ClassId}:{u.Name}"));
    }

    [Fact]
    public async Task NoTarget_WithOnlyAReferenceLibraryLoaded_SaysSoRatherThanPassing()
    {
        // "Found nothing" would read as a clean bill of health for code nobody checked.
        using var host = new TestHost();
        await LoadReference(host);

        var res = Assert.IsType<CheckFacadeResult>(
            await Tools(host).Check(checks: ["style", "spelling", "references"]));

        foreach (var answer in new[] { res.Style, res.Spelling, res.References })
            Assert.Contains("loaded for reference", Assert.IsType<ToolError>(answer).Error);
    }
}
