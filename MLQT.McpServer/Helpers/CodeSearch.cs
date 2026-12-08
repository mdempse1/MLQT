using System.Text.RegularExpressions;
using ModelicaGraph;
using ModelicaGraph.DataTypes;
using MLQT.McpServer.Dtos;
using MLQT.Services.Interfaces;

namespace MLQT.McpServer.Helpers;

/// <summary>
/// Search the source of every loaded class for text, the way an agent otherwise greps <c>.mo</c> files:
/// in the 2026-10-18 sessions about 240 reads went round MLQT through grep, sed and cat, looking for
/// where a name is used, a <c>Placement</c> or a <c>connect</c> (B503).
/// </summary>
/// <remarks>
/// <para><b>Each line is reported once, for the innermost class that holds it.</b> A class's stored
/// source includes the classes nested in it that are written inline, and each of those is a class of
/// its own; searching both would report the line twice. So each nested class's text is masked out of
/// its parent's before the parent is searched.</para>
/// <para><b>A file line is given only when it can be trusted</b>: when the stored source is still the
/// file's slice (<see cref="ModelNode.SourceMatchesFile"/>), through <see cref="ModelNode.TrimElision"/>
/// for a package whose standalone children were cut out. Otherwise the line within the class stands
/// alone, as a finding's does.</para>
/// </remarks>
internal static class CodeSearch
{
    public const int MaxLimit = 500;
    private const int MaxLineLength = 200;

    public static object Run(
        ILibraryDataService libraries, string query, bool regex, bool ignoreCase, string? libraryId,
        int limit, int offset, CancellationToken cancellationToken = default,
        int maxCharacters = ReplyBudget.DefaultCharacters)
    {
        if (string.IsNullOrEmpty(query))
            return new ToolError("query must be the text to look for in the code.");

        // Where on the line the query matched, or null: the snippet is cut around it.
        Func<string, (int Index, int Length)?> matches;
        if (regex)
        {
            Regex pattern;
            try
            {
                pattern = new Regex(query, RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : 0),
                    TimeSpan.FromSeconds(2));
            }
            catch (ArgumentException ex)
            {
                return new ToolError($"query is not a valid regular expression: {ex.Message}");
            }
            matches = line => pattern.Match(line) is { Success: true } m ? (m.Index, m.Length) : null;
        }
        else
        {
            var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            matches = line => line.IndexOf(query, comparison) is var at and >= 0 ? (at, query.Length) : null;
        }

        string? onlyLibrary = null;
        if (libraryId is not null)
        {
            var (library, error) = EntityResolver.ResolveLibrary(libraries, libraryId);
            if (error is not null)
                return error;
            onlyLibrary = library!.Id;
        }

