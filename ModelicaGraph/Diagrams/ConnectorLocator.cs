using ModelicaGraph.Analysis;
using ModelicaGraph.DataTypes;
using ModelicaParser.DataTypes;
using ModelicaParser.Helpers;
using ModelicaParser.Icons;
using ModelicaParser.Visitors;

namespace ModelicaGraph.Diagrams;

/// <summary>
/// Where each connector of one class's diagram is, and what is in the way of a line to it: the
/// half of routing a connection that <i>locates</i> (B535). The MCP server's router ends its lines
/// on these points and keeps them clear of these boxes, its layout view reports them, and
/// <see cref="DiagramLineFaults"/> judges a class's lines against them - one answer, so the router
/// never draws what the report calls a fault.
///
/// <para><b>The connector is located on the component the image draws</b> (B314): the type's
/// icon-layer placement (<c>iconTransformation</c> first), in the type's icon coordinate system,
/// turned about the placement's <c>origin</c>, mapped through the component's own Placement by
/// <see cref="DiagramSvgRenderer.PortOf"/>. When the type has no positioned connector, the
/// connector is inferred to sit on the left (an input) or right (an output) edge, else the
/// component centre.</para>
///
/// <para><b>One per class, then dropped.</b> Locating an endpoint means building its component as
/// the image draws it - the type's icon down its extends chain, its connectors, its parameter
/// values - and collecting the class's placements and members first. Each is built once however
/// many connections end on it (B392). Nothing here changes while a class is being looked at; a
/// locator made before an edit knows nothing of it.</para>
/// </summary>
public sealed class ConnectorLocator
{
    private readonly DirectedGraph _graph;
    private readonly string _classId;
    private readonly string _classCode;
    private readonly DiagramTypeCache? _types;
    private readonly Dictionary<string, ModelNode?> _componentTypes = new(StringComparer.Ordinal);
    private IReadOnlyList<(global::modelicaParser.EquationContext Equation, ConnectClause Clause)>? _own;
    private IReadOnlyList<(string Id, CoordinateMap Map, bool Own, IReadOnlyList<SourceConnect> Connects)>? _sources;
    private readonly Dictionary<string, DiagramComponent?> _components = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _isConnector = new(StringComparer.Ordinal);
    private Dictionary<string, ComponentPlacement>? _placements;
    private IReadOnlyList<ResolvedElement>? _members;
    private List<WrittenLine>? _written;
    private DiagramNets? _nets;

    /// <param name="graph">The graph the class and its bases are in.</param>
    /// <param name="classId">The class's full name.</param>
    /// <param name="classCode">The text to position against, which may be part-way through an edit.</param>
    /// <param name="built">Components the caller has already built exactly as
    /// <see cref="DiagramComponents.ComponentOn"/> would - an image has every one of them in hand.</param>
    /// <param name="types">What a run over a graph that does not change already knows about each
    /// component's class, or null to read every class afresh (<see cref="DiagramTypeCache"/>).</param>
    public ConnectorLocator(
        DirectedGraph graph, string classId, string classCode, IEnumerable<DiagramComponent>? built = null,
        DiagramTypeCache? types = null)
    {
        _graph = graph;
        _classId = classId;
        _classCode = classCode;
        _types = types;
        foreach (var component in built ?? [])
            _components[component.Name] = component;
    }

    /// <summary>The class's text, as given.</summary>
    public string ClassCode => _classCode;

    /// <summary>How many components this locator has built itself, for the test that holds B392.</summary>
    public int ComponentsBuilt { get; private set; }

    /// <summary>
    /// A line a <c>connect</c> of the class or of one of its bases is drawn with, on the class's
    /// diagram.
    /// </summary>
    /// <param name="PortA">The connect's first port, as written.</param>
    /// <param name="PortB">Its second.</param>
    /// <param name="BaseId">The base that writes it, or null for the class's own.</param>
    /// <param name="Points">Its points, a base's mapped as the image draws them.</param>
    public sealed record WrittenLine(string PortA, string PortB, string? BaseId, IReadOnlyList<DiagramPoint> Points);

    /// <summary>
    /// Where a connection meets <paramref name="portRef"/> and which way it leaves, or null when its
    /// component is not placed.
    /// </summary>
    public (DiagramPoint Point, DiagramFacing Facing)? Port(string portRef)
        => Locate(Component(ComponentOf(portRef)), portRef);

