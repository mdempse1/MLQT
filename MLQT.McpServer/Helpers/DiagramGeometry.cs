using ModelicaGraph.Analysis;
using System.Text.RegularExpressions;
using ModelicaParser.DataTypes;
using ModelicaParser.Icons;
using ModelicaParser.Visitors;
using MLQT.Services.Interfaces;
using ModelicaParser.Helpers;

namespace MLQT.McpServer.Helpers;

/// <summary>
/// Computes an orthogonal (horizontal/vertical only) route for a <c>connect(a, b)</c> line that starts and
/// ends at the actual connector positions on each component, leaving each connector in the direction of the
/// edge it sits on, round the other components and off other nets' lines (<see cref="GridSearch"/>, B534;
/// <see cref="Route(Pt, Facing, Pt, Facing)"/> is the fallback that ignores them). A connector is where mlqt_get_diagram_image draws it - its icon-layer Placement inside the
/// component's type, mapped through the component's own Placement by <see cref="DiagramSvgRenderer.PortOf"/>;
/// when the type has no positioned connector, the connector is inferred to sit on the left (an input) or
/// right (an output) edge, else the component centre. If neither endpoint's component is positioned there is nothing to draw (null).
/// </summary>
internal static class DiagramGeometry
{
    public readonly record struct Pt(double X, double Y);
    public readonly record struct Facing(double Dx, double Dy)
    {
        public static readonly Facing None = new(0, 0);
        public bool IsNone => Dx == 0 && Dy == 0;
    }

    /// <summary>A component's Placement: where its type's icon goes, and how it is turned.</summary>
    /// <param name="Extent">[x1,y1,x2,y2] in the enclosing diagram's coordinates, with any
    /// <c>origin</c> already added in — a Modelica extent is stated relative to it.</param>
    /// <param name="Rotation">Degrees counter-clockwise.</param>
    /// <param name="RotationCentre">The point the rotation turns about: the transformation's
    /// <c>origin</c>, which is <c>{0,0}</c> where none is written - never the extent's own centre,
    /// which differs from it for any extent not symmetric about the origin (B528).</param>
    public sealed record Placement(double[] Extent, double Rotation, double[] RotationCentre)
    {
        /// <summary>
        /// [x1,y1,x2,y2], the smallest box holding the component as it is drawn: <see cref="Extent"/>
        /// turned about <see cref="RotationCentre"/>. The same as the extent, sorted, when nothing is
        /// turned. Where a component is, rather than where its extent is written, which a rotation
        /// about an origin off the extent's centre moves (B528).
        /// </summary>
        public double[] Box
        {
            get
            {
                var e = Extent;
                if (Rotation == 0 || RotationCentre is not { Length: >= 2 })
                    return [Math.Min(e[0], e[2]), Math.Min(e[1], e[3]), Math.Max(e[0], e[2]), Math.Max(e[1], e[3])];

                var turned = new[] { (e[0], e[1]), (e[2], e[1]), (e[2], e[3]), (e[0], e[3]) }
                    .Select(p => Turn(p.Item1, p.Item2, RotationCentre[0], RotationCentre[1], Rotation))
                    .ToList();
                return
                [
                    Tidy(turned.Min(p => p.X)), Tidy(turned.Min(p => p.Y)),
                    Tidy(turned.Max(p => p.X)), Tidy(turned.Max(p => p.Y)),
                ];
            }
        }

        private static (double X, double Y) Turn(double x, double y, double cx, double cy, double degrees)
        {
            var r = degrees * Math.PI / 180;
            var (c, s) = (Math.Cos(r), Math.Sin(r));
            var (dx, dy) = (x - cx, y - cy);
            return (cx + c * dx - s * dy, cy + s * dx + c * dy);
        }

        // cos(90°) is 6e-17, not 0: rounded so a quarter turn gives the integers it should.
        private static double Tidy(double v) => Math.Round(v, 9);
    }

    /// <summary>
    /// A Modelica unsigned-or-negated real literal as a capture: <c>-1.77636e-15</c>, <c>.5</c> and
    /// <c>10.</c> included. Tools write a coordinate's rounding error with an exponent, and a pattern
    /// of digits-and-a-point dropped that point from a line, or a whole placement, without a word.
    /// </summary>
    internal const string Number = @"([-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?)";

    private static readonly Regex ExtentRegex = new(
        @"extent\s*=\s*\{\s*\{\s*" + Number + @"\s*,\s*" + Number + @"\s*\}\s*,\s*\{\s*" + Number + @"\s*,\s*" + Number + @"\s*\}",
        RegexOptions.Compiled);
    private static readonly Regex RotationRegex = new(@"rotation\s*=\s*" + Number, RegexOptions.Compiled);
    private static readonly Regex OriginRegex = new(
        @"origin\s*=\s*\{\s*" + Number + @"\s*,\s*" + Number + @"\s*\}", RegexOptions.Compiled);

    /// <summary>The orthogonal poly-line for a connection, or null when it cannot be drawn (an endpoint's
    /// component has no Placement). Points are integer diagram coordinates.
    ///
    /// <para>For one connection. A caller routing several in the same class uses one
    /// <see cref="Router"/> for all of them.</para></summary>
    public static IReadOnlyList<Pt>? RouteConnection(
        ILibraryDataService libraries, string classId, string classCode, string portA, string portB)
        => new Router(libraries, classId, classCode).Route(portA, portB);

