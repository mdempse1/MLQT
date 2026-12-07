using ModelicaGraph.Diagrams;
using ModelicaParser.Icons;
using MLQT.Services.Interfaces;
using Pt = ModelicaGraph.Diagrams.DiagramPoint;
using Facing = ModelicaGraph.Diagrams.DiagramFacing;

namespace MLQT.McpServer.Helpers;

/// <summary>
/// Computes an orthogonal (horizontal/vertical only) route for a <c>connect(a, b)</c> line that starts and
/// ends at the actual connector positions on each component, leaving each connector in the direction of the
/// edge it sits on, round the other components and off other nets' lines (<see cref="GridSearch"/>, B534;
/// <see cref="Route(Pt, Facing, Pt, Facing)"/> is the fallback that ignores them). This is the half of
/// routing that <i>routes</i>: where a connector is and what is in the way is
/// <see cref="ConnectorLocator"/>'s, in ModelicaGraph, which the diagram line check judges with too
/// (B535). If neither endpoint's component is positioned there is nothing to draw (null).
/// </summary>
internal static class DiagramGeometry
{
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
    /// end on it (B392), through one <see cref="ConnectorLocator"/>.
    ///
    /// <para><c>ConnectionLineAnnotator</c> can route several connections in the class on each
    /// <c>mlqt_edit_class's add_connection</c> and <c>mlqt_edit_class's set_component_placement</c>.
    /// Nothing here changes while a class is being routed, so one router serves every connection in it
    /// and then is dropped.</para>
    /// </summary>
    public sealed class Router
    {
        /// <param name="classCode">The text to position against, which may be part-way through an edit.</param>
        /// <param name="built">Components the caller has already built exactly as
        /// <see cref="DiagramComponents.ComponentOn"/> would - the image has every one of them in hand.</param>
        public Router(
            ILibraryDataService libraries, string classId, string classCode,
            IEnumerable<DiagramComponent>? built = null)
        {
            Locator = new ConnectorLocator(libraries.CombinedGraph, classId, classCode, built);
        }

        /// <summary>Where the class's connectors are and what is in the way, as the router sees it.</summary>
        public ConnectorLocator Locator { get; }

        /// <summary>How many components this router has built itself, for the test that holds B392.</summary>
        internal int ComponentsBuilt => Locator.ComponentsBuilt;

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
            var a = EndOf(portA);
            var b = EndOf(portB);
            if (a is null || b is null)
                return null;

            var key = ConnectorLocator.ConnectKey(portA, portB);
            var (endA, endB, net, obstacles, wires, grid) = Search(portA, a.Value, portB, b.Value);
            var route = Tries(endA, endB, net, obstacles, wires, grid);
            // Named once, and only while its latest route is the one that ignores what is in the way.
            FellBack.RemoveAll(f => ConnectorLocator.ConnectKey(f.PortA, f.PortB) == key);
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
            var keys = connects.Select(c => ConnectorLocator.ConnectKey(c.PortA, c.PortB)).ToList();
            for (var i = 0; i < connects.Count; i++)
                if (routes[i] is null)
                    _released.Remove(keys[i]);

