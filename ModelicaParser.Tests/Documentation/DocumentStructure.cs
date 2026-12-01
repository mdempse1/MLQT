using System.Net;
using System.Text;
using Markdig;
using ModelicaParser.Documentation;

namespace ModelicaParser.Tests.Documentation;

/// <summary>
/// What a reader relies on in a documentation page, counted so that the original HTML and the Markdown
/// made from it can be compared: the list items, headings, code blocks (and their text), tables (and
/// their cells), images and link targets. The Markdown is rendered back to HTML with Markdig and both
/// are read by the converter's own tree, so the two sides are counted the same way.
///
/// <para>Counted where the converter keeps the structure, and not where it rightly does not: inside a
/// table a list or code block is flattened into its cell, so only the cells are counted there; a table of
/// one cell is layout and is read as its content; an empty item, heading or code block is dropped.</para>
/// </summary>
internal sealed record DocumentStructure(
    int ListItems,
    int Headings,
    int CodeBlocks,
    int Tables,
    int Cells,
    IReadOnlyList<string> Code,
    IReadOnlyList<string> Images,
    IReadOnlySet<string> LinkTargets)
{
    public static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseAutoLinks()
        .Build();   // no strikethrough: "y ~= a | b ~= c" paired across the cells, and it is not counted

    public static DocumentStructure OfHtml(string html) =>
        Of(HtmlToMarkdown.HtmlTree.Parse(html.Replace("\r\n", "\n")));

    public static DocumentStructure OfMarkdown(string markdown) =>
        OfHtml(Markdown.ToHtml(ForMarkdig(markdown), Pipeline));

    /// <summary>
    /// Markdig reads emphasis before it splits a pipe table into cells, so the stars in
    /// <c>| y | 365*24*60*60 |</c> pair across a <c>|</c> and move every cell after them; a GFM reader
    /// splits the cells first. A lone star in a table row is escaped for Markdig alone.
    /// </summary>
    public static string ForMarkdig(string markdown) =>
        System.Text.RegularExpressions.Regex.Replace(markdown, @"(?m)^\|.*$",
            row => System.Text.RegularExpressions.Regex.Replace(row.Value, @"(?<![\*\\])\*(?!\*)", @"\*"));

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

        if (original.CodeBlocks == converted.CodeBlocks && !original.Code.SequenceEqual(converted.Code))
        {
            var block = Enumerable.Range(0, original.Code.Count).First(i => original.Code[i] != converted.Code[i]);
            var a = original.Code[block].Split('\n');
            var b = converted.Code[block].Split('\n');
            var line = Enumerable.Range(0, Math.Min(a.Length, b.Length)).FirstOrDefault(i => a[i] != b[i], Math.Min(a.Length, b.Length));
            differences.Add($"code block text differs (block {block + 1}, line {line + 1}: " +
                            $"'{(line < a.Length ? a[line] : "<end>")}' -> '{(line < b.Length ? b[line] : "<end>")}')");
        }

        var before = original.Images.Order(StringComparer.Ordinal).ToList();
        var after = converted.Images.Order(StringComparer.Ordinal).ToList();
        if (!before.SequenceEqual(after))
            differences.Add($"images {string.Join(", ", before.Except(after).Take(3))} lost");

        // A link written as its own target comes out as that target, which an autolink-less renderer
        // reads as text: in the Markdown, not necessarily a link in Markdig's HTML.
        // A mailto link whose text is its address keeps the address only.
        var lost = original.LinkTargets
            .Where(t => !converted.LinkTargets.Contains(t) && !markdown.Contains(t, StringComparison.Ordinal))
            .Where(t => !(t.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) &&
                          markdown.Contains(t["mailto:".Length..], StringComparison.OrdinalIgnoreCase)))
            .Take(3)
            .ToList();
        if (lost.Count > 0)
            differences.Add($"links {string.Join(", ", lost)} lost");

        return differences;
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
        public readonly HashSet<string> Links = new(StringComparer.Ordinal);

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
    // space and the blank lines at either end gone - the parts no two writers of it agree on. Its leading
    // space too: in a fence inside a list item Markdig drops a line's indentation beyond the fence's,
    // which CommonMark keeps and the converter writes (MSL's ModelicaReference.Annotations.version).
    private static string CodeText(HtmlToMarkdown.Element pre)
    {
        var text = new StringBuilder();
        Raw(pre, text);
        var lines = text.ToString().Replace(' ', ' ').Split('\n').Select(l => l.Trim()).ToList();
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
        target = System.Text.RegularExpressions.Regex.Replace(target, @"[ \t]*[\r\n]+[ \t]*|\t", "").Trim();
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