    /// <summary>
    /// Where a line to <paramref name="portRef"/> arrives when it ends on a bus (an expandable
    /// connector, <see cref="IsExpandable"/>) - the bus itself or a signal the bus does not draw - and
    /// which way it leaves; null for any other port, which a line meets at <see cref="Port"/>.
    /// </summary>
    /// <remarks>
    /// <para>A library draws each connection to a bus on its own path, arriving a grid step from the
    /// next, from each side and along the top and bottom; only lines to the same signal share. So each
    /// net on the bus has a point of its own on the edge of what the bus draws, on the side its other
    /// end lies towards, facing out of it. Along a side the points are a grid step apart, inside the
    /// corners, as near the other ends as they can be and in their order, so lines from one side never
    /// cross on the way in. Decided over every connect of the class and its bases, so a line routed
    /// alone arrives where it would routed with the rest.</para>
    ///
    /// <para>The side is the edge of what the bus draws, within its Placement box, where the fault report
    /// takes a line to it to end. More nets on a side than it has room for run on past its corners, a
    /// grid step at a time; that stays on the bus only while it is in the Placement box - eleven to a
    /// side of the usual 20-unit bus on a grid of 2 - and past that a line ends off it.</para>
    /// </remarks>
    public (DiagramPoint Point, DiagramFacing Facing)? Arrival(string portRef)
    {
        var bus = ComponentOf(portRef);
        if (!IsExpandable(bus) || (ModelicaName.Segments(portRef).Count > 1 && ConnectorBox(portRef) is not null))
            return null;
        var arrivals = _arrivals.TryGetValue(bus, out var known) ? known : _arrivals[bus] = Arrivals(bus);
        return arrivals.TryGetValue(NetOf(portRef), out var arrival) ? arrival : null;
    }

    private readonly Dictionary<string, Dictionary<string, (DiagramPoint, DiagramFacing)>> _arrivals = new(StringComparer.Ordinal);

    // Each net's point on the bus: by side, then along it in the order of the other ends.
    private Dictionary<string, (DiagramPoint, DiagramFacing)> Arrivals(string bus)
    {
        var result = new Dictionary<string, (DiagramPoint, DiagramFacing)>(StringComparer.Ordinal);
        if (Component(bus) is null || Placements().GetValueOrDefault(bus)?.Box is not { } placement)
            return result;
        // What the bus draws, within its Placement box: the fault report takes a line to a bus as
        // ending on it anywhere in that box, so a point on an edge drawn past it would be off it.
        var box = DrawnBox(bus) is { } drawn
                  && Math.Max(drawn[0], placement[0]) < Math.Min(drawn[2], placement[2])
                  && Math.Max(drawn[1], placement[1]) < Math.Min(drawn[3], placement[3])
            ? [Math.Max(drawn[0], placement[0]), Math.Max(drawn[1], placement[1]), Math.Min(drawn[2], placement[2]), Math.Min(drawn[3], placement[3])]
            : placement;

        // Each net once, with the first other end it reaches, in the order the connects are written.
        var ends = new List<(string Net, DiagramPoint Other)>();
        foreach (var (portA, portB, _) in SourceConnects().SelectMany(s => s.Connects))
            foreach (var (mine, other) in new[] { (portA, portB), (portB, portA) })
            {
                if (ComponentOf(mine) != bus || ComponentOf(other) == bus
                    || (ModelicaName.Segments(mine).Count > 1 && ConnectorBox(mine) is not null)
                    || Port(other) is not { } far)
                    continue;
                var net = NetOf(mine);
                if (!ends.Any(e => e.Net == net))
                    ends.Add((net, far.Point));
            }

        var grid = Grid();
        var (cx, cy) = ((box[0] + box[2]) / 2, (box[1] + box[3]) / 2);
        foreach (var side in ends.GroupBy(e => SideOf(e.Other.X - cx, e.Other.Y - cy)))
        {
            var (dx, dy) = side.Key;
            var across = dx != 0; // arriving from the left or right: the points are spread up the side
            var (lo, hi) = across ? (box[1], box[3]) : (box[0], box[2]);
            var at = across ? (dx < 0 ? box[0] : box[2]) : (dy < 0 ? box[1] : box[3]);
            var ordered = side.OrderBy(e => across ? e.Other.Y : e.Other.X).ToList();
            var wanted = ordered.Select(e => Math.Clamp(across ? e.Other.Y : e.Other.X, lo, hi)).ToList();
            var slots = Slots(lo, hi, grid, ordered.Count, (lo + hi) / 2);

            // The run of slots nearest the other ends, taken in their order.
            var best = Enumerable.Range(0, slots.Count - ordered.Count + 1)
                .MinBy(s => wanted.Select((w, i) => Math.Abs(slots[s + i] - w)).Sum());
            for (var i = 0; i < ordered.Count; i++)
            {
                var along = slots[best + i];
                result[ordered[i].Net] = (across ? new DiagramPoint(at, along) : new DiagramPoint(along, at), new DiagramFacing(dx, dy));
            }
        }
        return result;

        static (int Dx, int Dy) SideOf(double dx, double dy)
            => Math.Abs(dx) >= Math.Abs(dy) ? (dx < 0 ? -1 : 1, 0) : (0, dy < 0 ? -1 : 1);
    }

