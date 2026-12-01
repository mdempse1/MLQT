using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using ModelicaGraph.DataTypes;

namespace ModelicaParser.Tests.Documentation;

/// <summary>One documentation string converted, with what the structure check found.</summary>
/// <param name="Markdown">The conversion the checks and the sizes are of, its <c>modelica://</c> links as
/// written.</param>
/// <param name="Differences">What the structure check found.</param>
/// <param name="Shown">What the report shows, when it differs: the conversion an agent is given, each
/// resource on disk as its file.</param>
internal sealed record ConvertedString(DocumentationString Source, string Markdown, List<string> Differences, string? Shown = null)
{
    public bool KeptHtmlTable => Markdown.Contains("<table>", StringComparison.Ordinal);
}

/// <summary>
/// A page to read the converter's output by eye: for a sample of each library's documentation strings,
/// the original as a browser draws it, the Markdown an agent is given, and that Markdown drawn. The
/// sample is every string the structure check flagged, the tables kept as HTML, each library's largest
/// strings and a seeded random draw, so two runs over the same libraries show the same rows.
/// </summary>
internal static partial class MarkdownReport
{
    public const string Variable = "MLQT_MARKDOWN_REPORT";
    public const string SampleVariable = "MLQT_MARKDOWN_REPORT_SAMPLE";

    private const int Flagged = 100;
    private const int HtmlTables = 20;
    private const int Largest = 10;

    [GeneratedRegex("""(src|href)\s*=\s*(["'])(.*?)\2""", RegexOptions.IgnoreCase)]
    private static partial Regex Target();

