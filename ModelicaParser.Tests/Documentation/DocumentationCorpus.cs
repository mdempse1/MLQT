using System.Text.RegularExpressions;
using ModelicaParser.Documentation;
using ModelicaParser.Helpers;

namespace ModelicaParser.Tests.Documentation;

/// <summary>One <c>info</c> or <c>revisions</c> string of a library, as written and as HTML.</summary>
/// <param name="Library">The corpus root it was found under.</param>
/// <param name="File">The <c>.mo</c> file it is written in.</param>
/// <param name="Line">The line its argument starts on.</param>
/// <param name="Kind"><c>info</c> or <c>revisions</c>.</param>
/// <param name="Written">The string's contents with Modelica's escapes still in them.</param>
internal sealed record DocumentationString(string Library, string File, int Line, string Kind, string Written)
{
    public string Html { get; } = HtmlToMarkdown.UnescapeModelicaString(Written);

    public string Where => $"{File}:{Line} ({Kind})";
}

/// <summary>
/// Every documentation string under the roots <c>MLQT_FIDELITY_CORPUS</c> names, read straight from the
/// files: a regular expression rather than the parser, because a nested class's documentation is in its
/// package's file and <c>DocumentationExtractor</c> reads only the outermost class's.
/// </summary>
internal static partial class DocumentationCorpus
{
    public const string Variable = "MLQT_FIDELITY_CORPUS";

    // An info or revisions argument: the name, then one or more string literals joined by '+'.
    [GeneratedRegex("""\b(info|revisions)\s*=\s*((?:"(?:[^"\\]|\\.)*"\s*\+?\s*)+)""", RegexOptions.Singleline)]
    private static partial Regex Argument();

    [GeneratedRegex("\"(?:[^\"\\\\]|\\\\.)*\"", RegexOptions.Singleline)]
    private static partial Regex StringLiteral();

    /// <summary>The roots named, or none when the variable is unset - the test then has nothing to do.</summary>
    public static IReadOnlyList<string> Roots() =>
        (Environment.GetEnvironmentVariable(Variable) ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static IEnumerable<DocumentationString> Read(IEnumerable<string> roots)
    {
        foreach (var root in roots)
            foreach (var file in Directory.EnumerateFiles(root, "*.mo", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                var source = ModelicaFileEncoding.ReadAllTextOnly(file);
                foreach (Match argument in Argument().Matches(source))
                {
                    var written = string.Concat(StringLiteral().Matches(argument.Groups[2].Value).Select(m => m.Value[1..^1]));
                    if (written.Length == 0)
                        continue;
                    var line = 1 + source.AsSpan(0, argument.Index).Count('\n');
                    yield return new DocumentationString(root, file, line, argument.Groups[1].Value, written);
                }
            }
    }

    /// <summary>
    /// Resolves a <c>modelica://Library/path</c> resource to a file under one of <paramref name="roots"/>:
    /// a root that is the library, or a folder holding it (<c>Library</c>, or a versioned
    /// <c>Library 4.0.0</c>). Null when it is not there - the converter then keeps the URI.
    /// </summary>
    public static string? ResolveResource(string target, IEnumerable<string> roots)
    {
        const string scheme = "modelica://";
        if (!target.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            return null;
        var rest = target[scheme.Length..];
        var slash = rest.IndexOf('/');
        if (slash <= 0)
            return null;

        var segments = ModelicaName.Segments(rest[..slash]);
        var path = Uri.UnescapeDataString(rest[(slash + 1)..].TrimStart('/').Split('#')[0]);
        foreach (var root in roots)
        {
            var candidates = new List<string>();
            if (Path.GetFileName(root.TrimEnd('/', '\\')).Split(' ')[0] == segments[0])
                candidates.Add(root);
            candidates.Add(Path.Combine(root, segments[0]));
            if (Directory.Exists(root))
                candidates.AddRange(Directory.EnumerateDirectories(root, segments[0] + " *"));

            foreach (var library in candidates)
            {
                var file = Path.GetFullPath(Path.Combine([library, .. segments.Skip(1), .. path.Split('/')]));
                if (File.Exists(file))
                    return file;
            }
        }

        return null;
    }
}