    // The grid points strictly between lo and hi - a side without its corners - or the one nearest the
    // middle where there are none; then on past both ends, alternately, until there are enough.
    private static List<double> Slots(double lo, double hi, double grid, int count, double middle)
    {
        const double inside = 1e-6;
        var slots = new List<double>();
        for (var v = Math.Ceiling((lo + inside) / grid) * grid; v < hi - inside; v += grid)
            slots.Add(v);
        if (slots.Count == 0)
            slots.Add(Math.Round(middle / grid) * grid);
        for (var below = true; slots.Count < count; below = !below)
            if (below)
                slots.Insert(0, slots[0] - grid);
            else
                slots.Add(slots[^1] + grid);
        return slots;
    }

    /// <summary>
    /// The box [x1,y1,x2,y2] <paramref name="portRef"/>'s connector is drawn in on the diagram: the
    /// connector's icon placement on its component, mapped as <see cref="Port"/>'s point is. For a
    /// port that is a component itself (one of the class's own connectors), that component's box.
    /// Null when the component is not placed or does not place that connector - its point is then
    /// a guess. An array connector is one box, whichever element is named.
    /// </summary>
    public double[]? ConnectorBox(string portRef)
    {
        var segments = ModelicaName.Segments(portRef);
        var root = Bare(segments[0]);
        if (!Placements().TryGetValue(root, out var placement))
            return null;
        if (segments.Count < 2)
            return placement.Box;

        var connector = Bare(segments[1]);
        if (Component(root) is not { } component)
            return null;
        var child = component.Children?.FirstOrDefault(c => string.Equals(c.Name, connector, StringComparison.Ordinal))
                    ?? component.SwitchedOff?.FirstOrDefault(c => string.Equals(c.Name, connector, StringComparison.Ordinal));
        if (child is not { Extent.Length: >= 4 })
            return null;

        return OnDiagram(component, child);
    }

    // A connector as its component's icon draws it, each corner mapped into the diagram.
    private static double[] OnDiagram(DiagramComponent component, DiagramComponent connector)
    {
        var inIcon = new ComponentPlacement(connector.Extent, connector.Rotation, connector.RotationCentre ?? [0, 0]).Box;
        return MappedBox(component, inIcon[0], inIcon[1], inIcon[2], inIcon[3]);
    }

    // The diagram box of an icon-coordinate box: its corners mapped into the diagram.
    private static double[] MappedBox(DiagramComponent component, double x1, double y1, double x2, double y2)
    {
        var corners = new[] { (x1, y1), (x2, y1), (x2, y2), (x1, y2) }
            .Select(p => DiagramSvgRenderer.ToParent(component, p.Item1, p.Item2))
            .ToList();
        return [corners.Min(p => p.X), corners.Min(p => p.Y), corners.Max(p => p.X), corners.Max(p => p.Y)];
    }

    /// <summary>
    /// The box [x1,y1,x2,y2] round everything the component draws on the diagram: the union of
    /// <see cref="DrawnParts"/>. Null when it draws nothing but labels and shows no connector, or is
    /// not placed - its Placement box is then all there is to go by.
    /// </summary>
    public double[]? DrawnBox(string componentName)
    {
        var parts = DrawnParts(componentName);
        return parts.Count == 0 ? null
            : [parts.Min(b => b[0]), parts.Min(b => b[1]), parts.Max(b => b[2]), parts.Max(b => b[3])];
    }

