using System.Text.RegularExpressions;
using ModelicaParser.Documentation;

namespace ModelicaParser.Tests.Documentation;

/// <summary>
/// <see cref="HtmlToMarkdown"/> over every Documentation string of real libraries, which is where its
/// input comes from: what authors write is not what a unit test thinks of. Opt-in through
/// <c>MLQT_FIDELITY_CORPUS</c>, the variable the classifier's round trip uses (several roots separated by
/// <c>;</c>), because libraries that size are not in the repository.
///
/// <list type="bullet">
/// <item>No string makes it throw, no word the plain-text view gave is lost, and no markup is left but
/// what it keeps on purpose (sub, sup, br, and a table a pipe table cannot hold).</item>
/// <item>The structure survives: rendered back to HTML, the Markdown has the list items, headings, code
/// blocks, table cells, images and link targets the original had (<see cref="DocumentStructure"/>).</item>
/// <item>With <c>MLQT_MARKDOWN_REPORT</c> naming an .html file, a side-by-side page of a sample of each
/// library's strings is written there to be read by eye (<see cref="MarkdownReport"/>).</item>
/// </list>
/// </summary>
public partial class HtmlToMarkdownCorpusTests(ITestOutputHelper output)
{
    // A tag a Markdown reader would take for one: not "\<html>", which is prose about the tag, nor an
    // autolink (<https://...>, <a@b.c>).
    [GeneratedRegex(@"(?<!\\)</?([a-zA-Z][a-zA-Z0-9]*)(?=[\s/>])[^>]*>")]
    private static partial Regex Tag();

    // Inline HTML the converter keeps on purpose - <br> joins a pipe table cell's lines; any other tag
    // outside a table kept as HTML is a leak.
    private static readonly HashSet<string> KeptTags = new(StringComparer.OrdinalIgnoreCase) { "sub", "sup", "br" };

