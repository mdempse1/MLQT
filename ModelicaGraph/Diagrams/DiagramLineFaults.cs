using System.Globalization;
using ModelicaGraph.Analysis;
using ModelicaGraph.DataTypes;
using ModelicaParser.Helpers;
using ModelicaParser.Visitors;

namespace ModelicaGraph.Diagrams;

/// <summary>
/// One thing wrong with the line a <c>connect(PortA, PortB)</c> is drawn with.
/// </summary>
/// <param name="PortA">The connect's first port, as written.</param>
/// <param name="PortB">Its second.</param>
/// <param name="Kind">One of <see cref="DiagramLineFaults.ThroughComponent"/>,
/// <see cref="DiagramLineFaults.OnAnotherLine"/>, <see cref="DiagramLineFaults.EndOffConnector"/>,
/// <see cref="DiagramLineFaults.Diagonal"/> and <see cref="DiagramLineFaults.NoLine"/>.</param>
/// <param name="Other">The component a line runs through, the other connect a line runs along, or
/// the port an end is off; null for the rest.</param>
/// <param name="Detail">Where, in diagram coordinates.</param>
/// <param name="Line">The line of the class's text it is reported at, from 1: the connect equation's,
/// or, for a base's line through a component the class declares, that component's declaration's.</param>
/// <param name="InheritedFrom">The base that draws the line, for a base's line through a component the
/// class declares - the fault is the component's, since only it can move here; null for the class's own lines.</param>
public sealed record DiagramLineFault(
    string PortA, string PortB, string Kind, string? Other, string Detail, int Line, string? InheritedFrom = null);

/// <summary>
/// What is wrong with the lines a class's connections are drawn with: a line through a component, a
/// line along another connection's line, an end off its connector, a diagonal, a connect with no line.
/// </summary>
/// <remarks>
/// <para><b>Why it exists</b> (B534, B535). Agents judged a diagram by looking at a picture of it,
/// and the routes the MCP server drew were not a starting point they would accept. This states each
/// fault as data, so an agent can measure a diagram rather than eyeball it; it is the oracle the MCP
/// server's obstacle-avoiding router is tested by, and the diagram line check reports it.</para>
///
/// <para><b>The same diagram the image draws.</b> A component is what its icon draws
/// (<see cref="ConnectorLocator.DrawnBox"/>: its graphics, labels left out, and the connectors it
/// shows, which Modelica often places outside its extent), or its Placement box
/// where the icon draws nothing, inherited components included; a connector is where
/// <see cref="ConnectorLocator.Port"/> ends a line - the point the image draws it at (B314). A line
/// is its literal <c>points</c>, read as the image reads them, a point written twice in a row once.</para>
///
/// <para><b>What it judges.</b> Only the class's own connects written directly in an equation section:
/// a base's lines are the base's text - though an own line lying along one is the own line's fault,
/// since only it can move here, and a base's line through one of the class's own components is
/// reported under the base's connect, since only the component can move here - and one Line in a
/// <c>for</c>, <c>if</c> or <c>when</c> is every index's or branch's at once, which is the author's to
/// draw. A Line whose points are not literal numbers cannot be read. A smoothed one's inner points are
/// Bézier control points, not where it is drawn, so only its ends are judged: it is never diagonal,
/// through a component or along another line, and no other line is along it.</para>
///
/// <para><b>What a line may run through</b>, each learnt from a false report over MSL's hand-drawn
/// diagrams (the opt-in <c>RouteFaultCorpusTests</c>, 928 through-component reports down to 26):
/// <list type="bullet">
/// <item>Within a unit of a box's edge, the tolerance an end has: Buildings places volumes 0.2 off
/// the grid and draws their port lines along the edge, a fraction inside.</item>
/// <item>A frame - a component whose box holds another's whole, as a state graph's parallel branch
/// holds its steps - and a component with one MLQT cannot see sitting inside it, which may be one.</item>
/// <item>A component MLQT cannot see (<see cref="ConnectorLocator.CanSee"/>): whatever it draws is
/// unknown, so it is "cannot tell", never an obstacle (B535).</item>
/// <item>A component with a connector on the line's own net, the base's connects counted: the line
/// passes through something it is joined to.</item>
/// <item>Its own end's component when that is a connector - a bus, a plug, one of the class's own
/// ports - which lines run into, or when the connector's place on it is only guessed, so the line may
/// meet it anywhere: with the connector's library unloaded, excusing only the segment at that end
/// reported what the library loaded did not.</item>
/// <item>Its own end's component, for the segment at that end, when the segment leaves by the nearer
/// edge (<see cref="LeavesByNearerEdge"/>), as a connector drawn inside its icon - a Feedback block's
/// lower input - is left.</item>
/// <item>Its own end's connector, by any segment: a hand-drawn line reaches a connector outside the
/// icon and jogs a tenth on it, or runs along an array connector to its element, and only what
/// lies outside that connector is through the component.</item>
/// </list>
/// What is still reported over MSL is real: a line drawn across its own icon to a connector at the
/// middle, or across a sensor sitting on a shaft.</para>
///
/// <para><b>Connections joined through a connector are one net</b> (<see cref="DiagramNets"/>) and may
/// share segments - a fan-out is drawn as one trunk - so only lines of different nets lying on each
/// other are reported.</para>
/// </remarks>
public static class DiagramLineFaults
{
    /// <summary>A segment runs through a component's box.</summary>
    public const string ThroughComponent = "throughComponent";