    /// <summary>
    /// Routes the connections of one class, building each component once however many connections
    /// end on it (B392).
    ///
    /// <para>Locating an endpoint means building its component as the image draws it - the type's
    /// icon down its extends chain, its connectors, its parameter values - and collecting the class's
    /// placements and members first. Done per connection, a component with six wires was built
    /// twelve times over, and <c>ConnectionLineAnnotator</c> can route several connections in the class on
    /// each <c>mlqt_edit_class's add_connection</c> and <c>mlqt_edit_class's set_component_placement</c>. Nothing here changes while a
    /// class is being routed, so one router serves every connection in it and then is dropped.</para>
    /// </summary>
    public sealed class Router
    {
        private readonly ILibraryDataService _libraries;
        private readonly string _classId;
        private readonly string _classCode;
        private readonly Dictionary<string, DiagramComponent?> _components = new(StringComparer.Ordinal);
        private Dictionary<string, Placement>? _placements;
        private IReadOnlyList<ResolvedElement>? _members;

        /// <param name="classCode">The text to position against, which may be part-way through an edit.</param>
        /// <param name="built">Components the caller has already built exactly as
        /// <see cref="DiagramImage.ComponentOn"/> would - the image has every one of them in hand.</param>
        public Router(
            ILibraryDataService libraries, string classId, string classCode,
            IEnumerable<DiagramComponent>? built = null)
        {
            _libraries = libraries;
            _classId = classId;
            _classCode = classCode;
            foreach (var component in built ?? [])
                _components[component.Name] = component;
        }

        /// <summary>How many components this router has built itself, for the test that holds B392.</summary>
        internal int ComponentsBuilt { get; private set; }

        /// <summary>
        /// The route for <c>connect(portA, portB)</c>, or null when an end's component is not placed:
        /// round the class's components and along no other net's line (<see cref="GridSearch"/>, B534),
        /// or, where there is no way through, the route that ignores them.
        /// </summary>
        /// <remarks>
        /// Every Line the class and its bases draw is in the way, bar this connection's own; so is every
        /// line this router has already routed, so a picture of several unannotated connects - or an
        /// edit adding several - does not draw them on top of each other.
        /// </remarks>
        public IReadOnlyList<Pt>? Route(string portA, string portB)
        {
            var a = Locate(portA);
            var b = Locate(portB);
            if (a is null || b is null)
                return null;

            var key = ConnectKey(portA, portB);
            var (endA, endB, net, obstacles, wires, grid) = Search(portA, a.Value, portB, b.Value);
            var route = Tries(endA, endB, net, obstacles, wires, grid);
            // Named once, and only while its latest route is the one that ignores what is in the way.
            FellBack.RemoveAll(f => ConnectKey(f.PortA, f.PortB) == key);
            if (route is null)
            {
                FellBack.Add((portA, portB));
                route = DiagramGeometry.Route(a.Value.Point, a.Value.Facing, b.Value.Point, b.Value.Facing);
            }

            _routed.RemoveAll(d => d.Key == key);
            _routed.Add((key, new GridSearch.Wire(net, route)));
            return route;
        }

        // As designed, then with the facings let go, then clear of components alone - a line along
        // another is a lesser fault than one through a component. Null leaves the fallback to the caller.
        private static IReadOnlyList<Pt>? Tries(
            GridSearch.End endA, GridSearch.End endB, string net, IReadOnlyList<GridSearch.Obstacle> obstacles,
            IReadOnlyList<GridSearch.Wire> wires, double grid)
            => GridSearch.Route(endA, endB, net, obstacles, wires, grid)
               ?? GridSearch.Route(endA, endB, net, obstacles, wires, grid, keepFacings: false)
               ?? GridSearch.Route(endA, endB, net, obstacles, [], grid, keepFacings: false);

        /// <summary>
        /// Route <paramref name="connects"/> together, every other line fixed: their written lines out of
        /// the way, shortest first so a fan-out's later lines find its trunk (§4), then untangled - each
        /// that crosses another routed again against all the rest, kept where it crosses fewer
        /// (<see cref="GridSearch.Untangle"/>, §5) - and last nudged to the middle of their channels
        /// (<see cref="Nudger"/>, §6). The routes come back in the order given, null where an end is not
        /// placed.
        /// </summary>
        /// <param name="rounds">How many rounds of untangling: none, for the measurement that compares.</param>
        /// <param name="nudge">Whether to nudge: off, for the measurement that compares.</param>
        internal IReadOnlyList<IReadOnlyList<Pt>?> RouteTogether(
            IReadOnlyList<(string PortA, string PortB)> connects, int rounds = GridSearch.Rounds, bool nudge = true)
        {
            Release(connects);
            var routes = new IReadOnlyList<Pt>?[connects.Count];
            foreach (var i in Enumerable.Range(0, connects.Count).OrderBy(i => Span(connects[i].PortA, connects[i].PortB)).ThenBy(i => i))
                routes[i] = Route(connects[i].PortA, connects[i].PortB);

            // A connect with an end not placed was not routed, so its written line - which the picture
            // still draws - is back in the others' way.
            var keys = connects.Select(c => ConnectKey(c.PortA, c.PortB)).ToList();
            for (var i = 0; i < connects.Count; i++)
                if (routes[i] is null)
                    _released.Remove(keys[i]);

            // A line that fell back stays as it is: no search found it a way, so none will now.
            var fellBack = FellBack.Select(f => ConnectKey(f.PortA, f.PortB)).ToHashSet(StringComparer.Ordinal);
            var movable = Enumerable.Range(0, connects.Count)
                .Where(i => routes[i] is not null && !fellBack.Contains(keys[i]))
                .ToList();
            if (movable.Count == 0 || (rounds <= 0 && !nudge))
                return routes;

            var nets = movable.Select(i => NetOf(connects[i].PortA)).ToList();
            var movableKeys = movable.Select(i => keys[i]).ToHashSet(StringComparer.Ordinal);
            var settled = Drawn().Where(d => !movableKeys.Contains(d.Key)).Select(d => d.Wire).ToList();
            IReadOnlyList<IReadOnlyList<Pt>?> mine = [.. movable.Select(i => routes[i])];

            if (movable.Count >= 2 && rounds > 0)
            {
                var inputs = movable.Select(i => SearchFor(connects[i].PortA, connects[i].PortB)!.Value).ToList();
                (mine, var changed) = GridSearch.Untangle(nets, mine, settled,
                    (k, wires) => Tries(inputs[k].A, inputs[k].B, inputs[k].Net, inputs[k].Obstacles, wires, inputs[k].Grid),
                    rounds);
                Untangled += changed;
            }
            if (nudge)
            {
                var before = mine;
                mine = Nudger.Nudge(nets, mine, settled, Obstacles(), Grid());
                Nudged += mine.Where((r, k) => !ReferenceEquals(r, before[k]) && !r!.SequenceEqual(before[k]!)).Count();
            }

            for (var k = 0; k < movable.Count; k++)
            {
                var i = movable[k];
                routes[i] = mine[k];
                _routed.RemoveAll(d => d.Key == keys[i]);
                _routed.Add((keys[i], new GridSearch.Wire(nets[k], mine[k]!)));
            }
            return routes;
        }