    /// <summary>
    /// The boxes [x1,y1,x2,y2] the component draws in on the diagram, a line through any of which runs
    /// through it: the bounds of its icon's graphics, labels left out, then each connector it shows,
    /// mapped as <see cref="ConnectorBox"/> maps them. Empty when it draws nothing but labels and shows
    /// no connector, or is not placed - its Placement box is then all there is to go by.
    /// </summary>
    /// <remarks>
    /// <para>A Placement box is where the icon's coordinate system goes, not what is drawn in it. A
    /// machine's terminal box draws only the lower third of its system, and libraries run lines
    /// through the empty rest; judged by the Placement box, every such line went through it.</para>
    ///
    /// <para><b>Its connectors are part of it.</b> Modelica places connectors partly or wholly outside
    /// the icon's extent - a block's inputs at -120 on a -100..100 icon - and a line run between them
    /// and the icon crossed the triangles every other line met (B534, an agent's first diagram). Each is
    /// a box of its own rather than one box round them all, whose corners hold nothing: a flip-flop's
    /// clock line ran clear of every input and was "through" the box round them. A connector switched
    /// off by its condition is not drawn, and is no part of it. Where the icon draws nothing but shows
    /// connectors, its Placement box stands for the graphics.</para>
    /// </remarks>
    public IReadOnlyList<double[]> DrawnParts(string componentName)
    {
        if (Component(componentName) is not { } component)
            return [];

        var connectors = (component.Children ?? []).Where(c => c.Extent is { Length: >= 4 }).Select(c => OnDiagram(component, c)).ToList();
        var body = GraphicsBox(component)
                   ?? (connectors.Count > 0 && Placements().TryGetValue(componentName, out var placement) ? placement.Box : null);
        return body is null ? [] : [body, .. connectors];
    }

    // The box round what the component's icon graphics draw, labels left out, on the diagram; null
    // when they draw nothing but labels.
    private static double[]? GraphicsBox(DiagramComponent component)
    {
        var points = (component.Icon?.Graphics ?? []).Where(g => g.Visible && g is not TextPrimitive).SelectMany(Corners).ToList();
        return points.Count > 0
            ? MappedBox(component, points.Min(p => p.X), points.Min(p => p.Y), points.Max(p => p.X), points.Max(p => p.Y))
            : null;

        // A primitive's points in the icon's coordinates: its own turned about, then moved to, its origin.
        static IEnumerable<(double X, double Y)> Corners(GraphicsPrimitive g)
        {
            IEnumerable<(double X, double Y)> own = g switch
            {
                LinePrimitive line => line.Points.Where(p => p.Length >= 2).Select(p => (p[0], p[1])),
                PolygonPrimitive polygon => polygon.Points.Where(p => p.Length >= 2).Select(p => (p[0], p[1])),
                RectanglePrimitive rectangle => Box(rectangle.Extent),
                EllipsePrimitive ellipse => Box(ellipse.Extent),
                BitmapPrimitive bitmap => Box(bitmap.Extent),
                _ => [],
            };
            var angle = g.Rotation * Math.PI / 180;
            var (c, s) = (Math.Cos(angle), Math.Sin(angle));
            var (ox, oy) = g.Origin is { Length: >= 2 } o ? (o[0], o[1]) : (0, 0);
            return own.Select(p => (ox + c * p.X - s * p.Y, oy + s * p.X + c * p.Y));
        }

        static IEnumerable<(double X, double Y)> Box(double[] e)
            => e.Length >= 4 ? [(e[0], e[1]), (e[2], e[1]), (e[2], e[3]), (e[0], e[3])] : [];
    }

    /// <summary>
    /// Whether the class's component <paramref name="componentName"/> is itself a connector - one of
    /// the class's own ports, a bus, a plug of pins - after the redeclarations that reach it. Lines
    /// to its members converge on it, as a library draws them.
    /// </summary>
    public bool IsConnector(string componentName)
    {
        if (_isConnector.TryGetValue(componentName, out var known))
            return known;
        return _isConnector[componentName] =
            EffectiveComponentType(componentName)?.ClassType.Contains("connector", StringComparison.Ordinal) == true;
    }

    /// <summary>
    /// Whether the class's component <paramref name="componentName"/> is an expandable connector - a
    /// bus. Its signals are not joined by the bus: a line to <c>bus.speed</c> and one to
    /// <c>bus.torque</c> are different connections, each drawn on its own path to a point of its own
    /// on the bus, and only lines to the same signal run together.
    /// </summary>
    public bool IsExpandable(string componentName)
    {
        if (_isExpandable.TryGetValue(componentName, out var known))
            return known;
        return _isExpandable[componentName] = IsConnector(componentName)
            && EffectiveComponentType(componentName) is { } type && Completeness().IsExpandable(type);
    }

    private readonly Dictionary<string, bool> _isExpandable = new(StringComparer.Ordinal);

