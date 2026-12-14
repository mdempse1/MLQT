using ModelicaGraph.Diagrams;
using Facing = ModelicaGraph.Diagrams.DiagramFacing;
using Pt = ModelicaGraph.Diagrams.DiagramPoint;

namespace MLQT.McpServer.Helpers;

/// <summary>
/// The connection route that goes round components and other connections' lines: an A* search over
/// (grid point, heading) on the class's grid, where a bend costs a few steps (B534;
/// <c>MLQT.McpServer/CLAUDE.md</c>, <em>How the router works</em>).
/// </summary>
/// <remarks>
/// <para><b>What it may not do.</b> Pass through a component's box, except along the lead out of a
/// connector on or inside it - the ray along the connector's facing, which is how a connector drawn
/// inside its icon, a Feedback block's lower input, is reached; or, with no facing to go by, straight
/// out by the nearer edge. Run along another net's line, or bend on one, or touch one of its corners:
/// each reads as a connection that is not there. What it avoids where it can, each at a cost: running
/// on a component's edge or within two grid steps of it, crossing another net's line, bends off the
/// grid, and a feedback line above the forward path.</para>
///
/// <para><b>The grid is the class's</b>, with the two connectors' own coordinates and the other lines'
/// corners added as lines of it, so a connector off the grid (<c>step.y</c> at x=-69) is reached straight
/// and a crossing always falls on a point. A canvas too big for the cell cap doubles the step until it is
/// not. Neighbours are tried straight on first and ties go to the first found, so the same diagram gives
/// the same route every time.</para>
///
/// <para>Null where there is no way through - a connector boxed in - and the caller falls back to the
/// route that ignores obstacles.</para>
/// </remarks>
internal static class GridSearch
{
    /// <summary>A component the line keeps out of: its name, and the box it is drawn in.</summary>
    internal sealed record Obstacle(string Name, double[] Box);

    /// <summary>One end of the line: the connector's point and facing, and the component it is on.</summary>
    /// <param name="Lift">The component is no obstacle to this line at all: a connector component - a
    /// bus, a plug, one of the class's own ports - which lines run into. A port at a component's centre,
    /// with no facing, does not lift it: the line leaves straight out by the nearer edge, as the fault
    /// report allows, and goes round the rest of it.</param>
    internal readonly record struct End(Pt Point, Facing Facing, string? Component, bool Lift = false);

    /// <summary>A line already drawn, and the net it is on.</summary>
    internal sealed record Wire(string Net, IReadOnlyList<Pt> Points);

    // Costs, in grid steps. A bend is worth four steps of length; crossing another line three.
    internal const double BendCost = 4;
    internal const double CrossCost = 3;
    internal const double OffGridBendCost = 2;
    internal const double EdgeCost = 3;
    internal const double PadCost = 1;
    internal const double NearCost = 0.25;
    internal const double AboveCost = 0.5;

    /// <summary>A step along a line of the line's own net: a shared trunk, a tenth of a step.</summary>
    internal const double TrunkCost = 0.1;

    /// <summary>The most grid points a search runs over before the step is doubled.</summary>
    internal const int CellCap = 40_000;

    /// <summary>The most points a search runs over with the connectors, corners and component edges
    /// added as lines of the grid; past it the step is doubled while that still helps.</summary>
    internal const int TotalCellCap = 160_000;

    private const double Epsilon = 1e-6;

    // Headings: 0 right, 1 up, 2 left, 3 down.
    private static readonly (int Dx, int Dy)[] Steps = [(1, 0), (0, 1), (-1, 0), (0, -1)];

    /// <summary>How many rounds <see cref="Untangle"/> runs at most.</summary>
    internal const int Rounds = 3;

