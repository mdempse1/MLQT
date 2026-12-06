using System.Globalization;
using System.Text.RegularExpressions;
using ModelicaGraph.Analysis;
using ModelicaGraph.DataTypes;
using ModelicaParser.DataTypes;
using ModelicaParser.Icons;
using ModelicaParser.Visitors;

namespace ModelicaGraph.Diagrams;

/// <summary>
/// The one reader of a component's Placement from source, and of where a base's contents go on a
/// class's diagram or icon (B196, B436). The MCP server's layout view reports these, its router
/// positions connections with them, its image draws them, and the diagram line check judges
/// against them: a second regex for the same annotation is how three answers to one question start.
/// </summary>
public static class DiagramPlacements
{
    /// <summary>
    /// A Modelica unsigned-or-negated real literal as a capture: <c>-1.77636e-15</c>, <c>.5</c> and
    /// <c>10.</c> included. Tools write a coordinate's rounding error with an exponent, and a pattern
    /// of digits-and-a-point dropped that point from a line, or a whole placement, without a word.
    /// </summary>
    public const string Number = @"([-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?)";

    private static readonly Regex ExtentRegex = new(
        @"extent\s*=\s*\{\s*\{\s*" + Number + @"\s*,\s*" + Number + @"\s*\}\s*,\s*\{\s*" + Number + @"\s*,\s*" + Number + @"\s*\}",
        RegexOptions.Compiled);
    private static readonly Regex RotationRegex = new(@"rotation\s*=\s*" + Number, RegexOptions.Compiled);
    private static readonly Regex OriginRegex = new(
        @"origin\s*=\s*\{\s*" + Number + @"\s*,\s*" + Number + @"\s*\}", RegexOptions.Compiled);

    /// <summary>
    /// Every component declared in <paramref name="classCode"/> that has a Placement on the diagram,
    /// by name.
    ///
    /// <para><b>Only what the class declares itself.</b> Use the overload taking the graph for the
    /// components a class inherits - most blocks in the Modelica Standard Library declare no
    /// connector of their own at all.</para>
    /// </summary>
    public static Dictionary<string, ComponentPlacement> Of(string classCode)
        => Of(classCode, DiagramLayer.Diagram);

    /// <summary>Every component declared in the code with a placement on <paramref name="layer"/>.</summary>
    public static Dictionary<string, ComponentPlacement> Of(string classCode, DiagramLayer layer)
    {
        var result = new Dictionary<string, ComponentPlacement>(StringComparer.Ordinal);
        var layout = ClassBodyLocator.Analyze(classCode);
        foreach (var c in layout.Components)
        {
            // The component's annotation, wherever it is: after constrainedby it follows the
            // constraining clause, outside the declaration, and looking in the declaration left every
            // constrained replaceable component off the diagram.
            if (c.AnnotationSpan is not { } span || span.Start < 0 || span.Stop >= classCode.Length || span.Stop < span.Start)
                continue;
            if (Parse(classCode[span.Start..(span.Stop + 1)], layer) is { } placement)
                result[c.Name] = placement;
        }
        return result;
    }

