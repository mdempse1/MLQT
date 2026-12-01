using System.Text.RegularExpressions;
using ModelicaParser.Documentation;
using ModelicaParser.SpellChecking;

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
    [GeneratedRegex(@"\p{L}{3,}")]
    private static partial Regex Word();

    // What the converter drops whole, content and all, and the plain-text view keeps the words of: a
    // comment (BaseIF97's table has rows commented out) and the head's elements.
    [GeneratedRegex(@"<!--.*?-->|<(head|title|style|script)\b.*?</\1\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex DroppedWithContent();

    [GeneratedRegex(@"(?ms)^\s*(`{3,}).*?^\s*\1\s*$|`+[^`\n]*`+")]
    private static partial Regex Code();

    [GeneratedRegex(@"</?([a-zA-Z][a-zA-Z0-9]*)\b[^>]*>")]
    private static partial Regex Tag();

    private static readonly HashSet<string> KeptTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "sub", "sup", "br", "table", "tr", "td", "th",
    };

    private static readonly HashSet<string> HtmlTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "b", "blockquote", "body", "caption", "center", "code", "dd", "div", "dl", "dt", "em", "font",
        "h1", "h2", "h3", "h4", "h5", "h6", "head", "hr", "html", "i", "img", "li", "ol", "p", "pre",
        "small", "span", "strong", "tbody", "thead", "tt", "u", "ul", "var",
    };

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

            // As text, not as words: "A<small>transf</small>" is rightly "Atransf", where the plain-text
            // view made two words of it.
            var said = Words(TextExtractor.StripHtml(DroppedWithContent().Replace(html, " ")));
            var lost = said.Where(w => !markdown.Contains(w, StringComparison.Ordinal)).Take(5).ToList();
            if (lost.Count > 0)
                failures.Add($"{doc.Where}: lost {string.Join(", ", lost)}");

            // A tag written as &lt;html&gt; is prose about the tag, and rightly comes out as text; a table
            // kept as HTML is HTML throughout, a block of its own.
            var outsideTables = string.Join("\n\n", markdown.Split("\n\n")
                .Where(b => !b.TrimStart(' ', '>').StartsWith("<table>", StringComparison.Ordinal)));
            var left = Tag().Matches(Code().Replace(outsideTables, " "))
                .Select(m => m.Groups[1].Value)
                .Where(t => HtmlTags.Contains(t) && !KeptTags.Contains(t))
                .Where(t => !html.Contains("&lt;" + t, StringComparison.OrdinalIgnoreCase) &&
                            !html.Contains("&lt;/" + t, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (left.Count > 0)
                failures.Add($"{doc.Where}: left markup {string.Join(", ", left)}");
        }

        Assert.True(strings > 0, $"{DocumentationCorpus.Variable} matched no documentation strings: {string.Join(";", roots)}");
        output.WriteLine(
            $"{strings:N0} documentation strings: {htmlChars:N0} characters of HTML gave {markdownChars:N0} of Markdown " +
            $"({100.0 * markdownChars / htmlChars:F1}%); {htmlTables:N0} of {tables:N0} tables kept as HTML.");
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

        // What an agent is given: a resource that is on disk as its file, as the MCP server gives it. The
        // structure check is made on the conversion without that, which keeps the URIs to compare.
        var shown = Convert(roots).Select(c => c with
        {
            Markdown = HtmlToMarkdown.FromDocumentationString(c.Source.Written, t => DocumentationCorpus.ResolveResource(t, roots)),
        }).ToList();

        MarkdownReport.Write(path, shown, roots, sample);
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
        : Regex.Replace(difference, @" \d.*$", "");

    private static HashSet<string> Words(string text) =>
        Word().Matches(text).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
}
