using System.Net;
using System.Text;
using ModelicaParser.Helpers;

namespace ModelicaParser.Documentation;

/// <summary>
/// Converts the HTML of a Modelica <c>Documentation(info=..., revisions=...)</c> annotation to Markdown,
/// for a reader that is an agent rather than a browser: paragraphs, headings, lists, tables, links,
/// images and code blocks are kept, the presentation (fonts, colours, cell padding) is not.
///
/// <para>Written for what libraries actually contain, measured over 46,530 documentation strings from ten
/// libraries, the Modelica Standard Library's 5,156 among them: unclosed <c>&lt;p&gt;</c>, <c>&lt;li&gt;</c>
/// and <c>&lt;td&gt;</c>, capitalised tags, <c>&lt;font&gt;</c>, tables used for layout, paragraphs
/// between list items, and <c>&lt;pre&gt;</c> inside <c>&lt;blockquote&gt;</c>. So it reads a tag stream
/// into a forgiving tree - an open paragraph, item or cell is closed by the next one, an unmatched closing
/// tag is ignored and none reaches out of a table - and never fails on its input.</para>
///
/// <para>A <c>modelica://</c> link is kept as written, scheme included: the scheme is what tells a reader
/// the target is a class id (or, with a path after the library, a resource). A table that a pipe table
/// cannot hold - a spanned cell, a nested table, a code block in a cell - is kept as HTML, reduced to its
/// structure and HTML throughout, since a Markdown reader reads nothing inside an HTML block as Markdown.
/// Text is escaped only where a Markdown reader would otherwise read it as markup: <c>*</c>, <c>`</c> and
/// <c>|</c>, an <c>_</c> at a word's edge, a <c>&lt;</c> that would start a tag, and a line that would start
/// a list, heading, quote or rule. <c>m_flow</c> stays as written, since an underscore inside a word opens
/// nothing.</para>
/// </summary>
public static class HtmlToMarkdown
{
    /// <summary>
    /// Converts the value of a <c>Documentation</c> string as it is written in Modelica source - its
    /// escapes (<c>\"</c>, <c>\\</c>, <c>\n</c> ...) still in it, as <c>DocumentationExtractor</c> returns
    /// it - to Markdown.
    /// </summary>
    /// <param name="value">The string's contents, without its surrounding quotes.</param>
    /// <param name="rewriteTarget">Called with each link and image target; a non-null answer replaces it.
    /// The MCP server resolves a <c>modelica://</c> resource to a file this way.</param>
    public static string FromDocumentationString(string? value, Func<string, string?>? rewriteTarget = null) =>
        Convert(ModelicaStringEscapes.Unescape(value ?? string.Empty), rewriteTarget);

    /// <summary>Converts HTML that is already plain text (no Modelica string escapes) to Markdown.</summary>
    /// <param name="html">The HTML; a fragment or a whole <c>&lt;html&gt;</c> document.</param>
    /// <param name="rewriteTarget">Called with each link and image target; a non-null answer replaces it.</param>
    public static string Convert(string? html, Func<string, string?>? rewriteTarget = null)
    {
        if (string.IsNullOrWhiteSpace(html))
            return string.Empty;

        var root = HtmlTree.Parse(html.Replace("\r\n", "\n").Replace('\r', '\n'));
        return new Renderer(rewriteTarget).RenderDocument(root);
    }

    // ------------------------------------------------------------------------------------------------
    // The tree
    // ------------------------------------------------------------------------------------------------

    internal abstract class Node;

    internal sealed class TextNode(string text) : Node
    {
        public string Text { get; } = text;
    }

    internal sealed class Element(string name, Dictionary<string, string> attributes) : Node
    {
        public string Name { get; } = name;
        public Dictionary<string, string> Attributes { get; } = attributes;
        public List<Node> Children { get; } = [];

        public string? Attribute(string name) => Attributes.TryGetValue(name, out var v) ? v : null;
    }

    internal static class HtmlTree
    {
        // Every tag read as markup. A name not here - "<y" in "x<y", or a made-up tag - is text, so a
        // stray angle bracket in prose does not swallow everything up to the next '>'.
        private static readonly HashSet<string> KnownTags = new(StringComparer.Ordinal)
        {
            "a", "abbr", "acronym", "address", "article", "aside", "b", "big", "blockquote", "body", "br",
            "caption", "center", "cite", "code", "col", "colgroup", "dd", "del", "dfn", "div", "dl", "dt",
            "em", "figcaption", "figure", "font", "footer", "h1", "h2", "h3", "h4", "h5", "h6", "head",
            "header", "hr", "html", "i", "img", "ins", "kbd", "li", "link", "main", "mark", "meta", "nav",
            "nobr", "ol", "p", "pre", "q", "s", "samp", "script", "section", "small", "span", "strike",
            "strong", "style", "sub", "sup", "table", "tbody", "td", "tfoot", "th", "thead", "title", "tr",
            "tt", "u", "ul", "var",
        };