    /// <summary>A segment lies along a line of a connection not joined to this one.</summary>
    public const string OnAnotherLine = "onAnotherLine";

    /// <summary>An end of the line is not where its connector is drawn.</summary>
    public const string EndOffConnector = "endOffConnector";

    /// <summary>A segment is neither horizontal nor vertical.</summary>
    public const string Diagonal = "diagonal";

    /// <summary>Both ends are placed and the connect has no Line.</summary>
    public const string NoLine = "noLine";

    // How far an end may be off its connector's box, and a segment off level or plumb before it is a
    // diagonal: hand-drawn lines in MSL slip by tenths, and older MLQT routes were rounded to whole units.
    private const double EndTolerance = 1.0;

    private const double Epsilon = 1e-6;

    /// <summary>One connection's drawn line, with what it connects.</summary>
    /// <param name="BusEnds">Each end that is on a bus, with the bus (<see cref="ConnectorLocator.BusOf"/>).</param>
    /// <param name="Smooth">A smoothed line, whose inner points are control points: nothing is judged along it.</param>
    private sealed record Drawn(string PortA, string PortB, string Net, IReadOnlyList<DiagramPoint> Points,
        IReadOnlyList<(string Bus, DiagramPoint End)> BusEnds, bool Smooth);

    /// <summary>
    /// Whether two lines' shared run is the way into a bus both of them end on: lines carrying different
    /// signals of one expandable connector share the last units into it as a house style, and a person
    /// reads that as signals gathering into the bus, not as one connection (a 2026-12 session's report:
    /// 21 such findings in a project's experiments). The run must reach where one of them ends on the
    /// bus, so two signals' lines sharing a run anywhere else are still reported. Asked only where the
    /// repository accepts the style (<c>StyleCheckingSettings.BusLinesMayGather</c>): by default each
    /// signal is its own connection, and lines that look like one are one fault.
    /// </summary>
    private static bool IntoOneBus(
        IReadOnlyList<(string Bus, DiagramPoint End)> mine, IReadOnlyList<(string Bus, DiagramPoint End)> theirs,
        (DiagramPoint From, DiagramPoint To) run)
        => mine.Any(m => theirs.Any(t => t.Bus == m.Bus && (OnRun(m.End, run) || OnRun(t.End, run))));

    // A point on an axis-aligned run, its ends included, within a unit across it.
    private static bool OnRun(DiagramPoint p, (DiagramPoint From, DiagramPoint To) run)
        => p.X >= Math.Min(run.From.X, run.To.X) - EndTolerance && p.X <= Math.Max(run.From.X, run.To.X) + EndTolerance
           && p.Y >= Math.Min(run.From.Y, run.To.Y) - EndTolerance && p.Y <= Math.Max(run.From.Y, run.To.Y) + EndTolerance;

