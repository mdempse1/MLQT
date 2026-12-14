using MLQT.McpServer.Helpers;
using Xunit;
using ModelicaGraph.Diagrams;
using Obstacle = MLQT.McpServer.Helpers.GridSearch.Obstacle;
using Pt = ModelicaGraph.Diagrams.DiagramPoint;
using Wire = MLQT.McpServer.Helpers.GridSearch.Wire;

namespace MLQT.McpServer.Tests;

/// <summary>
/// Separation (B534; <c>MLQT.McpServer/CLAUDE.md</c>, <em>How the router works</em>): a line moved to the middle of the channel
/// it runs in, lines sharing one spread across it, and nothing made worse on the way.
/// </summary>
public class NudgerTests
{
    // Two rows of blocks with a channel from y=-10 to y=10 between them, 20 wide.
    private static readonly Obstacle[] Rows =
    [
        new("top", [-30, 10, 30, 30]),
        new("bottom", [-30, -30, 30, -10]),
    ];

    // In from the left at y, along the channel at y=at, out to the right at y.
    private static List<Pt> Through(double at, double y = 0) =>
        [new(-60, y), new(-40, y), new(-40, at), new(40, at), new(40, y), new(60, y)];

    private static IReadOnlyList<IReadOnlyList<Pt>?> Nudge(IReadOnlyList<string> nets, IReadOnlyList<Pt>?[] routes,
        IReadOnlyList<Wire>? settled = null, IReadOnlyList<Obstacle>? obstacles = null)
        => Nudger.Nudge(nets, routes, settled ?? [], obstacles ?? Rows, 2);

    [Fact]
    public void ALineAgainstOneSideOfAChannel_GoesToItsMiddle()
    {
        var nudged = Nudge(["n"], [Through(at: -8, y: -50)]);

        Assert.Equal(Through(at: 0, y: -50), nudged[0]);
    }

    [Fact]
    public void LinesSharingAChannel_AreSpreadAcrossIt()
    {
        var nudged = Nudge(["a", "b"], [Through(at: 0, y: -50), Through(at: 2, y: 50)]);

        var (a, b) = (nudged[0]![2].Y, nudged[1]![2].Y);
        Assert.True(b - a >= 6, $"the lines are {b - a} apart");
        Assert.True(a > -10 + 2 && b < 10 - 2, $"the lines are at {a} and {b}, against the rows");
    }

    [Fact]
    public void ALineInTheOpen_FarFromAnything_StaysWhereItIs()
    {
        var route = new List<Pt> { new(-60, 100), new(-40, 100), new(-40, 120), new(40, 120), new(40, 100), new(60, 100) };

        Assert.Equal(route, Nudge(["n"], [route])[0]);
    }

    [Fact]
    public void ALineTooCloseToAnotherInTheOpen_IsMovedOutToTwoGridSteps()
    {
        // Above the top row, another net's line 2 above this one and nothing beyond either.
        var other = new Wire("o", [new Pt(-50, 34), new Pt(50, 34)]);
        var route = new List<Pt> { new(-60, 80), new(-40, 80), new(-40, 36), new(40, 36), new(40, 80), new(60, 80) };

        var nudged = Nudge(["n"], [route], [other]);

        // Between the row's top at 30 and the line at 34 there is no room; above, it goes to 38.
        Assert.Equal(38, nudged[0]![2].Y);
    }

    [Fact]
    public void AShareOfItsOwnNetsTrunk_IsNotMoved()
    {
        var trunk = new Wire("n", [new Pt(-40, -8), new Pt(40, -8)]);

        Assert.Equal(Through(at: -8, y: -50), Nudge(["n"], [Through(at: -8, y: -50)], [trunk])[0]);
    }

    [Fact]
    public void AMoveThatWouldCrossAComponentOrAnotherLine_IsNotMade()
    {
        // The middle is clear, but the leg up to it would cross a small block sitting just above where
        // the line turns now; and further along a line of another net stands in the channel.
        Obstacle[] blocked = [.. Rows, new("gate", [-44, -6, -36, -1])];
        var route = Through(at: -8, y: -50);

        var nudged = Nudge(["n"], [route], [], blocked)[0]!;

        Assert.DoesNotContain(Enumerable.Range(0, nudged.Count - 1), s => DiagramLineFaults.Crosses(nudged[s], nudged[s + 1], blocked[2].Box));
        Assert.Equal(-8, nudged[2].Y); // the block closes the channel to -10..-6, and -8 is its middle

        // Another net's line standing in the channel from just above the line: every place nearer the
        // middle crosses it, so the line stays.
        var wall = new Wire("o", [new Pt(0, -7), new Pt(0, 9)]);
        var crossed = Nudge(["n"], [Through(at: -8, y: -50)], [wall])[0]!;
        Assert.Equal(0, DiagramLineFaults.Crossings(crossed, wall.Points));
        Assert.Equal(-8, crossed[2].Y);
    }

