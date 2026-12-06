using ModelicaGraph.Analysis;
using ModelicaGraph.DataTypes;
using ModelicaParser;
using ModelicaParser.DataTypes;
using ModelicaParser.Helpers;
using ModelicaParser.Icons;
using ModelicaParser.Visitors;

namespace ModelicaGraph.Diagrams;

/// <summary>
/// A class's diagram as it is drawn: each component at its placement, wearing its own type's icon
/// with its connectors, and the Diagram layer the class and its bases draw (B196).
///
/// <para><b>The one way to build a component as the picture shows it.</b> The MCP server's image
/// draws these, and <see cref="ConnectorLocator"/> ends lines on their connectors and judges lines
/// against what their icons draw: a line has to end on the connector the picture shows, which is
/// the type's icon-layer placement in the icon's coordinate system, and the one way to guarantee
/// that is for both to work from the same <see cref="DiagramComponent"/> (B314).</para>
/// </summary>
public static class DiagramComponents
{
    /// <summary>How far up an extends chain a coordinate system is looked for; guards a cycle.</summary>
    public const int MaxInheritanceDepth = 32;

    /// <summary>
    /// The components to draw: everything the class presents, declared or inherited, that carries a
    /// Placement. The set comes from <c>ClassElementResolver</c> rather than from the class's own
    /// text, because most blocks in the Modelica Standard Library declare no connector at all - a
    /// diagram built from the declarations alone leaves out the two ports every reader looks for.
    /// </summary>
    /// <param name="graph">The graph the class and its components' classes are in.</param>
    /// <param name="node">The class.</param>
    /// <param name="placements">Where each component is placed (<see cref="DiagramPlacements"/>).</param>
    /// <param name="types">What a run over a graph that does not change already knows about each
    /// component's class, or null to read every class afresh (<see cref="DiagramTypeCache"/>).</param>
    public static List<DiagramComponent> Of(
        DirectedGraph graph, ModelNode node, IReadOnlyDictionary<string, ComponentPlacement> placements,
        DiagramTypeCache? types = null)
    {
        var imports = ImportsOf(node, types);
        var components = new List<DiagramComponent>();

        foreach (var member in Members(graph, node))
        {
            // No Placement means Modelica does not draw it either - a parameter, or a component the
            // author never put on the diagram.
            if (placements.TryGetValue(member.Element.Name, out var placement))
                components.Add(Build(graph, node, member, placement, imports, types));
        }

        return components;
    }

    /// <summary>
    /// One component of the class's diagram, built exactly as the image draws it, or null when it has
    /// no placement in <paramref name="placements"/>. A component the graph does not know yet -
    /// declared in text mid-edit - is framed by its placement alone.
    /// </summary>
    /// <param name="members">The class's <see cref="Members"/>, when the caller already has them -
    /// a router asks for many components of one class and collects them once (B392).</param>
    /// <param name="types">What a run over a graph that does not change already knows about each
    /// component's class, or null to read every class afresh (<see cref="DiagramTypeCache"/>).</param>
    public static DiagramComponent? ComponentOn(
        DirectedGraph graph, string classId,
        IReadOnlyDictionary<string, ComponentPlacement> placements, string name,
        IEnumerable<ResolvedElement>? members = null, DiagramTypeCache? types = null)
    {
        if (!placements.TryGetValue(name, out var placement))
            return null;

        var node = graph.GetNode<ModelNode>(classId);
        var member = node is null
            ? null
            : (members ?? Members(graph, node)).FirstOrDefault(m => string.Equals(m.Element.Name, name, StringComparison.Ordinal));

        return member is null
            ? new DiagramComponent(name, placement.Extent, placement.Rotation, null, null, placement.RotationCentre)
            : Build(graph, node!, member, placement, ImportsOf(node!, types), types);
    }