            // A line that fell back stays as it is: no search found it a way, so none will now.
            var fellBack = FellBack.Select(f => ConnectorLocator.ConnectKey(f.PortA, f.PortB)).ToHashSet(StringComparer.Ordinal);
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
                // Two that still cross, the other way round: neither alone could move (Nudger.Uncross).
                (mine, var swapped) = Nudger.Uncross(nets, mine, settled, Obstacles());
                Untangled += swapped;
            }
            if (nudge)
            {
                var before = mine;
                mine = Nudger.Nudge(nets, mine, settled, Obstacles(), Locator.Grid());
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
            => EndOf(portA) is { } a && EndOf(portB) is { } b ? Search(portA, a, portB, b) : null;

        // Where a line to the port ends: its own point on a bus (ConnectorLocator.Arrival), else the port.
        private (Pt Point, Facing Facing)? EndOf(string portRef) => Locator.Arrival(portRef) ?? Locator.Port(portRef);

        private (GridSearch.End A, GridSearch.End B, string Net, IReadOnlyList<GridSearch.Obstacle> Obstacles,
            IReadOnlyList<GridSearch.Wire> Wires, double Grid) Search(
            string portA, (Pt Point, Facing Facing) a, string portB, (Pt Point, Facing Facing) b)
        {
            var key = ConnectorLocator.ConnectKey(portA, portB);
            var wires = Drawn().Where(d => d.Key != key).Select(d => d.Wire).ToList();
            return (End(portA, a), End(portB, b), NetOf(portA), Obstacles(), wires, Locator.Grid());
        }

        /// <summary>The net <paramref name="port"/> is on: connections joined through a shared connector,
        /// the bases' connects counted, are one.</summary>
        internal string NetOf(string port) => Locator.NetOf(port);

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
                _released.Add(ConnectorLocator.ConnectKey(portA, portB));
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
        private List<GridSearch.Obstacle>? _obstacles;

        // A connector component - a bus, a plug, the class's own port - is no obstacle to its own lines.
        // A port at a component's centre is left straight out by the nearer edge (GridSearch.OnLead).
        private GridSearch.End End(string portRef, (Pt Point, Facing Facing) at)
        {
            var root = ConnectorLocator.ComponentOf(portRef);
            return new GridSearch.End(at.Point, at.Facing, root, Lift: Locator.IsConnector(root));
        }

        // Each placed component, bar the frames drawn round others, as what its icon draws and its
        // Placement box both, and each connector it shows as an obstacle of its own under its name - a
        // connector stands outside the extent as often as not, and one box round them all would wall
        // off the empty corners between them. A connector component's own lines lift it in End. Which
        // are frames is decided on the boxes DiagramLineFaults judges by - all it draws, else the
        // Placement box - so the router never runs through a component the report then says it ran through.
        private List<GridSearch.Obstacle> Obstacles()
        {
            if (_obstacles is not null)
                return _obstacles;
            var placed = PlacementsOf().OrderBy(p => p.Key, StringComparer.Ordinal).ToList();
            var frames = DiagramLineFaults.Frames([.. placed.Select(p => (Name: p.Key, Box: DrawnBox(p.Key) ?? p.Value.Box))]);
            return _obstacles =
            [
                .. placed.Where(p => !frames.Contains(p.Key)).SelectMany(p => Locator.DrawnParts(p.Key) is { Count: > 0 } parts
                    ? [new GridSearch.Obstacle(p.Key, Union(parts[0], p.Value.Box)), .. parts.Skip(1).Select(c => new GridSearch.Obstacle(p.Key, c))]
                    : new[] { new GridSearch.Obstacle(p.Key, p.Value.Box) }),
            ];

            static double[] Union(double[] a, double[] b)
                => [Math.Min(a[0], b[0]), Math.Min(a[1], b[1]), Math.Max(a[2], b[2]), Math.Max(a[3], b[3])];
        }

        // The lines drawn now: those the class and its bases write, then those routed here. A base's
        // has no key: it is never released or replaced.
        private IEnumerable<(string Key, GridSearch.Wire Wire)> Drawn()
        {
            _written ??= [.. Locator.WrittenLines().Select(l => (
                l.BaseId is null ? ConnectorLocator.ConnectKey(l.PortA, l.PortB) : string.Empty,
                new GridSearch.Wire(NetOf(l.PortA), l.Points)))];
            return _written
                .Where(w => w.Key.Length == 0 || (!_released.Contains(w.Key) && !_routed.Any(r => r.Key == w.Key)))
                .Concat(_routed);
        }

        /// <inheritdoc cref="ConnectorLocator.InheritedLines"/>
        internal IReadOnlyList<ConnectorLocator.WrittenLine> InheritedLines() => Locator.InheritedLines();

        /// <inheritdoc cref="ConnectorLocator.Port"/>
        internal (Pt Point, Facing Facing)? Port(string portRef) => Locator.Port(portRef);

        /// <inheritdoc cref="ConnectorLocator.ConnectorBox"/>
        internal double[]? ConnectorBox(string portRef) => Locator.ConnectorBox(portRef);

        /// <inheritdoc cref="ConnectorLocator.DrawnBox"/>
        internal double[]? DrawnBox(string componentName) => Locator.DrawnBox(componentName);

        /// <inheritdoc cref="ConnectorLocator.IsConnector"/>
        internal bool IsConnector(string componentName) => Locator.IsConnector(componentName);

        /// <inheritdoc cref="ConnectorLocator.Placements"/>
        internal IReadOnlyDictionary<string, ComponentPlacement> PlacementsOf() => Locator.Placements();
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

    private static double Distance(Pt a, Pt b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
    private static bool Between(double a, double m, double b) => m >= Math.Min(a, b) && m <= Math.Max(a, b);
}