        private static readonly HashSet<string> VoidTags = new(StringComparer.Ordinal)
        {
            "br", "img", "hr", "col", "meta", "link",
        };

        // Read past whole, content and all.
        private static readonly HashSet<string> SkippedTags = new(StringComparer.Ordinal)
        {
            "head", "script", "style", "title",
        };

        // Structure with nothing to say: their children belong to whatever holds them.
        private static readonly HashSet<string> TransparentTags = new(StringComparer.Ordinal)
        {
            "html", "body", "tbody", "thead", "tfoot", "colgroup",
        };

        // Opening one of these closes an open paragraph, as HTML does.
        private static readonly HashSet<string> ClosesParagraph = new(StringComparer.Ordinal)
        {
            "address", "article", "aside", "blockquote", "center", "div", "dl", "figure", "footer", "h1",
            "h2", "h3", "h4", "h5", "h6", "header", "hr", "main", "nav", "ol", "p", "pre", "section",
            "table", "ul",
        };

        public static Element Parse(string html)
        {
            var root = new Element("#root", []);
            var stack = new List<Element> { root };
            var text = new StringBuilder();

            void FlushText()
            {
                if (text.Length == 0)
                    return;
                stack[^1].Children.Add(new TextNode(text.ToString()));
                text.Clear();
            }

            var i = 0;
            while (i < html.Length)
            {
                var c = html[i];
                if (c != '<')
                {
                    text.Append(c);
                    i++;
                    continue;
                }

                if (string.CompareOrdinal(html, i, "<!--", 0, 4) == 0)
                {
                    FlushText();
                    var end = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    i = end < 0 ? html.Length : end + 3;
                    continue;
                }

                if (i + 1 < html.Length && (html[i + 1] == '!' || html[i + 1] == '?'))
                {
                    FlushText();
                    var end = html.IndexOf('>', i);
                    i = end < 0 ? html.Length : end + 1;
                    continue;
                }

                if (!TryReadTag(html, i, out var tag))
                {
                    text.Append(c);
                    i++;
                    continue;
                }

                FlushText();
                i = tag.End;

                if (tag.Closing)
                {
                    if (tag.Name == "br")
                        stack[^1].Children.Add(new Element("br", []));
                    else if (!TransparentTags.Contains(tag.Name))
                        Close(stack, tag.Name);
                    continue;
                }

                if (SkippedTags.Contains(tag.Name))
                {
                    if (!tag.SelfClosing)
                        i = SkipPast(html, i, tag.Name);
                    continue;
                }

                if (TransparentTags.Contains(tag.Name))
                    continue;

                ImpliedCloses(stack, tag.Name);

                var element = new Element(tag.Name, tag.Attributes);
                stack[^1].Children.Add(element);
                if (!VoidTags.Contains(tag.Name) && !tag.SelfClosing)
                    stack.Add(element);
            }

            FlushText();
            return root;
        }

        private static void ImpliedCloses(List<Element> stack, string opening)
        {
            if (ClosesParagraph.Contains(opening))
                CloseWithin(stack, "p", "li", "td", "th", "dd", "dt", "blockquote", "div");

            switch (opening)
            {
                case "li":
                    CloseWithin(stack, "li", "ul", "ol");
                    break;
                case "dt" or "dd":
                    CloseWithin(stack, ["dt", "dd"], "dl");
                    break;
                case "tr":
                    CloseWithin(stack, "tr", "table");
                    break;
                case "td" or "th":
                    CloseWithin(stack, ["td", "th"], "tr", "table");
                    break;
            }
        }

        // Closes the nearest open `name`, unless one of `boundaries` is open nearer.
        private static void CloseWithin(List<Element> stack, string name, params string[] boundaries) =>
            CloseWithin(stack, [name], boundaries);

        private static void CloseWithin(List<Element> stack, string[] names, params string[] boundaries)
        {
            for (var k = stack.Count - 1; k > 0; k--)
            {
                var open = stack[k].Name;
                if (names.Contains(open))
                {
                    stack.RemoveRange(k, stack.Count - k);
                    return;
                }

                if (boundaries.Contains(open))
                    return;
            }
        }

        // A closing tag closes the nearest open element of its name and everything opened inside it; one
        // with nothing open to close is ignored. Only </table> reaches out of a table: a stray </li> or
        // </div> in a cell, closing what was opened before the table, took the table and every row after it.
        private static void Close(List<Element> stack, string name)
        {
            for (var k = stack.Count - 1; k > 0; k--)
            {
                if (stack[k].Name == name)
                {
                    stack.RemoveRange(k, stack.Count - k);
                    return;
                }

                if (stack[k].Name == "table")
                    return;
            }
        }

        private static int SkipPast(string html, int from, string name)
        {
            var end = html.IndexOf("</" + name, from, StringComparison.OrdinalIgnoreCase);
            if (end < 0)
                return html.Length;
            var close = html.IndexOf('>', end);
            return close < 0 ? html.Length : close + 1;
        }