        /// <summary>How many lines <see cref="RouteTogether"/>'s rounds have changed, for the measurement.</summary>
        internal int Untangled { get; private set; }

        /// <summary>How many lines <see cref="RouteTogether"/>'s nudging has moved, for the measurement.</summary>
        internal int Nudged { get; private set; }

        /// <summary>
        /// What <see cref="Route"/> would give the search for <c>connect(portA, portB)</c> now, or null
        /// when an end is not placed - for a test that asks why a connection found no way through.
        /// </summary>
        internal (GridSearch.End A, GridSearch.End B, string Net, IReadOnlyList<GridSearch.Obstacle> Obstacles,
            IReadOnlyList<GridSearch.Wire> Wires, double Grid)? SearchFor(string portA, string portB)
            => Locate(portA) is { } a && Locate(portB) is { } b ? Search(portA, a, portB, b) : null;

        private (GridSearch.End A, GridSearch.End B, string Net, IReadOnlyList<GridSearch.Obstacle> Obstacles,
            IReadOnlyList<GridSearch.Wire> Wires, double Grid) Search(
            string portA, (Pt Point, Facing Facing) a, string portB, (Pt Point, Facing Facing) b)
        {
            var key = ConnectKey(portA, portB);
            var wires = Drawn().Where(d => d.Key != key).Select(d => d.Wire).ToList();
            return (End(portA, a), End(portB, b), Nets().Of(portA), Obstacles(), wires, Grid());
        }

        /// <summary>The net <paramref name="port"/> is on: connections joined through a shared connector,
        /// the bases' connects counted, are one.</summary>
        internal string NetOf(string port) => Nets().Of(port);

        /// <summary>The connections <see cref="Route"/> found no way through for, and routed ignoring what is in the way.</summary>
        internal List<(string PortA, string PortB)> FellBack { get; } = [];

        /// <summary>
        /// Take these connections' written lines out of the way: they are about to be routed again
        /// together, and each old line would otherwise stand in the way of the others' new ones. A line
        /// is back in the way once <see cref="Route"/> has routed it, or once <see cref="RouteTogether"/>
        /// finds it cannot be routed.
        /// </summary>
        internal void Release(IEnumerable<(string PortA, string PortB)> connects)
        {
            foreach (var (portA, portB) in connects)
                _released.Add(ConnectKey(portA, portB));
        }

        /// <summary>
        /// How far apart a connection's ends are, across and up: the order a net's lines are routed in,
        /// shortest first, so the later ones find its trunk laid (§4). An end not placed is last.
        /// </summary>
        internal double Span(string portA, string portB)
            => Port(portA) is { } a && Port(portB) is { } b
                ? Math.Abs(a.Point.X - b.Point.X) + Math.Abs(a.Point.Y - b.Point.Y)
                : double.MaxValue;

        private readonly HashSet<string> _released = new(StringComparer.Ordinal);
        private readonly List<(string Key, GridSearch.Wire Wire)> _routed = [];
        private List<(string Key, GridSearch.Wire Wire)>? _written;
        private List<(string PortA, string PortB)>? _connects;
        private RouteFaults.Nets? _nets;
        private List<GridSearch.Obstacle>? _obstacles;
        private double? _grid;
        private readonly Dictionary<string, bool> _isConnector = new(StringComparer.Ordinal);

        // A connector component - a bus, a plug, the class's own port - is no obstacle to its own lines.
        // A port at a component's centre is left straight out by the nearer edge (GridSearch.OnLead).
        private GridSearch.End End(string portRef, (Pt Point, Facing Facing) at)
        {
            var root = Bare(Segment(portRef, 0));
            return new GridSearch.End(at.Point, at.Facing, root, Lift: IsConnectorCached(root));
        }

        private bool IsConnectorCached(string name)
            => _isConnector.TryGetValue(name, out var known) ? known : _isConnector[name] = IsConnector(name);

        // Each placed component, as what its icon draws and its Placement box both, bar the frames
        // drawn round others; a connector component's own lines lift it in End. Which are frames is
        // decided on the boxes RouteFaults judges by - what the icon draws, else the Placement box - so
        // the router never runs through a component the report then says it ran through.
        private List<GridSearch.Obstacle> Obstacles()
        {
            if (_obstacles is not null)
                return _obstacles;
            var placed = PlacementsOf().OrderBy(p => p.Key, StringComparer.Ordinal).ToList();
            var frames = RouteFaults.Frames([.. placed.Select(p => (Name: p.Key, Box: DrawnBox(p.Key) ?? p.Value.Box))]);
            return _obstacles =
            [
                .. placed.Where(p => !frames.Contains(p.Key)).Select(p => new GridSearch.Obstacle(
                    p.Key, DrawnBox(p.Key) is { } drawn ? Union(drawn, p.Value.Box) : p.Value.Box)),
            ];

            static double[] Union(double[] a, double[] b)
                => [Math.Min(a[0], b[0]), Math.Min(a[1], b[1]), Math.Max(a[2], b[2]), Math.Max(a[3], b[3])];
        }

