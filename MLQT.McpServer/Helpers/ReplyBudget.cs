using System.Text.Json;
using MLQT.McpServer.Dtos;
using MLQT.McpServer.Services;

namespace MLQT.McpServer.Helpers;

/// <summary>
/// How much of a list a reply may carry, in characters of the JSON the client reads. A count of items is
/// no measure of that: 200 style findings were 60,932 to 102,193 characters, 361 listed findings
/// 241,677, and 200 lines of code 50,553 - every one past what the client accepts, so each was saved to
/// a file the agent had to parse with a script (a 2026-12 session's report).
/// </summary>
internal static class ReplyBudget
{
    /// <summary>
    /// The default: under what Claude Code accepts from a tool (25,000 tokens), with room for the rest
    /// of the reply, since JSON with escaped paths runs at two to three characters a token.
    /// </summary>
    internal const int DefaultCharacters = 30_000;

    /// <summary>The least a caller may ask for, so a page always holds something worth reading.</summary>
    internal const int MinCharacters = 2_000;

    /// <summary>The parameter's description, the same wherever it is taken.</summary>
    internal const string Parameter =
        "Most characters of findings or items in the reply (default 30000, least 2000). A list is cut to fit, " +
        "and the reply says so: page on from where it stopped.";

    /// <summary>The budget a caller asked for, or the default for none.</summary>
    public static int Of(int? maxCharacters) =>
        maxCharacters is null or <= 0 ? DefaultCharacters : Math.Max(maxCharacters.Value, MinCharacters);

    /// <summary>
    /// The items from the start of <paramref name="items"/> whose JSON fits <paramref name="maxCharacters"/>
    /// between them - always the first, so a page is never empty for want of room.
    /// </summary>
    public static List<T> Take<T>(IEnumerable<T> items, int maxCharacters)
    {
        var kept = new List<T>();
        var used = 0;
        foreach (var item in items)
        {
            var size = JsonSerializer.Serialize(item, McpServerJson.Options).Length + 1;
            if (kept.Count > 0 && used + size > maxCharacters)
                break;
            kept.Add(item);
            used += size;
        }
        return kept;
    }

    /// <summary>What <paramref name="items"/> cost of a budget, counted as <see cref="Take{T}"/> counts it.</summary>
    public static int SizeOf<T>(IEnumerable<T> items) =>
        items.Sum(item => JsonSerializer.Serialize(item, McpServerJson.Options).Length + 1);

    /// <summary>
    /// A page of search results kept to <paramref name="maxCharacters"/>, and the note saying where to go on
    /// from when the budget, not the limit, ended it.
    /// </summary>
    public static (List<T> Items, string? Note) Page<T>(IReadOnlyCollection<T> page, int offset, int maxCharacters)
    {
        var kept = Take(page, maxCharacters);
        return (kept, CutNote(kept.Count, page.Count, maxCharacters, $"Ask again with offset={offset + kept.Count} for the rest."));
    }

    /// <summary>The note for a list the budget cut, or null when it did not.</summary>
    public static string? CutNote(int shown, int wanted, int maxCharacters, string howToGoOn) =>
        shown >= wanted
            ? null
            : $"{shown} of {wanted} shown, to keep the reply under {maxCharacters} characters. {howToGoOn}";
}

/// <summary>
/// The filters and the summary mode <c>mlqt_check</c>'s style check and <c>mlqt_list_findings</c> share,
/// so a library's findings can be narrowed to the ones in hand rather than paged through.
/// </summary>
/// <param name="RuleId">A rule id, or the start of one: <c>MLQT.Diagram.</c> keeps every diagram rule.</param>
/// <param name="ClassPrefix">A class, and the classes inside it.</param>
/// <param name="Summary">Counts by rule and by class instead of the findings.</param>
internal sealed record FindingQuery(string? RuleId = null, string? ClassPrefix = null, bool Summary = false,
    int MaxCharacters = ReplyBudget.DefaultCharacters)
{
    public static FindingQuery Default { get; } = new();

    public bool Keeps(string? ruleId, string modelId) =>
        (string.IsNullOrWhiteSpace(RuleId) || (ruleId?.StartsWith(RuleId.Trim(), StringComparison.Ordinal) ?? false))
        && (string.IsNullOrWhiteSpace(ClassPrefix) || IsIn(modelId, ClassPrefix.Trim()));

    private static bool IsIn(string modelId, string prefix) =>
        string.Equals(modelId, prefix, StringComparison.Ordinal)
        || modelId.StartsWith(prefix.EndsWith('.') ? prefix : prefix + ".", StringComparison.Ordinal);

    /// <summary>
    /// Findings counted by rule and by class, most first. The classes are kept to
    /// <paramref name="maxCharacters"/>, most findings first, and <see cref="FindingCounts.ClassesNotShown"/>
    /// says how many were left out: a library the size of MSL has a tally for every class with a finding,
    /// and the summary is what the guidance says to ask for first.
    /// </summary>
    public static FindingCounts Count(IEnumerable<(string? RuleId, string ModelId)> findings, int maxCharacters = ReplyBudget.DefaultCharacters)
    {
        var list = findings.ToList();
        static IReadOnlyList<FindingTally> Tally(IEnumerable<string> keys) => keys
            .GroupBy(k => k, StringComparer.Ordinal)
            .Select(g => new FindingTally(g.Key, g.Count()))
            .OrderByDescending(t => t.Count).ThenBy(t => t.Name, StringComparer.Ordinal)
            .ToList();
        var byRule = Tally(list.Select(f => f.RuleId ?? "(no rule id)"));
        var byClass = Tally(list.Select(f => f.ModelId));
        // What the rules leave; Take keeps the first class whatever that is.
        var shown = ReplyBudget.Take(byClass, maxCharacters - ReplyBudget.SizeOf(byRule));
        return new FindingCounts(byRule, shown, byClass.Count - shown.Count);
    }
}
