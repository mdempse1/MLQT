using System.Text.RegularExpressions;
using ModelicaGraph.Analysis;
using ModelicaGraph.DataTypes;
using ModelicaGraph.Diagrams;
using ModelicaParser.Helpers;
using ModelicaParser.Icons;
using ModelicaParser.Visitors;
using MLQT.Services.Interfaces;
using SkiaSharp;
using Svg.Skia;

namespace MLQT.McpServer.Helpers;

/// <summary>
/// Draws a class's diagram — its components at their placements, wearing their own types' icons,
/// with the connection lines between them — and rasterises it so an agent can look at it (B196).
///
/// <para><b>Why the tools needed this.</b> <c>mlqt_edit_class's set_component_placement</c> and <c>mlqt_edit_class's add_connection</c>
/// let an agent lay out a model and then tell it, in coordinates, what it just did. Reading numbers
/// back is not seeing the picture: components overlapping, a signal flowing right to left, a
/// connector left on the wrong edge and a component put outside the canvas are all obvious in an
/// image and invisible in a list of extents.</para>
///
/// <para><b>What it draws is ModelicaGraph's</b> (<see cref="DiagramComponents"/>,
/// <see cref="DiagramPlacements"/>, <see cref="DiagramLines"/>), the same components the router ends
/// lines on and the diagram line check judges (B535); only the routing of unannotated connects
/// (<see cref="DiagramGeometry"/>) and the picture are here. The desktop app does not want a PNG -
/// it has a browser - so the Skia dependency stays in this one project.</para>
/// </summary>
internal static class DiagramImage
{
    /// <summary>Widths outside this are refused: below it nothing is legible, above it is only bytes.</summary>
    public const int MinWidth = 200;
    public const int MaxWidth = 2000;

    /// <summary>The diagram as SVG, or null when the class has nothing to draw.</summary>
    public static string? RenderSvg(ILibraryDataService libraries, ModelNode node, int width)
    {
        var code = node.Definition.ModelicaCode ?? string.Empty;
        var tree = node.Definition.EnsureParsed();
        if (tree is null)
            return null;

        var graph = libraries.CombinedGraph;

        // A diagram is inherited as the element list is: the base's connect equations and its
        // Diagram layer are part of what the derived class draws (B316). Reading them from the
        // class's own text drew `extends PartialX` as the base's components with no wires and no
        // background - a model that looks as though nobody had connected it.
        var bases = ClassElementResolver.BaseClasses(graph, node);

        var placements = DiagramPlacements.Of(graph, node.Id, code);
        var components = DiagramComponents.Of(graph, node, placements);

        // One router for every connection, own and inherited, seeded with the components just built
        // for the picture: routing used to build each endpoint's component again per connection (B392).
        var router = new DiagramGeometry.Router(libraries, node.Id, code, components);
        var connections = Connections(libraries, node.Id, router, code, CoordinateMap.Identity, own: true);

        // A base's connect lines are drawn where its DiagramMap puts it, as its components are
        // (B436): the routed ones already are, since they end on the mapped components; the route a
        // base wrote down is in the base's coordinates and is mapped with the same map.
        var maps = DiagramPlacements.BaseMaps(graph, node, DiagramLayer.Diagram);
        foreach (var baseNode in bases)
            if (baseNode.Definition.ModelicaCode is { Length: > 0 } baseCode)
                connections.AddRange(Connections(
                    libraries, node.Id, router, baseCode, maps.GetValueOrDefault(baseNode.Id, CoordinateMap.Identity), own: false));
        var diagramLayer = DiagramComponents.InheritedDiagram(graph, node);

        if (components.Count == 0 && connections.Count == 0 && diagramLayer is not { HasGraphics: true })
            return null;

        return DiagramSvgRenderer.Render(diagramLayer, components, connections, width);
    }

    /// <summary>The SVG rasterised to PNG bytes.</summary>
    public static byte[] ToPng(string svg)
    {
        using var document = new SKSvg();
        var picture = document.FromSvg(svg)
            ?? throw new InvalidOperationException("the rendered diagram SVG could not be read back");

        // The SVG already carries the pixel size asked for, so the picture's own bounds are it.
        var bounds = picture.CullRect;
        var info = new SKImageInfo(
            Math.Max((int)Math.Ceiling(bounds.Width), 1), Math.Max((int)Math.Ceiling(bounds.Height), 1));

        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.White);
        surface.Canvas.DrawPicture(picture);
        surface.Canvas.Flush();

        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    // --- Connections -----------------------------------------------------------------------------

