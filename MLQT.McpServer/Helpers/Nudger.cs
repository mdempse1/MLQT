using ModelicaGraph.Diagrams;
using Pt = ModelicaGraph.Diagrams.DiagramPoint;

namespace MLQT.McpServer.Helpers;

/// <summary>
/// Separation (B534; <c>MLQT.McpServer/CLAUDE.md</c>, <em>How the router works</em>): routes moved sideways, a
/// segment at a time, so a line runs down the middle of the channel it is in rather than against one
/// side of it, and lines sharing a channel spread across it.
/// </summary>
/// <remarks>
/// <para><b>One rule does both.</b> A segment between two bends is moved to the middle of its channel -
/// the space between the nearest things beside it along its length: a component's edge, another net's
/// line, another part of its own line - where both are within <see cref="ChannelMax"/>. Where only one
/// side is that near, and nearer than two grid steps, it is moved out to two. Each pass centres every
/// segment between its neighbours as they are then, so three lines in one channel end up spread evenly
/// across it, the way a person spaces a bus of wires.</para>
///
/// <para><b>Nothing is made worse.</b> Only the segment and the two legs into it change, and each keeps
/// its direction: the shape of the route is the router's. A move is kept only where those segments cross
/// no component they did not already cross, the line lies along no other net's line it did not already,
/// crosses no more lines, and has no corner on another net's line or another net's corner on it. A
/// segment on a trunk its own net shares stays where it is, or the trunk would split. Where the middle
/// is not allowed, the positions between it and where the segment was are tried, nearest the middle
/// first.</para>
/// </remarks>
internal static class Nudger
{
    /// <summary>The widest channel, in diagram units, a segment is centred in: a 200-unit canvas holds
    /// rows of 20-unit blocks this far apart. Beyond it a side is open, and nothing is centred.</summary>
    internal const double ChannelMax = 40;

    /// <summary>How many passes over the lines, at most.</summary>
    internal const int Passes = 3;

    private const double Epsilon = 1e-6;