    /// <summary>
    /// Every component of the class that has a Placement, <b>including the ones it inherits</b>.
    ///
    /// <para>This is what a diagram is made of. <c>Modelica.Blocks.Continuous.Integrator</c> declares
    /// two optional connectors and gets its <c>u</c> and <c>y</c> from
    /// <c>Interfaces.SISO</c>; drawing only what a class declares itself left the two connectors
    /// every reader looks for off the picture entirely (B196).</para>
    ///
    /// <para><paramref name="classCode"/> is taken as given rather than read from the node, so a
    /// caller part-way through an edit positions against the text it is editing. A declaration in it
    /// shadows an inherited one of the same name, which is what Modelica means by redeclaring.</para>
    /// </summary>
    /// <param name="graph">The graph the class and its bases are in.</param>
    /// <param name="classId">The class's full name.</param>
    /// <param name="classCode">The class's text, which may be part-way through an edit.</param>
    /// <param name="layer">The layer whose placements are wanted.</param>
    /// <param name="types">A run's cache over a graph that does not change, which reads each base's
    /// placements once for the run (<see cref="DiagramTypeCache"/>), or null to read them afresh.</param>
    public static Dictionary<string, ComponentPlacement> Of(
        DirectedGraph graph, string classId, string classCode, DiagramLayer layer = DiagramLayer.Diagram,
        DiagramTypeCache? types = null)
    {
        var result = Of(classCode, layer);

        var node = graph.GetNode<ModelNode>(classId);
        if (node is null)
            return result;

        // One parse per base class rather than one per inherited component: SISO's two connectors
        // would otherwise cost two passes over the same source, and a deep chain many more.
        var byOwner = new Dictionary<string, IReadOnlyDictionary<string, ComponentPlacement>>(StringComparer.Ordinal);
        IReadOnlyDictionary<string, CoordinateMap>? maps = null;

        // A class's own diagram shows its protected components as well (B315); what it shows on its
        // icon, which its users see, is public only.
        foreach (var member in ClassElementResolver
                     .Collect(graph, node, includeProtected: layer == DiagramLayer.Diagram, includeInherited: true, types?.Interfaces)
                     .Where(m => m.Element.Kind == ClassElementKind.Component && m.InheritedFrom is not null))
        {
            if (result.ContainsKey(member.Element.Name))
                continue;

            if (!byOwner.TryGetValue(member.OwnerId, out var owned))
            {
                owned = graph.GetNode<ModelNode>(member.OwnerId) is not { Definition.ModelicaCode: { } ownerCode } owner
                    ? new Dictionary<string, ComponentPlacement>()
                    : types is null
                        ? Of(ownerCode, layer)
                        : types.OwnPlacements(owner, layer, _ => Of(ownerCode, layer));
                byOwner[member.OwnerId] = owned;
            }

            if (!owned.TryGetValue(member.Element.Name, out var placement))
                continue;

            // Placed where the extends clause's map puts the base, with its graphics (B436): the
            // base wrote this placement in its own coordinates.
            maps ??= BaseMaps(graph, node, layer);
            result[member.Element.Name] = maps.TryGetValue(member.OwnerId, out var map) && !map.IsIdentity
                ? Mapped(placement, map)
                : placement;
        }

        RedeclaredWithoutPlacement(graph, node, result, layer, types);
        return result;
    }

    /// <summary>
    /// A component the class redeclares in its own body without an annotation of its own -
    /// <c>redeclare Concrete engine;</c> - stays where the declaration it replaces put it, as a tool
    /// draws it. Read from the class's bases, each of which answers with what it declares or inherits,
    /// and mapped as the base is. Without this the redeclared component was not on the diagram at all.
    /// </summary>
    private static void RedeclaredWithoutPlacement(
        DirectedGraph graph, ModelNode node, Dictionary<string, ComponentPlacement> result, DiagramLayer layer,
        DiagramTypeCache? types)
    {
        var missing = ClassElementResolver
            .Collect(graph, node, includeProtected: layer == DiagramLayer.Diagram, includeInherited: false, types?.Interfaces)
            .Where(m => m.Element.Kind == ClassElementKind.Component
                        && m.Element.Prefixes.Contains("redeclare")
                        && !result.ContainsKey(m.Element.Name))
            .Select(m => m.Element.Name)
            .ToList();
        if (missing.Count == 0)
            return;

        var maps = BaseMaps(graph, node, layer);
        foreach (var (_, baseNode) in ClassElementResolver.DirectBases(graph, node))
        {
            if (baseNode.Definition.ModelicaCode is not { Length: > 0 } baseCode)
                continue;
            var inBase = Of(graph, baseNode.Id, baseCode, layer, types);
            foreach (var name in missing.Where(n => !result.ContainsKey(n)).ToList())
            {
                if (!inBase.TryGetValue(name, out var placement))
                    continue;
                result[name] = maps.TryGetValue(baseNode.Id, out var map) && !map.IsIdentity
                    ? Mapped(placement, map)
                    : placement;
            }
        }
    }