    // Whether every member of the component is on the component's net: a plug's pins, a thermal port's
    // ports - a connector, but not a bus, whose signals are each their own (IsExpandable).
    internal bool MembersJoin(string componentName) => IsConnector(componentName) && !IsExpandable(componentName);

    /// <summary>
    /// Whether MLQT can see what the component <paramref name="componentName"/> draws: its class
    /// resolves, and, where that class is recovered from an encrypted library's documentation, its icon
    /// was recovered too. Otherwise the image draws a dashed box with no connectors, every port on it
    /// is guessed, and its box is only its Placement - which says nothing about where a line may run
    /// or end (B535's "cannot tell").
    /// </summary>
    public bool CanSee(string componentName)
    {
        if (_canSee.TryGetValue(componentName, out var known))
            return known;
        if (EffectiveComponentType(componentName) is not { } type)
            return _canSee[componentName] = false;
        // A recovered class is seen when its icon was recovered. Any other is seen only when it is
        // complete - every base it names loaded, and theirs: a bus whose icon class is in a library not
        // loaded draws who knows what inside its Placement box.
        return _canSee[componentName] = type.IsExternalStub
            ? Component(componentName) is { Icon.HasGraphics: true }
            : Completeness().IsComplete(type);
    }

    private ClassCompleteness Completeness()
        => _completeness ??= _types?.Completeness(_graph) ?? new ClassCompleteness(_graph, new TypeResolver.AncestorCache());

    private ClassCompleteness? _completeness;

    /// <summary>
    /// Whether the connector <paramref name="portRef"/> ends on is one MLQT cannot place: its
    /// component's class has no member of that name, or the member's class is not loaded - a
    /// <c>RealInput</c> from a library left out. Its box is then unknown, and so is whether a line
    /// ends on it (B535's "cannot tell"). False for a port that is a component itself.
    /// </summary>
    public bool IsPortUnknown(string portRef)
    {
        var segments = ModelicaName.Segments(portRef);
        if (segments.Count < 2)
            return false;
        var key = Bare(segments[0]) + "." + Bare(segments[1]);
        if (_portUnknown.TryGetValue(key, out var known))
            return known;
        if (EffectiveComponentType(Bare(segments[0])) is not { } type)
            return _portUnknown[key] = true;
        var name = Bare(segments[1]);
        var member = ClassElementResolver
            .Collect(_graph, type, includeProtected: false, includeInherited: true, _types?.Interfaces)
            .FirstOrDefault(m => m.Element.Kind == ClassElementKind.Component
                                 && string.Equals(m.Element.Name, name, StringComparison.Ordinal));
        return _portUnknown[key] = member is null
            || TypeResolver.Resolve(_graph, member.OwnerId, member.Element.Type, member.OwnerImports, _types?.Ancestors) is null;
    }

    /// <summary>
    /// The bus - an expandable connector - that <paramref name="portRef"/> ends on, as a path in the
    /// class: a bus of the class's own (<c>chassisBus</c> for <c>chassisBus.speed</c>) or of one of its
    /// components (<c>vehicle.controlBus</c> for <c>vehicle.controlBus.chassisBus.x</c>); null for a port
    /// on no bus, or one whose type is not loaded.
    /// </summary>
    internal string? BusOf(string portRef)
    {
        var segments = ModelicaName.Segments(portRef);
        if (segments.Count == 0)
            return null;
        var root = Bare(segments[0]);
        if (IsExpandable(root))
            return root;
        if (segments.Count < 2 || IsPortUnknown(portRef) || EffectiveComponentType(root) is not { } type)
            return null;
        var key = root + "." + Bare(segments[1]);
        if (_busOf.TryGetValue(key, out var known))
            return known;
        var member = ClassElementResolver
            .Collect(_graph, type, includeProtected: false, includeInherited: true, _types?.Interfaces)
            .FirstOrDefault(m => m.Element.Kind == ClassElementKind.Component
                                 && string.Equals(m.Element.Name, Bare(segments[1]), StringComparison.Ordinal));
        return _busOf[key] = member is not null
            && TypeResolver.Resolve(_graph, member.OwnerId, member.Element.Type, member.OwnerImports, _types?.Ancestors) is { } memberType
            && Completeness().IsExpandable(memberType)
                ? key
                : null;
    }