    /// <summary>
    /// One poly-line per connection. The route the class already carries is used where there is one,
    /// because that is what the diagram actually looks like; a connection with no <c>Line</c>
    /// annotation is routed the same way <c>mlqt_edit_class's add_connection</c> would route it, so a model assembled
    /// by an agent draws before it has been annotated.
    /// </summary>
    /// <param name="router">Routes against the class being drawn.</param>
    /// <param name="source">The class whose <c>connect</c> equations to read: the class itself, or
    /// one of its bases - an inherited connection names the same components the class has.</param>
    /// <param name="map">Where <paramref name="source"/>'s coordinates go in the class being drawn:
    /// the identity for the class itself, a base's <c>DiagramMap</c> for a mapped base (B436).</param>
    /// <param name="own">Whether <paramref name="source"/> is the class itself, whose lines the tools write.</param>
    private static List<DiagramConnection> Connections(
        ILibraryDataService libraries, string classId, DiagramGeometry.Router router, string source,
        CoordinateMap map, bool own)
    {
        var composition = ModelicaParserHelper.Parse(source)?.class_definition()?.FirstOrDefault()
            ?.class_specifier()?.long_class_specifier()?.composition();
        var clauses = ConnectClauses.WithEquations(composition).ToList();
        var drawn = new DiagramConnection?[clauses.Count];

        // Nested connects too: one inside a for, if or when carries its Line annotation like any other,
        // and a tool draws it. Unannotated, one in a loop names `a[i]`, which the router finds no
        // component for, so it is not drawn rather than drawn at a guessed element. Each carries its
        // net, so the picture marks where a net branches (B534).
        var unannotated = new List<int>();
        for (var i = 0; i < clauses.Count; i++)
        {
            var (equation, clause) = clauses[i];
            if (DiagramLines.FromAnnotation(source, equation) is not { } annotated)
            {
                unannotated.Add(i);
                continue;
            }
            drawn[i] = (map.IsIdentity
                ? annotated
                : annotated with { Points = [.. annotated.Points.Select(p => map.Point(p))] }) with { Net = router.NetOf(clause.PortA) };
        }

        // The rest routed together, as route_connections would write them: shortest first, as a person
        // lays out a fan-out, the near connection's line the trunk the far ones share, then untangled
        // where one crosses another and nudged (MLQT.McpServer/CLAUDE.md, How the router works). The class's own
        // connects the tools would write go first, by themselves, so the picture draws them as
        // route_connections writes them; then those no tool writes - a nested connect, a line whose
        // points are an expression, a base's - round them.
        var (routable, pictureOnly) = (new List<int>(), new List<int>());
        foreach (var i in unannotated)
            (own && ConnectionLineAnnotator.IsRoutable(source, clauses[i].Equation, clauses[i].Clause) ? routable : pictureOnly).Add(i);
        var order = routable.Concat(pictureOnly).ToList();
        IReadOnlyList<IReadOnlyList<DiagramPoint>?> routes =
        [
            .. router.RouteTogether([.. routable.Select(i => (clauses[i].Clause.PortA, clauses[i].Clause.PortB))]),
            .. router.RouteTogether([.. pictureOnly.Select(i => (clauses[i].Clause.PortA, clauses[i].Clause.PortB))]),
        ];
        foreach (var (i, route) in order.Zip(routes))
        {
            var clause = clauses[i].Clause;
            if (route is not { Count: >= 2 })
                continue;
            drawn[i] = new DiagramConnection(
                [.. route.Select(p => new[] { p.X, p.Y })],
                ConnectorColor.Resolve(libraries, classId, clause.PortA) is { } literal
                    ? ParseColor(literal)
                    : null) { Net = router.NetOf(clause.PortA) };
        }

        return [.. drawn.OfType<DiagramConnection>()];
    }

    /// <summary>A Modelica colour literal, e.g. <c>{0,0,127}</c>, as RGB.</summary>
    private static int[]? ParseColor(string literal)
    {
        var all = Regex.Matches(literal, @"\d+");
        return all.Count >= 3
            ? [int.Parse(all[0].Value), int.Parse(all[1].Value), int.Parse(all[2].Value)]
            : null;
    }
}
