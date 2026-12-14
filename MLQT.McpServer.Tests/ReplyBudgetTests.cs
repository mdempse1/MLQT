using System.Text.Json;
using MLQT.McpServer.Dtos;
using MLQT.McpServer.Helpers;
using MLQT.McpServer.Services;
using MLQT.McpServer.Tools;

namespace MLQT.McpServer.Tests;

/// <summary>
/// What a library-wide call returns fits the client: mlqt_check and mlqt_list_findings narrow by rule
/// and class and can count instead of list, and they and mlqt_find's code search cut a list to a
/// character budget and say where to go on. A 2026-12 session's replies were 50,553 to 241,677
/// characters, every one past the client's limit.
/// </summary>
public class ReplyBudgetTests
{
    // Many classes with no description, and a few parameters with none, in two packages: two rules,
    // many classes, findings enough to overflow a small budget.
    private static AnalysisFacadeTools Load(TestHost host)
    {
        var classes = string.Join("\n", Enumerable.Range(0, 60).Select(i =>
            $"    model M{i}\n      parameter Real k{i} = 1;\n    end M{i};"));
        var package = $"within;\npackage P \"p\"\n  package A \"a\"\n{classes}\n  end A;\n  package B \"b\"\n{classes}\n  end B;\nend P;\n";
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = package });
        host.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();
        return new AnalysisFacadeTools(host.Libraries, host.Repositories, host.Resources, host.CodeReview,
            host.CustomDictionary, host.DictionaryManager, host.Impact, host.Session);
    }

    private static readonly StyleSettingsInput TwoRules = new() { ClassHasDescription = true, ParameterHasDescription = true };

    private static StyleTools Style(TestHost h) =>
        new(h.Libraries, h.CodeReview, h.Repositories, h.CustomDictionary, h.DictionaryManager, h.Session);

    private static CheckResult StyleOf(object result) =>
        Assert.IsType<CheckResult>(Assert.IsType<CheckFacadeResult>(result).Style);

    private static int Size(object o) => JsonSerializer.Serialize(o, o.GetType(), McpServerJson.Options).Length;

    [Fact]
    public async Task ACheck_IsCutToTheBudget_AndSaysWhereTheRestIs()
    {
        using var host = new TestHost();
        var tools = Load(host);

        var all = StyleOf(await tools.Check(libraryId: "P", settings: TwoRules, maxCharacters: 1_000_000));
        var cut = StyleOf(await tools.Check(libraryId: "P", settings: TwoRules, maxCharacters: 5_000));

        Assert.Equal(all.FindingCount, cut.FindingCount); // the count is every finding, cut or not
        Assert.True(cut.Findings.Count < all.Findings.Count);
        Assert.True(cut.Truncated);
        Assert.True(Size(cut.Findings) <= 5_000);
        Assert.Contains("to keep the reply under 5000 characters", cut.Note);
        Assert.Contains("mlqt_list_findings", cut.Note);
    }

    [Fact]
    public async Task ACheckOfText_CutToTheBudget_DoesNotSendTheAgentToListFindings()
    {
        // A check of text is recorded nowhere, so mlqt_list_findings could not page on through it.
        using var host = new TestHost();
        var tools = Load(host);
        var parameters = string.Join("\n", Enumerable.Range(0, 80).Select(i => $"  parameter Real k{i} = 1;"));

        var cut = StyleOf(await tools.Check(source: $"model T \"t\"\n{parameters}\nend T;", settings: TwoRules, maxCharacters: 2_000));

        Assert.True(cut.Truncated);
        Assert.DoesNotContain("mlqt_list_findings", cut.Note);
        Assert.Contains("summary=true", cut.Note);
    }

    [Fact]
    public async Task EveryPartOfACheck_SharesOneBudget()
    {
        // Sixty classes each using a class that is not there: unresolved references enough to fill a page.
        using var host = new TestHost();
        var classes = string.Join("\n", Enumerable.Range(0, 60).Select(i =>
            $"  model M{i} \"m\"\n    Missing.Part{i} part \"p\";\n  end M{i};"));
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = $"within;\npackage Q \"q\"\n{classes}\nend Q;\n" });
        await host.Libraries.AddLibraryFromDirectoryAsync(dir);
        var tools = new AnalysisFacadeTools(host.Libraries, host.Repositories, host.Resources, host.CodeReview,
            host.CustomDictionary, host.DictionaryManager, host.Impact, host.Session);

        var all = Assert.IsType<ReferenceValidationResult>(Assert.IsType<CheckFacadeResult>(
            await tools.Check(libraryId: "Q", checks: ["references"], maxCharacters: 1_000_000)).References);
        var cut = Assert.IsType<ReferenceValidationResult>(Assert.IsType<CheckFacadeResult>(
            await tools.Check(libraryId: "Q", checks: ["references"], maxCharacters: 2_000)).References);

        Assert.True(all.Unresolved.Count >= 60);
        Assert.True(cut.Unresolved.Count < all.Unresolved.Count);
        Assert.Equal(cut.Unresolved.Count, cut.Count);
        Assert.Equal(all.UnresolvedCount, cut.UnresolvedCount);   // the count is every one, cut or not
        Assert.True(Size(cut.Unresolved) <= 2_000);
        Assert.Contains($"The next page starts at offset {cut.Count}", cut.Note);
    }

    [Fact]
    public async Task ACheck_NarrowsByRuleAndClass_AndCountsWhatItKept()
    {
        using var host = new TestHost();
        var tools = Load(host);

        var parameters = StyleOf(await tools.Check(libraryId: "P", settings: TwoRules,
            ruleId: "MLQT.Doc.ParameterDescription", classPrefix: "P.A"));

        Assert.Equal(60, parameters.FindingCount);
        Assert.All(parameters.Findings, f =>
        {
            Assert.Equal("MLQT.Doc.ParameterDescription", f.RuleId);
            Assert.StartsWith("P.A.", f.ModelName);
        });
    }

    [Fact]
    public async Task ASummary_CountsByRuleAndClass_InsteadOfListing()
    {
        using var host = new TestHost();
        var tools = Load(host);

        var summary = StyleOf(await tools.Check(libraryId: "P", settings: TwoRules, summary: true));

        Assert.Empty(summary.Findings);
        Assert.False(summary.Truncated);
        Assert.NotNull(summary.Counts);
        Assert.Equal(summary.FindingCount, summary.Counts!.ByRule.Sum(r => r.Count));
        Assert.Equal(summary.FindingCount, summary.Counts.ByClass.Sum(c => c.Count));
        Assert.Contains(summary.Counts.ByRule, r => r is { Name: "MLQT.Doc.ParameterDescription", Count: 120 });
    }

    [Fact]
    public async Task ASummary_KeepsItsClassesToTheBudget_AndCountsTheRest()
    {
        // A tally per class with a finding: over a library the size of MSL, thousands of them.
        using var host = new TestHost();
        var tools = Load(host);

        var summary = StyleOf(await tools.Check(libraryId: "P", settings: TwoRules, summary: true, maxCharacters: 2_000));

        Assert.Equal(summary.FindingCount, summary.Counts!.ByRule.Sum(r => r.Count)); // every rule, always
        Assert.True(summary.Counts.ClassesNotShown > 0);
        Assert.Equal(120, summary.Counts.ByClass.Count + summary.Counts.ClassesNotShown);
        // The tallies themselves within the budget; the record's own names are the little over it.
        Assert.True(Size(summary.Counts) <= 2_000 + 100);
    }

    [Theory]
    [InlineData("name", "P.")]
    [InlineData("interface", "P.")]
    [InlineData("name", null)]
    public void AFindOfClasses_IsCutToTheBudget_AndPagesOnByOffset(string match, string? query)
    {
        using var host = new TestHost();
        Load(host);
        var find = new FindTools(host.Libraries);

        var (total, firstIds, note) = Page(find.Find(query, match, limit: 500, maxCharacters: 2_000));
        var (_, nextIds, _) = Page(find.Find(query, match, limit: 500, offset: firstIds.Count, maxCharacters: 2_000));

        Assert.True(firstIds.Count < total);
        Assert.Contains($"offset={firstIds.Count}", note);
        Assert.Empty(firstIds.Intersect(nextIds));
    }

    [Theory]
    [InlineData("name", "P.A.M")]
    [InlineData("interface", "P.A.M")]
    [InlineData("text", "heat")]
    public void EveryMatch_PagesByOffset(string match, string query)
    {
        // Paging one at a time gives what one page of all of them does, in the same order.
        using var host = new TestHost();
        Load(host);
        var described = string.Join("\n", Enumerable.Range(0, 5).Select(i => $"  model H{i} \"heat {i}\"\n  end H{i};"));
        host.Libraries.AddLibraryFromDirectoryAsync(host.WriteLibraryDir(new Dictionary<string, string>
        {
            ["package.mo"] = $"within;\npackage H \"h\"\n{described}\nend H;\n",
        })).GetAwaiter().GetResult();
        var find = new FindTools(host.Libraries);

        var (total, all, _) = Page(find.Find(query, match, limit: 200));
        var paged = Enumerable.Range(0, total).SelectMany(i => Page(find.Find(query, match, limit: 1, offset: i)).Ids).ToList();

        Assert.True(total > 1);
        Assert.Equal(all, paged);
    }

    // The total, the ids of a page and its note, whichever kind of search gave it.
    private static (int Total, List<string> Ids, string? Note) Page(object result) => result switch
    {
        ClassSearchResult r => (r.Total, r.Items.Select(i => i.Id).ToList(), r.Note),
        ClassListResult r => (r.Total, r.Items.Select(i => i.Id).ToList(), r.Note),
        TextSearchResult r => (r.Total, r.Items.Select(i => i.Id).ToList(), r.Note),
        InterfaceSearchResult r => (r.Total, r.Items.Select(i => i.Id).ToList(), r.Note),
        _ => throw new Xunit.Sdk.XunitException($"Not a page of classes: {result}"),
    };

    [Fact]
    public async Task ListedFindings_AreCutToTheBudget_FilteredAndSummarised()
    {
        using var host = new TestHost();
        var tools = Load(host);
        await tools.Check(libraryId: "P", settings: TwoRules);
        var style = Style(host);

        var page = ToolAssert.Ok<FindingsResult>(style.ListFindings(limit: 1000, maxCharacters: 5_000));
        Assert.True(page.Count < page.Total);
        Assert.True(Size(page.Items) <= 5_000);
        Assert.Contains($"The next page starts at offset {page.Count}", page.Note);

        var next = ToolAssert.Ok<FindingsResult>(style.ListFindings(limit: 1000, offset: page.Count, maxCharacters: 5_000));
        Assert.NotEqual(page.Items[0], next.Items[0]);

        var narrowed = ToolAssert.Ok<FindingsResult>(style.ListFindings(ruleId: "MLQT.Doc.Parameter", classPrefix: "P.B"));
        Assert.Equal(60, narrowed.Total);

        var counted = ToolAssert.Ok<FindingsResult>(style.ListFindings(summary: true));
        Assert.Empty(counted.Items);
        Assert.Equal(counted.Total, counted.Counts!.ByRule.Sum(r => r.Count));
    }

    [Fact]
    public void ACodeSearch_IsCutToTheBudget_AndSaysWhereToGoOn()
    {
        using var host = new TestHost();
        Load(host);
        var find = new FindTools(host.Libraries);

        var result = Assert.IsType<CodeSearchResult>(find.Find("parameter Real", match: "code", limit: 500, maxCharacters: 3_000));

        Assert.Equal(120, result.Total);
        Assert.True(result.Returned < 120);
        Assert.True(result.Truncated);
        Assert.True(Size(result.Items) <= 3_000);
        Assert.Contains($"offset {result.Returned}", result.Note);
    }

    [Fact]
    public void ABudgetBelowTheLeast_IsRaisedToIt()
    {
        Assert.Equal(ReplyBudget.DefaultCharacters, ReplyBudget.Of(null));
        Assert.Equal(ReplyBudget.MinCharacters, ReplyBudget.Of(10));
    }
}