        // The lines drawn now: those the class and its bases write, then those routed here.
        private IEnumerable<(string Key, GridSearch.Wire Wire)> Drawn()
        {
            if (_written is null)
            {
                _written = [];
                foreach (var (code, map, own) in Sources())
                {
                    foreach (var (equation, clause) in ConnectClauses.WithEquations(Composition(code)))
                        if (DiagramImage.FromAnnotation(code, equation) is { } line)
                            _written.Add((own ? ConnectKey(clause.PortA, clause.PortB) : string.Empty,
                                new GridSearch.Wire(Nets().Of(clause.PortA),
                                    [.. line.Points.Select(p => map.Point(p)).Select(p => new Pt(p[0], p[1]))])));
                }
            }
            return _written
                .Where(w => w.Key.Length == 0 || (!_released.Contains(w.Key) && !_routed.Any(r => r.Key == w.Key)))
                .Concat(_routed);
        }

        // Which connections are joined, the bases' connects counted.
        private RouteFaults.Nets Nets()
        {
            if (_nets is not null)
                return _nets;
            _connects = [];
            foreach (var (code, _, _) in Sources())
                _connects.AddRange(ConnectClauses.WithEquations(Composition(code)).Select(c => (c.Clause.PortA, c.Clause.PortB)));
            return _nets = new RouteFaults.Nets(_connects, IsConnectorCached);
        }

        // The class's own text, then each base's with the map that puts it on the class's diagram.
        private IEnumerable<(string Code, CoordinateMap Map, bool Own)> Sources()
            => SourcesById().Select(s => (s.Code, s.Map, s.Own));

        private IEnumerable<(string Id, string Code, CoordinateMap Map, bool Own)> SourcesById()
        {
            yield return (_classId, _classCode, CoordinateMap.Identity, true);
            if (_libraries.GetModelById(_classId) is not { } node)
                yield break;
            var maps = BaseMaps(_libraries, node, Layer.Diagram);
            foreach (var baseNode in ClassElementResolver.BaseClasses(_libraries.CombinedGraph, node))
                if (baseNode.Definition.ModelicaCode is { Length: > 0 } code)
                    yield return (baseNode.Id, code, maps.GetValueOrDefault(baseNode.Id, CoordinateMap.Identity), false);
        }

        /// <summary>
        /// The lines the class's bases write, on the class's diagram: each connect's ports, the base
        /// that writes it and its points mapped as the image draws them. They are the bases' to change,
        /// so the router keeps out of them and the fault report holds the class's own lines to them.
        /// </summary>
        internal IReadOnlyList<(string PortA, string PortB, string BaseId, IReadOnlyList<Pt> Points)> InheritedLines()
        {
            var lines = new List<(string, string, string, IReadOnlyList<Pt>)>();
            foreach (var (id, code, map, own) in SourcesById())
            {
                if (own)
                    continue;
                foreach (var (equation, clause) in ConnectClauses.WithEquations(Composition(code)))
                    if (DiagramImage.FromAnnotation(code, equation) is { } line)
                        lines.Add((clause.PortA, clause.PortB, id,
                            [.. line.Points.Select(p => map.Point(p)).Select(p => new Pt(p[0], p[1]))]));
            }
            return lines;
        }

        // The grid the diagram declares, else 2 (decision 3).
        private double Grid() => _grid ??= DiagramGrid(_classCode) ?? 2;

        private static global::modelicaParser.CompositionContext? Composition(string code)
            => ModelicaParserHelper.Parse(code)?.class_definition()?.FirstOrDefault()
                ?.class_specifier()?.long_class_specifier()?.composition();

        private static string ConnectKey(string portA, string portB)
        {
            var (a, b) = (Compact(portA), Compact(portB));
            return string.CompareOrdinal(a, b) <= 0 ? $"{a}|{b}" : $"{b}|{a}";

            static string Compact(string port) => string.Concat(port.Where(ch => !char.IsWhiteSpace(ch)));
        }

        /// <summary>
        /// Where a connection meets <paramref name="portRef"/> and which way it leaves - the point
        /// <see cref="Route"/> ends a line on - or null when its component is not placed.
        /// </summary>
        internal (Pt Point, Facing Facing)? Port(string portRef) => Locate(portRef);

        /// <summary>
        /// The box [x1,y1,x2,y2] <paramref name="portRef"/>'s connector is drawn in on the diagram: the
        /// connector's icon placement on its component, mapped as <see cref="Port"/>'s point is. For a
        /// port that is a component itself (one of the class's own connectors), that component's box.
        /// Null when the component is not placed or does not place that connector - its point is then
        /// a guess. An array connector is one box, whichever element is named.
        /// </summary>
        internal double[]? ConnectorBox(string portRef)
        {
            var segments = ModelicaName.Segments(portRef);
            var root = Bare(segments[0]);
            if (!PlacementsOf().TryGetValue(root, out var placement))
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

            // The connector as its component's icon draws it, then each corner into the diagram.
            var inIcon = new Placement(child.Extent, child.Rotation, child.RotationCentre ?? [0, 0]).Box;
            var corners = new[] { (inIcon[0], inIcon[1]), (inIcon[2], inIcon[1]), (inIcon[2], inIcon[3]), (inIcon[0], inIcon[3]) }
                .Select(p => DiagramSvgRenderer.ToParent(component, p.Item1, p.Item2))
                .ToList();
            return [corners.Min(p => p.X), corners.Min(p => p.Y), corners.Max(p => p.X), corners.Max(p => p.Y)];
        }