    /// <summary>
    /// The components that can appear on the class's own diagram, declared or inherited -
    /// <b>protected ones included</b>. Protection hides a component from the class's users, not from
    /// its diagram: MSL's <c>BusUsage</c> keeps the bus its five connections go to in a protected
    /// section (B315). Only the connectors on a component's <i>icon</i> are public-only
    /// (<see cref="ConnectorsOn"/>), because the icon is what a user of the class sees.
    /// </summary>
    /// <param name="graph">The graph the class and its bases are in.</param>
    /// <param name="node">The class.</param>
    /// <param name="types">A run's cache over a graph that does not change, whose interfaces of the
    /// bases walked through are shared (<see cref="DiagramTypeCache"/>), or null.</param>
    public static IEnumerable<ResolvedElement> Members(DirectedGraph graph, ModelNode node, DiagramTypeCache? types = null)
        => ClassElementResolver
            .Collect(graph, node, includeProtected: true, includeInherited: true, types?.Interfaces)
            .Where(m => m.Element.Kind == ClassElementKind.Component);

    private static DiagramComponent Build(
        DirectedGraph graph, ModelNode within, ResolvedElement member, ComponentPlacement placement,
        IReadOnlyList<string> imports, DiagramTypeCache? types)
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
        var resolved = RedeclaredClass.For(graph, within, member, types?.Ancestors)!;
        var type = resolved.Class;

        // What this instance's parameters are: the modification it was given - the redeclaration's,
        // when it was redeclared - then the type's own default. It answers both the %references in
        // the icon's text (B278) and whether a conditional connector on that icon is there at all
        // (B277).
        var valueOf = ComponentValues.For(graph, type, resolved.Modifications);
        var (shown, switchedOff) = type is null ? (null, null) : ConnectorsOn(graph, type, valueOf, types);