    private readonly Dictionary<string, bool> _canSee = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _portUnknown = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _busOf = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether the component <paramref name="componentName"/> is declared <c>replaceable</c>, or with a
    /// class that is - <c>replaceable model M = TwoPin; M m;</c>: its connectors are whatever a
    /// redeclaration makes them, so where a line meets one cannot be judged from the class alone - as
    /// <c>MLQT.Connection.Incompatible</c> leaves such a port alone.
    /// </summary>
    public bool IsReplaceable(string componentName)
    {
        if (_isReplaceable.TryGetValue(componentName, out var known))
            return known;
        return _isReplaceable[componentName] =
            _graph.GetNode<ModelNode>(_classId) is { } node
            && Members(node).FirstOrDefault(m => string.Equals(m.Element.Name, componentName, StringComparison.Ordinal)) is { } member
            && (member.Element.Prefixes.Contains("replaceable")
                || TypeResolver.Resolve(_graph, member.OwnerId, member.Element.Type, member.OwnerImports, _types?.Ancestors)
                    is { ElementPrefix: { } prefix } && prefix.Contains("replaceable", StringComparison.Ordinal));
    }

    private readonly Dictionary<string, bool> _isReplaceable = new(StringComparer.Ordinal);

    /// <summary>The class's placements, inherited ones included, as this locator positions against.</summary>
    public IReadOnlyDictionary<string, ComponentPlacement> Placements()
        => _placements ??= DiagramPlacements.Of(_graph, _classId, _classCode, DiagramLayer.Diagram, _types);

    /// <summary>Which connections are joined, the bases' connects counted.</summary>
    public DiagramNets Nets()
        => _nets ??= new DiagramNets(
            [.. SourceConnects().SelectMany(s => s.Connects).Select(c => (c.PortA, c.PortB))], MembersJoin);

    /// <summary>
    /// The class's own connect equations, nested ones included, read from its text once for everyone
    /// who asks - the fault report, the nets and the lines.
    /// </summary>
    internal IReadOnlyList<(global::modelicaParser.EquationContext Equation, ConnectClause Clause)> OwnConnects()
        => _own ??= [.. ConnectClauses.WithEquations(Composition(_classCode))];

    /// <summary>
    /// The connects of each base the class has that writes any, in <see cref="ClassElementResolver.BaseClasses"/>'s
    /// order: each base's read once for a run over a graph that does not change, through the run's
    /// <see cref="DiagramTypeCache"/>, rather than once for every class that extends it.
    /// </summary>
    internal IEnumerable<SourceConnect> BaseConnects()
        => SourceConnects().Where(s => !s.Own).SelectMany(s => s.Connects);

    /// <summary>A connect as a source writes it: its ports, and its line as written, before any map.</summary>
    internal sealed record SourceConnect(string PortA, string PortB, DiagramConnection? Line);

    /// <summary>Every connect <paramref name="code"/> writes, nested ones included.</summary>
    internal static IReadOnlyList<SourceConnect> ConnectsIn(string code)
        => ConnectsIn(code, ConnectClauses.WithEquations(Composition(code)));

    private static IReadOnlyList<SourceConnect> ConnectsIn(
        string code, IEnumerable<(global::modelicaParser.EquationContext Equation, ConnectClause Clause)> connects)
        => [.. connects.Select(c => new SourceConnect(c.Clause.PortA, c.Clause.PortB, DiagramLines.FromAnnotation(code, c.Equation)))];

    // The class's own connects, then each base's with the map that puts it on the class's diagram.
    private IReadOnlyList<(string Id, CoordinateMap Map, bool Own, IReadOnlyList<SourceConnect> Connects)> SourceConnects()
    {
        if (_sources is not null)
            return _sources;
        var sources = new List<(string, CoordinateMap, bool, IReadOnlyList<SourceConnect>)>();
        foreach (var (id, code, map, own) in Sources())
        {
            var connects = own
                ? ConnectsIn(code, OwnConnects())
                : _types is null || _graph.GetNode<ModelNode>(id) is not { } baseNode
                    ? ConnectsIn(code)
                    : _types.Connects(baseNode, _ => ConnectsIn(code));
            sources.Add((id, map, own, connects));
        }
        return _sources = sources;
    }

    /// <summary>The net <paramref name="port"/> is on: connections joined through a shared connector,
    /// the bases' connects counted, are one.</summary>
    public string NetOf(string port) => Nets().Of(port);