        /// <summary>
        /// The box [x1,y1,x2,y2] the component's icon actually draws in on the diagram: the bounds of
        /// its graphics, labels left out, mapped as its connectors are. Null when it draws nothing but
        /// labels, or is not placed - its Placement box is then all there is to go by.
        /// </summary>
        /// <remarks>
        /// A Placement box is where the icon's coordinate system goes, not what is drawn in it. A
        /// machine's terminal box draws only the lower third of its system, and libraries run lines
        /// through the empty rest; judged by the Placement box, every such line went through it.
        /// </remarks>
        internal double[]? DrawnBox(string componentName)
        {
            if (Component(componentName) is not { Icon.Graphics: { Count: > 0 } graphics } component)
                return null;

            var points = graphics.Where(g => g.Visible && g is not TextPrimitive).SelectMany(Corners).ToList();
            if (points.Count == 0)
                return null;

            var (x1, y1, x2, y2) = (points.Min(p => p.X), points.Min(p => p.Y), points.Max(p => p.X), points.Max(p => p.Y));
            var corners = new[] { (x1, y1), (x2, y1), (x2, y2), (x1, y2) }
                .Select(p => DiagramSvgRenderer.ToParent(component, p.Item1, p.Item2))
                .ToList();
            return [corners.Min(p => p.X), corners.Min(p => p.Y), corners.Max(p => p.X), corners.Max(p => p.Y)];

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
        internal bool IsConnector(string componentName)
        {
            if (_libraries.GetModelById(_classId) is not { } node)
                return false;
            _members ??= [.. DiagramImage.Members(_libraries, node)];
            var member = _members.FirstOrDefault(m => string.Equals(m.Element.Name, componentName, StringComparison.Ordinal));
            return member is not null
                   && RedeclaredClass.Of(_libraries.CombinedGraph, node, member)?.ClassType
                       .Contains("connector", StringComparison.Ordinal) == true;
        }

        /// <summary>The class's placements, inherited ones included, as this router positions against.</summary>
        internal IReadOnlyDictionary<string, Placement> PlacementsOf()
            => _placements ??= Placements(_libraries, _classId, _classCode);

        private DiagramComponent? Component(string name)
        {
            if (_components.TryGetValue(name, out var known))
                return known;

            _members ??= _libraries.GetModelById(_classId) is { } node
                ? [.. DiagramImage.Members(_libraries, node)]
                : [];
            var built = DiagramImage.ComponentOn(_libraries, _classId, PlacementsOf(), name, _members);
            ComponentsBuilt++;
            _components[name] = built;
            return built;
        }

        /// <inheritdoc cref="DiagramGeometry.Locate"/>
        private (Pt Point, Facing Facing)? Locate(string portRef)
            => DiagramGeometry.Locate(_libraries, _classId, _classCode, Component(Bare(Segment(portRef, 0))), portRef);
    }

    // --- Endpoint location -------------------------------------------------------------------------

    /// <summary>
    /// Where a connection meets <paramref name="portRef"/>, and which way it leaves.
    ///
    /// <para><b>The connector is located on the component the image draws</b> (B314): the type's
    /// icon-layer placement (<c>iconTransformation</c> first), in the type's icon coordinate system,
    /// turned about the placement's <c>origin</c>. This used to be worked out here a second way - the
    /// diagram-layer placement, the first <c>coordinateSystem</c> in the type's text and the extent's
    /// centre - so a line ended where no connector was drawn, and <c>mlqt_edit_class's add_connection</c> wrote those
    /// points into the user's file.</para>
    /// </summary>
    private static (Pt Point, Facing Facing)? Locate(
        ILibraryDataService libraries, string classId, string classCode,
        DiagramComponent? component, string portRef)
    {
        // Subscripts name an element, and an array - of components or of connectors - is drawn once, so
        // every element's line ends where that one is: sinks[1].u on sinks, table.y[1] on y. Read with
        // them, sinks[1] was no component (no line at all) and y[1] no connector (a line to the centre).
        var root = Bare(Segment(portRef, 0));
        if (component is not { } comp)
            return null; // component not positioned — cannot route to it

        var segments = ModelicaName.Segments(portRef);
        var connector = segments.Count < 2 ? null : Bare(segments[1]);
        var port = connector is null
            ? DiagramSvgRenderer.PortOnEdge(comp, 0, 0) // the port is the component itself (unusual for connect)
            : DiagramSvgRenderer.PortOf(comp, connector)
              ?? GuessedPort(libraries, classId, classCode, comp, root, connector);

        return (new Pt(port.X, port.Y), new Facing(port.FacingX, port.FacingY));
    }

    // A connector the type does not place on its icon: infer its edge from causality (an input sits
    // on the left, an output on the right), else the component centre.
    private static DiagramPort GuessedPort(
        ILibraryDataService libraries, string classId, string classCode, DiagramComponent comp,
        string componentName, string connectorName)
    {
        // The class the component is after its redeclarations, as the image draws it; the type as
        // written in the text being edited only for a component the graph does not know yet.
        var typeNode = EffectiveComponentType(libraries, classId, componentName) is { } effective
            ? effective
            : ComponentTypeText(classCode, componentName) is { } typeText
                ? TypeResolver.Resolve(libraries.CombinedGraph, classId, typeText, null)
                : null;
        var member = typeNode is null
            ? null
            : ClassElementResolver
                .Collect(libraries.CombinedGraph, typeNode, includeProtected: false, includeInherited: true)
                .FirstOrDefault(m => m.Element.Kind == ClassElementKind.Component &&
                                     string.Equals(m.Element.Name, connectorName, StringComparison.Ordinal));

        var (nx, ny) = member is null ? (0d, 0d) : CausalityOffset(member);
        return DiagramSvgRenderer.PortOnEdge(comp, nx, ny);
    }

