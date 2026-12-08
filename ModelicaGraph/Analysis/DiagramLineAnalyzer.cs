using ModelicaGraph.DataTypes;
using ModelicaGraph.Diagrams;
using ModelicaParser.DataTypes;
using RuleIdsRef = ModelicaParser.StyleRules.RuleIds;

namespace ModelicaGraph.Analysis;

/// <summary>
/// The lines a class's connections are drawn with (B535): <c>MLQT.Diagram.LineThroughComponent</c>,
/// <c>MLQT.Diagram.LineAlongAnotherLine</c>, <c>MLQT.Diagram.LineEndOffConnector</c> and
/// <c>MLQT.Diagram.DiagonalLine</c>, one rule per kind of <see cref="DiagramLineFaults"/>.
/// </summary>
/// <remarks>
/// <para><b>A thin wrapper over the report</b> the MCP server's layout view gives and its router is
/// held to, so the desktop app, <c>mlqt check</c>, <c>mlqt_check</c> and an agent's layout view say the
/// same of one diagram. What the report cannot see it does not judge: a component not loaded, an
/// encrypted one whose icon or connector places are not recovered, a replaceable component's
/// connectors, a nested connect, a Line whose points are an expression.</para>
///
/// <para><b>A connect with no Line is not a finding</b> (the user's decision): Modelica allows it. The
/// report's <c>noLine</c> is for an agent, which <c>route_connections</c> can draw one for.</para>
///
/// <para><b>One finding per connect and kind</b>, on the connect's line, with every place the report
/// found in the message: a line through one component in two segments, or with three diagonal
/// segments, is one thing to mend. Its <c>ElementPath</c> is the connect's two ports, normalised and in
/// order, as <c>MLQT.Connection.Duplicate</c> names one, and its <c>Discriminator</c> what else it is
/// about - the component it runs through, or the port it ends off; a line along others is one finding
/// naming them all in its message, with none, since a trunk of N lines would otherwise be N squared
/// findings. A base class's line through a component the
/// class declares is the exception: the class can only move the component, so the finding is the
/// component's, at its declaration, where an <c>__MLQT(suppress=...)</c> on it waives it.</para>
/// </remarks>
public sealed class DiagramLineAnalyzer : IGraphAnalyzer
{
    /// <inheritdoc/>
    public string Name => "DiagramLineAnalyzer";

    /// <inheritdoc/>
    public IReadOnlyList<string> RuleIds { get; } =
        [RuleIdsRef.LineThroughComponent, RuleIdsRef.LineAlongAnotherLine, RuleIdsRef.LineEndOffConnector, RuleIdsRef.DiagonalLine];

    private static readonly IReadOnlyDictionary<string, string> RuleOf = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [DiagramLineFaults.ThroughComponent] = RuleIdsRef.LineThroughComponent,
        [DiagramLineFaults.OnAnotherLine] = RuleIdsRef.LineAlongAnotherLine,
        [DiagramLineFaults.EndOffConnector] = RuleIdsRef.LineEndOffConnector,
        [DiagramLineFaults.Diagonal] = RuleIdsRef.DiagonalLine,
    };

    /// <inheritdoc/>
    public IEnumerable<Finding> Analyze(GraphAnalysisContext context)
    {
        var enabled = RuleIds.Where(id => context.Settings.SeverityFor(id) != RuleSeverity.Off).ToHashSet(StringComparer.Ordinal);
        if (enabled.Count == 0)
            return [];

        var models = context.Models;
        var perClass = new List<Finding>?[models.Count];
        // The graph does not change during an analysis, so each class placed as a component is read
        // once for the run rather than once in every class placing it - 70% of the time over MSL.
        var types = new DiagramTypeCache();
        Parallel.For(0, models.Count, i =>
        {
            var model = models[i];
            if (model.IsExternalStub || model.IsParseFailurePlaceholder || !MayHaveFaults(model.Definition.ModelicaCode))
                return;

            try
            {
                // Borrowed, so the class is parsed once for everything that collects its members
                // rather than once for each, and released again after.
                perClass[i] = model.Definition.Borrow(
                    _ => FindingsFor(context.Graph, model, enabled, types, context.Settings.BusLinesMayGather).ToList(), []);
            }
            catch
            {
                // A class that cannot be judged is skipped rather than breaking the run, as the other
                // analyses do; it reports nothing it is not sure of.
            }
        });

        return perClass.Where(f => f is not null).SelectMany(f => f!).ToList();
    }

    // Only a class that writes a connect, or places a component a base's line could run through, can be
    // at fault - which leaves most of a library's classes unparsed here.
    private static bool MayHaveFaults(string? code)
        => code is not null
           && (code.Contains("connect", StringComparison.Ordinal)
               || (code.Contains("Placement", StringComparison.Ordinal) && code.Contains("extends", StringComparison.Ordinal)));

    /// <summary>The findings for one class, at its own lines.</summary>
    internal static IEnumerable<Finding> FindingsFor(
        DirectedGraph graph, ModelNode model, IReadOnlySet<string> enabled, DiagramTypeCache? types = null,
        bool busLinesMayGather = false)
    {
        var code = model.Definition.ModelicaCode ?? string.Empty;
        var faults = DiagramLineFaults.Find(graph, model.Id, code, types, busLinesMayGather)
            .Where(f => RuleOf.TryGetValue(f.Kind, out var rule) && enabled.Contains(rule));

        // A line along others is one finding however many it runs along: Buildings' room model draws a
        // trunk of twenty heat-port lines, and a finding per pair was 554 findings for one diagram.
        foreach (var group in faults.GroupBy(f => (f.Kind, Pair: Pair(f.PortA, f.PortB),
                     Other: f.Kind == DiagramLineFaults.OnAnotherLine && f.InheritedFrom is null ? null : f.Other, f.InheritedFrom)))
        {
            var first = group.First();
            var inherited = first.InheritedFrom is not null;
            var where = string.Join("; ", group.Select(f => f.Detail).Distinct(StringComparer.Ordinal));
            yield return new Finding
            {
                RuleId = RuleOf[first.Kind],
                ModelId = model.Id,
                ElementPath = inherited ? first.Other : group.Key.Pair,
                Discriminator = inherited
                    ? group.Key.Pair
                    : group.Key.Other is { } other ? Normalised(other) : null,
                Message = $"connect({first.PortA}, {first.PortB}): {where}",
                LineNumber = first.Line,
            };
        }
    }

    // The connect's two ports, as MLQT.Connection.Duplicate names one, so either way round is one connect.
    private static string Pair(string portA, string portB)
    {
        var (a, b) = (ConnectionIntegrityAnalyzer.Normalised(portA), ConnectionIntegrityAnalyzer.Normalised(portB));
        return string.CompareOrdinal(a, b) <= 0 ? $"{a}, {b}" : $"{b}, {a}";
    }

    // The other connect named as `connect(a, b)` is reduced to its ports the same way; a port or a
    // component name is normalised as a port.
    private static string Normalised(string other)
        => other.StartsWith("connect(", StringComparison.Ordinal) && other.EndsWith(')')
           && other[8..^1].Split(',') is [var a, var b]
            ? Pair(a, b)
            : ConnectionIntegrityAnalyzer.Normalised(other);
}