    /// <summary>
    /// Lines routed one after another, each knowing only those before it, untangled (B534;
    /// <c>MLQT.McpServer/CLAUDE.md</c>, <em>How the router works</em>): for a few rounds, each line that crosses another net's line
    /// is routed again against all the others, and the new route is kept only where it crosses fewer
    /// and lies along no more of them. So the first line's free choice - which of two equal ways round - no longer forces a later line
    /// across it. A route is never kept for crossing as many, so the total falls each time one changes
    /// and the rounds end; they stop early when a round changes nothing.
    /// </summary>
    /// <param name="routes">The lines as first routed, in order, null where a line could not be.</param>
    /// <param name="settled">The lines that never move: the class's other lines and its bases'.</param>
    /// <param name="routeAgain">Line <c>i</c> routed against the given wires, or null where there is no
    /// way through.</param>
    /// <returns>The routes, and how many lines a round changed.</returns>
    internal static (IReadOnlyList<IReadOnlyList<Pt>?> Routes, int Changed) Untangle(
        IReadOnlyList<string> nets, IReadOnlyList<IReadOnlyList<Pt>?> routes, IReadOnlyList<Wire> settled,
        Func<int, IReadOnlyList<Wire>, IReadOnlyList<Pt>?> routeAgain, int rounds = Rounds)
    {
        var current = routes.ToList();
        var changed = new HashSet<int>();
        for (var round = 0; round < rounds; round++)
        {
            var any = false;
            for (var i = 0; i < current.Count; i++)
            {
                if (current[i] is not { Count: >= 2 } route)
                    continue;
                var wires = settled.Concat(current.Select((r, j) => (r, j))
                        .Where(x => x.j != i && x.r is { Count: >= 2 })
                        .Select(x => new Wire(nets[x.j], x.r!)))
                    .ToList();
                var crossings = Crossed(route, nets[i], wires);
                if (crossings == 0)
                    continue;
                // Fewer crossings, and along no more of the other lines: the last of the router's tries
                // ignores the other lines, and a line lying along another reads as a connection that is
                // not there, which is worse than a crossing.
                if (routeAgain(i, wires) is { Count: >= 2 } again && Crossed(again, nets[i], wires) < crossings
                    && Along(again, nets[i], wires) <= Along(route, nets[i], wires))
                {
                    current[i] = again;
                    changed.Add(i);
                    any = true;
                }
            }
            if (!any)
                break;
        }
        return (current, changed.Count);

        static int Crossed(IReadOnlyList<Pt> route, string net, IReadOnlyList<Wire> wires)
            => wires.Where(w => w.Net != net).Sum(w => DiagramLineFaults.Crossings(route, w.Points));

        static int Along(IReadOnlyList<Pt> route, string net, IReadOnlyList<Wire> wires)
            => wires.Count(w => w.Net != net && DiagramLineFaults.Overlap(route, w.Points) is not null);
    }