    // The class a component of the class is, declared or inherited - an inherited connection (B316)
    // names components the class's own text does not - after the redeclarations that reach it
    // (RedeclaredClass), as DiagramImage draws it.
    private static ModelicaGraph.DataTypes.ModelNode? EffectiveComponentType(
        ILibraryDataService libraries, string classId, string componentName)
    {
        if (libraries.GetModelById(classId) is not { } node)
            return null;
        var member = DiagramImage.Members(libraries, node)
            .FirstOrDefault(m => string.Equals(m.Element.Name, componentName, StringComparison.Ordinal));
        return member is null ? null : RedeclaredClass.Of(libraries.CombinedGraph, node, member);
    }

    private static (double, double) CausalityOffset(ResolvedElement member)
    {
        if (string.Equals(member.Element.Causality, "input", StringComparison.Ordinal)) return (-1, 0);
        if (string.Equals(member.Element.Causality, "output", StringComparison.Ordinal)) return (1, 0);

        var type = member.Element.Type ?? string.Empty;
        if (type.Contains("Input", StringComparison.Ordinal)) return (-1, 0);
        if (type.Contains("Output", StringComparison.Ordinal)) return (1, 0);
        return (0, 0); // acausal / unknown — treat as the component centre
    }

    // --- Orthogonal routing ------------------------------------------------------------------------

    internal static IReadOnlyList<Pt> Route(Pt a, Facing fa, Pt b, Facing fb)
    {
        var da = Resolve(fa, a, b);
        var db = Resolve(fb, b, a);

        // One end leaves horizontally and the other vertically, and the corner where they meet is in
        // front of both: that L is the route, as a person draws it. The stubs below were added anyway,
        // so a line from a component's bottom edge to a connector a few units lower on another's left
        // edge went 15 down, back up, then across - over itself (VehicleInterfaces' engine mount to its
        // chassis frame, where Dymola draws the plain L).
        if ((da.Dy == 0) != (db.Dy == 0))
        {
            var corner = da.Dy == 0 ? new Pt(b.X, a.Y) : new Pt(a.X, b.Y);
            if (Ahead(a, da, corner) && Ahead(b, db, corner))
                return Clean([a, corner, b]);
        }

        var stub = Math.Clamp(Distance(a, b) * 0.2, 3, 15);
        var sa = new Pt(a.X + da.Dx * stub, a.Y + da.Dy * stub);
        var sb = new Pt(b.X + db.Dx * stub, b.Y + db.Dy * stub);

        var aHorizontal = da.Dy == 0;
        var bHorizontal = db.Dy == 0;

        // Facing each other along one axis, closer than the two leads: the leads cross, and going
        // round them drew a closed loop ({-20,-72},{-20,-75},{-5,-75},{-5,-71},{-20,-71},{-20,-74}).
        // Without leads it is one turn half way between the ends, or a straight line where they line
        // up (B530).
        if (aHorizontal == bHorizontal && Ahead(a, da, b) && Ahead(b, db, a))
        {
            if (aHorizontal && (sb.X - sa.X) * da.Dx < 0)
            {
                var mx = (a.X + b.X) / 2;
                return Clean([a, new Pt(mx, a.Y), new Pt(mx, b.Y), b]);
            }
            if (!aHorizontal && (sb.Y - sa.Y) * da.Dy < 0)
            {
                var my = (a.Y + b.Y) / 2;
                return Clean([a, new Pt(a.X, my), new Pt(b.X, my), b]);
            }
        }

        var pts = new List<Pt> { a, sa };

        // Both ends leave along the same axis. Turning half way between the leads is right only when the
        // connectors face each other with room between them; facing apart - an output whose target is
        // behind it, two shafts back to back - the half-way turn lies behind a lead, and the line ran
        // out, back over itself and on (a speed sensor's output to a bus on the class's left edge:
        // {41,40},{56,40},{-14,40},...). Then it goes round instead: out of each lead and across
        // between them, at the height (or width) half way between the two ends, or clear of them both
        // where they are level.
        if (aHorizontal && bHorizontal)
        {
            if ((sb.X - sa.X) * da.Dx >= 0 && (sa.X - sb.X) * db.Dx >= 0)
            {
                var mx = (sa.X + sb.X) / 2;
                pts.Add(new Pt(mx, sa.Y));
                pts.Add(new Pt(mx, sb.Y));
            }
            else
            {
                var my = Crossing(sa.Y, sb.Y, stub);
                pts.Add(new Pt(sa.X, my));
                pts.Add(new Pt(sb.X, my));
            }
        }
        else if (!aHorizontal && !bHorizontal)
        {
            if ((sb.Y - sa.Y) * da.Dy >= 0 && (sa.Y - sb.Y) * db.Dy >= 0)
            {
                var my = (sa.Y + sb.Y) / 2;
                pts.Add(new Pt(sa.X, my));
                pts.Add(new Pt(sb.X, my));
            }
            else
            {
                var mx = Crossing(sa.X, sb.X, stub);
                pts.Add(new Pt(mx, sa.Y));
                pts.Add(new Pt(mx, sb.Y));
            }
        }
        else
        {
            // One lead horizontal, one vertical: a single corner joins them. Turning on from the first
            // lead is how a person draws it, unless that runs back along a lead - the corner level
            // with a connector that faces up or down, or behind one that faces sideways - when the
            // line went out and back over itself ({0,-100},{95,-100},{95,-115},{95,-100}). The other
            // corner never does: both of its legs cross the leads they meet (B530).
            var (along, across) = aHorizontal
                ? (new Pt(sb.X, sa.Y), new Pt(sa.X, sb.Y))
                : (new Pt(sa.X, sb.Y), new Pt(sb.X, sa.Y));
            pts.Add(DoublesBack(sa, da, along, sb, db) ? across : along);
        }
        pts.Add(sb);
        pts.Add(b);
        return Clean(pts);
    }

    // Where a line going round crosses between two leads: half way between them where they are far
    // enough apart for that to clear both, or else clear of them both. Only exactly level ends went
    // round before: ends 4 apart crossed 2 from each, through the components between them.
    private static double Crossing(double a, double b, double stub)
    {
        var clear = Math.Max(2 * stub, 15);
        return Math.Abs(a - b) >= 2 * clear ? (a + b) / 2 : Math.Max(a, b) + clear;
    }