        internal readonly record struct Tag(
            string Name, bool Closing, bool SelfClosing, Dictionary<string, string> Attributes, int End);

        internal static bool TryReadTag(string html, int start, out Tag tag)
        {
            tag = default;
            var i = start + 1;
            var closing = i < html.Length && html[i] == '/';
            if (closing)
                i++;

            var nameStart = i;
            while (i < html.Length && char.IsAsciiLetterOrDigit(html[i]))
                i++;
            if (i == nameStart || !char.IsAsciiLetter(html[nameStart]))
                return false;

            var name = html[nameStart..i].ToLowerInvariant();
            if (!KnownTags.Contains(name))
                return false;
            if (i < html.Length && !(char.IsWhiteSpace(html[i]) || html[i] is '>' or '/'))
                return false;

            var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
            var selfClosing = false;
            while (i < html.Length)
            {
                var c = html[i];
                if (c == '>')
                {
                    tag = new Tag(name, closing, selfClosing, attributes, i + 1);
                    return true;
                }

                if (c == '/')
                {
                    selfClosing = true;
                    i++;
                    continue;
                }

                if (char.IsWhiteSpace(c))
                {
                    i++;
                    continue;
                }

                selfClosing = false;
                var attrStart = i;
                while (i < html.Length && !char.IsWhiteSpace(html[i]) && html[i] is not ('=' or '>' or '/'))
                    i++;
                var attrName = html[attrStart..i].ToLowerInvariant();
                if (attrName.Length == 0)
                {
                    // A stray '=' or quote: step over it rather than loop on it.
                    i++;
                    continue;
                }

                while (i < html.Length && char.IsWhiteSpace(html[i]))
                    i++;

                var value = string.Empty;
                if (i < html.Length && html[i] == '=')
                {
                    i++;
                    while (i < html.Length && char.IsWhiteSpace(html[i]))
                        i++;
                    if (i < html.Length && html[i] is '"' or '\'')
                    {
                        var quote = html[i];
                        var valueEnd = html.IndexOf(quote, i + 1);
                        if (valueEnd < 0)
                            return false;
                        value = html[(i + 1)..valueEnd];
                        i = valueEnd + 1;
                    }
                    else
                    {
                        var valueStart = i;
                        while (i < html.Length && !char.IsWhiteSpace(html[i]) && html[i] != '>')
                            i++;
                        value = html[valueStart..i];
                    }
                }

                attributes.TryAdd(attrName, WebUtility.HtmlDecode(value));
            }

            // No '>' before the end: not a tag.
            return false;
        }
    }

    // ------------------------------------------------------------------------------------------------
    // Rendering
    // ------------------------------------------------------------------------------------------------

    private sealed class Renderer(Func<string, string?>? rewriteTarget)
    {
        // Stands for a line break while inline text is built, so whitespace collapsing cannot eat it;
        // a paragraph turns it into a newline, a table cell into <br>.
        private const char LineBreak = '\uE000';

        private static readonly HashSet<string> BlockTags = new(StringComparer.Ordinal)
        {
            "address", "article", "aside", "blockquote", "caption", "center", "dd", "div", "dl", "dt",
            "figcaption", "figure", "footer", "h1", "h2", "h3", "h4", "h5", "h6", "header", "hr", "li",
            "main", "nav", "ol", "p", "pre", "section", "table", "td", "th", "tr", "ul",
        };

        public string RenderDocument(Element root) => string.Join("\n\n", Blocks(root.Children)).Trim();

        // ---- blocks ----------------------------------------------------------------------------------

        private List<string> Blocks(IEnumerable<Node> nodes)
        {
            var blocks = new List<string>();
            var inline = new List<Node>();

            void FlushInline()
            {
                if (inline.Count == 0)
                    return;
                var paragraph = Paragraph(InlineOf(inline));
                if (paragraph.Length > 0)
                    blocks.Add(paragraph);
                inline.Clear();
            }

            foreach (var node in nodes)
            {
                if (node is Element element && IsBlock(element))
                {
                    FlushInline();
                    blocks.AddRange(Block(element));
                }
                else
                {
                    inline.Add(node);
                }
            }

            FlushInline();
            return blocks;
        }

        // A block tag, or an inline one wrapped around blocks (<font><p>..</p></font>), which is then
        // read as its children: the wrapper's own formatting is lost, the structure inside it is not.
        private bool IsBlock(Element element) =>
            BlockTags.Contains(element.Name) ||
            element.Children.Any(c => c is Element e && IsBlock(e));