    /// <summary>The route from <paramref name="a"/> to <paramref name="b"/>, or null where there is none.</summary>
    /// <param name="net">The net the line is on: lines of its own net may be run along.</param>
    /// <param name="grid">The class's grid step; interior points go on it.</param>
    /// <param name="keepFacings">Leave and arrive along the ends' facings. Off, a line may leave or
    /// arrive any way - the second try where a facing, guessed from the nearest edge of an icon, points
    /// into what sits beside it, as a machine's terminal box's points into the machine.</param>
    public static IReadOnlyList<Pt>? Route(
        End a, End b, string net, IReadOnlyList<Obstacle> obstacles, IReadOnlyList<Wire> wires, double grid,
        bool keepFacings = true)
    {
        if (grid <= 0)
            grid = 2;
        obstacles = [.. obstacles.Where(o => !(a.Lift && o.Name == a.Component) && !(b.Lift && o.Name == b.Component))];
        // A quarter turn leaves -7.999999999999999 where -8 is meant.
        a = a with { Point = new Pt(Math.Round(a.Point.X, 6), Math.Round(a.Point.Y, 6)) };
        b = b with { Point = new Pt(Math.Round(b.Point.X, 6), Math.Round(b.Point.Y, 6)) };
        var others = wires.Where(w => w.Net != net && w.Points.Count >= 2).ToList();
        var own = wires.Where(w => w.Net == net && w.Points.Count >= 2).ToList();

        // Bounds: the usual coordinate system, everything drawn, a margin to go round the outside.
        var (x1, y1, x2, y2) = (-100.0, -100.0, 100.0, 100.0);
        void Take(double x, double y) => (x1, y1, x2, y2) = (Math.Min(x1, x), Math.Min(y1, y), Math.Max(x2, x), Math.Max(y2, y));
        foreach (var o in obstacles)
        {
            Take(o.Box[0], o.Box[1]);
            Take(o.Box[2], o.Box[3]);
        }
        foreach (var p in others.Concat(own).SelectMany(w => w.Points).Append(a.Point).Append(b.Point))
            Take(p.X, p.Y);

        var step = grid;
        var margin = 5 * grid;
        while (Count(x1 - margin, x2 + margin, step) * Count(y1 - margin, y2 + margin, step) > CellCap)
            step *= 2;
        // The components' edges are lines of the grid too, so no step can jump a box thinner than it.
        var drawn = others.Concat(own).SelectMany(w => w.Points).ToList();
        double[] extraX = [a.Point.X, b.Point.X, .. drawn.Select(p => p.X), .. obstacles.SelectMany(o => new[] { o.Box[0], o.Box[2] })];
        double[] extraY = [a.Point.Y, b.Point.Y, .. drawn.Select(p => p.Y), .. obstacles.SelectMany(o => new[] { o.Box[1], o.Box[3] })];
        var xs = Axis(x1 - margin, x2 + margin, step, extraX);
        var ys = Axis(y1 - margin, y2 + margin, step, extraY);
        // The added lines count too: a diagram of hundreds of components and lines adds as many again,
        // and the search's arrays are four to a point. The step doubles while that still helps.
        while ((long)xs.Length * ys.Length > TotalCellCap && step < Math.Max(x2 - x1, y2 - y1) + 2 * margin)
        {
            step *= 2;
            xs = Axis(x1 - margin, x2 + margin, step, extraX);
            ys = Axis(y1 - margin, y2 + margin, step, extraY);
        }
        int nx = xs.Length, ny = ys.Length;
        int Node(int ix, int iy) => iy * nx + ix;

        var (ax, ay) = (Index(xs, a.Point.X), Index(ys, a.Point.Y));
        var (bx, by) = (Index(xs, b.Point.X), Index(ys, b.Point.Y));
        var (start, goal) = (Node(ax, ay), Node(bx, by));
        if (start == goal)
            return [a.Point, b.Point];

        // What each point is: inside a component, on its edge, close to it, on another net's line or one
        // of its corners. Inside is forbidden, and so is a step through the inside between two points
        // that are not; the rest costs, so a line keeps off components where there is room and still
        // gets through where they are packed.
        var blocked = new bool[nx * ny];
        var stepBlockedX = new bool[nx * ny]; // the step from (ix,iy) to (ix+1,iy) goes through a component
        var stepBlockedY = new bool[nx * ny];
        var penalty = new double[nx * ny];
        foreach (var o in obstacles)
            Mark(o);
        blocked[start] = blocked[goal] = false;

        var corner = new bool[nx * ny];
        var crossing = new bool[nx * ny];
        var alongX = new bool[nx * ny]; // the step from (ix,iy) to (ix+1,iy) lies on another net's line
        var alongY = new bool[nx * ny]; // the step from (ix,iy) to (ix,iy+1) does
        foreach (var w in others)
        {
            foreach (var p in w.Points)
                corner[Node(Index(xs, p.X), Index(ys, p.Y))] = true;
            MarkAlong(w, alongX, alongY, crossing);
        }
        corner[goal] = crossing[goal] = false;

        // The line's own net's lines: a step along one is a trunk shared, nearly free (§4), so the
        // connections of a fan-out run together until they part.
        var trunkX = new bool[nx * ny];
        var trunkY = new bool[nx * ny];
        foreach (var w in own)
            MarkAlong(w, trunkX, trunkY, null);
        // With a trunk to share, a step can cost less than one, and the estimate must not say more.
        var estimateScale = own.Count > 0 ? TrunkCost : 1;

        // A feedback line - from an output facing right to an end on its left - keeps below the forward path.
        var feedbackTop = double.PositiveInfinity;
        if ((Heading(a.Facing) == 0 && b.Point.X < a.Point.X - Epsilon) || (Heading(b.Facing) == 0 && a.Point.X < b.Point.X - Epsilon))
            feedbackTop = Math.Max(a.Point.Y, b.Point.Y);

        // A* over (point, heading). The first step leaves along the start's facing; the last arrives
        // against the goal's.
        var startHeading = keepFacings ? Heading(a.Facing) : -1;
        var goalHeading = keepFacings && Heading(b.Facing) is var h and >= 0 ? (h + 2) % 4 : -1;
        var states = nx * ny * 4;
        var cost = new double[states];
        Array.Fill(cost, double.PositiveInfinity);
        var parent = new int[states];
        var queue = new PriorityQueue<int, (double F, long Order)>();
        long order = 0;
        double Estimate(int n) => estimateScale * (Math.Abs(xs[n % nx] - b.Point.X) + Math.Abs(ys[n / nx] - b.Point.Y)) / grid;

        foreach (var d in startHeading >= 0 ? [startHeading] : new[] { 0, 1, 2, 3 })
        {
            cost[start * 4 + d] = 0;
            parent[start * 4 + d] = -1;
            queue.Enqueue(start * 4 + d, (Estimate(start), order++));
        }

        var done = new bool[states];
        var found = -1;
        while (queue.TryDequeue(out var state, out _))
        {
            if (done[state])
                continue;
            done[state] = true;
            var (n, d) = (state / 4, state % 4);
            if (n == goal)
            {
                if (goalHeading < 0 || d == goalHeading)
                {
                    found = state;
                    break;
                }
                continue; // arrived the wrong way: it may not go on through its own connector
            }

            var (ix, iy) = (n % nx, n / nx);
            // Straight on first, then each turn; never back. Not turning at the start, nor on a line.
            foreach (var nd in (n == start && startHeading >= 0) || crossing[n] ? [d] : new[] { d, (d + 1) % 4, (d + 3) % 4 })
            {
                var (jx, jy) = (ix + Steps[nd].Dx, iy + Steps[nd].Dy);
                if (jx < 0 || jy < 0 || jx >= nx || jy >= ny)
                    continue;
                var m = Node(jx, jy);
                if (blocked[m] || (corner[m] && m != goal))
                    continue;
                var low = nd % 2 == 0 ? Node(Math.Min(ix, jx), iy) : Node(ix, Math.Min(iy, jy));
                if (nd % 2 == 0 ? alongX[low] || stepBlockedX[low] : alongY[low] || stepBlockedY[low])
                    continue;

                var length = nd % 2 == 0 ? Math.Abs(xs[jx] - xs[ix]) : Math.Abs(ys[jy] - ys[iy]);
                var trunk = nd % 2 == 0 ? trunkX[low] : trunkY[low];
                var c = cost[state] + (trunk ? TrunkCost : 1 + penalty[m]) * length / grid;
                if (nd != d)
                    c += BendCost + (OnGrid(xs[ix], grid) && OnGrid(ys[iy], grid) ? 0 : OffGridBendCost);
                if (crossing[m])
                    c += CrossCost;
                if (nd % 2 == 0 && ys[iy] > feedbackTop + Epsilon)
                    c += AboveCost * length / grid;

                var next = m * 4 + nd;
                if (c < cost[next] - Epsilon)
                {
                    cost[next] = c;
                    parent[next] = state;
                    queue.Enqueue(next, (c + Estimate(m), order++));
                }
            }
        }

        if (found < 0)
            return null;

        // Back from the goal, keeping the points where the heading changes.
        var path = new List<Pt> { b.Point };
        for (var s = found; parent[s] >= 0; s = parent[s])
            if (parent[s] % 4 != s % 4)
                path.Add(new Pt(xs[parent[s] / 4 % nx], ys[parent[s] / 4 / nx]));
        path.Add(a.Point);
        path.Reverse();
        return path;

        // Marks the steps along a line's segments, and the points strictly inside them.
        void MarkAlong(Wire w, bool[] stepsX, bool[] stepsY, bool[]? inside)
        {
            for (var i = 0; i + 1 < w.Points.Count; i++)
            {
                var (p, q) = (w.Points[i], w.Points[i + 1]);
                if (Math.Abs(p.Y - q.Y) < Epsilon)
                {
                    var (iy, lo, hi) = (Index(ys, p.Y), Index(xs, Math.Min(p.X, q.X)), Index(xs, Math.Max(p.X, q.X)));
                    for (var ix = lo; ix < hi; ix++)
                        stepsX[Node(ix, iy)] = true;
                    for (var ix = lo + 1; inside is not null && ix < hi; ix++)
                        inside[Node(ix, iy)] = true;
                }
                else if (Math.Abs(p.X - q.X) < Epsilon)
                {
                    var (ix, lo, hi) = (Index(xs, p.X), Index(ys, Math.Min(p.Y, q.Y)), Index(ys, Math.Max(p.Y, q.Y)));
                    for (var iy = lo; iy < hi; iy++)
                        stepsY[Node(ix, iy)] = true;
                    for (var iy = lo + 1; inside is not null && iy < hi; iy++)
                        inside[Node(ix, iy)] = true;
                }
            }
        }

        // Marks what one component does to the points round it, and the steps through it.
        void Mark(Obstacle o)
        {
            var box = o.Box;
            if (box[2] - box[0] < Epsilon || box[3] - box[1] < Epsilon)
                return;
            // An end's lead may leave a component it is on, or one it is inside - a terminal box drawn
            // over its machine.
            var (leadA, leadB) = (Leaves(a, o, keepFacings), Leaves(b, o, keepFacings));
            bool Lead(double x, double y) => (leadA && OnLead(a, o, x, y, keepFacings)) || (leadB && OnLead(b, o, x, y, keepFacings));
            bool Inside(double x, double y)
                => x > box[0] + Epsilon && x < box[2] - Epsilon && y > box[1] + Epsilon && y < box[3] - Epsilon;

            var reach = 2 * grid;
            var (lo, hi) = (First(xs, box[0] - reach - Epsilon), First(ys, box[1] - reach - Epsilon));
            for (var ix = lo; ix < nx && xs[ix] <= box[2] + reach + Epsilon; ix++)
            for (var iy = hi; iy < ny && ys[iy] <= box[3] + reach + Epsilon; iy++)
            {
                var (x, y) = (xs[ix], ys[iy]);
                var n = Node(ix, iy);
                if (Inside(x, y))
                {
                    if (!Lead(x, y))
                        blocked[n] = true;
                }
                else if (!Lead(x, y))
                {
                    var off = Math.Max(Math.Max(box[0] - x, x - box[2]), Math.Max(box[1] - y, y - box[3]));
                    penalty[n] = Math.Max(penalty[n], off < Epsilon ? EdgeCost : off < grid - Epsilon ? PadCost : off < reach - Epsilon ? NearCost : 0);
                }

                if (ix + 1 < nx && Inside((x + xs[ix + 1]) / 2, y) && !(Lead(x, y) && Lead(xs[ix + 1], y)))
                    stepBlockedX[n] = true;
                if (iy + 1 < ny && Inside(x, (y + ys[iy + 1]) / 2) && !(Lead(x, y) && Lead(x, ys[iy + 1])))
                    stepBlockedY[n] = true;
            }
        }
    }