    [Fact]
    public void OnlyTheSegmentBetweenBends_Moves_AndTheLegsKeepTheirWay()
    {
        // Ends at y=-4 and y=4 just either side of the channel's line: the legs must keep going up and
        // down respectively, so the segment cannot pass either end.
        var route = new List<Pt> { new(-60, -4), new(-40, -4), new(-40, -8), new(40, -8), new(40, 4), new(60, 4) };

        var nudged = Nudge(["n"], [route])[0]!;

        Assert.Equal(route[0], nudged[0]);
        Assert.Equal(route[^1], nudged[^1]);
        Assert.True(nudged[2].Y < -4, $"the segment went to {nudged[2].Y}, past the end it leaves from");
    }

    [Fact]
    public void ARouteWithNoSegmentBetweenBends_IsLeftAsItIs()
    {
        List<Pt> straight = [new(-60, -8), new(60, -8)];
        List<Pt> corner = [new(-60, -8), new(0, -8), new(0, 60)];

        var nudged = Nudge(["a", "b"], [straight, corner, null]);

        Assert.Equal(straight, nudged[0]);
        Assert.Equal(corner, nudged[1]);
        Assert.Null(nudged[2]);
    }

    // Two lines into a bus's left side at x=90, as the router first drew an agent's diagram: the upper
    // point's line (from a block to the left at y=-50) up the column nearer the bus, the lower point's
    // (from below) up the one further out - crossing twice.
    private static List<Pt> Upper(double column) => [new(41, -50), new(column, -50), new(column, -4), new(90, -4)];
    private static List<Pt> Lower(double column) => [new(90, -6), new(column, -6), new(column, -96), new(10, -96)];

    [Fact]
    public void TwoLinesCrossingTwice_TradeColumns_AndDoNotCross()
    {
        Assert.Equal(2, DiagramLineFaults.Crossings(Upper(88), Lower(86)));

        var (routes, changed) = Nudger.Uncross(["upper", "lower"], [Upper(88), Lower(86)], [], []);

        Assert.Equal(2, changed);
        Assert.Equal(Upper(86), routes[0]);
        Assert.Equal(Lower(88), routes[1]);
    }

    [Fact]
    public void ASwapIntoAComponent_IsNotMade()
    {
        // Something drawn across the outer column's way down at x=88.
        var (routes, changed) = Nudger.Uncross(["upper", "lower"], [Upper(88), Lower(86)], [],
            [new Obstacle("block", [87, -82, 95, -78])]);

        Assert.Equal(0, changed);
        Assert.Equal(Upper(88), routes[0]);
        Assert.Equal(Lower(86), routes[1]);
    }

    [Fact]
    public void ASwapOntoAnotherLine_IsNotMade()
    {
        // Another net's line already runs up x=88 below the upper line.
        var (_, changed) = Nudger.Uncross(["upper", "lower"], [Upper(88), Lower(86)],
            [new Wire("other", [new(88, -90), new(88, -60)])], []);

        Assert.Equal(0, changed);
    }

    [Fact]
    public void ASegmentOnItsOwnNetsTrunk_IsNotSwapped()
    {
        // Another line of the upper line's net shares the top of its way up x=88, above where the lower
        // line would come to: moving the upper line would split the trunk.
        var (_, changed) = Nudger.Uncross(["upper", "lower"], [Upper(88), Lower(86)],
            [new Wire("upper", [new(80, -5), new(88, -5), new(88, -4)])], []);

        Assert.Equal(0, changed);
    }

    [Fact]
    public void LinesOfOneNet_AreNotSwapped()
    {
        var (_, changed) = Nudger.Uncross(["n", "n"], [Upper(88), Lower(86)], [], []);

        Assert.Equal(0, changed);
    }
}