    /// <summary>The faults of <paramref name="classCode"/>'s own connections, in the order of its connects.</summary>
    /// <param name="graph">The graph the class and its bases are in.</param>
    /// <param name="classId">The class's full name.</param>
    /// <param name="classCode">The class's text, which may be part-way through an edit.</param>
    /// <param name="types">What a run over a graph that does not change already knows about each
    /// component's class, or null to read every class afresh (<see cref="DiagramTypeCache"/>).</param>
    /// <param name="busLinesMayGather">Whether lines to different signals of one bus may share their way
    /// into it (<c>StyleCheckingSettings.BusLinesMayGather</c>); a shared run anywhere else is still
    /// <see cref="OnAnotherLine"/>.</param>
    public static IReadOnlyList<DiagramLineFault> Find(
        DirectedGraph graph, string classId, string classCode, DiagramTypeCache? types = null,
        bool busLinesMayGather = false)
    {
        // The locator reads the class's text once for its connects, which the nets and lines share.
        var locator = new ConnectorLocator(graph, classId, classCode, types: types);
        var clauses = locator.OwnConnects().Where(c => !c.Clause.IsNested).ToList();
        // With no connects of its own, only a base's line through a component the class places can be
        // at fault, so a class with no base drawing a line, or placing nothing itself, has none: a
        // base's line through a base's component is the base's. The bases' lines first, since a run
        // has them already and the placements would be a parse of the class.
        if (clauses.Count == 0 && (locator.InheritedLines().Count == 0 || DiagramPlacements.Of(classCode).Count == 0))
            return [];

        var placed = locator.Placements();
        // What each component draws, where its icon says; its Placement box where it draws nothing.
        var boxes = placed.Select(p => (Name: p.Key, Box: locator.DrawnBox(p.Key) ?? p.Value.Box)).ToList();
        // And the parts a line runs through it by: its icon and each connector, each a box of its own.
        var partsOf = placed.ToDictionary(p => p.Key,
            p => locator.DrawnParts(p.Key) is { Count: > 0 } parts ? parts : (IReadOnlyList<double[]>)[p.Value.Box], StringComparer.Ordinal);

        // A base's connects join nets as the class's own do, though they are the base's to draw: a
        // polyphase source's port runs through the plug adaptor its base connected it to.
        var joins = clauses.Select(c => (c.Clause.PortA, c.Clause.PortB)).ToList();
        joins.AddRange(locator.BaseConnects().Select(c => (c.PortA, c.PortB)));

        var nets = new DiagramNets(joins, locator.MembersJoin);

        // The nets each component has a connector on: a line passing through one of them passes
        // through something it is joined to, which reads as what it is.
        var netsOf = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (portA, portB) in joins)
            foreach (var port in new[] { portA, portB })
            {
                if (!netsOf.TryGetValue(Root(port), out var set))
                    netsOf[Root(port)] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(nets.Of(port));
            }

        // Where an end of a line counts as on its connector: anywhere on the connector as drawn, and
        // for a member of a connector component - a bus's signal, one of a plug's pins - or a
        // connector whose place is only guessed, anywhere on the component. Null where nobody can
        // judge the end: a component not placed, one MLQT cannot see (not loaded, a base of it not
        // loaded, or encrypted with no icon recovered), a connector of an encrypted component whose
        // place is not recovered, a connector whose class is not loaded, and a replaceable component's,
        // which a redeclaration decides (B535's "cannot tell").
        double[]? Landing(string port)
        {
            var root = Root(port);
            if (!placed.TryGetValue(root, out var placement) || !locator.CanSee(root) || locator.IsReplaceable(root))
                return null;
            var connector = locator.ConnectorBox(port);
            // A member of a connector component - an expandable bus's signal, declared or not - lands
            // anywhere on it, so only a member of any other component can be unknown.
            if (connector is null && (IsRecovered(root) || (!locator.IsConnector(root) && locator.IsPortUnknown(port))))
                return null;
            return connector is null || locator.IsConnector(root) ? Union(connector, placement.Box) : connector;
        }

        bool IsRecovered(string component)
            => locator.EffectiveComponentType(component) is { IsExternalStub: true };

