using System.Text.RegularExpressions;
using ModelicaParser.Documentation;
using ModelicaParser.Helpers;
using ModelicaParser.SpellChecking;

namespace ModelicaParser.Tests.Documentation;

/// <summary>
/// <see cref="HtmlToMarkdown"/> over every Documentation string of a real library, which is where its
/// input comes from: what authors write is not what a unit test thinks of. Opt-in through
/// <c>MLQT_FIDELITY_CORPUS</c>, the variable the classifier's round trip uses (several roots separated by
/// <c>;</c>), because a library that size is not in the repository.
///
/// <para>Three things are held: no string makes it throw; no word the plain-text view gave is lost; and
/// no markup is left but what it keeps on purpose (sub, sup, br, and a table a pipe table cannot hold).
/// It reports how much smaller the Markdown is than the HTML it came from.</para>
/// </summary>
public partial class HtmlToMarkdownCorpusTests(ITestOutputHelper output)
{
    // An info or revisions argument: the name, then one or more string literals joined by '+'.
    [GeneratedRegex("""\b(?:info|revisions)\s*=\s*((?:"(?:[^"\\]|\\.)*"\s*\+?\s*)+)""", RegexOptions.Singleline)]
    private static partial Regex DocumentationArgument();

    [GeneratedRegex("\"(?:[^\"\\\\]|\\\\.)*\"", RegexOptions.Singleline)]
    private static partial Regex StringLiteral();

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
        var roots = Environment.GetEnvironmentVariable("MLQT_FIDELITY_CORPUS");
        if (string.IsNullOrWhiteSpace(roots))
            return;

        var failures = new List<string>();
        int strings = 0, tables = 0, htmlTables = 0;
        long htmlChars = 0, markdownChars = 0;

        foreach (var root in roots.Split(';', StringSplitOptions.RemoveEmptyEntries))
            foreach (var file in Directory.EnumerateFiles(root.Trim(), "*.mo", SearchOption.AllDirectories))
            {
                var source = ModelicaFileEncoding.ReadAllTextOnly(file);
                foreach (Match argument in DocumentationArgument().Matches(source))
                {
                    var written = string.Concat(StringLiteral().Matches(argument.Groups[1].Value)
                        .Select(m => m.Value[1..^1]));
                    if (written.Length == 0)
                        continue;

                    strings++;
                    var html = HtmlToMarkdown.UnescapeModelicaString(written);
                    string markdown;
                    try
                    {
                        markdown = HtmlToMarkdown.FromDocumentationString(written);
                    }
                    catch (Exception e)
                    {
                        failures.Add($"{file}: threw {e.GetType().Name}: {e.Message}");
                        continue;
                    }

                    htmlChars += html.Length;
                    markdownChars += markdown.Length;
                    tables += Regex.Matches(html, "<table", RegexOptions.IgnoreCase).Count;
                    htmlTables += Regex.Matches(markdown, "<table>").Count;

                    // As text, not as words: "A<small>transf</small>" is rightly "Atransf", where the
                    // plain-text view made two words of it.
                    var said = Words(TextExtractor.StripHtml(DroppedWithContent().Replace(html, " ")));
                    var lost = said.Where(w => !markdown.Contains(w, StringComparison.Ordinal)).Take(5).ToList();
                    if (lost.Count > 0)
                        failures.Add($"{file}: lost {string.Join(", ", lost)}");

                    // A tag written as &lt;html&gt; is prose about the tag, and rightly comes out as text.
                    var left = Tag().Matches(Code().Replace(markdown, " "))
                        .Select(m => m.Groups[1].Value)
                        .Where(t => HtmlTags.Contains(t) && !KeptTags.Contains(t))
                        .Where(t => !html.Contains("&lt;" + t, StringComparison.OrdinalIgnoreCase) &&
                                    !html.Contains("&lt;/" + t, StringComparison.OrdinalIgnoreCase))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    if (left.Count > 0)
                        failures.Add($"{file}: left markup {string.Join(", ", left)}");
                }
            }

        Assert.True(strings > 0, $"MLQT_FIDELITY_CORPUS matched no documentation strings: {roots}");
        output.WriteLine(
            $"{strings:N0} documentation strings: {htmlChars:N0} characters of HTML gave {markdownChars:N0} of Markdown " +
            $"({100.0 * markdownChars / htmlChars:F1}%); {htmlTables:N0} of {tables:N0} tables kept as HTML.");
        Assert.True(failures.Count == 0,
            $"{failures.Count} of {strings} strings failed:{Environment.NewLine}" +
            string.Join(Environment.NewLine, failures.Take(30)));
    }

    private static HashSet<string> Words(string text) =>
        Word().Matches(text).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
}
