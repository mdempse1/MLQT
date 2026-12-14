using MLQT.McpServer.Helpers;
using Xunit;
using ModelicaGraph.Diagrams;
using End = MLQT.McpServer.Helpers.GridSearch.End;
using Facing = ModelicaGraph.Diagrams.DiagramFacing;
using Obstacle = MLQT.McpServer.Helpers.GridSearch.Obstacle;
using Pt = ModelicaGraph.Diagrams.DiagramPoint;
using Wire = MLQT.McpServer.Helpers.GridSearch.Wire;

namespace MLQT.McpServer.Tests;

/// <summary>
/// The route that goes round components and other nets' lines (B534; <c>MLQT.McpServer/CLAUDE.md</c>,
/// <em>How the router works</em>), on its own: given boxes, lines and two ends, what it draws. Each property is stated once
/// over generated layouts, and the cases that taught it are stated alone.
/// </summary>
public class GridSearchTests
{
    private static readonly Facing Right = new(1, 0);
    private static readonly Facing Left = new(-1, 0);
    private static readonly Facing Down = new(0, -1);

    // A 20x20 block at x..x+20, y-10..y+10: its output at (x+21, y) facing right, its input at (x-1, y) facing left.
    private static Obstacle Block(string name, double x, double y) => new(name, [x, y - 10, x + 20, y + 10]);
    private static End Out(string name, double x, double y) => new(new Pt(x + 21, y), Right, name);
    private static End In(string name, double x, double y) => new(new Pt(x - 1, y), Left, name);

    [Fact]
    public void ConnectorsInLineWithNothingBetween_AreJoinedStraight()
    {
        var route = GridSearch.Route(Out("a", -60, 0), In("b", 20, 0), "n", [Block("a", -60, 0), Block("b", 20, 0)], [], 2);

        Assert.Equal([new Pt(-39, 0), new Pt(19, 0)], route);
    }

    [Fact]
    public void AComponentInTheWay_IsGoneRound()
    {
        var blocks = new[] { Block("a", -60, 0), Block("mid", -20, 0), Block("b", 20, 0) };

        var route = GridSearch.Route(Out("a", -60, 0), In("b", 20, 0), "n", blocks, [], 2)!;

        Assert.DoesNotContain(Segments(route), s => DiagramLineFaults.Crosses(s.P, s.Q, blocks[1].Box));
        Assert.Equal(new Pt(-39, 0), route[0]);
        Assert.Equal(new Pt(19, 0), route[^1]);
        Assert.Equal(6, route.Count); // out, up or down round mid, back, in: four bends
    }

    [Fact]
    public void AnotherNetsLine_IsNotRunAlong_ButItsOwnNetsIs()
    {
        var blocks = new[] { Block("a", -60, 0), Block("b", 20, 0) };
        var trunk = new Wire("other", [new Pt(-30, 0), new Pt(10, 0)]);

        var apart = GridSearch.Route(Out("a", -60, 0), In("b", 20, 0), "n", blocks, [trunk], 2)!;
        var shared = GridSearch.Route(Out("a", -60, 0), In("b", 20, 0), "n", blocks, [trunk with { Net = "n" }], 2)!;

        Assert.Null(DiagramLineFaults.Overlap(apart, trunk.Points));
        Assert.Equal([new Pt(-39, 0), new Pt(19, 0)], shared);
    }

    [Fact]
    public void AFanOutsSecondLine_RunsAlongTheFirstsTrunk_AndLeavesItWhereItMust()
    {
        // a feeds d, already drawn down x = -10, and now c, half way down: every bend x from -39 to 19
        // is as short as any other, and only the trunk's near-free cost decides where c's line turns.
        var blocks = new[] { Block("a", -60, 0), Block("c", 20, -30), Block("d", 20, -60) };
        var first = new Wire("n", [new Pt(-39, 0), new Pt(-10, 0), new Pt(-10, -60), new Pt(19, -60)]);

        var route = GridSearch.Route(Out("a", -60, 0), In("c", 20, -30), "n", blocks, [first], 2)!;

        Assert.Equal([new Pt(-39, 0), new Pt(-10, 0), new Pt(-10, -30), new Pt(19, -30)], route);
    }