    [Fact]
    public void ConvertsEveryDocumentationStringOfAWholeLibrary()
    {
        var roots = DocumentationCorpus.Roots();
        if (roots.Count == 0)
            return;

        var failures = new List<string>();
        int strings = 0, tables = 0, htmlTables = 0;
        long htmlChars = 0, markdownChars = 0;

        foreach (var doc in DocumentationCorpus.Read(roots))
        {
            strings++;
            string markdown;
            try
            {
                markdown = HtmlToMarkdown.FromDocumentationString(doc.Written);
            }
            catch (Exception e)
            {
                failures.Add($"{doc.Where}: threw {e.GetType().Name}: {e.Message}");
                continue;
            }

            var html = doc.Html;
            htmlChars += html.Length;
            markdownChars += markdown.Length;
            tables += Regex.Matches(html, "<table", RegexOptions.IgnoreCase).Count;
            htmlTables += Regex.Matches(markdown, "<table>").Count;

            // Words, as a browser shows them on one side and the Markdown holds them on the other: an
            // inline tag joins ("A<small>transf</small>" is "Atransf"), a block or cell separates.
            var kept = DocumentStructure.WordsOfMarkdown(markdown);
            var lost = DocumentStructure.WordsOfHtml(html).Where(w => !kept.Contains(w)).Take(5).ToList();
            if (lost.Count > 0)
                failures.Add($"{doc.Where}: lost {string.Join(", ", lost)}");

            // A table kept as HTML is HTML throughout, a block of its own; everywhere else only the
            // inline HTML kept on purpose may be left.
            var outsideTables = string.Join("\n\n", markdown.Split("\n\n")
                .Where(b => !b.TrimStart(' ', '>').StartsWith("<table>", StringComparison.Ordinal)));
            var left = Tag().Matches(DocumentStructure.CodeOfMarkdown().Replace(outsideTables, " "))
                .Select(m => m.Groups[1].Value)
                .Where(t => !KeptTags.Contains(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (left.Count > 0)
                failures.Add($"{doc.Where}: left markup {string.Join(", ", left)}");
        }

        Assert.True(strings > 0, $"{DocumentationCorpus.Variable} matched no documentation strings: {string.Join(";", roots)}");
        output.WriteLine(
            $"{strings:N0} documentation strings: {htmlChars:N0} characters of HTML gave {markdownChars:N0} of Markdown " +
            $"({100.0 * markdownChars / htmlChars:F1}%); {htmlTables:N0} of the {tables:N0} <table> elements stayed HTML " +
            "(a nested one counted on its own, a one-cell frame read as its content).");
        Assert.True(failures.Count == 0,
            $"{failures.Count} of {strings} strings failed:{Environment.NewLine}" +
            string.Join(Environment.NewLine, failures.Take(30)));
    }

    [Fact]
    public void KeepsTheStructureOfEveryDocumentationString()
    {
        var roots = DocumentationCorpus.Roots();
        if (roots.Count == 0)
            return;

        var converted = Convert(roots);
        var flagged = converted.Where(c => c.Differences.Count > 0).ToList();

        foreach (var root in roots)
        {
            var mine = converted.Where(c => c.Source.Library == root).ToList();
            output.WriteLine($"{root}: {mine.Count:N0} strings, {mine.Count(c => c.Differences.Count > 0):N0} with a structure difference");
        }

        foreach (var kind in flagged.SelectMany(c => c.Differences).GroupBy(Category).OrderByDescending(g => g.Count()))
            output.WriteLine($"  {kind.Key}: {kind.Count():N0}");

        Assert.True(flagged.Count == 0,
            $"{flagged.Count} of {converted.Count} strings lost structure:{Environment.NewLine}" +
            string.Join(Environment.NewLine, flagged.Take(30).Select(c => $"{c.Source.Where}: {string.Join("; ", c.Differences)}")));
    }

    [Fact]
    public void WritesASideBySideReport_WhenAskedTo()
    {
        var roots = DocumentationCorpus.Roots();
        var path = Environment.GetEnvironmentVariable(MarkdownReport.Variable);
        if (roots.Count == 0 || string.IsNullOrWhiteSpace(path))
            return;

        var sample = int.TryParse(Environment.GetEnvironmentVariable(MarkdownReport.SampleVariable), out var n) ? n : 30;

        // Shown as an agent is given it: a resource that is on disk as its file, as the MCP server gives it.
        // The structure check and the sizes are of the conversion without that, the figures the corpus
        // test prints, which keeps the URIs to compare.
        var libraries = DocumentationCorpus.Libraries(roots);
        var converted = Convert(roots).Select(c => c with
        {
            Shown = HtmlToMarkdown.FromDocumentationString(c.Source.Written,
                t => DocumentationCorpus.ResolveResource(t, libraries, c.Source.File)),
        }).ToList();

        MarkdownReport.Write(path, converted, roots, libraries, sample);
        output.WriteLine($"Report written to {Path.GetFullPath(path)}");
    }

    private static List<ConvertedString> Convert(IReadOnlyList<string> roots) =>
        DocumentationCorpus.Read(roots)
            .AsParallel().AsOrdered()
            .Select(doc =>
            {
                var markdown = HtmlToMarkdown.FromDocumentationString(doc.Written);
                var differences = DocumentStructure.Differences(
                    DocumentStructure.OfHtml(doc.Html), DocumentStructure.OfMarkdown(markdown), markdown);
                return new ConvertedString(doc, markdown, differences);
            })
            .ToList();

    // "list items 3 -> 4" is "list items"; "images x lost" is "images".
    private static string Category(string difference) =>
        difference.StartsWith("images", StringComparison.Ordinal) ? "images lost"
        : difference.StartsWith("links", StringComparison.Ordinal) ? "links lost"
        : difference.StartsWith("code block", StringComparison.Ordinal) ? "code block text"
        : Regex.Replace(difference, @" \d.*$", "");
}
