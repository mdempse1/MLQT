using ModelicaGraph.Diagrams;
using Pt = ModelicaGraph.Diagrams.DiagramPoint;

namespace MLQT.McpServer.Helpers;

/// <summary>
/// Moves one end of a connection line to where its connector now is, changing as few of the line's
/// points as will keep it orthogonal, so a route somebody drew round other components survives a move.
/// </summary>
/// <remarks>
/// <para>Re-routing a moved component's lines from scratch replaced a hand-drawn route - one taken
/// round the other components to keep lines apart - with the router's default, and an agent that
/// could not get the shape back deleted the connection and added it again. A move usually shifts one
/// end a few units; the rest of the route is still right.</para>
///
/// <para><b>The walk.</b> The end point goes to its new place. Each following point then changes the
/// one coordinate that keeps the segment before it horizontal or vertical as it was, and the walk
/// stops at the first point that already lines up - so moving a component along a horizontal lead
/// changes one point, and across it two. A diagonal segment ends the walk where it is: it is the
/// author's, and stays a diagonal. The other end is never moved, since its connector did not; where
/// the walk would have to, one dogleg goes into the last segment instead, at its middle.</para>
/// </remarks>
internal static class LineReshaper
{
    /// <summary>
    /// <paramref name="points"/> with the first point (<paramref name="atStart"/>) or the last moved to
    /// <paramref name="end"/> and the line kept orthogonal with as few changes as that takes.
    /// </summary>
    public static IReadOnlyList<Pt> MoveEnd(IReadOnlyList<Pt> points, bool atStart, Pt end)
    {
        if (points.Count < 2)
            return points;

        var old = atStart ? points.ToList() : points.Reverse().ToList();
        var moved = old.ToList();
        moved[0] = end;

        for (var i = 1; i < moved.Count; i++)
        {
            var horizontal = old[i - 1].Y == old[i].Y;
            var vertical = old[i - 1].X == old[i].X;
            var previous = moved[i - 1];

            if (horizontal && vertical)
            {
                // Two points on top of each other: keep them so.
                if (i == moved.Count - 1)
                    break; // the fixed end: a zero-length stub becomes whatever joins the two
                moved[i] = previous;
                continue;
            }

            var lined = horizontal ? moved[i].Y == previous.Y : vertical ? moved[i].X == previous.X : true;
            if (lined)
                break; // this point already lines up, or the segment is a diagonal of the author's

            if (i == moved.Count - 1)
            {
                // The far end's connector did not move: put one dogleg in this segment instead.
                var fixedEnd = moved[i];
                if (horizontal)
                {
                    var midX = (previous.X + fixedEnd.X) / 2;
                    moved.InsertRange(i, [new Pt(midX, previous.Y), new Pt(midX, fixedEnd.Y)]);
                }
                else
                {
                    var midY = (previous.Y + fixedEnd.Y) / 2;
                    moved.InsertRange(i, [new Pt(previous.X, midY), new Pt(fixedEnd.X, midY)]);
                }
                break;
            }

            moved[i] = horizontal ? moved[i] with { Y = previous.Y } : moved[i] with { X = previous.X };
        }

        if (!atStart)
            moved.Reverse();
        return Untangle(moved);
    }

    /// <summary>
    /// <paramref name="points"/> without what no one would draw: a point repeated where it stands, and
    /// a point a line goes out to and straight back from along the same line.
    /// </summary>
    /// <remarks>
    /// The walk keeps two points on top of each other so, and moves a point along its segment without
    /// asking whether that takes it past the next one: a move wrote <c>{70,-90},{90,-90},{90,-90},{90,-90}</c>
    /// and lines that doubled back on themselves (B530). Every other point - a corner, or one the
    /// author put on a straight run - is the author's and stays.
    /// </remarks>
    internal static IReadOnlyList<Pt> Untangle(IReadOnlyList<Pt> points)
    {
        var result = new List<Pt>();
        foreach (var p in points)
        {
            // A reversal at the last point kept: going prev -> last -> p along one line, with last beyond
            // both, is a spur. Drop it and look again, since the point before may now be one too.
            while (result.Count >= 2 && IsSpur(result[^2], result[^1], p))
                result.RemoveAt(result.Count - 1);
            if (result.Count == 0 || result[^1] != p)
                result.Add(p);
        }
        // Both ends on one point: the line is that point twice, as it was given.
        return result.Count >= 2 || points.Count < 2 ? result : [points[0], points[^1]];
    }

    // cur lies on the line through prev and next but not between them: the line runs out to it and back.
    private static bool IsSpur(Pt prev, Pt cur, Pt next)
    {
        if (prev.X == cur.X && cur.X == next.X)
            return (cur.Y - prev.Y) * (next.Y - cur.Y) < 0;
        if (prev.Y == cur.Y && cur.Y == next.Y)
            return (cur.X - prev.X) * (next.X - cur.X) < 0;
        return false;
    }

    /// <summary>Every point moved by the same amount: a line whose two ends moved together.</summary>
    public static IReadOnlyList<Pt> Translate(IReadOnlyList<Pt> points, Pt by)
        => [.. points.Select(p => new Pt(Tidy(p.X + by.X), Tidy(p.Y + by.Y)))];

    /// <summary>
    /// How far a component moved, when the move kept its size and turn - so each of its connectors
    /// moved by exactly that much. Null for a resize, a rotation or a flip, where they did not.
    /// </summary>
    public static Pt? Translation(ComponentPlacement? before, ComponentPlacement? after)
    {
        if (before is null || after is null || !Same(before.Rotation, after.Rotation))
            return null;
        // Same size and same way round: the extent moved without resizing or flipping.
        if (!Same(after.Extent[2] - after.Extent[0], before.Extent[2] - before.Extent[0])
            || !Same(after.Extent[3] - after.Extent[1], before.Extent[3] - before.Extent[1]))
            return null;

        // Then the component as drawn moved as a whole, but not necessarily by as much as its extent
        // did: it is turned about its origin, which need not have moved with the extent - from the
        // origin-less form to the canonical one it moves from {0,0} to the box's centre (B528). So
        // the move is read off the drawn box.
        var (b, a) = (before.Box, after.Box);
        var dx = a[0] - b[0];
        var dy = a[1] - b[1];
        // Compared within a tolerance, and the move rounded to it: 0.1 to 0.3 and 20.1 to 20.3 are the
        // same move, but not to the last bit, and taken for a resize the line went to the router's point.
        return Same(a[2] - b[2], dx) && Same(a[3] - b[3], dy)
            ? new Pt(Tidy(dx), Tidy(dy))
            : null;
    }

    private const double Tolerance = 1e-6;

    private static bool Same(double a, double b) => Math.Abs(a - b) < Tolerance;

    // A displacement to the precision a diagram is drawn at, so 0.19999999999999998 is written 0.2.
    private static double Tidy(double v) => Math.Round(v, 6);

    /// <summary>
    /// How far a point is from a component's box: zero inside it or on its edge. Which end of a line
    /// is the moved component's is read from this, since a Line need not run from the connect's first
    /// port to its second.
    /// </summary>
    public static double DistanceTo(Pt p, ComponentPlacement placement)
    {
        // The box as drawn, turned about its origin, not the extent as written (B528).
        var box = placement.Box;
        var (x1, y1, x2, y2) = (box[0], box[1], box[2], box[3]);
        var dx = Math.Max(Math.Max(x1 - p.X, 0), p.X - x2);
        var dy = Math.Max(Math.Max(y1 - p.Y, 0), p.Y - y2);
        return Math.Sqrt(dx * dx + dy * dy);
    }
}