    /// <summary>
    /// Every line the class and its bases write, the class's own first, each base's mapped onto the
    /// class's diagram as the image draws it. A connect whose points are not literal numbers has none.
    /// </summary>
    public IReadOnlyList<WrittenLine> WrittenLines()
    {
        if (_written is not null)
            return _written;
        _written = [];
        foreach (var (id, map, own, connects) in SourceConnects())
            foreach (var connect in connects)
                if (connect.Line is { } line)
                    _written.Add(new WrittenLine(connect.PortA, connect.PortB, own ? null : id,
                        [.. line.Points.Select(p => map.Point(p)).Select(p => new DiagramPoint(p[0], p[1]))]));
        return _written;
    }

    /// <summary>
    /// The lines the class's bases write, on the class's diagram. They are the bases' to change, so
    /// a router keeps out of them and the fault report holds the class's own lines to them.
    /// </summary>
    public IReadOnlyList<WrittenLine> InheritedLines() => [.. WrittenLines().Where(l => l.BaseId is not null)];

    /// <summary>The grid the diagram declares, else 2.</summary>
    public double Grid() => _grid ??= DiagramPlacements.Grid(_classCode) ?? 2;

    private double? _grid;

    /// <summary>
    /// The key a connect is known by, whichever way round its ports are written and however they are
    /// spaced: <c>connect(a.p, b.n)</c> and <c>connect(b.n,a.p)</c> are one.
    /// </summary>
    public static string ConnectKey(string portA, string portB)
    {
        var (a, b) = (Compact(portA), Compact(portB));
        return string.CompareOrdinal(a, b) <= 0 ? $"{a}|{b}" : $"{b}|{a}";

        static string Compact(string port) => string.Concat(port.Where(ch => !char.IsWhiteSpace(ch)));
    }

    /// <summary>The component a port is on: its first segment without subscripts - <c>sinks</c> for
    /// <c>sinks[1].u</c>. A quoted name keeps everything.</summary>
    public static string ComponentOf(string portRef)
        => Bare(ModelicaName.Segments(portRef).FirstOrDefault() ?? string.Empty);

    // The class's own text, then each base's with the map that puts it on the class's diagram.
    private IEnumerable<(string Id, string Code, CoordinateMap Map, bool Own)> Sources()
    {
        yield return (_classId, _classCode, CoordinateMap.Identity, true);
        if (_graph.GetNode<ModelNode>(_classId) is not { } node)
            yield break;
        var maps = DiagramPlacements.BaseMaps(_graph, node, DiagramLayer.Diagram);
        foreach (var baseNode in ClassElementResolver.BaseClasses(_graph, node))
            if (baseNode.Definition.ModelicaCode is { Length: > 0 } code)
                yield return (baseNode.Id, code, maps.GetValueOrDefault(baseNode.Id, CoordinateMap.Identity), false);
    }

    internal static global::modelicaParser.CompositionContext? Composition(string code)
        => ModelicaParserHelper.Parse(code)?.class_definition()?.FirstOrDefault()
            ?.class_specifier()?.long_class_specifier()?.composition();

    private IReadOnlyList<ResolvedElement> Members(ModelNode node)
        => _members ??= [.. DiagramComponents.Members(_graph, node, _types)];

    private DiagramComponent? Component(string name)
    {
        if (_components.TryGetValue(name, out var known))
            return known;

        var members = _graph.GetNode<ModelNode>(_classId) is { } node ? Members(node) : [];
        var built = DiagramComponents.ComponentOn(_graph, _classId, Placements(), name, members, _types);
        ComponentsBuilt++;
        _components[name] = built;
        return built;
    }

    // Subscripts name an element, and an array - of components or of connectors - is drawn once, so
    // every element's line ends where that one is: sinks[1].u on sinks, table.y[1] on y. Read with
    // them, sinks[1] was no component (no line at all) and y[1] no connector (a line to the centre).
    private (DiagramPoint Point, DiagramFacing Facing)? Locate(DiagramComponent? component, string portRef)
    {
        if (component is not { } comp)
            return null; // component not positioned - cannot route to it

        var segments = ModelicaName.Segments(portRef);
        var connector = segments.Count < 2 ? null : Bare(segments[1]);
        var port = connector is null
            ? DiagramSvgRenderer.PortOnEdge(comp, 0, 0) // the port is the component itself (unusual for connect)
            : DiagramSvgRenderer.PortOf(comp, connector)
              ?? GuessedPort(comp, ComponentOf(portRef), connector);

        var point = new DiagramPoint(port.X, port.Y);
        var facing = new DiagramFacing(port.FacingX, port.FacingY);
        return (point, connector is null ? facing : OutOfDrawing(comp, point, facing));
    }