    [Fact]
    public void Crossings_CountsLinesPassingThrough_NotTouchingOrLyingAlong()
    {
        Pt[] across = [new(-10, 0), new(10, 0)];

        Assert.Equal(1, DiagramLineFaults.Crossings(across, [new Pt(0, -10), new Pt(0, 10)]));
        Assert.Equal(2, DiagramLineFaults.Crossings(across, [new Pt(-5, -10), new Pt(-5, 10), new Pt(5, 10), new Pt(5, -10)]));
        Assert.Equal(0, DiagramLineFaults.Crossings(across, [new Pt(0, 0), new Pt(0, 10)]));      // an end on it
        Assert.Equal(0, DiagramLineFaults.Crossings(across, [new Pt(10, 0), new Pt(10, 10)]));    // corners meeting
        Assert.Equal(0, DiagramLineFaults.Crossings(across, [new Pt(-5, 0), new Pt(5, 0)]));      // along it
        Assert.Equal(0, DiagramLineFaults.Crossings(across, [new Pt(-20, -10), new Pt(20, 10)])); // a diagonal
    }

    // Two lines whose first, routed alone, takes a way round the second must then cross twice: the
    // first goes from (0,0) to (40,40) and may turn up anywhere between, the second up from below at
    // x=20 and away right at y=10.
    private static readonly End FirstFrom = new(new Pt(0, 0), Right, null);
    private static readonly End FirstTo = new(new Pt(40, 40), Left, null);
    private static readonly End SecondFrom = new(new Pt(20, -20), new Facing(0, 1), null);
    private static readonly End SecondTo = new(new Pt(60, 10), Left, null);

    [Fact]
    public void Untangling_RoutesAgainALineThatCrosses_AndKeepsItWhereItCrossesFewer()
    {
        var first = GridSearch.Route(FirstFrom, FirstTo, "f", [], [], 2)!;
        var second = GridSearch.Route(SecondFrom, SecondTo, "s", [], [new Wire("f", first)], 2)!;
        var before = DiagramLineFaults.Crossings(first, second);
        Assert.True(before > 0, "the case no longer needs untangling: the first route left the second a clear way");

        var (routes, changed) = GridSearch.Untangle(["f", "s"], [first, second], [],
            (i, wires) => i == 0 ? GridSearch.Route(FirstFrom, FirstTo, "f", [], wires, 2)
                                 : GridSearch.Route(SecondFrom, SecondTo, "s", [], wires, 2));

        Assert.True(changed > 0);
        Assert.True(DiagramLineFaults.Crossings(routes[0]!, routes[1]!) < before);
        Assert.Equal(FirstFrom.Point, routes[0]![0]);
        Assert.Equal(SecondTo.Point, routes[1]![^1]);
    }

    [Fact]
    public void Untangling_LeavesAlone_ACrossingThatCannotBeHelped_AndALineThatCrossesNothing()
    {
        // A cross, and a search that can only offer each arm another way across the other - as where
        // components close every way round. A route crossing as many is not taken.
        List<Pt> up = [new(0, -20), new(0, 20)];
        List<Pt> down = [new(-20, 0), new(20, 0)];
        var apart = new List<Pt> { new(-40, -60), new(40, -60) };
        var calls = 0;

        var (routes, changed) = GridSearch.Untangle(["u", "d", "x"], [up, down, apart], [], (i, _) =>
        {
            calls++;
            return i switch
            {
                0 => [new(0, -20), new(0, -10), new(2, -10), new(2, 20)],
                1 => [new(-20, 0), new(-10, 0), new(-10, 2), new(20, 2)],
                _ => throw new InvalidOperationException("a line that crosses nothing is not routed again"),
            };
        });

        Assert.Equal(0, changed);
        Assert.Same(up, routes[0]);
        Assert.Same(down, routes[1]);
        Assert.Same(apart, routes[2]);
        Assert.Equal(2, calls); // one round: nothing changed, so no second
    }

