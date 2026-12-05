namespace ModelicaGraph.Diagrams;

/// <summary>A point on a class's diagram, in its coordinates.</summary>
public readonly record struct DiagramPoint(double X, double Y);

/// <summary>
/// Which way a connection leaves a connector: a unit step along the edge it sits on, or
/// <see cref="None"/> where the connector is at its component's centre and may be left either way.
/// </summary>
public readonly record struct DiagramFacing(double Dx, double Dy)
{
    /// <summary>No facing: the connector is at its component's centre.</summary>
    public static readonly DiagramFacing None = new(0, 0);

    /// <summary>Whether this is <see cref="None"/>.</summary>
    public bool IsNone => Dx == 0 && Dy == 0;
}