        private IEnumerable<string> Block(Element element)
        {
            switch (element.Name)
            {
                case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                    var heading = OneLine(InlineOf(element.Children));
                    return heading.Length == 0 ? [] : [new string('#', element.Name[1] - '0') + " " + heading];
                case "ul":
                    return List(element, ordered: false);
                case "ol":
                    return List(element, ordered: true);
                case "dl":
                    return NonEmpty(DefinitionList(element));
                case "pre":
                    return NonEmpty(CodeBlock(element));
                case "blockquote":
                    return NonEmpty(Blockquote(element));
                case "hr":
                    return ["---"];
                case "table":
                    return Table(element);
                default:
                    // p, div, center, caption, address, an inline tag holding blocks, and an li, dt, dd,
                    // tr, td or th outside the container that gives it a meaning: what it holds.
                    return Blocks(element.Children);
            }
        }

        private static IEnumerable<string> NonEmpty(string block) => block.Length == 0 ? [] : [block];

        // Content between the items - a <p> written after an </li>, as authors do - belongs to the item
        // before it, which is where a browser draws it; content before the first item comes before the list.
        private IEnumerable<string> List(Element list, bool ordered)
        {
            var number = ordered && int.TryParse(list.Attribute("start"), out var start) ? start : 1;
            var before = new List<Node>();
            var items = new List<List<Node>>();

            foreach (var child in list.Children)
            {
                if (child is Element { Name: "li" } item)
                    items.Add([.. item.Children]);
                else if (items.Count == 0)
                    before.Add(child);
                else
                    items[^1].Add(child);
            }

            var blocks = Blocks(before);
            var rendered = new List<string>();
            foreach (var content in items)
            {
                var body = JoinTight(Blocks(content));
                if (body.Length == 0)
                    continue;
                var marker = ordered ? $"{number++}. " : "- ";
                rendered.Add(Indent(body, marker));
            }

            if (rendered.Count > 0)
                blocks.Add(string.Join("\n", rendered));
            return blocks;
        }

        // An item's blocks one to a line, keeping the list tight - except round a table, which a reader
        // takes for a table only after a blank line ("- If x:\n  | a | b |" read as one paragraph), and
        // before a rule, which right under a line of text makes that line a heading.
        private static string JoinTight(List<string> blocks)
        {
            var joined = new StringBuilder();
            for (var i = 0; i < blocks.Count; i++)
            {
                if (i > 0)
                    joined.Append(IsTable(blocks[i]) || IsTable(blocks[i - 1]) || blocks[i] == "---" ? "\n\n" : "\n");
                joined.Append(blocks[i]);
            }

            return joined.ToString();
        }

        private static bool IsTable(string block) =>
            block.StartsWith("| ", StringComparison.Ordinal) || block.StartsWith("<table>", StringComparison.Ordinal);

        private string DefinitionList(Element list)
        {
            var lines = new List<string>();
            foreach (var child in list.Children)
            {
                if (child is not Element element)
                {
                    var text = OneLine(InlineOf([child]));
                    if (text.Length > 0)
                        lines.Add(text);
                    continue;
                }

                var body = JoinTight(Blocks(element.Children));
                if (body.Length == 0)
                    continue;

                if (element.Name == "dt")
                {
                    // A term its author already made bold is not made bold twice.
                    var term = OneLine(body);
                    lines.Add(term.StartsWith("**", StringComparison.Ordinal) && term.EndsWith("**", StringComparison.Ordinal)
                        ? "- " + term
                        : "- **" + term + "**");
                }
                else
                    lines.Add(Indent(body, "  "));
            }

            return string.Join("\n", lines);
        }

        private string Blockquote(Element quote)
        {
            var blocks = Blocks(quote.Children);
            if (blocks.Count == 0)
                return string.Empty;

            // MSL wraps nearly every code block and equation in a blockquote for its indent; a fence
            // or a table says as much without one.
            var meaningful = quote.Children.Where(c => c is not TextNode t || !string.IsNullOrWhiteSpace(t.Text)).ToList();
            if (meaningful.All(c => c is Element { Name: "pre" or "table" }))
                return string.Join("\n\n", blocks);

            var joined = string.Join("\n\n", blocks);
            return string.Join("\n", joined.Split('\n').Select(line => line.Length == 0 ? ">" : "> " + line));
        }

        private static string CodeBlock(Element pre)
        {
            var text = new StringBuilder();
            RawText(pre, text);
            var code = text.ToString();
            if (code.StartsWith('\n'))
                code = code[1..];
            code = string.Join("\n", code.Split('\n').Select(l => l.TrimEnd())).TrimEnd('\n');
            if (code.Trim().Length == 0)
                return string.Empty;

            var fence = new string('`', Math.Max(3, LongestRun(code, '`') + 1));
            return fence + "\n" + code + "\n" + fence;
        }

        // The text of a <pre>, as written: entities decoded, a <br> a newline, other markup dropped.
        private static void RawText(Element element, StringBuilder into)
        {
            foreach (var child in element.Children)
            {
                switch (child)
                {
                    case TextNode t:
                        into.Append(WebUtility.HtmlDecode(t.Text).Replace('\u00A0', ' '));
                        break;
                    case Element { Name: "br" }:
                        into.Append('\n');
                        break;
                    case Element e:
                        RawText(e, into);
                        break;
                }
            }
        }

