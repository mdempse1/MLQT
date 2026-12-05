namespace ModelicaGraph.Diagrams;

/// <summary>A component's Placement: where its type's icon goes, and how it is turned.</summary>
/// <param name="Extent">[x1,y1,x2,y2] in the enclosing diagram's coordinates, with any
/// <c>origin</c> already added in - a Modelica extent is stated relative to it.</param>
/// <param name="Rotation">Degrees counter-clockwise.</param>
/// <param name="RotationCentre">The point the rotation turns about: the transformation's
/// <c>origin</c>, which is <c>{0,0}</c> where none is written - never the extent's own centre,
/// which differs from it for any extent not symmetric about the origin (B528).</param>
public sealed record ComponentPlacement(double[] Extent, double Rotation, double[] RotationCentre)
{
    /// <summary>
    /// [x1,y1,x2,y2], the smallest box holding the component as it is drawn: <see cref="Extent"/>
    /// turned about <see cref="RotationCentre"/>. The same as the extent, sorted, when nothing is
    /// turned. Where a component is, rather than where its extent is written, which a rotation
    /// about an origin off the extent's centre moves (B528).
    /// </summary>
    public double[] Box
    {
        get
        {
            var e = Extent;
            if (Rotation == 0 || RotationCentre is not { Length: >= 2 })
                return [Math.Min(e[0], e[2]), Math.Min(e[1], e[3]), Math.Max(e[0], e[2]), Math.Max(e[1], e[3])];

            var turned = new[] { (e[0], e[1]), (e[2], e[1]), (e[2], e[3]), (e[0], e[3]) }
                .Select(p => Turn(p.Item1, p.Item2, RotationCentre[0], RotationCentre[1], Rotation))
                .ToList();
            return
            [
                Tidy(turned.Min(p => p.X)), Tidy(turned.Min(p => p.Y)),
                Tidy(turned.Max(p => p.X)), Tidy(turned.Max(p => p.Y)),
            ];
        }
    }

    private static (double X, double Y) Turn(double x, double y, double cx, double cy, double degrees)
    {
        var r = degrees * Math.PI / 180;
        var (c, s) = (Math.Cos(r), Math.Sin(r));
        var (dx, dy) = (x - cx, y - cy);
        return (cx + c * dx - s * dy, cy + s * dx + c * dy);
    }

    // cos(90°) is 6e-17, not 0: rounded so a quarter turn gives the integers it should.
    private static double Tidy(double v) => Math.Round(v, 9);
}

/// <summary>
/// Which of a Placement's two transformations to read.
///
/// <para>A Placement says where a component goes on the enclosing class's <b>diagram</b>, in
/// <c>transformation</c>, and where it goes on the enclosing class's <b>icon</b>, in
/// <c>iconTransformation</c>. The second is what puts a connector on the outside of a block, and
/// <b>where it is absent the first stands in for it</b> - which is how most of the Modelica
/// Standard Library is written, so reading only the explicit ones finds almost none.</para>
/// </summary>
public enum DiagramLayer
{
    /// <summary>Where the component sits on the enclosing class's diagram.</summary>
    Diagram,

    /// <summary>Where it sits on the enclosing class's icon, falling back to the diagram's.</summary>
    Icon,
}