    // Whether an end's lead may run through a component: its own, or one its connector is inside or on.
    // With no facing to go by - the facings let go, or a connector at its component's centre - only one
    // it is inside or on, and then only out by the nearer edge (OnLead).
    private static bool Leaves(End end, Obstacle o, bool keepFacings)
        => (keepFacings && !end.Facing.IsNone && end.Component == o.Name)
           || (end.Point.X >= o.Box[0] - Epsilon && end.Point.X <= o.Box[2] + Epsilon
               && end.Point.Y >= o.Box[1] - Epsilon && end.Point.Y <= o.Box[3] + Epsilon);

    // How far a lead with no facing may favour the farther edge: a connector at the middle, within a
    // unit, may be left either way - DiagramLineFaults.LeavesByNearerEdge's rule, so the two agree.
    private const double NearerEdgeTolerance = 1.0;

    // The lead out of an end through o: the ray from the connector along its facing, or with no facing
    // to go by, along either axis toward an edge of o no farther than the one opposite - out of the box
    // by the shorter way, never across it, which the fault report would call a line through it.
    private static bool OnLead(End end, Obstacle o, double x, double y, bool keepFacings)
    {
        var (dx, dy) = (x - end.Point.X, y - end.Point.Y);
        if (keepFacings && !end.Facing.IsNone)
            return end.Facing.Dy == 0
                ? Math.Abs(dy) < Epsilon && dx * end.Facing.Dx >= -Epsilon
                : Math.Abs(dx) < Epsilon && dy * end.Facing.Dy >= -Epsilon;

        var (p, box) = (end.Point, o.Box);
        if (Math.Abs(dy) < Epsilon)
            return Math.Abs(dx) < Epsilon
                   || (dx > 0 ? box[2] - p.X <= p.X - box[0] + NearerEdgeTolerance : p.X - box[0] <= box[2] - p.X + NearerEdgeTolerance);
        if (Math.Abs(dx) < Epsilon)
            return dy > 0 ? box[3] - p.Y <= p.Y - box[1] + NearerEdgeTolerance : p.Y - box[1] <= box[3] - p.Y + NearerEdgeTolerance;
        return false;
    }

