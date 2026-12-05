using System.Globalization;
using System.Text.RegularExpressions;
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
/// <para><b>The same diagram the image draws.</b> Components are their drawn boxes
/// (<see cref="DiagramGeometry.Placement.Box"/>, turned about their origin), inherited ones included,
/// and a connector is where <see cref="DiagramGeometry.Router"/> ends a line - the point the image
/// draws it at (B314). A line is its literal <c>points</c>, read as the image reads them.</para>
///
/// <para><b>What it judges.</b> Only the class's own connects written directly in an equation section:
/// a base's lines are the base's text, and one Line in a <c>for</c>, <c>if</c> or <c>when</c> is every
/// index's or branch's at once, which is the author's to draw. A Line whose points are not literal
/// numbers cannot be read, and a smoothed one may have diagonal control points, so neither is called
/// diagonal.</para>
///
/// <para><b>A line may enter its own component</b> where its connector sits inside the component's
/// box - a Feedback block's lower input does - so the segment that ends on a connector is allowed
/// inside that connector's component while it heads the way the connector faces. Running the other
/// way, into the component, is a fault like any other.</para>
///
/// <para><b>Connections joined through a connector are one net</b> and may share segments - a fan-out
/// is drawn as one trunk - so only lines of different nets lying on each other are reported. An
/// element of an array connector joins the array's net, as the router draws every element at the
/// array.</para>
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

    // How far an end may be from its connector: MLQT writes routes in whole units, and a connector
    // is often at half of one.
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
        if (clauses.Count == 0)
            return [];

        var router = new DiagramGeometry.Router(libraries, classId, classCode);
        var boxes = router.PlacementsOf().Select(p => (Name: p.Key, Box: p.Value.Box)).ToList();
        var nets = new Nets(clauses.Select(c => (c.Clause.PortA, c.Clause.PortB)));

        var faults = new List<RouteFault>();
        var lines = new List<Drawn>();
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

            var points = annotated.Points.Select(p => new Pt(p[0], p[1])).ToList();
            var smooth = LineText(classCode, equation)?.Contains("Bezier", StringComparison.Ordinal) == true;

            // Which end of the line is which port's: a Line need not run from the connect's first port
            // to its second.
            var reversed = a is not null && b is not null
                && !(Near(points[0], a.Value.Point) || Near(points[^1], b.Value.Point))
                && (Near(points[0], b.Value.Point) || Near(points[^1], a.Value.Point));
            var (startPort, endPort) = reversed ? (portB, portA) : (portA, portB);
            var (start, end) = reversed ? (b, a) : (a, b);

            if (start is { } s && !Near(points[0], s.Point))
                faults.Add(new RouteFault(portA, portB, EndOffConnector, startPort,
                    $"the line starts at {P(points[0])}, but '{startPort}' is drawn at {P(s.Point)}"));
            if (end is { } e && !Near(points[^1], e.Point))
                faults.Add(new RouteFault(portA, portB, EndOffConnector, endPort,
                    $"the line ends at {P(points[^1])}, but '{endPort}' is drawn at {P(e.Point)}"));

            for (var i = 0; i + 1 < points.Count; i++)
            {
                var (p, q) = (points[i], points[i + 1]);
                if (p == q)
                    continue;
                if (!smooth && !Same(p.X, q.X) && !Same(p.Y, q.Y))
                    faults.Add(new RouteFault(portA, portB, Diagonal, null,
                        $"the segment {P(p)} to {P(q)} is neither horizontal nor vertical"));

                foreach (var (name, box) in boxes)
                {
                    if (!Crosses(p, q, box))
                        continue;
                    if (i == 0 && Exempt(name, startPort, start, p, q))
                        continue;
                    if (i == points.Count - 2 && Exempt(name, endPort, end, q, p))
                        continue;
                    faults.Add(new RouteFault(portA, portB, ThroughComponent, name,
                        $"the segment {P(p)} to {P(q)} runs through '{name}', drawn at {{{P(new Pt(box[0], box[1]))},{P(new Pt(box[2], box[3]))}}}"));
                }
            }

            var drawn = new Drawn(portA, portB, nets.Of(portA), points);
            foreach (var other in lines.Where(l => l.Net != drawn.Net))
            {
                if (Overlap(drawn.Points, other.Points) is { } run)
                    faults.Add(new RouteFault(portA, portB, OnAnotherLine, $"connect({other.PortA}, {other.PortB})",
                        $"the line runs along connect({other.PortA}, {other.PortB})'s line from {P(run.From)} to {P(run.To)}, so it reads as one connection"));
            }
            lines.Add(drawn);
        }

        return faults;
    }

    // The segment of a line that ends on a connector, inside that connector's own component, heading
    // the way the connector faces - out of the component - or from a connector that faces nowhere.
    private static bool Exempt(
        string component, string port, (Pt Point, DiagramGeometry.Facing Facing)? connector, Pt atConnector, Pt away)
    {
        if (connector is not { } c || !string.Equals(Root(port), component, StringComparison.Ordinal))
            return false;
        if (c.Facing.IsNone)
            return true;
        var heading = (away.X - atConnector.X) * c.Facing.Dx + (away.Y - atConnector.Y) * c.Facing.Dy;
        return heading > 0;
    }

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
    /// compared without white space and without subscripts, so <c>g[1].p</c> is on <c>g.p</c>'s net.
    /// </summary>
    internal sealed class Nets
    {
        private readonly Dictionary<string, string> _parent = new(StringComparer.Ordinal);

        public Nets(IEnumerable<(string PortA, string PortB)> connects)
        {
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

        private static string Key(string port)
            => Subscripts.Replace(string.Concat(port.Where(ch => !char.IsWhiteSpace(ch))), string.Empty);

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

    private static bool Near(Pt a, Pt b) => Math.Abs(a.X - b.X) <= EndTolerance && Math.Abs(a.Y - b.Y) <= EndTolerance;

    private static bool Same(double a, double b) => Math.Abs(a - b) < Epsilon;

    private static string P(Pt p) => $"{{{N(p.X)},{N(p.Y)}}}";

    private static string N(double v) => (Math.Abs(v) < Epsilon ? 0 : v).ToString("0.##", CultureInfo.InvariantCulture);
}