        // ---- tables ----------------------------------------------------------------------------------

        private IEnumerable<string> Table(Element table)
        {
            var output = new List<string>();
            var rows = new List<List<Element>>();
            var spannedOrStray = false;   // no pipe table, nor a frame of one cell, can hold it
            var blockInCell = false;      // a pipe table cannot hold it; a frame of one cell can

            foreach (var child in table.Children)
            {
                switch (child)
                {
                    case Element { Name: "caption" } caption:
                        var text = OneLine(InlineOf(caption.Children));
                        if (text.Length > 0)
                            output.Add("**" + text + "**");
                        break;
                    case Element { Name: "tr" } row:
                        var cells = new List<Element>();
                        foreach (var cellNode in row.Children)
                        {
                            if (cellNode is Element { Name: "td" or "th" } cell)
                            {
                                spannedOrStray |= Span(cell.Attribute("colspan")) > 1 || Span(cell.Attribute("rowspan")) > 1;
                                blockInCell |= Contains(cell, "table", "pre");
                                cells.Add(cell);
                            }
                            else if (!IsBlank(cellNode))
                            {
                                spannedOrStray = true;
                            }
                        }

                        rows.Add(cells);
                        break;
                    default:
                        // Content between rows has nowhere to go in a pipe table.
                        if (!IsBlank(child) && child is not Element { Name: "col" })
                            spannedOrStray = true;
                        break;
                }
            }

            rows.RemoveAll(r => r.Count == 0);
            if (rows.Count == 0)
            {
                output.AddRange(Blocks(table.Children.Where(c => c is not Element { Name: "caption" or "tr" })));
                return output;
            }

            // A table of one cell is layout - a frame round an image, an equation or a code block - not
            // data, and is read as what it frames.
            if (rows.Count == 1 && rows[0].Count == 1 && !spannedOrStray)
            {
                output.AddRange(Blocks(rows[0][0].Children));
                return output;
            }

            var complex = spannedOrStray || blockInCell;

            // The caption goes inside the HTML table, as it was written.
            if (complex)
                return [HtmlTable(table)];

            var width = rows.Max(r => r.Count);
            var lines = new List<string>();
            for (var r = 0; r < rows.Count; r++)
            {
                // Prose has its "|" escaped already; a code span's, a link target's and the like are not.
                var texts = rows[r].Select(c => UnescapedPipe.Replace(CellText(c), "\\|")).ToList();
                while (texts.Count < width)
                    texts.Add(string.Empty);
                lines.Add("| " + string.Join(" | ", texts) + " |");
                if (r == 0)
                    lines.Add("|" + string.Concat(Enumerable.Repeat(" --- |", width)));
            }

            output.Add(string.Join("\n", lines));
            return output;
        }

        // ---- a table kept as HTML -----------------------------------------------------------------

        // Written out again as HTML throughout, not with Markdown in its cells: a table is an HTML block
        // to a Markdown reader, and nothing inside one is read as Markdown, so a link or an image written
        // there as Markdown was text to anything that rendered it.
        private static readonly HashSet<string> KeptAsHtml = new(StringComparer.Ordinal)
        {
            "a", "b", "blockquote", "br", "caption", "cite", "code", "dd", "del", "dl", "dt", "em", "h1", "h2",
            "h3", "h4", "h5", "h6", "hr", "i", "img", "kbd", "li", "ol", "p", "pre", "q", "s", "samp", "strike",
            "strong", "sub", "sup", "table", "td", "th", "tr", "tt", "ul", "var",
        };

        private string HtmlTable(Element table)
        {
            var html = new StringBuilder();
            WriteHtml(table, html, inPre: false);
            return html.ToString();
        }