        // The ends of a line that are on a bus: the first point is the start port's, the last the end's.
        // None unless lines may gather into a bus, so IntoOneBus excuses nothing and no bus is looked up.
        List<(string Bus, DiagramPoint End)> BusEnds(string startPort, string endPort, IReadOnlyList<DiagramPoint> points)
        {
            var ends = new List<(string, DiagramPoint)>();
            if (!busLinesMayGather)
                return ends;
            if (locator.BusOf(startPort) is { } startBus)
                ends.Add((startBus, points[0]));
            if (locator.BusOf(endPort) is { } endBus)
                ends.Add((endBus, points[^1]));
            return ends;
        }

        // A component MLQT cannot see is no obstacle it can judge: its Placement box says nothing of
        // what it draws, and an icon may fill a third of it.
        var unseen = boxes.Where(b => !locator.CanSee(b.Name)).Select(b => placed[b.Name].Box).ToList();
        boxes = [.. boxes.Where(b => locator.CanSee(b.Name))];

        // Frames among what MLQT can see, and, for what it cannot, any component one sits inside: the
        // unseen one may draw a box wholly inside it, which would make it a frame. Judged by its
        // Placement box instead, a component that is a frame with the library loaded could be an
        // obstacle without it, and leaving a library out would add a finding.
        var frames = Frames(boxes);
        foreach (var (name, box) in boxes)
            if (unseen.Any(u => Inside((u[0] + u[2]) / 2, (u[1] + u[3]) / 2, box)))
                frames.Add(name);