        return new DiagramComponent(
            member.Element.Name, placement.Extent, placement.Rotation,
            IconOf(graph, type, types),
            resolved.Written,
            placement.RotationCentre,
            shown,
            valueOf,
            NamesAConstant(graph, member.OwnerId, scope, type))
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
        DirectedGraph graph, string declaringId, IReadOnlyList<string> imports, ModelNode? type)
        => value =>
        {
            var prefix = ModelicaName.EnclosingPackageOf(value);
            if (prefix.Length == 0)
                return false;
            return TypeResolver.Resolve(graph, declaringId, prefix, imports) is not null
                || (type is not null && TypeResolver.Resolve(graph, type.Id, prefix, null) is not null);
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
    private static IconData? IconOf(DirectedGraph graph, ModelNode? type, DiagramTypeCache? types)
        => type is null ? null
            : types is null ? IconOf(graph, type)
            : types.Icon(type, t => IconOf(graph, t));

    private static IconData? IconOf(DirectedGraph graph, ModelNode type)
    {
        if (string.Equals(type.ClassType, "connector", StringComparison.Ordinal)
            && DiagramLayerOf(graph, type) is { } diagram)
            return diagram;
        return IconWithInheritance(graph, type);
    }

    // The base a short class names (`model Gearbox = Manual`), or null for any other class.
    private static ModelNode? ShortClassBase(DirectedGraph graph, ModelNode node)
        => node.Definition.Borrow(tree => ClassInterfaceExtractor.Extract(tree).ShortClassBase) is { } written
            ? ClassElementResolver.DirectBases(graph, node)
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
    /// enclosing class's icon; where it does not - which is most of the Modelica Standard Library -
    /// the <c>transformation</c> serves for both. And it is the connector's ICON layer that is drawn
    /// here, not its diagram layer: this is an icon.</para>
    ///
    /// <para>The second list is the connectors this instance has switched off, which are not drawn
    /// but are where a connection to one ends (<see cref="DiagramComponent.SwitchedOff"/>).
    /// VehicleInterfaces connects its engines' optional accelerator pedal, off by default, in every
    /// example, and the line was routed to the engine's centre.</para>
    /// </summary>
    private static (List<DiagramComponent>? Shown, List<DiagramComponent>? SwitchedOff) ConnectorsOn(
        DirectedGraph graph, ModelNode type, Func<string, string?> valueOf, DiagramTypeCache? types)
    {
        var templates = types is null
            ? ConnectorTemplates(graph, type, null)
            : types.Connectors(type, t => ConnectorTemplates(graph, t, types));
        if (templates is null)
            return (null, null);

        var connectors = new List<DiagramComponent>();
        var switchedOff = new List<DiagramComponent>();

        foreach (var connector in templates)
        {
            // A connector declared `if <expr>` is only there when the expression holds, and an
            // instance that never enabled it has no such port: MSL's Integrator, Torque and
            // SpringDamper each carry one that is off by default, and drawing them put three ports
            // on a diagram that Dymola leaves bare (B277). Undecidable answers are drawn - showing a
            // port that is switched off is a smaller lie than hiding one that is switched on. One
            // that is off is still kept, undrawn, for a connection that ends on it.
            var off = ModelicaCondition.Evaluate(connector.Condition, valueOf) == false;

            (off ? switchedOff : connectors).Add(new DiagramComponent(
                connector.Name, connector.Placement.Extent, connector.Placement.Rotation,
                off ? null : connector.Icon,
                connector.Type,
                connector.Placement.RotationCentre));
        }

        return (connectors.Count > 0 ? connectors : null, switchedOff.Count > 0 ? switchedOff : null);
    }

    /// <summary>
    /// A connector a class shows on its icon, before any instance decides whether it is there: what
    /// <see cref="ConnectorsOn"/> reads from the class, kept per class by <see cref="DiagramTypeCache"/>.
    /// </summary>
    internal sealed record ConnectorTemplate(
        string Name, ComponentPlacement Placement, string? Condition, string? Type, IconData? Icon);

    // Every connector `type` places on its icon layer, public and inherited, or null for none.
    private static IReadOnlyList<ConnectorTemplate>? ConnectorTemplates(
        DirectedGraph graph, ModelNode type, DiagramTypeCache? types)
    {
        var code = type.Definition.ModelicaCode;
        if (string.IsNullOrEmpty(code))
            return null;

        var placements = DiagramPlacements.Of(graph, type.Id, code, DiagramLayer.Icon, types);
        if (placements.Count == 0)
            return null;

        var templates = new List<ConnectorTemplate>();
        foreach (var member in ClassElementResolver
                     .Collect(graph, type, includeProtected: false, includeInherited: true, types?.Interfaces)
                     .Where(m => m.Element.Kind == ClassElementKind.Component))
        {
            if (!placements.TryGetValue(member.Element.Name, out var placement))
                continue;

            var memberType = TypeResolver.Resolve(graph, member.OwnerId, member.Element.Type, member.OwnerImports);

            // Only connectors. A block that contains other blocks does not draw them on its icon -
            // that is its diagram, and it is a different picture.
            if (memberType is null || !string.Equals(memberType.ClassType, "connector", StringComparison.Ordinal))
                continue;

            templates.Add(new ConnectorTemplate(
                member.Element.Name, placement, member.Element.Condition, member.Element.Type,
                IconWithInheritance(graph, memberType, types)));
        }

        return templates;
    }

    /// <summary>
    /// A class's Icon layer, merged down its extends chain - and, for a short class with no icon of
    /// its own, its base's: <c>model Gearbox = Manual</c> is Manual, and <c>connector AliasPort =
    /// Port</c> is Port, as an extends clause would make them, while the icon extractor follows only
    /// extends clauses. A redeclared replaceable class is usually written that way, and so is a
    /// library's alias of a connector; both were drawn blank.
    /// </summary>
    private static IconData? IconWithInheritance(DirectedGraph graph, ModelNode? type, DiagramTypeCache? types)
        => type is null ? null
            : types is null ? IconWithInheritance(graph, type)
            : types.IconWithInheritance(type, t => IconWithInheritance(graph, t));

    private static IconData? IconWithInheritance(DirectedGraph graph, ModelNode? type)
    {
        for (var depth = 0; type is not null && depth <= MaxInheritanceDepth; depth++)
        {
            if (type.Definition.ModelicaCode is not { Length: > 0 } source)
                return null;

            var current = type;
            var package = ModelicaName.EnclosingPackageOf(current.Id);
            var icon = IconSvgRenderer.ExtractIconWithInheritance(
                source,
                baseName => TypeResolver.Resolve(graph, current.Id, baseName, null)?.Definition.ModelicaCode,
                initialPackageContext: package.Length > 0 ? package : null);
            if (icon is { HasGraphics: true } || ShortClassBase(graph, current) is not { } shortBase)
                return icon;
            type = shortBase;
        }
        return null;
    }

    /// <summary>
    /// A connector's diagram layer, merged down its extends chain as any class's is, or null when it
    /// draws none and the icon layer must stand in.
    /// </summary>
    private static IconData? DiagramLayerOf(DirectedGraph graph, ModelNode type)
    {
        var diagram = InheritedDiagram(graph, type);
        return diagram is { HasGraphics: true } ? diagram : null;
    }

    /// <summary>
    /// The Diagram layer a class draws: each base's graphics beneath the next, the class's own on
    /// top, in the coordinate system the specification gives the class (<see cref="SystemOf"/>).
    /// Null when neither the class nor any base has a Diagram annotation.
    /// </summary>
    /// <remarks>
    /// Walked clause by clause rather than over <see cref="ClassElementResolver.BaseClasses"/>,
    /// because each extends clause's <c>DiagramMap</c> decides what its base contributes (MLS 3.6
    /// §18.6.3, B420): <c>primitivesVisible=false</c> hides the base's graphics and an extent maps
    /// them into a region. The order is the same - each base after its own bases, clause by clause,
    /// a base reached twice drawn once.
    /// </remarks>
    public static IconData? InheritedDiagram(DirectedGraph graph, ModelNode node)
    {
        var graphics = DiagramGraphics(graph, node, [node.Id], 0, out var any);
        return any ? DiagramSystem(graph, node).WithGraphics(graphics) : null;
    }

    /// <summary>
    /// The Diagram graphics <paramref name="node"/> draws, its bases' beneath its own, in its own
    /// coordinate system. <paramref name="any"/> says whether it or a base has a Diagram annotation.
    /// </summary>
    private static List<GraphicsPrimitive> DiagramGraphics(
        DirectedGraph graph, ModelNode node, HashSet<string> drawn, int depth, out bool any)
    {
        var own = node.Definition.Borrow(IconExtractor.ExtractDiagramWithInheritance);
        any = own?.Icon is not null;
        var graphics = new List<GraphicsPrimitive>();

        if (depth <= MaxInheritanceDepth)
        {
            foreach (var (written, baseNode) in ClassElementResolver.DirectBases(graph, node))
            {
                if (!drawn.Add(baseNode.Id))
                    continue;

                var inherited = DiagramGraphics(graph, baseNode, drawn, depth + 1, out var baseAny);
                any |= baseAny;

                var map = own?.MapFor(written);
                if (map is { PrimitivesVisible: false })
                    continue;
                graphics.AddRange(map?.Region is { } region
                    ? GraphicsMapping.Into(inherited, DiagramSystem(graph, baseNode), region)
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
    public static IconData SystemOf(DirectedGraph graph, ModelNode node, DiagramLayer layer)
        => SystemOf(graph, node, layer, [], 0);

    private static IconData SystemOf(
        DirectedGraph graph, ModelNode node, DiagramLayer layer, HashSet<string> visiting, int depth)
    {
        var own = LayerOf(node, layer);
        if (depth > MaxInheritanceDepth || !visiting.Add(node.Id))
            return IconData.ResolveCoordinateSystem(own?.Icon, null);

        IconData? inherited = null;
        foreach (var (written, baseNode) in ClassElementResolver.DirectBases(graph, node))
        {
            if (own?.MappedExtends.Contains(written) == true)
                continue;
            inherited = SystemOf(graph, baseNode, layer, visiting, depth + 1);
            break;
        }

        visiting.Remove(node.Id);
        return IconData.ResolveCoordinateSystem(own?.Icon, inherited);
    }

    private static IconData DiagramSystem(DirectedGraph graph, ModelNode node)
        => SystemOf(graph, node, DiagramLayer.Diagram);

    /// <summary>
    /// The class's own annotation for <paramref name="layer"/> - its graphics, coordinate system and
    /// its extends clauses' maps for that layer - or null when it has none.
    /// </summary>
    public static IconExtractionResult? LayerOf(ModelNode node, DiagramLayer layer)
        => layer == DiagramLayer.Diagram
            ? node.Definition.Borrow(IconExtractor.ExtractDiagramWithInheritance)
            : node.Definition.Borrow(tree => IconExtractor.ExtractIconWithInheritance(tree));

    private static IReadOnlyList<string> ImportsOf(ModelNode node, DiagramTypeCache? types)
        => types is null ? Imports(node) : types.Imports(node, Imports);

    private static IReadOnlyList<string> Imports(ModelNode node)
    {
        var tree = node.Definition.EnsureParsed();
        if (tree is null)
            return [];
        return [.. ClassInterfaceExtractor.Extract(tree).Elements
            .Where(e => e.Kind == ClassElementKind.Import)
            .Select(e => e.Name)];
    }
}