        var models = libraries.GetAllModels()
            .Where(m => !m.IsParseFailurePlaceholder && IsSearchable(m))
            .Where(m => onlyLibrary is null || libraries.GetOwningLibrary(m.Id)?.Id == onlyLibrary)
            .ToList();
        var nestedByParent = models
            .Where(m => m.IsNested && m.ParentModelName is not null)
            .GroupBy(m => m.ParentModelName!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var items = new List<CodeSearchItem>();
        var total = 0;
        try
        {
            foreach (var model in models.OrderBy(m => m.Id, StringComparer.Ordinal))
            {
                // Before each class, so a cancelled search stops once the class it is reading is done.
                cancellationToken.ThrowIfCancellationRequested();
                var code = model.Definition.ModelicaCode;
                if (string.IsNullOrEmpty(code))
                    continue;
                var lines = code.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
                var masked = NestedLines(code, lines.Length, nestedByParent.GetValueOrDefault(model.Id));
                string? filePath = null;
                for (var i = 0; i < lines.Length; i++)
                {
                    if (masked.Contains(i) || matches(lines[i]) is not { } match)
                        continue;
                    total++;
                    if (total <= offset || items.Count >= limit)
                        continue;
                    filePath ??= FilePathOf(libraries, model);
                    items.Add(new CodeSearchItem(model.Id, i + 1, filePath, FileLine(model, i + 1),
                        Shorten(lines[i], match.Index, match.Length)));
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return new ToolError("The regular expression took too long on a line; simplify it.");
        }

        // Cut to the reply's budget too: 200 lines were 50,553 characters, the file path repeated on each.
        var shown = ReplyBudget.Take(items, maxCharacters);
        var note = ReplyBudget.CutNote(shown.Count, items.Count, maxCharacters,
            $"The next page starts at offset {offset + shown.Count}.");
        return new CodeSearchResult(query, total, offset, shown.Count, total > offset + shown.Count, shown, note);
    }

    /// <summary>
    /// Whether a class's stored source is code to search: a class read from source, or a supplied one,
    /// whose stored source is the text its host supplied - exactly what <c>mlqt_get_class</c>'s source
    /// view returns for it, so a hit shows nothing that view would not. Not a class recovered from
    /// documentation: its stored source is a declaration MLQT synthesized from help pages, which nobody
    /// wrote and which would answer a search for code that is not there.
    /// </summary>
    internal static bool IsSearchable(ModelNode model) =>
        ReadOnlySources.KindOf(model) != ReadOnlySourceKind.RecoveredFromDocumentation;

    // The 0-based lines of 'code' that belong to a class nested in it with a node of its own.
    private static HashSet<int> NestedLines(string code, int lineCount, List<ModelNode>? nested)
    {
        var masked = new HashSet<int>();
        if (nested is null)
            return masked;
        var text = code.Replace("\r\n", "\n", StringComparison.Ordinal);
        foreach (var child in nested)
        {
            // Found once, and without a read-only class's banner when that is how the package holds it
            // (InlineClassText): a supplied package reported its children's lines as its own too.
            var childCode = child.Definition.ModelicaCode?.Replace("\r\n", "\n", StringComparison.Ordinal);
            if (childCode is null || InlineClassText.Locate(text, childCode) is not { } found)
                continue;
            var first = text.AsSpan(0, found.Start).Count('\n');
            var last = first + text.AsSpan(found.Start, found.Length).Count('\n');
            for (var line = first; line <= last && line < lineCount; line++)
                masked.Add(line);
        }
        return masked;
    }

    private static string? FilePathOf(ILibraryDataService libraries, ModelNode model) =>
        model.ContainingFileId is { } fileId ? libraries.CombinedGraph.GetNode<FileNode>(fileId)?.FilePath : null;

    private static int? FileLine(ModelNode model, int classLine)
    {
        if (!model.SourceMatchesFile || model.StartLine <= 0)
            return null;
        var sourceLine = model.TrimElision?.ToSourceLine(classLine) ?? classLine;
        return model.StartLine + sourceLine - 1;
    }

    /// <summary>
    /// The line trimmed, and when it is longer than <see cref="MaxLineLength"/>, the part of it around
    /// the match, with "…" where text was cut. Cut from the start, a library example's extends clause -
    /// often one line of a thousand characters - lost the very modifier the search had found.
    /// </summary>
    internal static string Shorten(string line, int matchIndex, int matchLength)
    {
        var trimmed = line.Trim();
        if (trimmed.Length <= MaxLineLength)
            return trimmed;

        var lead = line.Length - line.TrimStart().Length;
        var at = Math.Clamp(matchIndex - lead, 0, trimmed.Length);
        var length = Math.Min(matchLength, trimmed.Length - at);

        // The match in the middle of the window, or from its start when it is longer than the window.
        var start = length >= MaxLineLength ? at : at - (MaxLineLength - length) / 2;
        start = Math.Clamp(start, 0, trimmed.Length - MaxLineLength);
        var end = start + MaxLineLength;
        return (start > 0 ? "…" : "") + trimmed[start..end] + (end < trimmed.Length ? "…" : "");
    }
}