    // Whether a point is out in front of a connector facing that way - strictly, so each leg of the L
    // has length: a corner on a connector itself would make the line leave or enter it sideways,
    // along its component's edge (a=(0,0) facing right, b=(20,0) facing up gave the one segment a->b).
    private static bool Ahead(Pt from, Facing facing, Pt point)
        => (point.X - from.X) * facing.Dx + (point.Y - from.Y) * facing.Dy > 0;

    // Whether going lead sa -> corner -> lead sb runs back along a lead: back past sa toward its
    // connector, or on past sb and then back to its connector b (which lies at sb - db * stub).
    private static bool DoublesBack(Pt sa, Facing da, Pt corner, Pt sb, Facing db)
        => (corner.X - sa.X) * da.Dx + (corner.Y - sa.Y) * da.Dy < 0
           || (sb.X - corner.X) * db.Dx + (sb.Y - corner.Y) * db.Dy > 0;

    // A None facing points along the dominant axis toward the other endpoint.
    private static Facing Resolve(Facing f, Pt from, Pt to)
    {
        if (!f.IsNone)
            return f;
        return Math.Abs(to.X - from.X) >= Math.Abs(to.Y - from.Y)
            ? new Facing(Math.Sign(to.X - from.X) is 0 ? 1 : Math.Sign(to.X - from.X), 0)
            : new Facing(0, Math.Sign(to.Y - from.Y) is 0 ? 1 : Math.Sign(to.Y - from.Y));
    }

    // Round, drop consecutive duplicates, then collapse collinear runs so aligned stubs disappear.
    private static IReadOnlyList<Pt> Clean(List<Pt> pts)
    {
        var rounded = pts.Select(p => new Pt(Math.Round(p.X), Math.Round(p.Y))).ToList();
        var dedup = new List<Pt>();
        foreach (var p in rounded)
            if (dedup.Count == 0 || dedup[^1] != p)
                dedup.Add(p);

        var result = new List<Pt>();
        for (var i = 0; i < dedup.Count; i++)
        {
            if (i > 0 && i < dedup.Count - 1)
            {
                var (prev, cur, next) = (dedup[i - 1], dedup[i], dedup[i + 1]);
                // Drop a point only when it lies BETWEEN its neighbours on a straight run. A collinear point
                // that overshoots (a stub that reverses direction, e.g. a right-facing output whose line must
                // then head left) is kept so the line still leaves/enters the connector on its own side.
                var onVertical = prev.X == cur.X && cur.X == next.X && Between(prev.Y, cur.Y, next.Y);
                var onHorizontal = prev.Y == cur.Y && cur.Y == next.Y && Between(prev.X, cur.X, next.X);
                if (onVertical || onHorizontal)
                    continue;
            }
            result.Add(dedup[i]);
        }
        return result.Count >= 2 ? result : dedup;
    }

    // --- Parsing helpers ---------------------------------------------------------------------------

    /// <summary>
    /// Every component declared in <paramref name="classCode"/> that has a Placement, by name. The
    /// one reader of a placement from source: mlqt_get_class's layout view reports these, the router positions
    /// connections with them and mlqt_get_diagram_image draws them, and a second regex for the same
    /// annotation is how three answers to one question start (B196).
    ///
    /// <para><b>Only what the class declares itself.</b> Use the overload taking the graph for the
    /// components a class inherits — most blocks in the Modelica Standard Library declare no
    /// connector of their own at all.</para>
    /// </summary>
    public static Dictionary<string, Placement> Placements(string classCode)
        => Placements(classCode, Layer.Diagram);

    /// <summary>
    /// Which of a Placement's two transformations to read.
    ///
    /// <para>A Placement says where a component goes on the enclosing class's <b>diagram</b>, in
    /// <c>transformation</c>, and where it goes on the enclosing class's <b>icon</b>, in
    /// <c>iconTransformation</c>. The second is what puts a connector on the outside of a block, and
    /// <b>where it is absent the first stands in for it</b> — which is how most of the Modelica
    /// Standard Library is written, so reading only the explicit ones finds almost none.</para>
    /// </summary>
    public enum Layer
    {
        /// <summary>Where the component sits on the enclosing class's diagram.</summary>
        Diagram,

        /// <summary>Where it sits on the enclosing class's icon, falling back to the diagram's.</summary>
        Icon,
    }