    public static void Write(string path, IReadOnlyList<ConvertedString> all, IReadOnlyList<string> roots,
        List<LibraryInfo> libraries, int sample)
    {
        var html = new StringBuilder();
        html.Append("""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Markdown Converter Review</title>
            <style>
            :root { --bg:#fff; --fg:#1d1d1f; --muted:#6e6e73; --line:#d8d8dc; --panel:#f6f6f8; --flag:#b3261e; --ok:#1e7d32; }
            @media (prefers-color-scheme: dark) { :root { --bg:#161618; --fg:#ececf0; --muted:#9a9aa2; --line:#36363c; --panel:#1f1f23; --flag:#ff8a80; --ok:#81c784; } }
            body { margin:0; padding:16px; background:var(--bg); color:var(--fg); font:14px/1.45 system-ui, sans-serif; }
            h1 { font-size:20px; margin:0 0 4px; } h2 { font-size:17px; margin:28px 0 8px; border-bottom:1px solid var(--line); padding-bottom:4px; }
            .muted { color:var(--muted); } table.summary { border-collapse:collapse; margin:12px 0; }
            table.summary td, table.summary th { border:1px solid var(--line); padding:4px 8px; text-align:right; }
            table.summary td:first-child, table.summary th:first-child { text-align:left; }
            details { border:1px solid var(--line); border-radius:6px; margin:8px 0; background:var(--panel); }
            summary { cursor:pointer; padding:6px 10px; font-family:ui-monospace, monospace; font-size:12px; overflow-wrap:anywhere; }
            .why { font-family:system-ui, sans-serif; color:var(--muted); margin-left:8px; } .flag { color:var(--flag); font-weight:600; }
            .grid { display:grid; grid-template-columns:repeat(3, minmax(0, 1fr)); gap:8px; padding:8px; }
            @media (max-width:900px) { .grid { grid-template-columns:1fr; } }
            .grid > div { min-width:0; } .label { font-size:12px; color:var(--muted); margin-bottom:4px; }
            iframe, pre.md { width:100%; height:420px; resize:vertical; border:1px solid var(--line); border-radius:4px; background:#fff; box-sizing:border-box; }
            pre.md { margin:0; overflow:auto; padding:8px; font-size:12px; white-space:pre-wrap; overflow-wrap:anywhere; background:var(--bg); color:var(--fg); }
            </style></head><body>
            <h1>Markdown Converter Review</h1>
            """);
        html.Append($"<p class=\"muted\">{all.Count:N0} documentation strings from {roots.Count} root(s), generated {DateTime.Now:yyyy-MM-dd HH:mm}. " +
                    "Each row: the original HTML as a browser draws it, the Markdown an agent is given, and that Markdown drawn.</p>\n");

        html.Append("<table class=\"summary\"><tr><th>Library</th><th>Strings</th><th>Markdown / HTML</th><th>Tables kept as HTML</th><th>Structure differs</th></tr>\n");
        foreach (var root in roots)
        {
            var mine = all.Where(c => c.Source.Library == root).ToList();
            var htmlChars = mine.Sum(c => (long)c.Source.Html.Length);
            var mdChars = mine.Sum(c => (long)c.Markdown.Length);
            html.Append($"<tr><td><a href=\"#{Anchor(root)}\">{Encode(root)}</a></td><td>{mine.Count:N0}</td>" +
                        $"<td>{(htmlChars == 0 ? 0 : 100.0 * mdChars / htmlChars):F1}%</td>" +
                        $"<td>{mine.Count(c => c.KeptHtmlTable):N0}</td><td>{mine.Count(c => c.Differences.Count > 0):N0}</td></tr>\n");
        }

        html.Append("</table>\n");

        foreach (var root in roots)
        {
            var mine = all.Where(c => c.Source.Library == root).ToList();
            html.Append($"<h2 id=\"{Anchor(root)}\">{Encode(root)}</h2>\n");
            foreach (var (converted, why) in Sample(mine, sample))
                Row(html, converted, why, root, libraries);
        }

        html.Append("</body></html>\n");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, html.ToString());
    }

    private static List<(ConvertedString, string)> Sample(List<ConvertedString> strings, int random)
    {
        var chosen = new Dictionary<ConvertedString, List<string>>(ReferenceEqualityComparer.Instance);

        void Choose(IEnumerable<ConvertedString> which, string why)
        {
            foreach (var c in which)
            {
                if (!chosen.TryGetValue(c, out var reasons))
                    chosen[c] = reasons = [];
                reasons.Add(why);
            }
        }

        Choose(strings.Where(c => c.Differences.Count > 0).Take(Flagged), "structure differs");
        Choose(strings.Where(c => c.KeptHtmlTable).Take(HtmlTables), "table kept as HTML");
        Choose(strings.OrderByDescending(c => c.Source.Html.Length).Take(Largest), "largest");
        var rng = new Random(20261201);
        Choose(strings.OrderBy(_ => rng.Next()).Take(random), "random");

        return chosen.Select(kv => (kv.Key, string.Join(", ", kv.Value))).ToList();
    }

    private static void Row(StringBuilder html, ConvertedString converted, string why, string root, List<LibraryInfo> libraries)
    {
        var source = converted.Source;
        var shown = converted.Shown ?? converted.Markdown;
        var flagged = converted.Differences.Count > 0;
        var where = Path.GetRelativePath(root, source.File) + ":" + source.Line + " " + source.Kind;
        html.Append($"<details{(flagged ? " open" : "")}><summary>{Encode(where)}" +
                    $"<span class=\"why\">{Encode(why)} · {source.Html.Length:N0} → {converted.Markdown.Length:N0} chars</span>");
        if (flagged)
            html.Append($" <span class=\"flag\">{Encode(string.Join("; ", converted.Differences))}</span>");
        html.Append("</summary><div class=\"grid\">");

        html.Append("<div><div class=\"label\">Original HTML</div>");
        html.Append(Frame(WithFiles(source.Html, libraries, source.File)));
        html.Append("</div><div><div class=\"label\">Markdown, as an agent is given it</div><pre class=\"md\">");
        html.Append(Encode(shown));
        html.Append("</pre></div><div><div class=\"label\">Markdown, drawn</div>");
        html.Append(Frame(WithFiles(Markdown.ToHtml(DocumentStructure.ForMarkdig(shown), DocumentStructure.Pipeline), libraries, source.File)));
        html.Append("</div></div></details>\n");
    }

    // A page of its own, so a document's own markup and styles cannot reach the report; no scripts run.
    private static string Frame(string body) =>
        "<iframe sandbox=\"allow-same-origin\" loading=\"lazy\" srcdoc=\"" +
        Encode("<!doctype html><meta charset=\"utf-8\"><style>body{font:14px/1.45 system-ui,sans-serif;margin:8px;color:#1d1d1f;background:#fff}" +
               "img{max-width:100%}table{border-collapse:collapse}td,th{border:1px solid #ccc;padding:2px 6px;vertical-align:top}" +
               "pre{background:#f3f3f5;padding:6px;overflow:auto}</style>" + body) +
        "\"></iframe>";

    // Images and links shown from disk: a modelica:// resource or an absolute path becomes a file URL.
    private static string WithFiles(string html, List<LibraryInfo> libraries, string referencingFile) =>
        Target().Replace(html, m =>
        {
            var target = WebUtility.HtmlDecode(m.Groups[3].Value);
            var file = DocumentationCorpus.ResolveResource(target, libraries, referencingFile) ??
                       (Path.IsPathRooted(target) && File.Exists(target) ? target : null);
            return file is null ? m.Value : $"{m.Groups[1].Value}=\"{Encode(new Uri(file).AbsoluteUri)}\"";
        });

    private static string Anchor(string root) => "lib-" + Regex.Replace(root, "[^A-Za-z0-9]+", "-");

    private static string Encode(string text) => WebUtility.HtmlEncode(text);
}