    /// <summary>
    /// <paramref name="routes"/> nudged; <paramref name="settled"/> lines and <paramref name="obstacles"/>
    /// never move. Null routes stay null.
    /// </summary>
    internal static IReadOnlyList<IReadOnlyList<Pt>?> Nudge(
        IReadOnlyList<string> nets, IReadOnlyList<IReadOnlyList<Pt>?> routes,
        IReadOnlyList<GridSearch.Wire> settled, IReadOnlyList<GridSearch.Obstacle> obstacles, double grid)
    {
        if (grid <= 0)
            grid = 2;
        var current = routes.Select(r => r?.ToList()).ToList();
        for (var pass = 0; pass < Passes; pass++)
        {
            var moved = false;
            for (var i = 0; i < current.Count; i++)
            {
                if (current[i] is not { Count: >= 4 })
                    continue;
                for (var k = 1; k + 2 < current[i]!.Count; k++)
                    moved |= TryMove(i, k);
            }
            if (!moved)
                break;
        }
        return [.. current.Select(r => (IReadOnlyList<Pt>?)r)];

        // The lines other than i, by whether they are i's net.
        IEnumerable<(IReadOnlyList<Pt> Points, bool Own)> Others(int i)
            => settled.Where(w => w.Points.Count >= 2).Select(w => (w.Points, w.Net == nets[i]))
                .Concat(current.Select((r, j) => (r, j))
                    .Where(x => x.j != i && x.r is { Count: >= 2 })
                    .Select(x => ((IReadOnlyList<Pt>)x.r!, nets[x.j] == nets[i])));

        bool TryMove(int i, int k)
        {
            var route = current[i]!;
            var (p, q) = (route[k], route[k + 1]);
            bool horizontal;
            if (Same(p.Y, q.Y) && !Same(p.X, q.X))
                horizontal = true;
            else if (Same(p.X, q.X) && !Same(p.Y, q.Y))
                horizontal = false;
            else
                return false;

            double Along(Pt v) => horizontal ? v.X : v.Y;
            double Across(Pt v) => horizontal ? v.Y : v.X;

            var others = Others(i).ToList();
            // A trunk its own net shares: moving one line's part of it would split it.
            if (others.Where(o => o.Own).Any(o => DiagramLineFaults.Overlap([p, q], o.Points) is not null))
                return false;

            var c = Across(p);
            var (a0, a1) = (Math.Min(Along(p), Along(q)), Math.Max(Along(p), Along(q)));

            // What is beside the segment along its length: components' edges, other nets' lines, and the
            // rest of its own line.
            var beside = new List<double>();
            foreach (var o in obstacles)
            {
                var (b0, b1, c0, c1) = horizontal ? (o.Box[0], o.Box[2], o.Box[1], o.Box[3]) : (o.Box[1], o.Box[3], o.Box[0], o.Box[2]);
                if (Math.Min(a1, b1) - Math.Max(a0, b0) > Epsilon)
                    beside.AddRange([c0, c1]);
            }
            void Parallel(IReadOnlyList<Pt> line, int skip)
            {
                for (var s = 0; s + 1 < line.Count; s++)
                {
                    if (s == skip)
                        continue;
                    var (u, v) = (line[s], line[s + 1]);
                    if (Same(Across(u), Across(v)) && Math.Min(a1, Math.Max(Along(u), Along(v))) - Math.Max(a0, Math.Min(Along(u), Along(v))) > Epsilon)
                        beside.Add(Across(u));
                }
            }
            foreach (var o in others.Where(o => !o.Own))
                Parallel(o.Points, -1);
            Parallel(route, k);

            var below = beside.Where(b => b < c - Epsilon && b >= c - ChannelMax).DefaultIfEmpty(double.NaN).Max();
            var above = beside.Where(b => b > c + Epsilon && b <= c + ChannelMax).DefaultIfEmpty(double.NaN).Min();
            var gap = 2 * grid;
            double target;
            if (!double.IsNaN(below) && !double.IsNaN(above))
                target = (below + above) / 2;
            else if (!double.IsNaN(below) && c - below < gap)
                target = below + gap;
            else if (!double.IsNaN(above) && above - c < gap)
                target = above - gap;
            else
                return false;

            // The legs into the segment keep their direction, and some length.
            var (cp, cn) = (Across(route[k - 1]), Across(route[k + 2]));
            if (Same(c, cp) || Same(c, cn))
                return false;
            double lo = double.NegativeInfinity, hi = double.PositiveInfinity;
            foreach (var leg in new[] { cp, cn })
            {
                var keep = Math.Min(grid, Math.Abs(c - leg));
                if (leg < c)
                    lo = Math.Max(lo, leg + keep);
                else
                    hi = Math.Min(hi, leg - keep);
            }

            var snapped = Math.Clamp(Math.Round(target / grid) * grid, lo, hi);
            var step = snapped > c ? -grid : grid;
            for (var t = snapped; Math.Abs(t - c) > Epsilon && Math.Sign(t - c) == Math.Sign(snapped - c); t += step)
            {
                var moved = route.ToList();
                moved[k] = horizontal ? p with { Y = t } : p with { X = t };
                moved[k + 1] = horizontal ? q with { Y = t } : q with { X = t };
                if (Allowed(route, moved, k, others))
                {
                    current[i] = moved;
                    return true;
                }
            }
            return false;
        }

        bool Allowed(List<Pt> before, List<Pt> after, int k, List<(IReadOnlyList<Pt> Points, bool Own)> others)
        {
            // No component newly crossed by the segment or its legs.
            for (var s = k - 1; s <= k + 1; s++)
            {
                foreach (var o in obstacles)
                    if (DiagramLineFaults.Crosses(after[s], after[s + 1], o.Box) && !DiagramLineFaults.Crosses(before[s], before[s + 1], o.Box))
                        return false;
            }

            var foreign = others.Where(o => !o.Own).Select(o => o.Points).ToList();
            if (foreign.Sum(w => DiagramLineFaults.Crossings(after, w)) > foreign.Sum(w => DiagramLineFaults.Crossings(before, w)))
                return false;
            foreach (var w in foreign)
            {
                if (DiagramLineFaults.Overlap(after, w) is not null && DiagramLineFaults.Overlap(before, w) is null)
                    return false;
                // A corner on the other line, or the other's corner on one of the changed segments.
                if (w.Any(v => OnAny(v, after, k - 1, k + 1)) || OnAny(after[k], w, 0, w.Count - 2) || OnAny(after[k + 1], w, 0, w.Count - 2))
                    return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Two lines that cross, put in the other order: a segment between bends of one and a parallel one
    /// of the other trade places, as a person draws the two the other way round. Lines into a bus from
    /// below, the lower point's taken up the column further from it, cross twice; with the columns
    /// swapped, not at all - and no single line can be routed again to say so, since the other holds the
    /// only column it could take. A swap is kept only where the two cross fewer lines between them,
    /// each leg keeps its direction, and neither line newly crosses a component, lies along another
    /// net's line or has a corner on one. A segment on a trunk its own net shares stays where it is, or
    /// the trunk would split, as <see cref="Nudge"/> keeps it. Returns the routes and how many lines it
    /// changed.
    /// </summary>
    internal static (IReadOnlyList<IReadOnlyList<Pt>?> Routes, int Changed) Uncross(
        IReadOnlyList<string> nets, IReadOnlyList<IReadOnlyList<Pt>?> routes,
        IReadOnlyList<GridSearch.Wire> settled, IReadOnlyList<GridSearch.Obstacle> obstacles)
    {
        var current = routes.Select(r => r?.ToList()).ToList();
        var changed = new HashSet<int>();
        for (var pass = 0; pass < Passes; pass++)
        {
            var any = false;
            for (var i = 0; i < current.Count; i++)
                for (var j = i + 1; j < current.Count; j++)
                    if (current[i] is { Count: >= 4 } a && current[j] is { Count: >= 4 } b && nets[i] != nets[j]
                        && DiagramLineFaults.Crossings(a, b) > 0 && TrySwap(i, j))
                    {
                        changed.UnionWith([i, j]);
                        any = true;
                    }
            if (!any)
                break;
        }
        return ([.. current.Select(r => (IReadOnlyList<Pt>?)r)], changed.Count);

        // The lines of other nets than i's, bar j.
        List<IReadOnlyList<Pt>> Foreign(int i, int j)
            => [.. settled.Where(w => w.Points.Count >= 2 && w.Net != nets[i]).Select(w => w.Points)
                .Concat(current.Select((r, n) => (r, n))
                    .Where(x => x.n != i && x.n != j && x.r is { Count: >= 2 } && nets[x.n] != nets[i])
                    .Select(x => (IReadOnlyList<Pt>)x.r!))];

        bool TrySwap(int i, int j)
        {
            var (a, b) = (current[i]!, current[j]!);
            var (foreignA, foreignB) = (Foreign(i, j), Foreign(j, i));
            var before = DiagramLineFaults.Crossings(a, b)
                + foreignA.Sum(w => DiagramLineFaults.Crossings(a, w)) + foreignB.Sum(w => DiagramLineFaults.Crossings(b, w));
            for (var k = 1; k + 2 < a.Count; k++)
                for (var m = 1; m + 2 < b.Count; m++)
                {
                    if (Orientation(a, k) is not { } ha || Orientation(b, m) is not { } hb || ha != hb
                        || OnOwnTrunk(i, a[k], a[k + 1]) || OnOwnTrunk(j, b[m], b[m + 1]))
                        continue;
                    var (ca, cb) = ha ? (a[k].Y, b[m].Y) : (a[k].X, b[m].X);
                    if (Same(ca, cb) || Moved(a, k, cb, ha) is not { } newA || Moved(b, m, ca, hb) is not { } newB)
                        continue;
                    var after = DiagramLineFaults.Crossings(newA, newB)
                        + foreignA.Sum(w => DiagramLineFaults.Crossings(newA, w)) + foreignB.Sum(w => DiagramLineFaults.Crossings(newB, w));
                    if (after >= before
                        || !Clear(a, newA, k, [.. foreignA, b], [.. foreignA, newB])
                        || !Clear(b, newB, m, [.. foreignB, a], [.. foreignB, newA]))
                        continue;
                    current[i] = newA;
                    current[j] = newB;
                    return true;
                }
            return false;
        }

        // Whether the segment p-q is on a trunk line i's net shares: moving it would split the trunk.
        bool OnOwnTrunk(int i, Pt p, Pt q)
            => settled.Where(w => w.Net == nets[i] && w.Points.Count >= 2).Select(w => w.Points)
                .Concat(current.Where((r, n) => n != i && nets[n] == nets[i] && r is { Count: >= 2 }).Select(r => (IReadOnlyList<Pt>)r!))
                .Any(w => DiagramLineFaults.Overlap([p, q], w) is not null);

        // Segment k moved across to c, its legs keeping their direction and some length; null where they
        // would not.
        static List<Pt>? Moved(List<Pt> route, int k, double c, bool horizontal)
        {
            double Across(Pt v) => horizontal ? v.Y : v.X;
            var now = Across(route[k]);
            foreach (var leg in new[] { Across(route[k - 1]), Across(route[k + 2]) })
                if (Same(leg, now) || Same(leg, c) || Math.Sign(now - leg) != Math.Sign(c - leg))
                    return null;
            var moved = route.ToList();
            moved[k] = horizontal ? route[k] with { Y = c } : route[k] with { X = c };
            moved[k + 1] = horizontal ? route[k + 1] with { Y = c } : route[k + 1] with { X = c };
            return moved;
        }

        // Whether segments k-1..k+1 newly cross a component, or the line newly lies along, or has a corner
        // on, one of the foreign lines - the other line of the pair among them, last in both lists, as it
        // was and as it would be.
        bool Clear(List<Pt> before, List<Pt> after, int k, List<IReadOnlyList<Pt>> foreignBefore, List<IReadOnlyList<Pt>> foreign)
        {
            for (var s = k - 1; s <= k + 1; s++)
                foreach (var o in obstacles)
                    if (DiagramLineFaults.Crosses(after[s], after[s + 1], o.Box) && !DiagramLineFaults.Crosses(before[s], before[s + 1], o.Box))
                        return false;
            for (var n = 0; n < foreign.Count; n++)
            {
                var w = foreign[n];
                if (DiagramLineFaults.Overlap(after, w) is not null && DiagramLineFaults.Overlap(before, foreignBefore[n]) is null)
                    return false;
                if (w.Any(v => OnAny(v, after, k - 1, k + 1)) || OnAny(after[k], w, 0, w.Count - 2) || OnAny(after[k + 1], w, 0, w.Count - 2))
                    return false;
            }
            return true;
        }

        // True for a horizontal segment, false for a vertical one, null for neither.
        static bool? Orientation(List<Pt> route, int k)
            => Same(route[k].Y, route[k + 1].Y) && !Same(route[k].X, route[k + 1].X) ? true
                : Same(route[k].X, route[k + 1].X) && !Same(route[k].Y, route[k + 1].Y) ? false
                : null;
    }

    // Whether v lies on any of line's segments first..last, ends included.
    private static bool OnAny(Pt v, IReadOnlyList<Pt> line, int first, int last)
    {
        for (var s = Math.Max(first, 0); s <= last && s + 1 < line.Count; s++)
        {
            var (u, w) = (line[s], line[s + 1]);
            if (v.X >= Math.Min(u.X, w.X) - Epsilon && v.X <= Math.Max(u.X, w.X) + Epsilon
                && v.Y >= Math.Min(u.Y, w.Y) - Epsilon && v.Y <= Math.Max(u.Y, w.Y) + Epsilon
                && Math.Abs((w.X - u.X) * (v.Y - u.Y) - (w.Y - u.Y) * (v.X - u.X)) < Epsilon)
                return true;
        }
        return false;
    }

    private static bool Same(double a, double b) => Math.Abs(a - b) < Epsilon;
}