    /// <summary>
    /// The way a connector on or outside an edge of what its component's icon draws faces: out of that
    /// edge. <see cref="DiagramSvgRenderer.PortOf"/> reads the facing from the icon's coordinate
    /// system, whose centre need not be the drawing's: a machine's terminal box draws only the lower
    /// part of its system, and its supply plug on top of the drawing faced down, into the box and the
    /// machine it sits on, so no line could leave it without crossing one or the other (B534). A
    /// connector inside the drawing, or on an edge that agrees, keeps the facing it has.
    /// </summary>
    private static DiagramFacing OutOfDrawing(DiagramComponent component, DiagramPoint p, DiagramFacing given)
    {
        if (GraphicsBox(component) is not { } b)
            return given;

        // How far the point is out past each edge; a little inside still counts as on it.
        var tolerance = Math.Min(EdgeTolerance, Math.Min(b[2] - b[0], b[3] - b[1]) / 4);
        (int Dx, int Dy, double Out)[] edges =
            [(-1, 0, b[0] - p.X), (1, 0, p.X - b[2]), (0, -1, b[1] - p.Y), (0, 1, p.Y - b[3])];
        var on = edges.Where(e => e.Out >= -tolerance).ToList();
        if (on.Count == 0 || on.Any(e => e.Dx == (int)given.Dx && e.Dy == (int)given.Dy))
            return given;
        var (dx, dy, _) = on.MaxBy(e => e.Out);
        return new DiagramFacing(dx, dy);
    }

    // How far inside an edge of the drawing a connector still counts as on it: a connector's point is
    // its centre, and a plug drawn across the edge has it a little inside.
    private const double EdgeTolerance = 1.0;

    // A connector the type does not place on its icon: infer its edge from causality (an input sits
    // on the left, an output on the right), else the component centre.
    private DiagramPort GuessedPort(DiagramComponent comp, string componentName, string connectorName)
    {
        // The class the component is after its redeclarations, as the image draws it; the type as
        // written in the text being edited only for a component the graph does not know yet.
        var typeNode = EffectiveComponentType(componentName) is { } effective
            ? effective
            : ComponentTypeText(componentName) is { } typeText
                ? TypeResolver.Resolve(_graph, _classId, typeText, null)
                : null;
        var member = typeNode is null
            ? null
            : ClassElementResolver
                .Collect(_graph, typeNode, includeProtected: false, includeInherited: true)
                .FirstOrDefault(m => m.Element.Kind == ClassElementKind.Component &&
                                     string.Equals(m.Element.Name, connectorName, StringComparison.Ordinal));

        var (nx, ny) = member is null ? (0d, 0d) : CausalityOffset(member);
        return DiagramSvgRenderer.PortOnEdge(comp, nx, ny);
    }

    // The class a component of the class is, declared or inherited - an inherited connection (B316)
    // names components the class's own text does not - after the redeclarations that reach it
    // (RedeclaredClass), as the image draws it.
    // Kept per component: the fault report asks it of each component from several places.
    internal ModelNode? EffectiveComponentType(string componentName)
    {
        if (_componentTypes.TryGetValue(componentName, out var known))
            return known;
        if (_graph.GetNode<ModelNode>(_classId) is not { } node)
            return _componentTypes[componentName] = null;
        var member = Members(node)
            .FirstOrDefault(m => string.Equals(m.Element.Name, componentName, StringComparison.Ordinal));
        return _componentTypes[componentName] = member is null ? null : RedeclaredClass.Of(_graph, node, member, _types?.Ancestors);
    }

    private static (double, double) CausalityOffset(ResolvedElement member)
    {
        if (string.Equals(member.Element.Causality, "input", StringComparison.Ordinal)) return (-1, 0);
        if (string.Equals(member.Element.Causality, "output", StringComparison.Ordinal)) return (1, 0);

        var type = member.Element.Type ?? string.Empty;
        if (type.Contains("Input", StringComparison.Ordinal)) return (-1, 0);
        if (type.Contains("Output", StringComparison.Ordinal)) return (1, 0);
        return (0, 0); // acausal / unknown - treat as the component centre
    }

    private string? ComponentTypeText(string componentName)
        => ClassBodyLocator.Analyze(_classCode).Components
            .FirstOrDefault(c => string.Equals(c.Name, componentName, StringComparison.Ordinal))?.TypeText;

    // A name segment without its subscripts: `sinks[1]` is `sinks`. A quoted name keeps everything.
    private static string Bare(string segment) =>
        segment.IndexOf('[') is var at and >= 0 && !segment.StartsWith('\'') ? segment[..at].Trim() : segment.Trim();
}