    private static ComponentPlacement Mapped(ComponentPlacement placement, CoordinateMap map)
    {
        var (extent, rotation, centre) = map.Placement(placement.Extent, placement.Rotation, placement.RotationCentre);
        return new ComponentPlacement(extent, rotation, centre);
    }

    /// <summary>
    /// Where each of the class's bases, by id, is drawn on <paramref name="layer"/>: the map its
    /// coordinates go through into the class's, composed down the extends chain from each clause's
    /// <c>IconMap</c> / <c>DiagramMap</c> extent (MLS 3.6 §18.6.3). A base with no map is the
    /// identity, and one reached twice keeps the first way it was reached.
    ///
    /// <para><b>The one answer to where a base's contents go</b> (B436). Its components' placements
    /// are mapped with it here, which puts the connectors on an icon and the components on a diagram
    /// where the base's graphics are drawn (B420); the connection router ends lines on those same
    /// components, and the image maps a base's own connect lines with it.</para>
    /// </summary>
    public static IReadOnlyDictionary<string, CoordinateMap> BaseMaps(DirectedGraph graph, ModelNode node, DiagramLayer layer)
    {
        var maps = new Dictionary<string, CoordinateMap>(StringComparer.Ordinal);
        var keyword = layer == DiagramLayer.Diagram ? "DiagramMap" : "IconMap";
        Walk(node, CoordinateMap.Identity, 0);
        return maps;

        void Walk(ModelNode current, CoordinateMap toClass, int depth)
        {
            if (depth > DiagramComponents.MaxInheritanceDepth)
                return;

            // Reading the annotation parses the class, so only a class that mentions a map is read.
            var own = current.Definition.ModelicaCode?.Contains(keyword, StringComparison.Ordinal) == true
                ? DiagramComponents.LayerOf(current, layer)
                : null;

            foreach (var (written, baseNode) in ClassElementResolver.DirectBases(graph, current))
            {
                if (baseNode.Id == node.Id || maps.ContainsKey(baseNode.Id))
                    continue;

                var map = own?.MapFor(written)?.Region is { } region
                          && CoordinateMap.Into(DiagramComponents.SystemOf(graph, baseNode, layer), region) is { } into
                    ? into.Then(toClass)
                    : toClass;
                maps[baseNode.Id] = map;
                Walk(baseNode, map, depth + 1);
            }
        }
    }

    /// <summary>
    /// The <c>transformation(...)</c> of a declaration's Placement, or null when it has none.
    ///
    /// <para><b>The transformation, not the whole annotation.</b> A Placement may also carry an
    /// <c>iconTransformation</c>, which says where the component sits in the enclosing class's
    /// <em>icon</em> - a different question, and searching the declaration for the first
    /// <c>extent=</c> answers whichever one happens to be written first.</para>
    ///
    /// <para><b>The extent is relative to <c>origin</c></b>, which defaults to the centre of the
    /// coordinate system. Reading the extent and ignoring the origin puts every component that uses
    /// one in the middle of the diagram: MSL writes an optional connector as
    /// <c>extent={{-20,-20},{20,20}}, rotation=90, origin={60,-120}</c>, and without the origin that
    /// is a 40x40 box at the centre rather than a connector on the bottom edge.</para>
    ///
    /// <para><b>The rotation turns about <c>origin</c> too, and so about <c>{0,0}</c> when none is
    /// written</b> (MLS §18.6.1.1). <c>extent={{-10,-40},{10,-20}}, rotation=90</c> is the box
    /// <c>(20..40, -10..10)</c> in every other tool. This once turned such a placement about its
    /// extent's centre instead, and <c>set_component_placement</c> wrote exactly that form, so MLQT
    /// drew and routed lines to a place no other tool put the component (B528).</para>
    /// </summary>
    private static ComponentPlacement? Parse(string declaration, DiagramLayer layer)
    {
        var transformation =
            (layer == DiagramLayer.Icon ? TransformationArguments(declaration, "iconTransformation") : null)
            ?? TransformationArguments(declaration, "transformation")
            ?? declaration;

        var e = ExtentRegex.Match(transformation);
        if (!e.Success)
            return null;

        var extent = new[]
        {
            Num(e.Groups[1].Value), Num(e.Groups[2].Value),
            Num(e.Groups[3].Value), Num(e.Groups[4].Value),
        };

        var rotation = RotationRegex.Match(transformation);
        var origin = OriginRegex.Match(transformation);
        var (ox, oy) = origin.Success
            ? (Num(origin.Groups[1].Value), Num(origin.Groups[2].Value))
            : (0d, 0d);

        double[] absolute = [extent[0] + ox, extent[1] + oy, extent[2] + ox, extent[3] + oy];

        // The rotation turns about origin, written or not: {0,0} when it is absent, never the
        // extent's own centre (B528).
        return new ComponentPlacement(absolute, rotation.Success ? Num(rotation.Groups[1].Value) : 0, [ox, oy]);
    }