    // The heading a facing points along: 0 right, 1 up, 2 left, 3 down, -1 for none.
    private static int Heading(Facing f)
        => f.IsNone ? -1 : Math.Abs(f.Dx) >= Math.Abs(f.Dy) ? (f.Dx > 0 ? 0 : 2) : (f.Dy > 0 ? 1 : 3);

    private static double Count(double lo, double hi, double step) => Math.Floor(hi / step) - Math.Ceiling(lo / step) + 1;

    // The grid lines between lo and hi, with the given coordinates added, sorted and without repeats.
    private static double[] Axis(double lo, double hi, double step, IEnumerable<double> extra)
    {
        var values = new SortedSet<double>();
        for (var k = Math.Ceiling(lo / step); k * step <= hi + Epsilon; k++)
            values.Add(Math.Round(k * step, 6));
        foreach (var v in extra)
            values.Add(Math.Round(v, 6));
        return [.. values];
    }

    private static int Index(double[] axis, double v)
    {
        var at = Array.BinarySearch(axis, Math.Round(v, 6));
        return at >= 0 ? at : Math.Clamp(~at, 0, axis.Length - 1);
    }

    // The first index whose coordinate is at least v.
    private static int First(double[] axis, double v)
    {
        var at = Array.BinarySearch(axis, v);
        return at >= 0 ? at : ~at;
    }

    private static bool OnGrid(double v, double grid) => Math.Abs(v / grid - Math.Round(v / grid)) < Epsilon;
}
