using System.Globalization;
using ModelicaGraph.DataTypes;
using ModelicaGraph.Diagrams;
using ModelicaParser.DataTypes;
using ModelicaParser.Visitors;
using RuleIdsRef = ModelicaParser.StyleRules.RuleIds;

namespace ModelicaGraph.Analysis;

/// <summary>
/// Where a class places its components on its diagram: <c>MLQT.Diagram.ComponentOutsideDiagram</c>,
/// a component placed beyond the diagram's coordinate system, and <c>MLQT.Diagram.ComponentOverlap</c>,
/// two components placed over each other.
/// </summary>
/// <remarks>
/// <para><b>Judged on Placement boxes</b> - the extent as drawn, rotation included
/// (<see cref="ComponentPlacement.Box"/>) - not on what each icon draws, so a component MLQT cannot
/// see is judged as well: where it is placed is written in the class, whatever its type.</para>
///
/// <para><b>Only what the class can move.</b> A component outside the diagram is reported only where
/// the class declares it; a connector of the class is never reported, since Modelica draws a class's
/// connectors on or beyond its edge. An overlap needs at least one of the two to be the class's own:
/// two a base places over each other are the base's to move. Between two of its own, the one declared
/// second is reported, naming the first; one over an inherited component is reported at itself.</para>
///
/// <para><b>Not an overlap:</b> boxes that meet within one unit either way, as a line's end may stop
/// short of its connector; one box wholly inside a larger one, which is a frame drawn round other
/// components; and two components both declared with a condition (<c>if</c>), which are often
/// alternatives drawn in one place.</para>
/// </remarks>
internal sealed class DiagramPlacementAnalyzer : IGraphAnalyzer
{
    // As for a line's end: a unit of slack either way, since libraries place off the grid by fractions.
    private const double Tolerance = 1.0;

    /// <inheritdoc/>
    public string Name => "DiagramPlacementAnalyzer";

    /// <inheritdoc/>
    public IReadOnlyList<string> RuleIds { get; } = [RuleIdsRef.ComponentOutsideDiagram, RuleIdsRef.ComponentOverlap];

    /// <inheritdoc/>
    public IEnumerable<Finding> Analyze(GraphAnalysisContext context)
    {
        var enabled = RuleIds.Where(id => context.Settings.SeverityFor(id) != RuleSeverity.Off).ToHashSet(StringComparer.Ordinal);
        if (enabled.Count == 0)
            return [];

        var models = context.Models;
        var perClass = new List<Finding>?[models.Count];
        var types = new DiagramTypeCache();
        Parallel.For(0, models.Count, i =>
        {
            var model = models[i];
            if (model.IsExternalStub || model.IsParseFailurePlaceholder
                || model.Definition.ModelicaCode?.Contains("Placement", StringComparison.Ordinal) != true)
                return;

            try
            {
                perClass[i] = model.Definition.Borrow(_ => FindingsFor(context.Graph, model, enabled, types).ToList(), []);
            }
            catch
            {
                // A class that cannot be judged is skipped rather than breaking the run.
            }
        });

        return perClass.Where(f => f is not null).SelectMany(f => f!).ToList();
    }

