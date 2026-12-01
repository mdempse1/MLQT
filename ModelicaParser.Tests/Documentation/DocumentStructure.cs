using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using ModelicaParser.Documentation;

namespace ModelicaParser.Tests.Documentation;

/// <summary>
/// What a reader relies on in a documentation page, counted so that the original HTML and the Markdown
/// made from it can be compared: the list items, headings, code blocks, tables (and their cells), images
/// and link targets, and the words. The Markdown is rendered back to HTML with Markdig and both are read
/// by the converter's own tree, so the two sides are counted the same way; a code block's text, the link
/// targets and the words are looked for in the Markdown itself.
///
/// <para>Counted where the converter keeps the structure, and not where it rightly does not: inside a
/// table a list or code block is flattened into its cell, so only the cells are counted there; a table of
/// one cell is layout and is read as its content; an empty item, heading or code block is dropped.</para>
/// </summary>
internal sealed partial record DocumentStructure(
    int ListItems,
    int Headings,
    int CodeBlocks,
    int Tables,
    int Cells,
    IReadOnlyList<string> Code,
    IReadOnlyList<string> Images,
    IReadOnlyList<string> LinkTargets)
{
    public static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseAutoLinks()
        .Build();   // no strikethrough: "y ~= a | b ~= c" paired across the cells, and it is not counted

    // The elements a reader sees as separate - their text never runs into the next element's.
    private static readonly HashSet<string> Separating = new(StringComparer.Ordinal)
    {
        "blockquote", "br", "caption", "dd", "div", "dl", "dt", "h1", "h2", "h3", "h4", "h5", "h6", "hr",
        "img", "li", "ol", "p", "pre", "table", "td", "th", "tr", "ul",
    };

    [GeneratedRegex(@"\p{L}{3,}")]
    private static partial Regex Word();

    [GeneratedRegex(@"[ \t]*[\r\n]+[ \t]*|\t")]
    private static partial Regex WrappedTarget();


    public static DocumentStructure OfHtml(string html) => Of(Parse(html));

    public static DocumentStructure OfMarkdown(string markdown) =>
        OfHtml(Markdown.ToHtml(ForMarkdig(markdown), Pipeline));

    /// <summary>
    /// Markdig reads emphasis before it splits a pipe table into cells, so the stars in
    /// <c>| y | 365*24*60*60 |</c> pair across a <c>|</c> and move every cell after them; a GFM reader
    /// splits the cells first. A lone star in a table row is escaped for Markdig alone.
    /// </summary>
    public static string ForMarkdig(string markdown) =>
        Regex.Replace(markdown, @"(?m)^\|.*$", row => Regex.Replace(row.Value, @"(?<![\*\\])\*(?!\*)", @"\*"));

    /// <summary>The words of the page as a browser shows them: an inline tag joins its text to what is
    /// around it ("A&lt;small&gt;transf&lt;/small&gt;" is "Atransf"), a block or cell does not.</summary>
    public static HashSet<string> WordsOfHtml(string html)
    {
        var text = new StringBuilder();
        Text(Parse(html), text);
        return Words(text.ToString());
    }

    /// <summary>The words of the Markdown as a reader of it sees them: rendered by Markdig and read the
    /// way the original is, so emphasis, escapes, link syntax and code fences are a renderer's business
    /// rather than this check's guesses ("R.T***der**(" is "R.T*der(").</summary>
    public static HashSet<string> WordsOfMarkdown(string markdown) =>
        WordsOfHtml(Markdown.ToHtml(ForMarkdig(markdown), Pipeline));

    /// <summary>A fenced code block or a code span of Markdown.</summary>
    [GeneratedRegex(@"(?ms)^[ >]*(`{3,}).*?^[ >]*\1[ \t]*$|`+[^`\n]*`+")]
    public static partial Regex CodeOfMarkdown();

    /// <summary>Where <paramref name="converted"/> does not keep what <paramref name="original"/> has, one
    /// line each; empty when it keeps all of it.</summary>
    public static List<string> Differences(DocumentStructure original, DocumentStructure converted, string markdown)
    {
        var differences = new List<string>();

        void Count(string what, int before, int after)
        {
            if (before != after)
                differences.Add($"{what} {before} -> {after}");
        }

        Count("list items", original.ListItems, converted.ListItems);
        Count("headings", original.Headings, converted.Headings);
        Count("code blocks", original.CodeBlocks, converted.CodeBlocks);
        Count("tables", original.Tables, converted.Tables);
        Count("table cells", original.Cells, converted.Cells);

        var lines = markdown.Split('\n');
        foreach (var (code, block) in original.Code.Select((c, i) => (c, i + 1)))
        {
            if (!ContainsVerbatim(lines, code.Split('\n')))
            {
                differences.Add($"code block {block} not in the Markdown as written (first line '{code.Split('\n')[0]}')");
                break;
            }
        }

        var before = original.Images.Order(StringComparer.Ordinal).ToList();
        var after = converted.Images.Order(StringComparer.Ordinal).ToList();
        if (!before.SequenceEqual(after))
            differences.Add($"images {string.Join(", ", before.Except(after).Take(3))} lost");

        // Each target as many times as the original gives it. Looked for in the Markdown's text, since a
        // link written as its own target comes out as that target alone, and a mailto link whose text is
        // its address as the address.
        var lost = original.LinkTargets
            .GroupBy(t => t, StringComparer.Ordinal)
            .Where(g => Occurrences(markdown, g.Key) < g.Count())
            .Select(g => g.Key)
            .Take(3)
            .ToList();
        if (lost.Count > 0)
            differences.Add($"links {string.Join(", ", lost)} lost");

        return differences;
    }

    // Targets are compared percent-decoded, as both sides' are.
    private static int Occurrences(string markdown, string target)
    {
        var decoded = Uri.UnescapeDataString(markdown);
        var found = Regex.Matches(decoded, Regex.Escape(target)).Count;
        return found == 0 && target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
            ? Regex.Matches(decoded, Regex.Escape(target["mailto:".Length..]), RegexOptions.IgnoreCase).Count
            : found;
    }

    // The code's lines, one after another, each behind the same prefix - the indentation of a list item,
    // a quote's "> " - and a blank line blank or the prefix alone. Independent of Markdig, which drops a
    // fenced line's indentation inside a list item where CommonMark keeps it.
    private static bool ContainsVerbatim(string[] markdown, string[] code)
    {
        for (var start = 0; start < markdown.Length; start++)
        {
            if (!markdown[start].EndsWith(code[0], StringComparison.Ordinal))
                continue;
            var prefix = markdown[start][..^code[0].Length];
            if (prefix.Any(c => c is not (' ' or '>')))
                continue;
            if (start + code.Length > markdown.Length)
                continue;

            var all = true;
            for (var i = 1; i < code.Length && all; i++)
            {
                var line = markdown[start + i];
                all = code[i].Length == 0
                    ? line.Length == 0 || line == prefix.TrimEnd()
                    : line == prefix + code[i];
            }

            if (all)
                return true;
        }

        return false;
    }

    // .NET's decoder knows HTML 4's entities; Markdig, like a browser, also knows HTML5's (&percnt;,
    // &rcaron;). The original is decoded with both, so a word is compared with the same word.
    private static string DecodeEntities(string text) =>
        EntityReference().Replace(WebUtility.HtmlDecode(text),
            m => Markdig.Helpers.EntityHelper.DecodeEntity(m.Groups[1].Value.AsSpan()) ?? m.Value);

    [GeneratedRegex(@"&([A-Za-z][A-Za-z0-9]*);")]
    private static partial Regex EntityReference();

    private static HtmlToMarkdown.Element Parse(string html) => HtmlToMarkdown.HtmlTree.Parse(html.Replace("\r\n", "\n"));

    private static HashSet<string> Words(string text) =>
        Word().Matches(text).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);

    private static void Text(HtmlToMarkdown.Element element, StringBuilder into)
    {
        foreach (var child in element.Children)
        {
            if (child is HtmlToMarkdown.TextNode t)
            {
                into.Append(DecodeEntities(t.Text));
                continue;
            }

            var e = (HtmlToMarkdown.Element)child;
            var separates = Separating.Contains(e.Name);
            if (separates)
                into.Append(' ');
            Text(e, into);
            if (separates)
                into.Append(' ');
        }
    }

    private static DocumentStructure Of(HtmlToMarkdown.Element root)
    {
        var counter = new Counter();
        counter.Walk(root, parent: null, inTable: false);
        return new DocumentStructure(counter.ListItems, counter.Headings, counter.Code.Count, counter.Tables,
            counter.Cells, counter.Code, counter.Images, counter.Links);
    }

    private sealed class Counter
    {
        public int ListItems;
        public int Headings;
        public int Tables;
        public int Cells;
        public readonly List<string> Code = [];
        public readonly List<string> Images = [];
        public readonly List<string> Links = [];

        public void Walk(HtmlToMarkdown.Element element, HtmlToMarkdown.Element? parent, bool inTable)
        {
            switch (element.Name)
            {
                // A definition list's terms are what its Markdown makes items of ("- **term**").
                case "li" when !inTable && parent?.Name is "ul" or "ol" && HasContent(element):
                case "dt" when !inTable && parent?.Name is "dl" && HasContent(element):
                    ListItems++;
                    break;
                case "h1" or "h2" or "h3" or "h4" or "h5" or "h6" when !inTable && HasContent(element):
                    Headings++;
                    break;
                case "pre" when !inTable:
                    var code = CodeText(element);
                    if (code.Length > 0)
                        Code.Add(code);
                    return;
                case "img":
                    var src = element.Attribute("src")?.Trim();
                    if (!string.IsNullOrEmpty(src))
                        Images.Add(Normalise(src));
                    return;
                case "a":
                    var href = element.Attribute("href")?.Trim();
                    if (!string.IsNullOrEmpty(href) && !href.StartsWith('#'))
                        Links.Add(Normalise(href));
                    break;
                case "table":
                    var cells = CellsOf(element);
                    if (cells <= 1)
                        break;   // layout: read as its content
                    if (!inTable)
                    {
                        Tables++;
                        Cells += cells;
                    }

                    foreach (var child in element.Children.OfType<HtmlToMarkdown.Element>())
                        Walk(child, element, inTable: true);
                    return;
            }

            foreach (var child in element.Children.OfType<HtmlToMarkdown.Element>())
                Walk(child, element, inTable);
        }

        // The cells of this table, not of one nested in it: its rows' td and th. Without a spanned cell a
        // table is a grid - a pipe table pads a short row to the table's width - so it is rows x columns;
        // with one it stays HTML, as written, and is the cells there are.
        private static int CellsOf(HtmlToMarkdown.Element table)
        {
            var rows = table.Children.OfType<HtmlToMarkdown.Element>()
                .Where(r => r.Name == "tr")
                .Select(r => r.Children.OfType<HtmlToMarkdown.Element>().Where(c => c.Name is "td" or "th").ToList())
                .Where(r => r.Count > 0)
                .ToList();
            if (rows.Count == 0)
                return 0;
            var spanned = rows.SelectMany(r => r).Any(c =>
                int.TryParse(c.Attribute("colspan"), out var cs) && cs > 1 || int.TryParse(c.Attribute("rowspan"), out var rs) && rs > 1);
            return spanned ? rows.Sum(r => r.Count) : rows.Count * rows.Max(r => r.Count);
        }
    }

    private static bool HasContent(HtmlToMarkdown.Element element) =>
        element.Children.Any(c => c switch
        {
            HtmlToMarkdown.TextNode t => !string.IsNullOrWhiteSpace(WebUtility.HtmlDecode(t.Text).Replace(' ', ' ')),
            HtmlToMarkdown.Element { Name: "img" } img => !string.IsNullOrWhiteSpace(img.Attribute("src")),
            HtmlToMarkdown.Element e => HasContent(e),
            _ => false,
        });

    // A code block's text as a reader sees it: entities decoded, a <br> a newline, every line's trailing
    // space and the blank lines at either end gone - the parts no two writers of it agree on. Its
    // indentation is kept, and is checked.
    private static string CodeText(HtmlToMarkdown.Element pre)
    {
        var text = new StringBuilder();
        Raw(pre, text);
        var lines = text.ToString().Replace(' ', ' ').Split('\n').Select(l => l.TrimEnd()).ToList();
        while (lines.Count > 0 && lines[0].Length == 0)
            lines.RemoveAt(0);
        while (lines.Count > 0 && lines[^1].Length == 0)
            lines.RemoveAt(lines.Count - 1);
        return string.Join("\n", lines);
    }

    private static void Raw(HtmlToMarkdown.Element element, StringBuilder into)
    {
        foreach (var child in element.Children)
        {
            switch (child)
            {
                case HtmlToMarkdown.TextNode t:
                    into.Append(WebUtility.HtmlDecode(t.Text));
                    break;
                case HtmlToMarkdown.Element { Name: "br" }:
                    into.Append('\n');
                    break;
                case HtmlToMarkdown.Element e:
                    Raw(e, into);
                    break;
            }
        }
    }

    // Markdig percent-encodes what a URL may not hold; the original did not. A line break or tab in a
    // target is not part of it, to a browser or to the converter.
    private static string Normalise(string target)
    {
        target = WrappedTarget().Replace(target, "").Trim();
        try
        {
            return Uri.UnescapeDataString(target);
        }
        catch (UriFormatException)
        {
            return target;
        }
    }
}
