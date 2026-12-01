using System.Text.RegularExpressions;
using ModelicaGraph;
using ModelicaGraph.DataTypes;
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
    public string Html { get; } = ModelicaStringEscapes.Unescape(Written);

    public string Where => $"{File}:{Line} ({Kind})";
}

/// <summary>
/// Every documentation string under the roots <c>MLQT_FIDELITY_CORPUS</c> names, read straight from the
/// files: a regular expression rather than the parser, because a nested class's documentation is in its
/// package's file and <c>DocumentationExtractor</c> reads only the outermost class's. Only an
/// <c>info</c> or <c>revisions</c> inside a <c>Documentation(...)</c> counts, not any modification of
/// that name.
/// </summary>
internal static partial class DocumentationCorpus
{
    public const string Variable = "MLQT_FIDELITY_CORPUS";

    [GeneratedRegex(@"\bDocumentation\s*\(")]
    private static partial Regex DocumentationAnnotation();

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
                foreach (Match annotation in DocumentationAnnotation().Matches(source))
                {
                    var start = annotation.Index + annotation.Length;
                    var arguments = source[start..ClosingParenthesis(source, start)];
                    foreach (Match argument in Argument().Matches(arguments))
                    {
                        var written = string.Concat(StringLiteral().Matches(argument.Groups[2].Value).Select(m => m.Value[1..^1]));
                        if (written.Length == 0)
                            continue;
                        var line = 1 + source.AsSpan(0, start + argument.Index).Count('\n');
                        yield return new DocumentationString(root, file, line, argument.Groups[1].Value, written);
                    }
                }
            }
    }

    // Where the parenthesis opened just before `start` closes, string literals skipped; the end of the text
    // when it does not.
    private static int ClosingParenthesis(string source, int start)
    {
        var depth = 1;
        for (var i = start; i < source.Length; i++)
        {
            switch (source[i])
            {
                case '"':
                    for (i++; i < source.Length && source[i] != '"'; i++)
                        if (source[i] == '\\')
                            i++;
                    break;
                case '(':
                    depth++;
                    break;
                case ')' when --depth == 0:
                    return i;
            }
        }

        return source.Length;
    }

    /// <summary>
    /// The libraries under <paramref name="roots"/> as <c>GraphBuilder</c> wants them: a root that is a
    /// library (it holds a <c>package.mo</c>), each folder in a root that is one, its name before any
    /// version (<c>Modelica 4.0.0</c>), and each single-file library in a root.
    /// </summary>
    public static List<LibraryInfo> Libraries(IEnumerable<string> roots)
    {
        var libraries = new List<LibraryInfo>();
        foreach (var root in roots.Where(Directory.Exists))
        {
            if (File.Exists(Path.Combine(root, "package.mo")))
                libraries.Add(new LibraryInfo(NameOf(root), root));
            foreach (var folder in Directory.EnumerateDirectories(root).Where(d => File.Exists(Path.Combine(d, "package.mo"))))
                libraries.Add(new LibraryInfo(NameOf(folder), folder));
            foreach (var file in Directory.EnumerateFiles(root, "*.mo").Where(f => Path.GetFileName(f) != "package.mo"))
                libraries.Add(new LibraryInfo(Path.GetFileNameWithoutExtension(file), root));
        }

        return libraries;

        static string NameOf(string folder) => Path.GetFileName(folder.TrimEnd('/', '\\')).Split(' ')[0];
    }

    /// <summary>A <c>modelica://</c> resource's file, resolved as the MCP server resolves it; null when it
    /// is not one or is not there, and the converter then keeps the URI.</summary>
    public static string? ResolveResource(string target, List<LibraryInfo> libraries, string? referencingFile) =>
        GraphBuilder.ResolveModelicaLinkTarget(target, libraries, referencingFile);
}