    /// <summary>Every component declared in the code with a placement on <paramref name="layer"/>.</summary>
    public static Dictionary<string, Placement> Placements(string classCode, Layer layer)
    {
        var result = new Dictionary<string, Placement>(StringComparer.Ordinal);
        var layout = ClassBodyLocator.Analyze(classCode);
        foreach (var c in layout.Components)
        {
            // The component's annotation, wherever it is: after constrainedby it follows the
            // constraining clause, outside the declaration, and looking in the declaration left every
            // constrained replaceable component off the diagram.
            if (c.AnnotationSpan is not { } span || span.Start < 0 || span.Stop >= classCode.Length || span.Stop < span.Start)
                continue;
            if (ParsePlacement(classCode[span.Start..(span.Stop + 1)], layer) is { } placement)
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
    public static Dictionary<string, Placement> Placements(
        ILibraryDataService libraries, string classId, string classCode, Layer layer = Layer.Diagram)
    {
        var result = Placements(classCode, layer);

        var node = libraries.GetModelById(classId);
        if (node is null)
            return result;

        // One parse per base class rather than one per inherited component: SISO's two connectors
        // would otherwise cost two passes over the same source, and a deep chain many more.
        var byOwner = new Dictionary<string, Dictionary<string, Placement>>(StringComparer.Ordinal);
        IReadOnlyDictionary<string, CoordinateMap>? maps = null;

        // A class's own diagram shows its protected components as well (B315); what it shows on its
        // icon, which its users see, is public only.
        foreach (var member in ClassElementResolver
                     .Collect(libraries.CombinedGraph, node, includeProtected: layer == Layer.Diagram, includeInherited: true)
                     .Where(m => m.Element.Kind == ClassElementKind.Component && m.InheritedFrom is not null))
        {
            if (result.ContainsKey(member.Element.Name))
                continue;

            if (!byOwner.TryGetValue(member.OwnerId, out var owned))
            {
                var ownerCode = libraries.GetModelById(member.OwnerId)?.Definition.ModelicaCode;
                owned = ownerCode is null ? [] : Placements(ownerCode, layer);
                byOwner[member.OwnerId] = owned;
            }

            if (!owned.TryGetValue(member.Element.Name, out var placement))
                continue;

            // Placed where the extends clause's map puts the base, with its graphics (B436): the
            // base wrote this placement in its own coordinates.
            maps ??= BaseMaps(libraries, node, layer);
            result[member.Element.Name] = maps.TryGetValue(member.OwnerId, out var map) && !map.IsIdentity
                ? Mapped(placement, map)
                : placement;
        }

        RedeclaredWithoutPlacement(libraries, node, result, layer);
        return result;
    }

    /// <summary>
    /// A component the class redeclares in its own body without an annotation of its own -
    /// <c>redeclare Concrete engine;</c> - stays where the declaration it replaces put it, as a tool
    /// draws it. Read from the class's bases, each of which answers with what it declares or inherits,
    /// and mapped as the base is. Without this the redeclared component was not on the diagram at all.
    /// </summary>
    private static void RedeclaredWithoutPlacement(
        ILibraryDataService libraries, ModelicaGraph.DataTypes.ModelNode node,
        Dictionary<string, Placement> result, Layer layer)
    {
        var missing = ClassElementResolver
            .Collect(libraries.CombinedGraph, node, includeProtected: layer == Layer.Diagram, includeInherited: false)
            .Where(m => m.Element.Kind == ClassElementKind.Component
                        && m.Element.Prefixes.Contains("redeclare")
                        && !result.ContainsKey(m.Element.Name))
            .Select(m => m.Element.Name)
            .ToList();
        if (missing.Count == 0)
            return;

        var maps = BaseMaps(libraries, node, layer);
        foreach (var (_, baseNode) in ClassElementResolver.DirectBases(libraries.CombinedGraph, node))
        {
            if (baseNode.Definition.ModelicaCode is not { Length: > 0 } baseCode)
                continue;
            var inBase = Placements(libraries, baseNode.Id, baseCode, layer);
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

    private static Placement Mapped(Placement placement, CoordinateMap map)
    {
        var (extent, rotation, centre) = map.Placement(placement.Extent, placement.Rotation, placement.RotationCentre);
        return new Placement(extent, rotation, centre);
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
    internal static IReadOnlyDictionary<string, CoordinateMap> BaseMaps(
        ILibraryDataService libraries, ModelicaGraph.DataTypes.ModelNode node, Layer layer)
    {
        var maps = new Dictionary<string, CoordinateMap>(StringComparer.Ordinal);
        var keyword = layer == Layer.Diagram ? "DiagramMap" : "IconMap";
        Walk(node, CoordinateMap.Identity, 0);
        return maps;

        void Walk(ModelicaGraph.DataTypes.ModelNode current, CoordinateMap toClass, int depth)
        {
            if (depth > DiagramImage.MaxInheritanceDepth)
                return;

            // Reading the annotation parses the class, so only a class that mentions a map is read.
            var own = current.Definition.ModelicaCode?.Contains(keyword, StringComparison.Ordinal) == true
                ? DiagramImage.LayerOf(current, layer)
                : null;

            foreach (var (written, baseNode) in ClassElementResolver.DirectBases(libraries.CombinedGraph, current))
            {
                if (baseNode.Id == node.Id || maps.ContainsKey(baseNode.Id))
                    continue;

                var map = own?.MapFor(written)?.Region is { } region
                          && CoordinateMap.Into(DiagramImage.SystemOf(libraries, baseNode, layer), region) is { } into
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
    /// <em>icon</em> — a different question, and searching the declaration for the first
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
    private static Placement? ParsePlacement(string declaration, Layer layer)
    {
        var transformation =
            (layer == Layer.Icon ? TransformationArguments(declaration, "iconTransformation") : null)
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
        return new Placement(absolute, rotation.Success ? Num(rotation.Groups[1].Value) : 0, [ox, oy]);
    }

    /// <summary>
    /// The text between the parentheses of <c>transformation(</c>, matched by depth so a nested
    /// <c>extent={{..},{..}}</c> cannot end it early. Null when the declaration has no
    /// <c>transformation</c> — deliberately not matching <c>iconTransformation</c>, which ends in the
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
    internal static double? DiagramGrid(string classCode)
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

    private static string? ComponentTypeText(string classCode, string componentName)
        => ClassBodyLocator.Analyze(classCode).Components
            .FirstOrDefault(c => string.Equals(c.Name, componentName, StringComparison.Ordinal))?.TypeText;

    // --- Small maths -------------------------------------------------------------------------------

    private static string Segment(string portRef, int i) => ModelicaName.Segments(portRef)[i];

    // A name segment without its subscripts: `sinks[1]` is `sinks`. A quoted name keeps everything.
    private static string Bare(string segment) =>
        segment.IndexOf('[') is var at and >= 0 && !segment.StartsWith('\'') ? segment[..at].Trim() : segment.Trim();
    private static double Distance(Pt a, Pt b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
    private static double Num(string s) => double.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
    private static bool Between(double a, double m, double b) => m >= Math.Min(a, b) && m <= Math.Max(a, b);
}