    /// <summary>
    /// The text between the parentheses of <c>transformation(</c>, matched by depth so a nested
    /// <c>extent={{..},{..}}</c> cannot end it early. Null when the declaration has no
    /// <c>transformation</c> - deliberately not matching <c>iconTransformation</c>, which ends in the
    /// same characters.
    /// </summary>
    private static string? TransformationArguments(string declaration, string keyword)
    {
        var search = 0;
        while (true)
        {
            var start = declaration.IndexOf(keyword, search, StringComparison.Ordinal);
            if (start < 0)
                return null;
            search = start + 1;

            if (start > 0 && (char.IsLetterOrDigit(declaration[start - 1]) || declaration[start - 1] == '_'))
                continue;   // iconTransformation when transformation was asked for, and the like

            var open = start + keyword.Length;
            while (open < declaration.Length && char.IsWhiteSpace(declaration[open]))
                open++;
            if (open >= declaration.Length || declaration[open] != '(')
                continue;

            var depth = 0;
            for (var i = open; i < declaration.Length; i++)
            {
                if (declaration[i] == '(')
                    depth++;
                else if (declaration[i] == ')' && --depth == 0)
                    return declaration[(open + 1)..i];
            }

            return declaration[(open + 1)..];   // unbalanced; take what there is
        }
    }

    private static readonly Regex DiagramCoordinateSystem = new(@"\bDiagram\s*\(\s*coordinateSystem\s*\(", RegexOptions.Compiled);
    private static readonly Regex GridRegex = new(@"\bgrid\s*=\s*\{\s*" + Number + @"\s*,\s*" + Number + @"\s*\}", RegexOptions.Compiled);

    /// <summary>
    /// The grid step the class's Diagram declares in its <c>coordinateSystem</c> - the smaller of its
    /// two, where they differ - or null where it declares none, or none above nought.
    /// </summary>
    public static double? Grid(string classCode)
    {
        if (DiagramCoordinateSystem.Match(classCode) is not { Success: true } open)
            return null;

        // The coordinateSystem's own arguments, matched by depth, so the Diagram's graphics' grid-less
        // text after it is not read.
        var (from, depth) = (open.Index + open.Length, 1);
        var to = from;
        for (; to < classCode.Length && depth > 0; to++)
            depth += classCode[to] switch { '(' => 1, ')' => -1, _ => 0 };

        if (GridRegex.Match(classCode[from..to]) is not { Success: true } grid)
            return null;
        var step = Math.Min(Num(grid.Groups[1].Value), Num(grid.Groups[2].Value));
        return step > 0 ? step : null;
    }

    internal static double Num(string s) => double.Parse(s, CultureInfo.InvariantCulture);
}