        var faults = new List<DiagramLineFault>();
        var lines = new List<Drawn>();
        var inherited = locator.InheritedLines();
        foreach (var (equation, clause) in clauses)
        {
            var (portA, portB) = (clause.PortA, clause.PortB);
            var line = equation.Start.Line;
            var a = locator.Port(portA);
            var b = locator.Port(portB);

            if (DiagramLines.FromAnnotation(classCode, equation) is not { } annotated)
            {
                if (a is not null && b is not null && !HasLine(equation))
                    faults.Add(new DiagramLineFault(portA, portB, NoLine, null,
                        "both ends are placed but the connect has no Line annotation, so other tools draw nothing for it", line));
                continue;
            }

            // A point written twice where it stands is common in hand-drawn lines, and would hide which
            // segment is the one at an end.
            var points = new List<DiagramPoint>();
            foreach (var p in annotated.Points.Select(p => new DiagramPoint(p[0], p[1])))
                if (points.Count == 0 || points[^1] != p)
                    points.Add(p);
            if (points.Count < 2)
                continue;
            var smooth = LineText(classCode, equation)?.Contains("Bezier", StringComparison.Ordinal) == true;
            var net = nets.Of(portA);
            var (landA, landB) = (Landing(portA), Landing(portB));

            // Which end of the line is which port's: a Line need not run from the connect's first port
            // to its second. Where one end cannot be judged, the other decides alone: taken in connect
            // order, a line drawn the other way had its known end tested against the unknown one's
            // point, and a library left unloaded added a finding.
            var reversed = (landA, landB) switch
            {
                ({ } la, { } lb) => !(On(points[0], la) || On(points[^1], lb)) && (On(points[0], lb) || On(points[^1], la)),
                ({ } la, null) => !On(points[0], la) && On(points[^1], la),
                (null, { } lb) => !On(points[^1], lb) && On(points[0], lb),
                _ => false,
            };
            var (startPort, endPort) = reversed ? (portB, portA) : (portA, portB);
            var (start, end) = reversed ? ((Land: landB, Port: b), (Land: landA, Port: a)) : ((Land: landA, Port: a), (Land: landB, Port: b));

            if (start.Land is { } s && !On(points[0], s))
                faults.Add(new DiagramLineFault(portA, portB, EndOffConnector, startPort,
                    $"the line starts at {P(points[0])}, off '{startPort}', drawn at {Box(s)}", line));
            if (end.Land is { } e && !On(points[^1], e))
                faults.Add(new DiagramLineFault(portA, portB, EndOffConnector, endPort,
                    $"the line ends at {P(points[^1])}, off '{endPort}', drawn at {Box(e)}", line));

            // An end's own component is no obstacle at all when it is a connector - a bus, a plug, one of
            // the class's own ports - which the lines to it run into; nor when the connector's place on it
            // is only guessed, so the line may meet it anywhere and reach it by any segment, as it may a
            // connector whose place is known. Excusing only the segment at that end, a line that ran a unit
            // into its component and back was reported with the connector's library unloaded and not with
            // it loaded.
            var (startRoot, endRoot) = (Root(startPort), Root(endPort));
            var (startFree, endFree) = (locator.IsConnector(startRoot), locator.IsConnector(endRoot));
            var (startConnector, endConnector) = (locator.ConnectorBox(startPort), locator.ConnectorBox(endPort));
            var (startGuessed, endGuessed) = (startConnector is null, endConnector is null);
            // A smoothed line's inner points are control points, not where it is drawn: the curve may
            // miss a box its control polygon crosses, so only its ends - which the curve does reach - are
            // judged. That is the line route_connections leaves as written.
            for (var i = 0; !smooth && i + 1 < points.Count; i++)
            {
                var (p, q) = (points[i], points[i + 1]);
                if (Math.Abs(p.X - q.X) > EndTolerance && Math.Abs(p.Y - q.Y) > EndTolerance)
                    faults.Add(new DiagramLineFault(portA, portB, Diagonal, null,
                        $"the segment {P(p)} to {P(q)} is neither horizontal nor vertical", line));

                foreach (var (name, box) in boxes)
                {
                    if (frames.Contains(name))
                        continue;
                    // The first of what it draws the segment runs through, bar the line's own connector
                    // at an end, which it may reach by any segment.
                    var part = partsOf[name].FirstOrDefault(b => Crosses(p, q, Inset(b))
                        && !(name == startRoot && OnlyInto(p, q, Inset(b), startConnector))
                        && !(name == endRoot && OnlyInto(p, q, Inset(b), endConnector)));
                    if (part is null)
                        continue;
                    var isEnd = name == startRoot || name == endRoot;
                    if (!isEnd && netsOf.TryGetValue(name, out var joined) && joined.Contains(net))
                        continue;
                    if ((name == startRoot && (startFree || startGuessed)) || (name == endRoot && (endFree || endGuessed)))
                        continue;
                    if (i == 0 && name == startRoot && LeavesByNearerEdge(p, q, box))
                        continue;
                    if (i == points.Count - 2 && name == endRoot && LeavesByNearerEdge(q, p, box))
                        continue;
                    faults.Add(new DiagramLineFault(portA, portB, ThroughComponent, name,
                        $"the segment {P(p)} to {P(q)} runs through '{name}', drawn at {Box(part)}", line));
                }
            }

            var drawn = new Drawn(portA, portB, net, points, BusEnds(startPort, endPort, points), smooth);
            if (smooth)
            {
                lines.Add(drawn);
                continue;
            }
            foreach (var other in lines.Where(l => l.Net != drawn.Net && !l.Smooth))
            {
                if (Overlap(drawn.Points, other.Points) is { } run && !IntoOneBus(drawn.BusEnds, other.BusEnds, run))
                    faults.Add(new DiagramLineFault(portA, portB, OnAnotherLine, $"connect({other.PortA}, {other.PortB})",
                        $"the line runs along connect({other.PortA}, {other.PortB})'s line from {P(run.From)} to {P(run.To)}, so it reads as one connection", line));
            }
            // A base's line is as much in the picture as the class's own, and it cannot move here: a line
            // of the class's own along one is this line's fault, whatever the text order.
            foreach (var (otherA, otherB, baseId, otherPoints) in inherited)
            {
                // Which end is which port's is not known for a base's line, so each end is taken for
                // either port's: only a bus both lines end on can excuse the run.
                var otherEnds = BusEnds(otherA, otherB, otherPoints).Concat(BusEnds(otherB, otherA, otherPoints)).ToList();
                if (nets.Of(otherA) != net && Overlap(drawn.Points, otherPoints) is { } run && !IntoOneBus(drawn.BusEnds, otherEnds, run))
                    faults.Add(new DiagramLineFault(portA, portB, OnAnotherLine, $"connect({otherA}, {otherB})",
                        $"the line runs along connect({otherA}, {otherB})'s line, inherited from '{baseId}', from {P(run.From)} to {P(run.To)}, so it reads as one connection", line));
            }
            lines.Add(drawn);
        }

