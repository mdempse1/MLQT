using System.Globalization;
using System.Text.RegularExpressions;
using ModelicaGraph.Analysis;
using ModelicaGraph.DataTypes;
using ModelicaParser;
using ModelicaParser.DataTypes;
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
/// <para><b>It lives here rather than in a service</b> because everything it composes with is here:
/// the placement reader and the connection router in <see cref="DiagramGeometry"/>, which the
/// diagram tools already share. The desktop app does not want a PNG — it has a browser — so the
/// Skia dependency stays in this one project.</para>
/// </summary>
internal static class DiagramImage
{
    /// <summary>Widths outside this are refused: below it nothing is legible, above it is only bytes.</summary>
    public const int MinWidth = 200;
    public const int MaxWidth = 2000;

    private static readonly Regex PointRegex = new(
        @"\{\s*" + DiagramGeometry.Number + @"\s*,\s*" + DiagramGeometry.Number + @"\s*\}", RegexOptions.Compiled);
    private static readonly Regex ColorRegex = new(
        @"color\s*=\s*\{\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*\}", RegexOptions.Compiled);

    /// <summary>The diagram as SVG, or null when the class has nothing to draw.</summary>
    public static string? RenderSvg(ILibraryDataService libraries, ModelNode node, int width)
    {
        var code = node.Definition.ModelicaCode ?? string.Empty;
        var tree = node.Definition.EnsureParsed();
        if (tree is null)
            return null;

        // A diagram is inherited as the element list is: the base's connect equations and its
        // Diagram layer are part of what the derived class draws (B316). Reading them from the
        // class's own text drew `extends PartialX` as the base's components with no wires and no
        // background - a model that looks as though nobody had connected it.
        var bases = ClassElementResolver.BaseClasses(libraries.CombinedGraph, node);

        var placements = DiagramGeometry.Placements(libraries, node.Id, code);
        var components = Components(libraries, node, placements);

        // One router for every connection, own and inherited, seeded with the components just built
        // for the picture: routing used to build each endpoint's component again per connection (B392).
        var router = new DiagramGeometry.Router(libraries, node.Id, code, components);
        var connections = Connections(libraries, node.Id, router, code, CoordinateMap.Identity, own: true);

        // A base's connect lines are drawn where its DiagramMap puts it, as its components are
        // (B436): the routed ones already are, since they end on the mapped components; the route a
        // base wrote down is in the base's coordinates and is mapped with the same map.
        var maps = DiagramGeometry.BaseMaps(libraries, node, DiagramGeometry.Layer.Diagram);
        foreach (var baseNode in bases)
            if (baseNode.Definition.ModelicaCode is { Length: > 0 } baseCode)
                connections.AddRange(Connections(
                    libraries, node.Id, router, baseCode, maps.GetValueOrDefault(baseNode.Id, CoordinateMap.Identity), own: false));
        var diagramLayer = InheritedDiagram(libraries, node);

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

    // --- Components ------------------------------------------------------------------------------

    /// <summary>
    /// The components to draw: everything the class presents, declared or inherited, that carries a
    /// Placement. The set comes from <c>ClassElementResolver</c> rather than from the class's own
    /// text, because most blocks in the Modelica Standard Library declare no connector at all - a
    /// diagram built from the declarations alone leaves out the two ports every reader looks for.
    /// </summary>
    private static List<DiagramComponent> Components(
        ILibraryDataService libraries, ModelNode node,
        IReadOnlyDictionary<string, DiagramGeometry.Placement> placements)
    {
        var imports = Imports(node);
        var components = new List<DiagramComponent>();

        foreach (var member in Members(libraries, node))
        {
            // No Placement means Modelica does not draw it either - a parameter, or a component the
            // author never put on the diagram.
            if (placements.TryGetValue(member.Element.Name, out var placement))
                components.Add(Build(libraries, node, member, placement, imports));
        }

        return components;
    }

    /// <summary>
    /// One component of the class's diagram, built exactly as the image draws it, or null when it has
    /// no placement in <paramref name="placements"/>.
    ///
    /// <para><b>The connection router asks this</b> rather than reading the declarations itself
    /// (B314): a line has to end on the connector the picture shows, which is the type's icon-layer
    /// placement in the icon's coordinate system, and the one way to guarantee that is for both to
    /// work from the same <see cref="DiagramComponent"/>. A component the graph does not know yet -
    /// declared in text mid-edit - is framed by its placement alone.</para>
    /// </summary>
    /// <param name="members">The class's <see cref="Members"/>, when the caller already has them -
    /// a router asks for many components of one class and collects them once (B392).</param>
    public static DiagramComponent? ComponentOn(
        ILibraryDataService libraries, string classId,
        IReadOnlyDictionary<string, DiagramGeometry.Placement> placements, string name,
        IEnumerable<ResolvedElement>? members = null)
    {
        if (!placements.TryGetValue(name, out var placement))
            return null;

        var node = libraries.GetModelById(classId);
        var member = node is null
            ? null
            : (members ?? Members(libraries, node)).FirstOrDefault(m => string.Equals(m.Element.Name, name, StringComparison.Ordinal));

        return member is null
            ? new DiagramComponent(name, placement.Extent, placement.Rotation, null, null, placement.RotationCentre)
            : Build(libraries, node!, member, placement, Imports(node!));
    }

    /// <summary>
    /// The components that can appear on the class's own diagram, declared or inherited -
    /// <b>protected ones included</b>. Protection hides a component from the class's users, not from
    /// its diagram: MSL's <c>BusUsage</c> keeps the bus its five connections go to in a protected
    /// section (B315). Only the connectors on a component's <i>icon</i> are public-only
    /// (<see cref="ConnectorsOn"/>), because the icon is what a user of the class sees.
    /// </summary>
    internal static IEnumerable<ResolvedElement> Members(ILibraryDataService libraries, ModelNode node)
        => ClassElementResolver
            .Collect(libraries.CombinedGraph, node, includeProtected: true, includeInherited: true)
            .Where(m => m.Element.Kind == ClassElementKind.Component);

    private static DiagramComponent Build(
        ILibraryDataService libraries, ModelNode within, ResolvedElement member, DiagramGeometry.Placement placement,
        IReadOnlyList<string> imports)
    {
        // Resolved in the scope of the class that DECLARED it, which for an inherited connector
        // is the base class and not this one.
        var scope = member.InheritedFrom is null ? imports : member.OwnerImports;

        // The class the component IS, after the redeclarations that reach it - an extends clause's
        // `redeclare Concrete engine`, or a replaceable class redeclared on the way: its icon, its
        // connectors and its %class are that class's, as Dymola draws it. Drawn with the declared
        // class, a model built from a template was a page of the template's blank boxes. %class
        // shows the name as written - the redeclaration's, not the constraining class it replaced -
        // as it shows a declared component's.
        var resolved = RedeclaredClass.For(libraries.CombinedGraph, within, member)!;
        var type = resolved.Class;

        // What this instance's parameters are: the modification it was given - the redeclaration's,
        // when it was redeclared - then the type's own default. It answers both the %references in
        // the icon's text (B278) and whether a conditional connector on that icon is there at all
        // (B277).
        var valueOf = ComponentValues.For(libraries.CombinedGraph, type, resolved.Modifications);
        var (shown, switchedOff) = type is null ? (null, null) : ConnectorsOn(libraries, type, valueOf);

        return new DiagramComponent(
            member.Element.Name, placement.Extent, placement.Rotation,
            IconOf(libraries, type),
            resolved.Written,
            placement.RotationCentre,
            shown,
            valueOf,
            NamesAConstant(libraries, member.OwnerId, scope, type))
        {
            SwitchedOff = switchedOff,
        };
    }

    /// <summary>
    /// Whether a dotted value names a constant or an enumeration literal - what a label may show by
    /// its last segment - rather than another component's variable (B317). It does when the part
    /// before the last dot is a class: <c>Modelica.Blocks.Types.SimpleController.PI</c> is,
    /// <c>pulse.y</c> is not. A value is written either in the declaring class (the instance's
    /// modification) or in the component's type (its default), so both scopes are asked.
    /// </summary>
    private static Func<string, bool> NamesAConstant(
        ILibraryDataService libraries, string declaringId, IReadOnlyList<string> imports, ModelNode? type)
        => value =>
        {
            var prefix = ModelicaName.EnclosingPackageOf(value);
            if (prefix.Length == 0)
                return false;
            return TypeResolver.Resolve(libraries.CombinedGraph, declaringId, prefix, imports) is not null
                || (type is not null && TypeResolver.Resolve(libraries.CombinedGraph, type.Id, prefix, null) is not null);
        };

    /// <summary>
    /// What a component's type draws when it is shown on someone else's diagram. Null when the type
    /// is not loaded - the renderer draws an outline for that, because "MLQT cannot resolve this
    /// type" and "this component is not there" must not look the same.
    ///
    /// <para><b>A connector is the exception, and it is the whole of what a block's diagram shows.</b>
    /// Modelica gives a connector two representations: the icon layer, used where the connector
    /// appears on the enclosing class's own icon, and the diagram layer, used where it appears on
    /// the enclosing class's diagram. They are different drawings - <c>RealInput</c>'s icon is a
    /// triangle filling its whole coordinate system, its diagram layer is a smaller triangle sitting
    /// against the edge plus a <c>%name</c> label - so drawing the icon in a diagram gives a
    /// connector several times the size Dymola draws, and no name beside it.</para>
    /// </summary>
    /// <remarks>
    /// A short class with no icon of its own wears its base's (<see cref="IconWithInheritance"/>).
    /// </remarks>
    private static IconData? IconOf(ILibraryDataService libraries, ModelNode? type)
    {
        if (type is null)
            return null;
        if (string.Equals(type.ClassType, "connector", StringComparison.Ordinal)
            && DiagramLayerOf(libraries, type) is { } diagram)
            return diagram;
        return IconWithInheritance(libraries, type);
    }

    // The base a short class names (`model Gearbox = Manual`), or null for any other class.
    private static ModelNode? ShortClassBase(ILibraryDataService libraries, ModelNode node)
        => node.Definition.Borrow(tree => ClassInterfaceExtractor.Extract(tree).ShortClassBase) is { } written
            ? ClassElementResolver.DirectBases(libraries.CombinedGraph, node)
                .Where(b => string.Equals(b.Written.Trim(), written.Trim(), StringComparison.Ordinal))
                .Select(b => b.Base)
                .FirstOrDefault()
            : null;

    /// <summary>
    /// The connectors a component shows on its icon, in the icon's own coordinates.
    ///
    /// <para><b>Without these a diagram is a row of boxes with lines ending near them.</b> A block's
    /// icon graphics draw the block; its ports are separate components of the type, each with a
    /// placement of its own, and Modelica puts them on the icon so a reader can see what connects to
    /// what.</para>
    ///
    /// <para><b>Where they go is the icon layer's answer, which usually is not written down.</b> A
    /// Placement may carry an <c>iconTransformation</c> saying where the connector sits on the
    /// enclosing class's icon; where it does not — which is most of the Modelica Standard Library —
    /// the <c>transformation</c> serves for both. And it is the connector's ICON layer that is drawn
    /// here, not its diagram layer: this is an icon.</para>
    ///
    /// <para>The second list is the connectors this instance has switched off, which are not drawn
    /// but are where a connection to one ends (<see cref="DiagramComponent.SwitchedOff"/>).
    /// VehicleInterfaces connects its engines' optional accelerator pedal, off by default, in every
    /// example, and the line was routed to the engine's centre.</para>
    /// </summary>
    private static (List<DiagramComponent>? Shown, List<DiagramComponent>? SwitchedOff) ConnectorsOn(
        ILibraryDataService libraries, ModelNode type, Func<string, string?> valueOf)
    {
        var code = type.Definition.ModelicaCode;
        if (string.IsNullOrEmpty(code))
            return (null, null);

        var placements = DiagramGeometry.Placements(
            libraries, type.Id, code, DiagramGeometry.Layer.Icon);
        if (placements.Count == 0)
            return (null, null);

        var connectors = new List<DiagramComponent>();
        var switchedOff = new List<DiagramComponent>();

        foreach (var member in ClassElementResolver
                     .Collect(libraries.CombinedGraph, type, includeProtected: false, includeInherited: true)
                     .Where(m => m.Element.Kind == ClassElementKind.Component))
        {
            if (!placements.TryGetValue(member.Element.Name, out var placement))
                continue;

            // A connector declared `if <expr>` is only there when the expression holds, and an
            // instance that never enabled it has no such port: MSL's Integrator, Torque and
            // SpringDamper each carry one that is off by default, and drawing them put three ports
            // on a diagram that Dymola leaves bare (B277). Undecidable answers are drawn — showing a
            // port that is switched off is a smaller lie than hiding one that is switched on. One
            // that is off is still kept, undrawn, for a connection that ends on it.
            var off = ModelicaCondition.Evaluate(member.Element.Condition, valueOf) == false;

            var memberType = TypeResolver.Resolve(
                libraries.CombinedGraph, member.OwnerId, member.Element.Type, member.OwnerImports);

            // Only connectors. A block that contains other blocks does not draw them on its icon —
            // that is its diagram, and it is a different picture.
            if (memberType is null || !string.Equals(memberType.ClassType, "connector", StringComparison.Ordinal))
                continue;

            (off ? switchedOff : connectors).Add(new DiagramComponent(
                member.Element.Name, placement.Extent, placement.Rotation,
                off ? null : IconWithInheritance(libraries, memberType),
                member.Element.Type,
                placement.RotationCentre));
        }

        return (connectors.Count > 0 ? connectors : null, switchedOff.Count > 0 ? switchedOff : null);
    }

    /// <summary>
    /// A class's Icon layer, merged down its extends chain - and, for a short class with no icon of
    /// its own, its base's: <c>model Gearbox = Manual</c> is Manual, and <c>connector AliasPort =
    /// Port</c> is Port, as an extends clause would make them, while the icon extractor follows only
    /// extends clauses. A redeclared replaceable class is usually written that way, and so is a
    /// library's alias of a connector; both were drawn blank.
    /// </summary>
    private static IconData? IconWithInheritance(ILibraryDataService libraries, ModelNode? type)
    {
        for (var depth = 0; type is not null && depth <= MaxInheritanceDepth; depth++)
        {
            if (type.Definition.ModelicaCode is not { Length: > 0 } source)
                return null;

            var current = type;
            var package = ModelicaName.EnclosingPackageOf(current.Id);
            var icon = IconSvgRenderer.ExtractIconWithInheritance(
                source,
                baseName => Resolve(libraries, current.Id, baseName)?.Definition.ModelicaCode,
                initialPackageContext: package.Length > 0 ? package : null);
            if (icon is { HasGraphics: true } || ShortClassBase(libraries, current) is not { } shortBase)
                return icon;
            type = shortBase;
        }
        return null;
    }

    /// <summary>
    /// A connector's diagram layer, merged down its extends chain as any class's is, or null when it
    /// draws none and the icon layer must stand in.
    /// </summary>
    private static IconData? DiagramLayerOf(ILibraryDataService libraries, ModelNode type)
    {
        var diagram = InheritedDiagram(libraries, type);
        return diagram is { HasGraphics: true } ? diagram : null;
    }

    /// <summary>
    /// The Diagram layer a class draws: each base's graphics beneath the next, the class's own on
    /// top, in the coordinate system the specification gives the class (<see cref="DiagramSystem"/>).
    /// Null when neither the class nor any base has a Diagram annotation.
    /// </summary>
    /// <remarks>
    /// Walked clause by clause rather than over <see cref="ClassElementResolver.BaseClasses"/>,
    /// because each extends clause's <c>DiagramMap</c> decides what its base contributes (MLS 3.6
    /// §18.6.3, B420): <c>primitivesVisible=false</c> hides the base's graphics and an extent maps
    /// them into a region. The order is the same - each base after its own bases, clause by clause,
    /// a base reached twice drawn once.
    /// </remarks>
    private static IconData? InheritedDiagram(ILibraryDataService libraries, ModelNode node)
    {
        var graphics = DiagramGraphics(libraries, node, [node.Id], 0, out var any);
        return any ? DiagramSystem(libraries, node).WithGraphics(graphics) : null;
    }

    /// <summary>
    /// The Diagram graphics <paramref name="node"/> draws, its bases' beneath its own, in its own
    /// coordinate system. <paramref name="any"/> says whether it or a base has a Diagram annotation.
    /// </summary>
    private static List<GraphicsPrimitive> DiagramGraphics(
        ILibraryDataService libraries, ModelNode node, HashSet<string> drawn, int depth, out bool any)
    {
        var own = node.Definition.Borrow(IconExtractor.ExtractDiagramWithInheritance);
        any = own?.Icon is not null;
        var graphics = new List<GraphicsPrimitive>();

        if (depth <= MaxInheritanceDepth)
        {
            foreach (var (written, baseNode) in ClassElementResolver.DirectBases(libraries.CombinedGraph, node))
            {
                if (!drawn.Add(baseNode.Id))
                    continue;

                var inherited = DiagramGraphics(libraries, baseNode, drawn, depth + 1, out var baseAny);
                any |= baseAny;

                var map = own?.MapFor(written);
                if (map is { PrimitivesVisible: false })
                    continue;
                graphics.AddRange(map?.Region is { } region
                    ? GraphicsMapping.Into(inherited, DiagramSystem(libraries, baseNode), region)
                    : inherited);
            }
        }

        graphics.AddRange(own?.Icon?.Graphics ?? []);
        return graphics;
    }

    /// <summary>
    /// A class's coordinate system on <paramref name="layer"/> by MLS 3.6 §18.6.1.1 (B394): each
    /// attribute from the class's own <c>coordinateSystem</c> where it states it, else from the
    /// <b>first</b> base whose extends clause leaves that layer's map (<c>DiagramMap</c> /
    /// <c>IconMap</c>) at the null region - that base's own resolved system, which is the default if
    /// nothing up its chain states one - else the default.
    ///
    /// <para>This used to be "the most derived class that states an extent", taken whole. That
    /// took the last base rather than the first where a class extends two, and let a class that
    /// states only <c>preserveAspectRatio</c> lose its base's extent.</para>
    /// </summary>
    internal static IconData SystemOf(ILibraryDataService libraries, ModelNode node, DiagramGeometry.Layer layer)
        => SystemOf(libraries, node, layer, [], 0);

    private static IconData SystemOf(
        ILibraryDataService libraries, ModelNode node, DiagramGeometry.Layer layer, HashSet<string> visiting, int depth)
    {
        var own = LayerOf(node, layer);
        if (depth > MaxInheritanceDepth || !visiting.Add(node.Id))
            return IconData.ResolveCoordinateSystem(own?.Icon, null);

        IconData? inherited = null;
        foreach (var (written, baseNode) in ClassElementResolver.DirectBases(libraries.CombinedGraph, node))
        {
            if (own?.MappedExtends.Contains(written) == true)
                continue;
            inherited = SystemOf(libraries, baseNode, layer, visiting, depth + 1);
            break;
        }

        visiting.Remove(node.Id);
        return IconData.ResolveCoordinateSystem(own?.Icon, inherited);
    }

    private static IconData DiagramSystem(ILibraryDataService libraries, ModelNode node)
        => SystemOf(libraries, node, DiagramGeometry.Layer.Diagram);

    /// <summary>
    /// The class's own annotation for <paramref name="layer"/> - its graphics, coordinate system and
    /// its extends clauses' maps for that layer - or null when it has none.
    /// </summary>
    internal static IconExtractionResult? LayerOf(ModelNode node, DiagramGeometry.Layer layer)
        => layer == DiagramGeometry.Layer.Diagram
            ? node.Definition.Borrow(IconExtractor.ExtractDiagramWithInheritance)
            : node.Definition.Borrow(tree => IconExtractor.ExtractIconWithInheritance(tree));

    /// <summary>How far up an extends chain a coordinate system is looked for; guards a cycle.</summary>
    internal const int MaxInheritanceDepth = 32;

    private static ModelNode? Resolve(ILibraryDataService libraries, string fromId, string name)
        => TypeResolver.Resolve(libraries.CombinedGraph, fromId, name, null);

    private static IReadOnlyList<string> Imports(ModelNode node)
    {
        var tree = node.Definition.EnsureParsed();
        if (tree is null)
            return [];
        return [.. ClassInterfaceExtractor.Extract(tree).Elements
            .Where(e => e.Kind == ClassElementKind.Import)
            .Select(e => e.Name)];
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
            if (FromAnnotation(source, equation) is not { } annotated)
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
        // where one crosses another and nudged (Design/connection-routing.md §4 to §6). The class's own
        // connects the tools would write go first, by themselves, so the picture draws them as
        // route_connections writes them; then those no tool writes - a nested connect, a line whose
        // points are an expression, a base's - round them.
        var (routable, pictureOnly) = (new List<int>(), new List<int>());
        foreach (var i in unannotated)
            (own && ConnectionLineAnnotator.IsRoutable(source, clauses[i].Equation, clauses[i].Clause) ? routable : pictureOnly).Add(i);
        var order = routable.Concat(pictureOnly).ToList();
        IReadOnlyList<IReadOnlyList<DiagramGeometry.Pt>?> routes =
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

    /// <summary>The <c>Line(points=…, color=…)</c> the connect already carries, or null - also when
    /// its points are not literal numbers. <see cref="RouteFaults"/> judges the line drawn here.</summary>
    internal static DiagramConnection? FromAnnotation(string code, modelicaParser.EquationContext equation)
    {
        var annotation = equation.comment()?.annotation();
        var arguments = annotation?.class_modification()?.argument_list()?.argument();
        if (arguments is null)
            return null;

        foreach (var argument in arguments)
        {
            var modification = argument.element_modification_or_replaceable()?.element_modification();
            if (!string.Equals(modification?.name()?.GetText(), "Line", StringComparison.Ordinal))
                continue;
            if (modification!.Start is null || modification.Stop is null)
                continue;

            var text = code[modification.Start.StartIndex..(modification.Stop.StopIndex + 1)];
            if (PointsArray(text) is not { } list)
                return null;

            var parsed = PointRegex.Matches(list)
                .Select(m => new[] { Num(m.Groups[1].Value), Num(m.Groups[2].Value) })
                .ToList();
            if (parsed.Count < 2)
                return null;

            var color = ColorRegex.Match(text);
            return new DiagramConnection(parsed, color.Success
                ? [int.Parse(color.Groups[1].Value), int.Parse(color.Groups[2].Value), int.Parse(color.Groups[3].Value)]
                : null);
        }

        return null;
    }

    /// <summary>A Modelica colour literal, e.g. <c>{0,0,127}</c>, as RGB.</summary>
    /// <summary>
    /// The contents of a <c>points={{..},{..},..}</c> array, matched by brace depth.
    ///
    /// <para>The obvious regex is <c>points=\{(.*?)\}\s*\}</c>, and it is wrong in a way that looks
    /// right: lazily, the first <c>}}</c> it can reach is the one closing the <em>last</em> point, so
    /// the array comes back with its final point cut in half. A two-point connection then had one
    /// point and was silently re-routed, and a six-point one was drawn with five — the connection
    /// lines that stopped short of what they connect.</para>
    /// </summary>
    private static string? PointsArray(string text)
    {
        var at = text.IndexOf("points", StringComparison.Ordinal);
        if (at < 0)
            return null;

        var open = text.IndexOf('{', at);
        if (open < 0)
            return null;

        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == '{')
                depth++;
            else if (text[i] == '}' && --depth == 0)
                return text[(open + 1)..i];
        }

        return null;
    }

    private static int[]? ParseColor(string literal)
    {
        var all = Regex.Matches(literal, @"\d+");
        return all.Count >= 3
            ? [int.Parse(all[0].Value), int.Parse(all[1].Value), int.Parse(all[2].Value)]
            : null;
    }

    private static double Num(string s) => double.Parse(s, CultureInfo.InvariantCulture);
}
