using System.Globalization;
using System.Text.RegularExpressions;
using ModelicaGraph.Analysis;
using ModelicaParser;
using ModelicaParser.Helpers;
using ModelicaParser.Visitors;
using MLQT.McpServer.Dtos;
using MLQT.Services.Interfaces;
using Pt = MLQT.McpServer.Helpers.DiagramGeometry.Pt;

namespace MLQT.McpServer.Helpers;

/// <summary>
/// What is wrong with the lines a class's connections are drawn with: a line through a component, a
/// line along another connection's line, an end off its connector, a diagonal, a connect with no line.
/// </summary>
/// <remarks>
/// <para><b>Why it exists</b> (B534, <c>Design/connection-routing.md</c>, increment 1). Agents judged
/// a diagram by looking at <c>mlqt_get_diagram_image</c>, and the routes the server drew were not a
/// starting point they would accept. This states each fault as data, so an agent can measure a
/// diagram rather than eyeball it, and it is the oracle the obstacle-avoiding router is tested by.</para>
///
/// <para><b>The same diagram the image draws.</b> A component is what its icon draws
/// (<see cref="DiagramGeometry.Router.DrawnBox"/>: its graphics, labels left out), or its Placement box
/// where the icon draws nothing, inherited components included; a connector is where
/// <see cref="DiagramGeometry.Router"/> ends a line - the point the image draws it at (B314). A line
/// is its literal <c>points</c>, read as the image reads them, a point written twice in a row once.</para>
///
/// <para><b>What it judges.</b> Only the class's own connects written directly in an equation section:
/// a base's lines are the base's text - though an own line lying along one is the own line's fault,
/// since only it can move here, and a base's line through one of the class's own components is
/// reported under the base's connect, since only the component can move here - and one Line in a <c>for</c>, <c>if</c> or <c>when</c> is every
/// index's or branch's at once, which is the author's to draw. A Line whose points are not literal
/// numbers cannot be read, and a smoothed one may have diagonal control points, so neither is called
/// diagonal.</para>
///
/// <para><b>What a line may run through</b>, each learnt from a false report over MSL's hand-drawn
/// diagrams (the opt-in <c>RouteFaultCorpusTests</c>, 928 through-component reports down to 26):
/// <list type="bullet">
/// <item>A frame - a component whose box holds another's whole, as a state graph's parallel branch
/// holds its steps.</item>
/// <item>A component with a connector on the line's own net, the base's connects counted: the line
/// passes through something it is joined to.</item>
/// <item>Its own end's component when that is a connector - a bus, a plug, one of the class's own
/// ports - which lines run into.</item>
/// <item>Its own end's component, for the segment at that end, when the connector's place on it is only
/// guessed, or when the segment leaves by the nearer edge (<see cref="LeavesByNearerEdge"/>), as a
/// connector drawn inside its icon - a Feedback block's lower input - is left.</item>
/// </list>
/// What is still reported over MSL is real: a line drawn across its own icon to a connector at the
/// middle, or across a sensor sitting on a shaft.</para>
///
/// <para><b>Connections joined through a connector are one net</b> and may share segments - a fan-out
/// is drawn as one trunk - so only lines of different nets lying on each other are reported. An
/// element of an array connector joins the array's net, as the router draws every element at the
/// array, and a member of a connector component joins the component's.</para>
/// </remarks>
internal static class RouteFaults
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
    private sealed record Drawn(string PortA, string PortB, string Net, IReadOnlyList<Pt> Points);

    /// <summary>The faults of <paramref name="classCode"/>'s own connections, in the order of its connects.</summary>
    public static IReadOnlyList<RouteFault> Find(ILibraryDataService libraries, string classId, string classCode)
    {
        var composition = ModelicaParserHelper.Parse(classCode)?.class_definition()?.FirstOrDefault()
            ?.class_specifier()?.long_class_specifier()?.composition();
        var clauses = ConnectClauses.WithEquations(composition).Where(c => !c.Clause.IsNested).ToList();
        // With no connects of its own and no component of its own placed, nothing here can be at fault:
        // a base's line through a base's component is the base's.
        if (clauses.Count == 0 && DiagramGeometry.Placements(classCode).Count == 0)
            return [];

        var router = new DiagramGeometry.Router(libraries, classId, classCode);
        var placed = router.PlacementsOf();
        // What each component draws, where its icon says; its Placement box where it draws nothing.
        var boxes = placed.Select(p => (Name: p.Key, Box: router.DrawnBox(p.Key) ?? p.Value.Box)).ToList();
        var frames = Frames(boxes);

        var connectors = new Dictionary<string, bool>(StringComparer.Ordinal);
        bool IsConnector(string component)
            => connectors.TryGetValue(component, out var known) ? known : connectors[component] = router.IsConnector(component);

        // A base's connects join nets as the class's own do, though they are the base's to draw: a
        // polyphase source's port runs through the plug adaptor its base connected it to.
        var joins = clauses.Select(c => (c.Clause.PortA, c.Clause.PortB)).ToList();
        if (libraries.GetModelById(classId) is { } node)
            foreach (var baseNode in ClassElementResolver.BaseClasses(libraries.CombinedGraph, node))
                if (baseNode.Definition.ModelicaCode is { Length: > 0 } baseCode)
                    joins.AddRange(ConnectClauses.WithEquations(ModelicaParserHelper.Parse(baseCode)?.class_definition()
                            ?.FirstOrDefault()?.class_specifier()?.long_class_specifier()?.composition())
                        .Select(c => (c.Clause.PortA, c.Clause.PortB)));

        var nets = new Nets(joins, IsConnector);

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
        // connector whose place is only guessed, anywhere on the component. Null for a component not
        // placed, whose line nobody can judge the end of.
        double[]? Landing(string port)
        {
            var root = Root(port);
            if (!placed.TryGetValue(root, out var placement))
                return null;
            var connector = router.ConnectorBox(port);
            return connector is null || IsConnector(root) ? Union(connector, placement.Box) : connector;
        }

        var faults = new List<RouteFault>();
        var lines = new List<Drawn>();
        var inherited = router.InheritedLines();
        foreach (var (equation, clause) in clauses)
        {
            var (portA, portB) = (clause.PortA, clause.PortB);
            var a = router.Port(portA);
            var b = router.Port(portB);

            if (DiagramImage.FromAnnotation(classCode, equation) is not { } annotated)
            {
                if (a is not null && b is not null && !HasLine(equation))
                    faults.Add(new RouteFault(portA, portB, NoLine, null,
                        "both ends are placed but the connect has no Line annotation, so other tools draw nothing for it"));
                continue;
            }

            // A point written twice where it stands is common in hand-drawn lines, and would hide which
            // segment is the one at an end.
            var points = new List<Pt>();
            foreach (var p in annotated.Points.Select(p => new Pt(p[0], p[1])))
                if (points.Count == 0 || points[^1] != p)
                    points.Add(p);
            if (points.Count < 2)
                continue;
            var smooth = LineText(classCode, equation)?.Contains("Bezier", StringComparison.Ordinal) == true;
            var net = nets.Of(portA);
            var (landA, landB) = (Landing(portA), Landing(portB));

            // Which end of the line is which port's: a Line need not run from the connect's first port
            // to its second.
            var reversed = landA is not null && landB is not null
                && !(On(points[0], landA) || On(points[^1], landB))
                && (On(points[0], landB) || On(points[^1], landA));
            var (startPort, endPort) = reversed ? (portB, portA) : (portA, portB);
            var (start, end) = reversed ? ((Land: landB, Port: b), (Land: landA, Port: a)) : ((Land: landA, Port: a), (Land: landB, Port: b));

            if (start.Land is { } s && !On(points[0], s))
                faults.Add(new RouteFault(portA, portB, EndOffConnector, startPort,
                    $"the line starts at {P(points[0])}, off '{startPort}', drawn at {Box(s)}"));
            if (end.Land is { } e && !On(points[^1], e))
                faults.Add(new RouteFault(portA, portB, EndOffConnector, endPort,
                    $"the line ends at {P(points[^1])}, off '{endPort}', drawn at {Box(e)}"));

            // An end's own component is no obstacle at all when it is a connector - a bus, a plug, one of
            // the class's own ports - which the lines to it run into; nor, for the segment at that end,
            // when the connector's place on it is only guessed, so the line may meet it anywhere.
            var (startRoot, endRoot) = (Root(startPort), Root(endPort));
            var (startFree, endFree) = (IsConnector(startRoot), IsConnector(endRoot));
            var (startGuessed, endGuessed) = (router.ConnectorBox(startPort) is null, router.ConnectorBox(endPort) is null);
            for (var i = 0; i + 1 < points.Count; i++)
            {
                var (p, q) = (points[i], points[i + 1]);
                if (!smooth && Math.Abs(p.X - q.X) > EndTolerance && Math.Abs(p.Y - q.Y) > EndTolerance)
                    faults.Add(new RouteFault(portA, portB, Diagonal, null,
                        $"the segment {P(p)} to {P(q)} is neither horizontal nor vertical"));

                foreach (var (name, box) in boxes)
                {
                    if (frames.Contains(name) || !Crosses(p, q, box))
                        continue;
                    var isEnd = name == startRoot || name == endRoot;
                    if (!isEnd && netsOf.TryGetValue(name, out var joined) && joined.Contains(net))
                        continue;
                    if ((name == startRoot && startFree) || (name == endRoot && endFree))
                        continue;
                    if (i == 0 && name == startRoot && (startGuessed || LeavesByNearerEdge(p, q, box)))
                        continue;
                    if (i == points.Count - 2 && name == endRoot && (endGuessed || LeavesByNearerEdge(q, p, box)))
                        continue;
                    faults.Add(new RouteFault(portA, portB, ThroughComponent, name,
                        $"the segment {P(p)} to {P(q)} runs through '{name}', drawn at {Box(box)}"));
                }
            }

            var drawn = new Drawn(portA, portB, net, points);
            foreach (var other in lines.Where(l => l.Net != drawn.Net))
            {
                if (Overlap(drawn.Points, other.Points) is { } run)
                    faults.Add(new RouteFault(portA, portB, OnAnotherLine, $"connect({other.PortA}, {other.PortB})",
                        $"the line runs along connect({other.PortA}, {other.PortB})'s line from {P(run.From)} to {P(run.To)}, so it reads as one connection"));
            }
            // A base's line is as much in the picture as the class's own, and it cannot move here: a line
            // of the class's own along one is this line's fault, whatever the text order.
            foreach (var (otherA, otherB, baseId, otherPoints) in inherited)
            {
                if (nets.Of(otherA) != net && Overlap(drawn.Points, otherPoints) is { } run)
                    faults.Add(new RouteFault(portA, portB, OnAnotherLine, $"connect({otherA}, {otherB})",
                        $"the line runs along connect({otherA}, {otherB})'s line, inherited from '{baseId}', from {P(run.From)} to {P(run.To)}, so it reads as one connection"));
            }
            lines.Add(drawn);
        }

        // A base's line through one of the class's own components: the line is the base's and cannot
        // move here, but the component can, so it is the class's fault to report - as after a move that
        // put a component on an inherited line. Named by the base's connect, with the component as Other.
        var own = DiagramGeometry.Placements(classCode).Keys.ToHashSet(StringComparer.Ordinal);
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
                    if (Crosses(otherPoints[i], otherPoints[i + 1], box))
                    {
                        faults.Add(new RouteFault(otherA, otherB, ThroughComponent, name,
                            $"the line inherited from '{baseId}' runs from {P(otherPoints[i])} to {P(otherPoints[i + 1])} through '{name}', " +
                            $"drawn at {Box(box)}: the line is the base's, so move '{name}'"));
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
    internal static bool LeavesByNearerEdge(Pt end, Pt next, double[] box)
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
    internal static HashSet<string> Frames(IReadOnlyList<(string Name, double[] Box)> boxes)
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

    private static double[] Union(double[]? a, double[] b)
        => a is null ? b : [Math.Min(a[0], b[0]), Math.Min(a[1], b[1]), Math.Max(a[2], b[2]), Math.Max(a[3], b[3])];

    // On a box, or within a unit of it: hand-drawn ends slip, and older MLQT routes were rounded.
    private static bool On(Pt p, double[] box)
        => p.X >= box[0] - EndTolerance && p.X <= box[2] + EndTolerance
           && p.Y >= box[1] - EndTolerance && p.Y <= box[3] + EndTolerance;

    private static string Box(double[] box) => $"{{{P(new Pt(box[0], box[1]))},{P(new Pt(box[2], box[3]))}}}";

    /// <summary>Whether the segment p-q passes through the inside of box [x1,y1,x2,y2] for some length:
    /// along an edge or touching a corner is not through.</summary>
    internal static bool Crosses(Pt p, Pt q, double[] box)
    {
        var (x1, y1, x2, y2) = (box[0] + Epsilon, box[1] + Epsilon, box[2] - Epsilon, box[3] - Epsilon);
        if (x1 >= x2 || y1 >= y2)
            return false;

        // Liang-Barsky: clip the segment to the box and see whether anything of length is left.
        var (dx, dy) = (q.X - p.X, q.Y - p.Y);
        var (t0, t1) = (0.0, 1.0);
        foreach (var (edge, distance) in new[] { (-dx, p.X - x1), (dx, x2 - p.X), (-dy, p.Y - y1), (dy, y2 - p.Y) })
        {
            if (Math.Abs(edge) < Epsilon)
            {
                if (distance <= 0)
                    return false; // parallel to this edge and outside it, or on it
                continue;
            }

            var t = distance / edge;
            if (edge < 0)
                t0 = Math.Max(t0, t);
            else
                t1 = Math.Min(t1, t);
            if (t0 >= t1)
                return false;
        }

        var length = Math.Sqrt(dx * dx + dy * dy);
        return (t1 - t0) * length > Epsilon;
    }

    /// <summary>
    /// How many times one line crosses the other: a segment of each passing through the inside of a
    /// segment of the other, at right angles. Lines that only touch - an end on the other, or two
    /// corners meeting - and lines lying along each other do not cross.
    /// </summary>
    internal static int Crossings(IReadOnlyList<Pt> first, IReadOnlyList<Pt> second)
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
    internal static (Pt From, Pt To)? Overlap(IReadOnlyList<Pt> first, IReadOnlyList<Pt> second)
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
                    return (new Pt(lo, p.Y), new Pt(hi, p.Y));
            }
            else if (Same(p.X, q.X) && Same(r.X, s.X) && Same(p.X, r.X) && !Same(p.Y, q.Y) && !Same(r.Y, s.Y))
            {
                var lo = Math.Max(Math.Min(p.Y, q.Y), Math.Min(r.Y, s.Y));
                var hi = Math.Min(Math.Max(p.Y, q.Y), Math.Max(r.Y, s.Y));
                if (hi - lo > Epsilon)
                    return (new Pt(p.X, lo), new Pt(p.X, hi));
            }
        }
        return null;
    }

    /// <summary>
    /// Which connections are joined: connects sharing a connector are one net, transitively. A port is
    /// compared without white space and without subscripts, so <c>g[1].p</c> is on <c>g.p</c>'s net,
    /// and a member of a component that is itself a connector - a bus's signal, a plug's pin, one port
    /// of a thermal port - is on that component's net, because a library draws the lines to them
    /// running together into it.
    /// </summary>
    internal sealed class Nets
    {
        private readonly Dictionary<string, string> _parent = new(StringComparer.Ordinal);
        private readonly Func<string, bool>? _isConnector;

        public Nets(IEnumerable<(string PortA, string PortB)> connects, Func<string, bool>? isConnector = null)
        {
            _isConnector = isConnector;
            foreach (var (a, b) in connects)
            {
                var (ra, rb) = (Find(Key(a)), Find(Key(b)));
                if (ra != rb)
                    _parent[ra] = rb;
            }
        }

        /// <summary>The net <paramref name="port"/> is on, named by one of its ports.</summary>
        public string Of(string port) => Find(Key(port));

        private string Find(string key)
        {
            while (_parent.TryGetValue(key, out var up) && up != key)
                key = up;
            return key;
        }

        private string Key(string port)
        {
            if (_isConnector is not null && ModelicaName.Segments(port).Count > 1 && _isConnector(Root(port)))
                return Root(port);
            return Subscripts.Replace(string.Concat(port.Where(ch => !char.IsWhiteSpace(ch))), string.Empty);
        }

        private static readonly Regex Subscripts = new(@"\[[^\]]*\]", RegexOptions.Compiled);
    }

    // The component a port is on: its first segment without subscripts.
    private static string Root(string port)
    {
        var head = ModelicaName.Segments(port).FirstOrDefault() ?? string.Empty;
        if (head.IndexOf('[') is var at and >= 0 && !head.StartsWith('\''))
            head = head[..at];
        return head.Trim();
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

    private static string P(Pt p) => $"{{{N(p.X)},{N(p.Y)}}}";

    private static string N(double v) => (Math.Abs(v) < Epsilon ? 0 : v).ToString("0.##", CultureInfo.InvariantCulture);
}