    [Fact]
    public void Untangling_DoesNotTrade_ACrossingForALineLyingAlongAnother()
    {
        // The router's last try ignores the other lines, so a route offered again can cross nothing by
        // lying along one - which reads as a connection that is not there, worse than the crossing.
        List<Pt> across = [new(0, 0), new(40, 0)];
        List<Pt> up = [new(20, -20), new(20, 20)];
        List<Pt> along = [new(20, -20), new(20, 0), new(40, 0), new(40, 20)];
        Assert.Equal(0, DiagramLineFaults.Crossings(along, across));
        Assert.NotNull(DiagramLineFaults.Overlap(along, across));

        var (routes, changed) = GridSearch.Untangle(["a", "u"], [across, up], [], (i, _) => i == 1 ? along : null);

        Assert.Equal(0, changed);
        Assert.Same(up, routes[1]);
    }

    [Fact]
    public void APortAtTheCentre_LeavesStraightOutByTheNearerEdge_AndGoesRoundTheRest()
    {
        // A connector the router can only put at its component's centre, with no facing. It lifted the
        // whole component, so the line bent inside it and ran on through, which the report calls a
        // line through the component: only the segment at that end may cross it.
        var box = new Obstacle("c", [-10, -10, 10, 10]);
        var centre = new End(new Pt(0, 0), Facing.None, "c");
        var far = new End(new Pt(5, 30), Down, null);

        var route = GridSearch.Route(centre, far, "n", [box], [], 2)!;

        Assert.True(DiagramLineFaults.LeavesByNearerEdge(route[0], route[1], box.Box));
        Assert.DoesNotContain(Segments(route).Skip(1), s => DiagramLineFaults.Crosses(s.P, s.Q, box.Box));
    }

    [Fact]
    public void WithTheFacingsLetGo_ALeadLeavesByTheNearerEdge_NeverAcrossItsOwnComponent()
    {
        // The connector on own's left edge is shut in on its left by wall. With the facings let go, its
        // lead ran along the row either way - straight across own to the right, a line through it.
        var own = new Obstacle("own", [0, -10, 20, 10]);
        var wall = new Obstacle("wall", [-20, -10, 0, 10]);
        var dst = new Obstacle("dst", [61, -10, 81, 10]);
        var from = new End(new Pt(0, 0), Left, "own");

        var route = GridSearch.Route(from, new End(new Pt(60, 0), Left, "dst"), "n", [own, wall, dst], [], 2, keepFacings: false)!;

        Assert.NotNull(route);
        Assert.DoesNotContain(Segments(route), s => DiagramLineFaults.Crosses(s.P, s.Q, own.Box) && !DiagramLineFaults.LeavesByNearerEdge(s.P, s.Q, own.Box));
        Assert.DoesNotContain(Segments(route), s => DiagramLineFaults.Crosses(s.P, s.Q, wall.Box));
    }

    [Fact]
    public void AnotherNetsLine_IsCrossed_WhereThereIsNoWayRound_ButNeverBentOn()
    {
        // A wall of another net's line from far below to far above: the route has to cross it.
        var wall = new Wire("other", [new Pt(0, -200), new Pt(0, 200)]);
        var blocks = new[] { Block("a", -60, 0), Block("b", 20, 0) };

        var route = GridSearch.Route(Out("a", -60, 0), In("b", 20, 0), "n", blocks, [wall], 2)!;

        Assert.Equal([new Pt(-39, 0), new Pt(19, 0)], route);
        Assert.DoesNotContain(route.Skip(1).SkipLast(1), p => p.X == 0);
    }

    [Fact]
    public void AConnectorInsideItsIcon_IsReachedAlongItsFacing()
    {
        // As a Feedback block's lower input: at (0,-8) inside its box, facing down.
        var fb = new Obstacle("fb", [-10, -10, 10, 10]);
        var src = Block("src", 30, -40);
        var end = new End(new Pt(0, -8), Down, "fb");

        var route = GridSearch.Route(Out("src", 30, -40), end, "n", [fb, src], [], 2)!;

        Assert.Equal(new Pt(0, -8), route[^1]);
        Assert.Equal(route[^1].X, route[^2].X); // arrives straight up its lead
        Assert.True(route[^2].Y < -10);
    }