        private void WriteHtml(Node node, StringBuilder into, bool inPre)
        {
            if (node is TextNode text)
            {
                var decoded = WebUtility.HtmlDecode(text.Text).Replace('\u00A0', ' ');
                // A blank line would end the HTML block; a <pre>'s lines are kept as <br>.
                into.Append(inPre ? EncodeText(decoded).Replace("\n", "<br>") : EncodeText(CollapseWhitespace(decoded)));
                return;
            }

            var element = (Element)node;
            var name = element.Name;
            if (!KeptAsHtml.Contains(name) || name == "a" && Href(element) is null)
            {
                WriteChildren(element, into, inPre);
                return;
            }

            into.Append('<').Append(name);
            switch (name)
            {
                case "a":
                    Attribute(into, "href", Href(element)!);
                    break;
                case "img":
                    var src = TargetOf(element, "src");
                    if (!string.IsNullOrEmpty(src))
                        Attribute(into, "src", rewriteTarget?.Invoke(src) ?? src);
                    if (element.Attribute("alt") is { Length: > 0 } alt)
                        Attribute(into, "alt", alt);
                    break;
                case "td" or "th":
                    foreach (var span in new[] { "colspan", "rowspan" })
                        if (Span(element.Attribute(span)) is var n && n > 1)
                            Attribute(into, span, n.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case "ol" when int.TryParse(element.Attribute("start"), out var start):
                    Attribute(into, "start", start.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    break;
            }

            into.Append('>');
            if (name is "br" or "img" or "hr")
                return;

            if (name is "table" or "tr")
            {
                // One row to a line, and nothing between the cells but the cells.
                foreach (var child in element.Children.Where(c => !IsBlank(c)))
                {
                    if (name == "table" && child is Element { Name: "tr" })
                        into.Append('\n');
                    WriteHtml(child, into, inPre);
                }

                if (name == "table")
                    into.Append('\n');
            }
            else if (name == "pre")
            {
                // The line break after <pre> is not part of its text.
                var code = new StringBuilder();
                WriteChildren(element, code, inPre: true);
                var written = code.ToString();
                into.Append(written.StartsWith("<br>", StringComparison.Ordinal) ? written[4..] : written);
            }
            else
            {
                WriteChildren(element, into, inPre);
            }

            into.Append("</").Append(name).Append('>');
        }

        // A container's content with the space at either end of it trimmed, which only the source's
        // line breaks put there.
        private void WriteChildren(Element element, StringBuilder into, bool inPre)
        {
            var inner = new StringBuilder();
            foreach (var child in element.Children)
                WriteHtml(child, inner, inPre);
            into.Append(inPre ? inner.ToString() : inner.ToString().Trim(' '));
        }

        // A link or image target without the line break an author wrapped it at, nor the indentation
        // around that break, nor a tab (one library writes "modelica://" and the class name on two lines).
        private static string? TargetOf(Element element, string attribute) =>
            element.Attribute(attribute) is { } value ? CleanTarget(value) : null;

        internal static string CleanTarget(string value) =>
            System.Text.RegularExpressions.Regex.Replace(value, @"[ \t]*[\r\n]+[ \t]*|\t", "").Trim();

        private string? Href(Element anchor)
        {
            var href = TargetOf(anchor, "href");
            return string.IsNullOrEmpty(href) || href.StartsWith('#') ? null : rewriteTarget?.Invoke(href) ?? href;
        }

        private static void Attribute(StringBuilder into, string name, string value) =>
            into.Append(' ').Append(name).Append("=\"").Append(EncodeText(value).Replace("\"", "&quot;")).Append('"');

        // Only what HTML needs: a non-ASCII letter stays itself.
        private static string EncodeText(string text) =>
            text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

        // A cell on one line: its blocks joined, and every line break in them a <br>.
        private int _cellDepth;

        private string CellText(Element cell)
        {
            _cellDepth++;
            try
            {
                return string.Join("<br>", Blocks(cell.Children)).Replace("\n", "<br>");
            }
            finally
            {
                _cellDepth--;
            }
        }

        private static readonly System.Text.RegularExpressions.Regex UnescapedPipe = new(@"(?<!\\)\|");

        private static int Span(string? value) => int.TryParse(value, out var n) && n > 1 ? n : 1;

        private static bool Contains(Element element, params string[] names) =>
            element.Children.Any(c => c is Element e && (names.Contains(e.Name) || Contains(e, names)));

        private static bool IsBlank(Node node) => node is TextNode t && string.IsNullOrWhiteSpace(t.Text);

        // ---- inline ----------------------------------------------------------------------------------

        private string InlineOf(IEnumerable<Node> nodes)
        {
            var text = new StringBuilder();
            foreach (var node in nodes)
                Inline(node, text, new InlineContext());
            return text.ToString();
        }

        private readonly record struct InlineContext(bool InStrong = false, bool InEmphasis = false, bool InStrike = false);

        private void Inline(Node node, StringBuilder into, InlineContext context)
        {
            if (node is TextNode text)
            {
                into.Append(EscapeInline(CollapseWhitespace(WebUtility.HtmlDecode(text.Text))));
                return;
            }

            var element = (Element)node;
            switch (element.Name)
            {
                case "br":
                    into.Append(LineBreak);
                    return;
                case "img":
                    into.Append(Image(element));
                    return;
                case "strong" or "b":
                    Wrapped(element, into, context.InStrong ? "" : "**", context with { InStrong = true });
                    return;
                case "em" or "i" or "cite" or "dfn":
                    Wrapped(element, into, context.InEmphasis ? "" : "*", context with { InEmphasis = true });
                    return;
                case "del" or "s" or "strike":
                    Wrapped(element, into, context.InStrike ? "" : "~~", context with { InStrike = true });
                    return;
                case "code" or "tt" or "var" or "kbd" or "samp":
                    into.Append(CodeHoldingLinks(element, context) ?? CodeSpan(element));
                    return;
                case "sub" or "sup":
                    // Its outer spaces outside it: "G<sub> dif</sub>" is two words.
                    var inner = Children(element, context);
                    var core = inner.Trim();
                    if (core.Length == 0)
                    {
                        into.Append(inner.Length > 0 ? " " : "");
                        return;
                    }

                    if (char.IsWhiteSpace(inner[0]))
                        into.Append(' ');
                    into.Append('<').Append(element.Name).Append('>').Append(core).Append("</").Append(element.Name).Append('>');
                    if (char.IsWhiteSpace(inner[^1]))
                        into.Append(' ');
                    return;
                case "q":
                    into.Append('"').Append(Children(element, context)).Append('"');
                    return;
                case "a":
                    into.Append(Link(element, context));
                    return;
                default:
                    // font, span, u, small, big, abbr, ins, ... and a block tag met inside inline text.
                    into.Append(Children(element, context));
                    return;
            }
        }

        private string Children(Element element, InlineContext context)
        {
            var text = new StringBuilder();
            foreach (var child in element.Children)
                Inline(child, text, context);
            return text.ToString();
        }

        // `**` round the content with its outer spaces moved outside, so "<b> x </b>" is " **x** ".
        private void Wrapped(Element element, StringBuilder into, string marker, InlineContext context)
        {
            var inner = Children(element, context);
            var trimmed = inner.Trim(' ', LineBreak);
            if (trimmed.Length == 0)
            {
                into.Append(inner);
                return;
            }

            var leading = inner[..inner.IndexOf(trimmed, StringComparison.Ordinal)];
            var trailing = inner[(leading.Length + trimmed.Length)..];
            into.Append(leading).Append(marker).Append(trimmed).Append(marker).Append(trailing);
        }

        // A code span is text alone, so a link inside one would be lost: "<code><a href=...>Name</a></code>",
        // how MSL names a class in prose, is the link with its label in code; any other code holding a link
        // keeps the link and gives up the code. Null when the element holds no link.
        private string? CodeHoldingLinks(Element code, InlineContext context)
        {
            if (!Contains(code, "a"))
                return null;

            var meaningful = code.Children.Where(c => !IsBlank(c)).ToList();
            if (meaningful is [Element { Name: "a" } anchor])
            {
                var label = new Element(code.Name, []);
                label.Children.AddRange(anchor.Children);
                var relabelled = new Element("a", anchor.Attributes);
                relabelled.Children.Add(label);
                return Link(relabelled, context);
            }

            return Children(code, context);
        }

        private static string CodeSpan(Element element)
        {
            var raw = new StringBuilder();
            RawText(element, raw);
            var code = CollapseWhitespace(raw.ToString()).Trim();
            // "<tt>&nbsp;</tt>" between two words, as MSL's grammar page spaces its keywords, is the space.
            if (code.Length == 0)
                return raw.Length > 0 ? " " : string.Empty;
            var ticks = new string('`', LongestRun(code, '`') + 1);
            var pad = code.StartsWith('`') || code.EndsWith('`') ? " " : "";
            // Its outer spaces outside it, as for emphasis: "uses<code> noEvent </code>around" is three words.
            var text = raw.ToString();
            var before = text.Length > 0 && char.IsWhiteSpace(text[0]) ? " " : "";
            var after = text.Length > 0 && char.IsWhiteSpace(text[^1]) ? " " : "";
            return before + ticks + pad + code + pad + ticks + after;
        }

        private string Link(Element anchor, InlineContext context)
        {
            var text = Children(anchor, context);
            var href = TargetOf(anchor, "href");

            // A named anchor, or a link within the page: the reader has the whole page already.
            if (string.IsNullOrEmpty(href) || href.StartsWith('#'))
                return text;

            var target = rewriteTarget?.Invoke(href) ?? href;
            var label = text.Trim(' ', LineBreak);
            // No label: the target, with the space the label held kept round it ("A<a href=x> </a>first").
            if (label.Length == 0)
                return (text.Length > 0 ? " " : "") + Destination(target) + (text.Length > 0 ? " " : "");

            // "<a href="https://x">https://x</a>" says it once.
            if (label == target || "mailto:" + label == href)
                return text;
            if (label == href)
                return text.Replace(label, target);

            var leading = text[..text.IndexOf(label, StringComparison.Ordinal)];
            var trailing = text[(leading.Length + label.Length)..];
            return leading + "[" + label.Replace(LineBreak, ' ') + "](" + Destination(target) + ")" + trailing;
        }

        private string Image(Element img)
        {
            var src = TargetOf(img, "src");
            if (string.IsNullOrEmpty(src))
                return string.Empty;

            var target = rewriteTarget?.Invoke(src) ?? src;
            var alt = img.Attribute("alt")?.Trim();
            if (string.IsNullOrEmpty(alt))
                alt = src[(src.LastIndexOfAny(['/', '\\']) + 1)..];
            return "![" + CollapseWhitespace(alt) + "](" + Destination(target) + ")";
        }

        // A destination with a space or a bracket in it is written <...>, as CommonMark allows.
        private static string Destination(string target) =>
            target.Any(c => char.IsWhiteSpace(c) || c is '(' or ')' or '<' or '>') ? "<" + target.Replace(">", "%3E") + ">" : target;

        // ---- text ------------------------------------------------------------------------------------

        // A paragraph's lines, each trimmed, with no blank line at either end and at most one together.
        // In a table cell a line is never read as a list or heading, so nothing there is escaped.
        private string Paragraph(string inline)
        {
            var lines = inline.Split(LineBreak).Select(l => CollapseWhitespace(l).Trim()).ToList();
            var kept = new List<string>();
            foreach (var line in lines)
            {
                if (line.Length == 0 && (kept.Count == 0 || kept[^1].Length == 0))
                    continue;
                kept.Add(line);
            }

            while (kept.Count > 0 && kept[^1].Length == 0)
                kept.RemoveAt(kept.Count - 1);
            return string.Join("\n", _cellDepth > 0 ? kept : kept.Select(EscapeLineStart));
        }

        // Prose that starts a line the way a list item, heading or quote does - "<br>- normally, ..." in
        // MSL - would be read as one, so its marker is escaped; so is a line of only "-", "=", "*" or "_",
        // which is a rule, or makes the line above it a heading.
        private static string EscapeLineStart(string line)
        {
            if (line.Length > 0 && line[0] is '-' or '=' or '*' or '_' && line.All(c => c == line[0] || c == ' '))
                return "\\" + line;

            var marker = 0;
            if (line.Length > 0 && line[0] is '-' or '+' or '*' or '>')
                marker = 1;
            else if (line.StartsWith('#'))
                marker = line.TakeWhile(c => c == '#').Count();
            else if (line.Length > 0 && char.IsAsciiDigit(line[0]))
            {
                var digits = line.TakeWhile(char.IsAsciiDigit).Count();
                if (digits < line.Length && line[digits] is '.' or ')')
                    marker = digits + 1;
            }

            if (marker == 0 || (marker < line.Length && line[marker] != ' ') || line.StartsWith("**", StringComparison.Ordinal))
                return line;
            // "1. x" is escaped at its full stop; a backslash before a digit is only a backslash.
            return char.IsAsciiDigit(line[0]) ? line[..(marker - 1)] + "\\" + line[(marker - 1)..] : "\\" + line;
        }

        // What in prose a Markdown reader would take for markup, escaped so it stays the character:
        // - "*", which pairs into emphasis even inside a word: "cv*m*der(T)" read as "cv" "m" in italics "der(T)"
        // - "_" where it can open or close emphasis, at a word's edge; inside one ("m_flow") it cannot
        // - "`", which opens a code span, and "|", which starts a table (MSL's grammar page writes its
        //   alternatives one to a line, each "| ...")
        // - "<" before a letter, "/", "!" or "?" - prose about a tag ("the &lt;html&gt; tag") decodes to
        //   "<html>" - and one at the end of the text, whose next character is the next element's
        //   ("&lt;<a href=mailto:..>a@b</a>&gt;")
        private static string EscapeInline(string text)
        {
            if (text.IndexOfAny(['*', '_', '`', '<', '|']) < 0)
                return text;

            var escaped = new StringBuilder(text.Length + 8);
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                var escape = c switch
                {
                    '*' or '`' or '|' => true,
                    '_' => !(i > 0 && char.IsLetterOrDigit(text[i - 1]) && i + 1 < text.Length && char.IsLetterOrDigit(text[i + 1])),
                    '<' => i + 1 == text.Length || char.IsAsciiLetter(text[i + 1]) || text[i + 1] is '/' or '!' or '?',
                    _ => false,
                };
                if (escape)
                    escaped.Append('\\');
                escaped.Append(c);
            }

            return escaped.ToString();
        }

        private static string OneLine(string text) =>
            CollapseWhitespace(text.Replace(LineBreak, ' ').Replace('\n', ' ')).Trim();

        // Every run of whitespace - a non-breaking space included, which is how &nbsp; arrives - one space.
        // The line-break marker is not whitespace to char.IsWhiteSpace, so it survives.
        private static string CollapseWhitespace(string text)
        {
            var result = new StringBuilder(text.Length);
            var space = false;
            foreach (var c in text)
            {
                if (char.IsWhiteSpace(c))
                {
                    space = true;
                    continue;
                }

                if (space)
                {
                    result.Append(' ');
                    space = false;
                }

                result.Append(c);
            }

            if (space)
                result.Append(' ');
            return result.ToString();
        }

        private static string Indent(string body, string firstPrefix)
        {
            var rest = new string(' ', firstPrefix.Length);
            var lines = body.Split('\n');
            return string.Join("\n", lines.Select((l, i) => i == 0 ? firstPrefix + l : l.Length == 0 ? l : rest + l));
        }

        private static int LongestRun(string text, char c)
        {
            int longest = 0, run = 0;
            foreach (var ch in text)
            {
                run = ch == c ? run + 1 : 0;
                longest = Math.Max(longest, run);
            }

            return longest;
        }
    }
}
