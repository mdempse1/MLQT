using ModelicaParser.Icons;
using Xunit;

namespace ModelicaParser.Tests.Icons;

/// <summary>
/// Where a diagram draws a branch dot: a point where one net's lines leave in three or more ways
/// (B534; <c>MLQT.McpServer/CLAUDE.md</c>, <em>How the router works</em>). Without it a fan-out drawn along one trunk reads
/// as lines that happen to touch, and two crossing nets as one.
/// </summary>
public class DiagramBranchPointTests
{
    private static DiagramConnection Line(string? net, params double[][] points) => new(points) { Net = net };

    [Fact]
    public void ALineLeavingATrunk_IsABranch()
    {
        // Both from {0,0}: one straight on to {40,0}, one along it to {20,0} and up.
        var dots = DiagramSvgRenderer.BranchPoints(
        [
            Line("n", [0, 0], [40, 0]),
            Line("n", [0, 0], [20, 0], [20, 30]),
        ]);

        var dot = Assert.Single(dots);
        Assert.Equal((20.0, 0.0), (dot.X, dot.Y));
    }

    [Fact]
    public void LinesAlongOneTrunk_ThatHaveNotParted_AreNoBranch()
    {
        Assert.Empty(DiagramSvgRenderer.BranchPoints(
        [
            Line("n", [0, 0], [40, 0]),
            Line("n", [0, 0], [40, 0]),
        ]));
    }

    [Fact]
    public void ThreeLinesLeavingOneCorner_AreABranch()
    {
        var dot = Assert.Single(DiagramSvgRenderer.BranchPoints(
        [
            Line("n", [0, 0], [10, 0], [10, 30]),
            Line("n", [0, 0], [10, 0], [10, -30]),
            Line("n", [0, 0], [10, 0], [40, 0]),
        ]));

        Assert.Equal((10.0, 0.0), (dot.X, dot.Y));
    }

    [Fact]
    public void TwoNetsCrossing_AreNoBranch_NorALineWithNoNet()
    {
        Assert.Empty(DiagramSvgRenderer.BranchPoints(
        [
            Line("a", [-20, 0], [20, 0]),
            Line("b", [0, -20], [0, 20]),
            Line("b", [0, 20], [30, 20]),
        ]));
        Assert.Empty(DiagramSvgRenderer.BranchPoints(
        [
            Line(null, [0, 0], [40, 0]),
            Line(null, [0, 0], [20, 0], [20, 30]),
        ]));
    }

    [Fact]
    public void TheDot_IsDrawnInTheNetsColour_AndScalesWithThePage()
    {
        var svg = DiagramSvgRenderer.Render(null, [],
        [
            new DiagramConnection([[0, 0], [40, 0]], [0, 128, 0]) { Net = "n" },
            new DiagramConnection([[0, 0], [20, 0], [20, 30]], [0, 128, 0]) { Net = "n" },
        ]);

        Assert.Contains("<circle cx=\"20\" cy=\"0\"", svg);
        Assert.Contains("fill=\"#008000\"", svg);
    }

    [Fact]
    public void ADegenerateSegment_AndADiagonal_DoNotMakeABranch()
    {
        Assert.Empty(DiagramSvgRenderer.BranchPoints(
        [
            Line("n", [0, 0], [0, 0], [40, 0]),
            Line("n", [0, 0], [30, 30]),
            Line("n", [0, 10], [10, 20]),
        ]));
    }
}