    /// <summary>The findings for one class, each at the declaration of the component to move.</summary>
    internal static IEnumerable<Finding> FindingsFor(
        DirectedGraph graph, ModelNode model, IReadOnlySet<string> enabled, DiagramTypeCache? types = null)
    {
        var code = model.Definition.ModelicaCode ?? string.Empty;
        var own = DiagramPlacements.Of(code);
        if (own.Count == 0)
            return [];

        // The class's own components with a Placement, in the order it declares them, with their lines.
        var declared = ClassBodyLocator.Analyze(code).Components
            .Where(c => own.ContainsKey(c.Name))
            .GroupBy(c => c.Name, StringComparer.Ordinal).Select(g => g.First())
            .Select((c, index) => (c.Name, Index: index, Line: LineAt(code, c.DeclStart)))
            .ToDictionary(c => c.Name, StringComparer.Ordinal);

        var locator = new ConnectorLocator(graph, model.Id, code, types: types);
        var findings = new List<Finding>();

        if (enabled.Contains(RuleIdsRef.ComponentOutsideDiagram))
        {
            var system = DiagramComponents.SystemOf(graph, model, DiagramLayer.Diagram).CoordinateExtent;
            var extent = Sorted(system);
            foreach (var (name, (_, _, line)) in declared.OrderBy(d => d.Value.Index))
            {
                var box = own[name].Box;
                if (Inside(box, extent) || locator.IsConnector(name))
                    continue;
                findings.Add(new Finding
                {
                    RuleId = RuleIdsRef.ComponentOutsideDiagram,
                    ModelId = model.Id,
                    ElementPath = name,
                    Message = $"'{name}' is placed at {Box(box)}, outside the diagram's coordinate system {Box(extent)}",
                    LineNumber = line,
                });
            }
        }

        if (enabled.Contains(RuleIdsRef.ComponentOverlap))
        {
            var placed = locator.Placements().ToList();
            var conditional = Conditional(graph, model, types);
            for (var i = 0; i < placed.Count; i++)
                for (var j = i + 1; j < placed.Count; j++)
                {
                    var (a, b) = (placed[i], placed[j]);
                    var (aOwn, bOwn) = (declared.TryGetValue(a.Key, out var da), declared.TryGetValue(b.Key, out var db));
                    if (!aOwn && !bOwn)
                        continue;
                    if (conditional.Contains(a.Key) && conditional.Contains(b.Key))
                        continue;
                    var (boxA, boxB) = (a.Value.Box, b.Value.Box);
                    if (!Overlap(boxA, boxB))
                        continue;

                    // The one to move: the class's own, and of two of its own, the one declared second.
                    var aMoves = aOwn && (!bOwn || da.Index > db.Index);
                    var (mover, other) = aMoves ? (a.Key, b.Key) : (b.Key, a.Key);
                    var (moverBox, otherBox) = aMoves ? (boxA, boxB) : (boxB, boxA);
                    findings.Add(new Finding
                    {
                        RuleId = RuleIdsRef.ComponentOverlap,
                        ModelId = model.Id,
                        ElementPath = mover,
                        Discriminator = other,
                        Message = $"'{mover}' at {Box(moverBox)} overlaps '{other}' at {Box(otherBox)}"
                                  + (declared.ContainsKey(other) ? string.Empty : ", which a base class places"),
                        LineNumber = declared[mover].Line,
                    });
                }
        }

        return findings;
    }

    // The components declared with a condition, inherited ones included.
    private static HashSet<string> Conditional(DirectedGraph graph, ModelNode model, DiagramTypeCache? types)
        => ClassElementResolver.Collect(graph, model, includeProtected: true, includeInherited: true, types?.Interfaces)
            .Where(m => m.Element.Kind == ClassElementKind.Component && !string.IsNullOrWhiteSpace(m.Element.Condition))
            .Select(m => m.Element.Name)
            .ToHashSet(StringComparer.Ordinal);

    private static double[] Sorted(double[] e)
        => [Math.Min(e[0], e[2]), Math.Min(e[1], e[3]), Math.Max(e[0], e[2]), Math.Max(e[1], e[3])];

    private static bool Inside(double[] box, double[] extent)
        => box[0] >= extent[0] - Tolerance && box[1] >= extent[1] - Tolerance
           && box[2] <= extent[2] + Tolerance && box[3] <= extent[3] + Tolerance;

    // More than a unit of each box over the other both ways, and neither a frame round the other: one
    // wholly inside a box larger by more than a unit is drawn round it; two the same size are stacked.
    private static bool Overlap(double[] a, double[] b)
    {
        var width = Math.Min(a[2], b[2]) - Math.Max(a[0], b[0]);
        var height = Math.Min(a[3], b[3]) - Math.Max(a[1], b[1]);
        if (width <= Tolerance || height <= Tolerance)
            return false;
        return SameSize(a, b) || !(Inside(a, b) || Inside(b, a));
    }

    private static bool SameSize(double[] a, double[] b)
        => Math.Abs(a[0] - b[0]) <= Tolerance && Math.Abs(a[1] - b[1]) <= Tolerance
           && Math.Abs(a[2] - b[2]) <= Tolerance && Math.Abs(a[3] - b[3]) <= Tolerance;

    private static string Box(double[] b) => $"{{{{{N(b[0])},{N(b[1])}}},{{{N(b[2])},{N(b[3])}}}}}";

    private static string N(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    private static int LineAt(string code, int offset)
    {
        var line = 1;
        for (var i = 0; i < offset && i < code.Length; i++)
            if (code[i] == '\n')
                line++;
        return line;
    }
}