        // A base's line through one of the class's own components: the line is the base's and cannot
        // move here, but the component can, so it is the class's fault to report - as after a move that
        // put a component on an inherited line. Named by the base's connect, with the component as Other.
        var own = DiagramPlacements.Of(classCode).Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var (otherA, otherB, baseId, otherPoints) in inherited)
        {
            var net = nets.Of(otherA);
            var ends = new[] { Root(otherA), Root(otherB) };
            foreach (var (name, box) in boxes)
            {
                if (!own.Contains(name) || frames.Contains(name) || ends.Contains(name)
                    || netsOf.TryGetValue(name, out var joined) && joined.Contains(net))
                    continue;
                for (var i = 0; i + 1 < otherPoints.Count; i++)
                    if (partsOf[name].FirstOrDefault(b => Crosses(otherPoints[i], otherPoints[i + 1], Inset(b))) is { } part)
                    {
                        faults.Add(new DiagramLineFault(otherA, otherB, ThroughComponent, name,
                            $"the line inherited from '{baseId}' runs from {P(otherPoints[i])} to {P(otherPoints[i + 1])} through '{name}', " +
                            $"drawn at {Box(part)}: the line is the base's, so move '{name}'", DeclarationLine(classCode, name), baseId));
                        break;
                    }
            }
        }

        return faults;
    }

    /// <summary>
    /// Whether a line's end segment, from <paramref name="end"/> inside (or on) its own component's
    /// box toward <paramref name="next"/>, leaves the box by the nearer of the two edges across its
    /// way - out of the component, as a connector drawn inside it is left - rather than crossing it.
    /// An end outside the box that runs into it, and a diagonal, do not.
    /// </summary>
    /// <remarks>
    /// Decided by where the end is, not by which way its connector is guessed to face: a connector
    /// inside its icon (an adaptor's, a bus's, a Feedback block's lower input) is given the facing of
    /// the edge it is nearest, and over MSL that guess flagged hundreds of lines drawn straight out.
    /// </remarks>
    public static bool LeavesByNearerEdge(DiagramPoint end, DiagramPoint next, double[] box)
    {
        if (end.X < box[0] - Epsilon || end.X > box[2] + Epsilon || end.Y < box[1] - Epsilon || end.Y > box[3] + Epsilon)
            return false;
        // Level or plumb within a unit, as hand-drawn lines are.
        var (dx, dy) = (Math.Abs(next.X - end.X), Math.Abs(next.Y - end.Y));
        // A connector at the middle, within a unit, may be left either way.
        if (dy <= EndTolerance && dx > dy)
            return next.X > end.X ? box[2] - end.X <= end.X - box[0] + EndTolerance : end.X - box[0] <= box[2] - end.X + EndTolerance;
        if (dx <= EndTolerance && dy > dx)
            return next.Y > end.Y ? box[3] - end.Y <= end.Y - box[1] + EndTolerance : end.Y - box[1] <= box[3] - end.Y + EndTolerance;
        return false;
    }

    /// <summary>
    /// The components drawn round others - a box that holds another component's box whole, as a
    /// state graph's parallel branch holds its steps. A line inside one is inside a frame, not
    /// through a component.
    /// </summary>
    public static HashSet<string> Frames(IReadOnlyList<(string Name, double[] Box)> boxes)
    {
        var frames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, outer) in boxes)
            if (boxes.Any(other => other.Name != name && Holds(outer, other.Box)))
                frames.Add(name);
        return frames;

        static bool Holds(double[] outer, double[] inner)
            => inner[2] - inner[0] > Epsilon && inner[3] - inner[1] > Epsilon
               && outer[0] <= inner[0] && outer[1] <= inner[1] && outer[2] >= inner[2] && outer[3] >= inner[3]
               && (outer[2] - outer[0]) * (outer[3] - outer[1]) > (inner[2] - inner[0]) * (inner[3] - inner[1]);
    }

    private static bool Inside(double x, double y, double[] box)
        => x > Math.Min(box[0], box[2]) + Epsilon && x < Math.Max(box[0], box[2]) - Epsilon
           && y > Math.Min(box[1], box[3]) + Epsilon && y < Math.Max(box[1], box[3]) - Epsilon;

    private static double[] Union(double[]? a, double[] b)
        => a is null ? b : [Math.Min(a[0], b[0]), Math.Min(a[1], b[1]), Math.Max(a[2], b[2]), Math.Max(a[3], b[3])];

    // On a box, or within a unit of it: hand-drawn ends slip, and older MLQT routes were rounded.
    private static bool On(DiagramPoint p, double[] box)
        => p.X >= box[0] - EndTolerance && p.X <= box[2] + EndTolerance
           && p.Y >= box[1] - EndTolerance && p.Y <= box[3] + EndTolerance;

    // A box less a unit at each edge, or a quarter of its size if that is less: a line drawn along a
    // component's edge within a unit of it - Buildings draws a volume's port line 0.2 inside the
    // volume's top edge - reads as along the edge, as an end within a unit reads as on its connector.
    private static double[] Inset(double[] box)
    {
        var (mx, my) = (Math.Min(EndTolerance, (box[2] - box[0]) / 4), Math.Min(EndTolerance, (box[3] - box[1]) / 4));
        return [box[0] + mx, box[1] + my, box[2] - mx, box[3] - my];
    }

    private static string Box(double[] box) => $"{{{P(new DiagramPoint(box[0], box[1]))},{P(new DiagramPoint(box[2], box[3]))}}}";

    /// <summary>Whether the segment p-q passes through the inside of box [x1,y1,x2,y2] for some length:
    /// along an edge or touching a corner is not through.</summary>
    public static bool Crosses(DiagramPoint p, DiagramPoint q, double[] box) => Clip(p, q, box) is not null;

    // The part of the segment p-q inside box, if it has some length; null if none has.
    private static (DiagramPoint From, DiagramPoint To)? Clip(DiagramPoint p, DiagramPoint q, double[] box)
    {
        var (x1, y1, x2, y2) = (box[0] + Epsilon, box[1] + Epsilon, box[2] - Epsilon, box[3] - Epsilon);
        if (x1 >= x2 || y1 >= y2)
            return null;

        // Liang-Barsky: clip the segment to the box and see whether anything of length is left.
        var (dx, dy) = (q.X - p.X, q.Y - p.Y);
        var (t0, t1) = (0.0, 1.0);
        foreach (var (edge, distance) in new[] { (-dx, p.X - x1), (dx, x2 - p.X), (-dy, p.Y - y1), (dy, y2 - p.Y) })
        {
            if (Math.Abs(edge) < Epsilon)
            {
                if (distance <= 0)
                    return null; // parallel to this edge and outside it, or on it
                continue;
            }

            var t = distance / edge;
            if (edge < 0)
                t0 = Math.Max(t0, t);
            else
                t1 = Math.Min(t1, t);
            if (t0 >= t1)
                return null;
        }

        var length = Math.Sqrt(dx * dx + dy * dy);
        return (t1 - t0) * length > Epsilon
            ? (new DiagramPoint(p.X + t0 * dx, p.Y + t0 * dy), new DiagramPoint(p.X + t1 * dx, p.Y + t1 * dy))
            : null;
    }

    // Whether all of the segment p-q that is inside box is on connector: the line reaching its own
    // connector, which may stand outside the icon, by however many segments it is drawn with.
    private static bool OnlyInto(DiagramPoint p, DiagramPoint q, double[] box, double[]? connector)
        => connector is not null && Clip(p, q, box) is var (from, to) && On(from, connector) && On(to, connector);

    /// <summary>
    /// How many times one line crosses the other: a segment of each passing through the inside of a
    /// segment of the other, at right angles. Lines that only touch - an end on the other, or two
    /// corners meeting - and lines lying along each other do not cross.
    /// </summary>
    public static int Crossings(IReadOnlyList<DiagramPoint> first, IReadOnlyList<DiagramPoint> second)
    {
        var count = 0;
        for (var i = 0; i + 1 < first.Count; i++)
        for (var j = 0; j + 1 < second.Count; j++)
        {
            var (p, q, r, s) = (first[i], first[i + 1], second[j], second[j + 1]);
            if (Same(p.Y, q.Y) && Same(r.X, s.X) && !Same(p.X, q.X) && !Same(r.Y, s.Y))
                count += Inside(r.X, p.X, q.X) && Inside(p.Y, r.Y, s.Y) ? 1 : 0;
            else if (Same(p.X, q.X) && Same(r.Y, s.Y) && !Same(p.Y, q.Y) && !Same(r.X, s.X))
                count += Inside(p.X, r.X, s.X) && Inside(r.Y, p.Y, q.Y) ? 1 : 0;
        }
        return count;

        static bool Inside(double v, double a, double b) => v > Math.Min(a, b) + Epsilon && v < Math.Max(a, b) - Epsilon;
    }

    /// <summary>The first run, of some length, where a segment of one line lies along a segment of the
    /// other, or null. Lines that only cross, or meet at a point, do not overlap.</summary>
    public static (DiagramPoint From, DiagramPoint To)? Overlap(IReadOnlyList<DiagramPoint> first, IReadOnlyList<DiagramPoint> second)
    {
        for (var i = 0; i + 1 < first.Count; i++)
        for (var j = 0; j + 1 < second.Count; j++)
        {
            var (p, q, r, s) = (first[i], first[i + 1], second[j], second[j + 1]);
            if (Same(p.Y, q.Y) && Same(r.Y, s.Y) && Same(p.Y, r.Y) && !Same(p.X, q.X) && !Same(r.X, s.X))
            {
                var lo = Math.Max(Math.Min(p.X, q.X), Math.Min(r.X, s.X));
                var hi = Math.Min(Math.Max(p.X, q.X), Math.Max(r.X, s.X));
                if (hi - lo > Epsilon)
                    return (new DiagramPoint(lo, p.Y), new DiagramPoint(hi, p.Y));
            }
            else if (Same(p.X, q.X) && Same(r.X, s.X) && Same(p.X, r.X) && !Same(p.Y, q.Y) && !Same(r.Y, s.Y))
            {
                var lo = Math.Max(Math.Min(p.Y, q.Y), Math.Min(r.Y, s.Y));
                var hi = Math.Min(Math.Max(p.Y, q.Y), Math.Max(r.Y, s.Y));
                if (hi - lo > Epsilon)
                    return (new DiagramPoint(p.X, lo), new DiagramPoint(p.X, hi));
            }
        }
        return null;
    }

    private static string Root(string port) => ConnectorLocator.ComponentOf(port);

    // The line the class declares a component on, from 1: where a waiver for it is written.
    private static int DeclarationLine(string classCode, string component)
    {
        var declared = ClassBodyLocator.Analyze(classCode).Components
            .FirstOrDefault(c => string.Equals(c.Name, component, StringComparison.Ordinal));
        if (declared is null)
            return 1;
        var line = 1;
        for (var i = 0; i < declared.DeclStart && i < classCode.Length; i++)
            if (classCode[i] == '\n')
                line++;
        return line;
    }

    private static bool HasLine(modelicaParser.EquationContext equation)
        => equation.comment()?.annotation()?.class_modification()?.argument_list()?.argument()
            .Any(a => string.Equals(
                a.element_modification_or_replaceable()?.element_modification()?.name()?.GetText(), "Line",
                StringComparison.Ordinal)) == true;

    // The connect's annotation as written, for what the points do not say.
    private static string? LineText(string code, modelicaParser.EquationContext equation)
        => equation.comment()?.annotation() is { Start: not null, Stop: not null } annotation
            ? code[annotation.Start.StartIndex..(annotation.Stop.StopIndex + 1)]
            : null;

    private static bool Same(double a, double b) => Math.Abs(a - b) < Epsilon;

    private static string P(DiagramPoint p) => $"{{{N(p.X)},{N(p.Y)}}}";

    private static string N(double v) => (Math.Abs(v) < Epsilon ? 0 : v).ToString("0.##", CultureInfo.InvariantCulture);
}