    [Fact]
    public void AConnectorBoxedIn_HasNoRoute()
    {
        // A closed ring of components round the source: along their edges is allowed, through is not.
        Obstacle[] ring =
        [
            Block("a", -60, 0), Block("b", 20, 0),
            new("left", [-80, -30, -78, 30]), new("right", [-30, -30, -28, 30]),
            new("top", [-80, 28, -28, 30]), new("bottom", [-80, -30, -28, -28]),
        ];

        Assert.Null(GridSearch.Route(Out("a", -60, 0), In("b", 20, 0), "n", ring, [], 2));
    }

    [Fact]
    public void EndsOffTheGrid_StayWhereTheyAre_AndTheBendsGoOnIt()
    {
        var a = new End(new Pt(-69, 3), Right, null);
        var b = new End(new Pt(23, -17), Left, null);

        var route = GridSearch.Route(a, b, "n", [], [], 2)!;

        Assert.Equal(a.Point, route[0]);
        Assert.Equal(b.Point, route[^1]);
        Assert.All(route.Skip(1).SkipLast(1), p => Assert.True(p.X % 2 == 0, $"{p} is off the grid"));
    }

    [Fact]
    public void AFeedbackLine_GoesBelowTheForwardPath()
    {
        // From an output on the right back to an input on the left: down and round, not up and over.
        var blocks = new[] { Block("a", -60, 0), Block("b", 20, 0) };

        var route = GridSearch.Route(Out("b", 20, 0), In("a", -60, 0), "n", blocks, [], 2)!;

        Assert.All(route, p => Assert.True(p.Y <= 0, $"{p} is above the forward path"));
    }

    /// <summary>
    /// The properties §Testing states, over seeded layouts: blocks on a 10 grid, each output wired to
    /// an input to its right or left, each line routed against those before it, all of separate nets.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void OverGeneratedLayouts_EveryRouteKeepsTheRules(int seed)
    {
        var random = new Random(seed);
        var cells = Enumerable.Range(0, 5).SelectMany(i => Enumerable.Range(0, 4).Select(j => (X: -100 + 40 * i, Y: -60 + 40 * j)))
            .OrderBy(_ => random.Next()).Take(9).ToList();
        var blocks = cells.Select((c, i) => Block($"b{i}", c.X, c.Y)).ToList();

        var wires = new List<Wire>();
        var routed = 0;
        for (var k = 0; k < 8; k++)
        {
            var (from, to) = (random.Next(cells.Count), random.Next(cells.Count));
            if (from == to)
                continue;
            var a = Out($"b{from}", cells[from].X, cells[from].Y);
            var b = In($"b{to}", cells[to].X, cells[to].Y);

            var route = GridSearch.Route(a, b, $"n{k}", blocks, wires, 2);
            Assert.Equal(route, GridSearch.Route(a, b, $"n{k}", blocks, wires, 2)); // the same twice
            if (route is null)
                continue;
            routed++;

            Assert.Equal(a.Point, route[0]);
            Assert.Equal(b.Point, route[^1]);
            Assert.True(route[1].X > route[0].X && route[1].Y == route[0].Y, "it leaves along the output's facing");
            Assert.True(route[^2].X < route[^1].X && route[^2].Y == route[^1].Y, "it enters along the input's facing");
            foreach (var (p, q) in Segments(route))
            {
                Assert.True(p.X == q.X || p.Y == q.Y, $"{p} to {q} is diagonal");
                Assert.DoesNotContain(blocks, o => DiagramLineFaults.Crosses(p, q, o.Box));
            }
            Assert.DoesNotContain(wires, w => DiagramLineFaults.Overlap(route, w.Points) is not null);

            wires.Add(new Wire($"n{k}", route));
        }

        Assert.True(routed > 0);
    }

    private static IEnumerable<(Pt P, Pt Q)> Segments(IReadOnlyList<Pt> route)
        => route.Zip(route.Skip(1), (p, q) => (p, q));
}
