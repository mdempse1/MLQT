using System.Globalization;
using System.Text;

namespace ModelicaParser.Icons;

/// <summary>One component on a diagram: where it sits, and what it looks like.</summary>
/// <param name="Name">The component's declared name, substituted for <c>%name</c> in its icon text.</param>
/// <param name="Extent">Its Placement extent as [x1,y1,x2,y2] in the parent's diagram coordinates.
/// A reversed pair mirrors the icon, which is what Modelica means by it.</param>
/// <param name="Rotation">Placement rotation in degrees, counter-clockwise, about
/// <paramref name="RotationCentre"/>.</param>
/// <param name="Icon">The component type's icon, merged down its extends chain, or null when the type
/// could not be resolved or draws nothing — in which case an outline is drawn in its place.</param>
/// <param name="TypeName">The declared type, shown in the placeholder when there is no icon.</param>
/// <param name="RotationCentre">
/// The point <paramref name="Rotation"/> turns about, as [x,y]: the transformation's <c>origin</c>,
/// which is <c>{0,0}</c> where none is written (MLS §18.6.1.1) - not the extent's centre, which differs
/// from it for any extent not symmetric about the origin (B528). Null turns it about the extent's own
/// centre, which is right only for such a symmetric extent; a caller reading a Placement passes the origin.
/// </param>
/// <param name="Children">
/// What is drawn <em>inside</em> this component's icon, in the icon's own coordinates: its
/// connectors. A Modelica component shows its type's connectors on its icon, which is what makes a
/// diagram look wired rather than like a row of boxes, and they are separate drawings with
/// placements of their own rather than graphics in the icon's list.
/// </param>
/// <param name="ValueOf">
/// What a parameter of this component is set to, for the <c>%name</c>-style references in its icon
/// text. Null answers only <c>%name</c>, which leaves an inertia labelled <c>J=%J</c> (B278).
/// </param>
/// <param name="NamesAConstant">
/// Whether a dotted value names an enumeration literal or a constant, which a label shows by its last
/// segment; a component reference such as <c>pulse.y</c> is shown whole (B317). Null shortens none.
/// </param>
public sealed record DiagramComponent(
    string Name, double[] Extent, double Rotation, IconData? Icon, string? TypeName = null,
    double[]? RotationCentre = null, IReadOnlyList<DiagramComponent>? Children = null,
    Func<string, string?>? ValueOf = null, Func<string, bool>? NamesAConstant = null)
{
    /// <summary>
    /// The connectors this instance has switched off - declared <c>if &lt;expr&gt;</c> where the
    /// expression is false - placed as <see cref="Children"/> are but never drawn, since the instance
    /// has no such port. A connection to one still ends where it would be: Modelica allows connecting
    /// a disabled conditional connector (the connection is dropped), and a tool draws the line to the
    /// connector's place. Without them <see cref="DiagramSvgRenderer.PortOf"/> knew no such port and a
    /// line was routed to the component's centre.
    /// </summary>
    public IReadOnlyList<DiagramComponent>? SwitchedOff { get; init; }
}

/// <summary>One connection line, as the poly-line the diagram draws for it.</summary>
/// <param name="Points">At least two points, in the parent's diagram coordinates.</param>
/// <param name="Color">RGB as [r,g,b], or null for the default connection colour.</param>
public sealed record DiagramConnection(IReadOnlyList<double[]> Points, int[]? Color = null)
{
    /// <summary>
    /// The net the connection is on - connections joined through a shared connector are one - or null
    /// when the caller does not know. Lines of one net may share a trunk, and where three or more of
    /// its segments meet the diagram draws a dot, so a branch is seen as one.
    /// </summary>
    public string? Net { get; init; }
}

/// <summary>Where a connection meets a component, in the coordinates the component is placed in.</summary>
/// <param name="FacingX">The outward direction of the edge it sits on, as a unit vector along one
/// axis; (0,0) for a point at the centre, which faces nowhere.</param>
public readonly record struct DiagramPort(double X, double Y, double FacingX, double FacingY);

/// <summary>
/// Renders a class's diagram — its components drawn at their placements with their own icons, the
/// connection lines between them, and whatever the class draws on its own diagram layer — as one SVG.
///
/// <para><b>Why this exists.</b> An agent authoring a model through the MCP tools sets placements and
/// connections and is then told, in numbers, what it just did. It is laying out a picture it cannot
/// look at (B196). This is that picture.</para>
///
/// <para><b>It shows what falls outside the frame rather than clipping it.</b> A Modelica viewer
/// scales to the declared coordinate system and cuts off anything beyond it; here the view is the
/// union of the coordinate system and everything drawn, with the declared system outlined. A
/// component the agent placed off-canvas is the single most useful thing a picture can tell it, and
/// a viewer's behaviour would hide exactly that.</para>
/// </summary>
public static class DiagramSvgRenderer
{
    /// <summary>Modelica's default coordinate system, used when the class declares none.</summary>
    public static readonly double[] DefaultExtent = [-100, -100, 100, 100];

    private const string ConnectionColor = "#0000C8";

    /// <summary>
    /// The diagram as an SVG document.
    /// </summary>
    /// <param name="diagramLayer">The class's own <c>Diagram</c> annotation — its coordinate system
    /// and any graphics it draws itself. Null for a class with none.</param>
    /// <param name="components">The placed components, in declaration order (drawn in that order).</param>
    /// <param name="connections">The connection lines.</param>
    /// <param name="width">Width of the rendered image in pixels; the height follows the aspect ratio.</param>
    /// <param name="fileNameResolver">Resolves a Bitmap's fileName to a data URI, as for an icon.</param>
    public static string Render(
        IconData? diagramLayer,
        IReadOnlyList<DiagramComponent> components,
        IReadOnlyList<DiagramConnection> connections,
        int width = 800,
        Func<string, string?>? fileNameResolver = null)
    {
        ArgumentNullException.ThrowIfNull(components);
        ArgumentNullException.ThrowIfNull(connections);

        var declared = Normalize(diagramLayer?.CoordinateExtent ?? DefaultExtent);
        var view = Union(declared, diagramLayer, components, connections);

        var viewWidth = view[2] - view[0];
        var viewHeight = view[3] - view[1];
        var height = (int)Math.Round(width * viewHeight / viewWidth);

        // Modelica states a line thickness and an arrow size in MILLIMETRES - a length on the page,
        // not in the drawing - so how many coordinate units they come to depends on how far in this
        // view is zoomed. A constant instead gives outlines ten pixels thick on a diagram, which is
        // what the red frames in Modelica.Blocks.Examples.PID_Controller came out as.
        var pixelsPerUnit = width / viewWidth;
        var context = ContextFor(pixelsPerUnit, scale: 1, mirrorX: false, mirrorY: false);

        var svg = new StringBuilder();
        svg.AppendLine(
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width}\" height=\"{Math.Max(height, 1)}\" "
            + $"viewBox=\"{F(view[0])} {F(-view[3])} {F(viewWidth)} {F(viewHeight)}\">");
        svg.AppendLine("  <rect x=\"-100%\" y=\"-100%\" width=\"300%\" height=\"300%\" fill=\"#ffffff\"/>");
        svg.AppendLine("  <g transform=\"scale(1,-1)\">");

        AppendFrame(svg, declared, view, context);

        // The class's own diagram graphics sit under the components, as a background does.
        if (diagramLayer is { HasGraphics: true })
            Indent(svg, IconSvgRenderer.RenderPrimitives(diagramLayer.Graphics, fileNameResolver, context));

        foreach (var component in components)
            AppendComponent(svg, component, fileNameResolver, pixelsPerUnit, 1, false, false, "    ");

        // Lines last, so a connection is never hidden by a component it runs past.
        foreach (var connection in connections)
            AppendConnection(svg, connection, context);
        foreach (var (x, y, color) in BranchPoints(connections))
            svg.AppendLine(
                $"    <circle cx=\"{F(x)}\" cy=\"{F(y)}\" r=\"{W(context.UnitsPerMillimetre * BranchDotMm)}\" fill=\"{color}\"/>");

        svg.AppendLine("  </g>");
        svg.AppendLine("</svg>");
        return svg.ToString();
    }

    /// <summary>
    /// The declared coordinate system, drawn only when something is outside it — otherwise it is the
    /// edge of the image and an outline says nothing.
    /// </summary>
    private static void AppendFrame(
        StringBuilder svg, double[] declared, double[] view, IconSvgRenderer.GraphicsContext context)
    {
        if (view.SequenceEqual(declared))
            return;

        var stroke = context.UnitsPerMillimetre * DefaultThicknessMm;
        svg.AppendLine(
            $"    <rect x=\"{F(declared[0])}\" y=\"{F(declared[1])}\" "
            + $"width=\"{F(declared[2] - declared[0])}\" height=\"{F(declared[3] - declared[1])}\" "
            + $"fill=\"none\" stroke=\"#c0c0c0\" stroke-width=\"{W(stroke)}\" "
            + $"stroke-dasharray=\"{F(stroke * 6)},{F(stroke * 4)}\"/>");
    }

    /// <summary>
    /// One component, and everything it carries, inside a transform that maps its type's icon
    /// coordinate system onto its Placement.
    /// </summary>
    /// <param name="pixelsPerUnit">Of the outermost view, for turning millimetres into units.</param>
    /// <param name="scale">How much the enclosing transforms have already scaled by, so a connector
    /// drawn two levels in still gets a one-pixel outline.</param>
    private static void AppendComponent(
        StringBuilder svg, DiagramComponent component, Func<string, string?>? fileNameResolver,
        double pixelsPerUnit, double scale, bool mirrorX, bool mirrorY, string indent)
    {
        var extent = component.Extent;
        var cx = (extent[0] + extent[2]) / 2;
        var cy = (extent[1] + extent[3]) / 2;

        if (component.Icon is not { HasGraphics: true })
        {
            AppendPlaceholder(svg, component, cx, cy, ContextFor(pixelsPerUnit, scale, mirrorX, mirrorY));
            return;
        }

        if (FrameOf(component) is not { } frame)
            return;

        svg.Append(indent).Append("<g transform=\"")
            .Append($"translate({F(frame.Rx)},{F(frame.Ry)})");
        if (component.Rotation != 0)
            svg.Append($" rotate({F(component.Rotation)})");
        svg.Append($" translate({F(frame.Cx - frame.Rx)},{F(frame.Cy - frame.Ry)})")
            .Append($" scale({F(frame.ScaleX)},{F(frame.ScaleY)}) translate({F(-frame.IconCx)},{F(-frame.IconCy)})")
            .AppendLine("\">");

        // A non-uniform scale does not have one answer for what it does to a stroke; the geometric
        // mean is what SVG itself approximates with, and these scales are square in practice.
        var inner = scale * Math.Sqrt(Math.Abs(frame.ScaleX * frame.ScaleY));
        var innerMirrorX = mirrorX ^ (frame.ScaleX < 0);
        var innerMirrorY = mirrorY ^ (frame.ScaleY < 0);

        Indent(svg, IconSvgRenderer.RenderPrimitives(
            component.Icon.Graphics.Select(g => WithText(g, component)), fileNameResolver,
            ContextFor(pixelsPerUnit, inner, innerMirrorX, innerMirrorY)), indent + "  ");

        // The connectors on the component's icon, each with a placement of its own inside it.
        foreach (var child in component.Children ?? [])
            AppendComponent(svg, child, fileNameResolver, pixelsPerUnit, inner,
                            innerMirrorX, innerMirrorY, indent + "  ");

        svg.Append(indent).AppendLine("</g>");
    }

    // --- Where things land ---------------------------------------------------------------------

    /// <summary>
    /// How a component's icon coordinate system is put onto its parent: the transform
    /// <see cref="AppendComponent"/> draws with, and the one every question about where a point of
    /// the icon ends up must be answered with.
    /// </summary>
    /// <param name="Cx">The placement extent's centre, where the icon's centre goes before turning.</param>
    /// <param name="Rx">The point the rotation turns about.</param>
    /// <param name="ScaleX">Placement size over icon size; negative where the extent is reversed.</param>
    /// <param name="IconCx">The centre of the icon's own coordinate system.</param>
    private readonly record struct Frame(
        double Cx, double Cy, double Rx, double Ry, double Rotation,
        double ScaleX, double ScaleY, double IconCx, double IconCy, double IconHalfWidth, double IconHalfHeight);

    /// <summary>
    /// The component's frame, or null when its icon's coordinate system has no area. A component
    /// with no icon is framed against Modelica's default system, which is what its connectors'
    /// placements are written in when the type declares none.
    /// </summary>
    private static Frame? FrameOf(DiagramComponent component)
    {
        var extent = component.Extent;
        if (extent.Length < 4)
            return null;

        var icon = Normalize(component.Icon?.CoordinateExtent ?? DefaultExtent);
        var iconWidth = icon[2] - icon[0];
        var iconHeight = icon[3] - icon[1];
        if (iconWidth == 0 || iconHeight == 0)
            return null;

        var cx = (extent[0] + extent[2]) / 2;
        var cy = (extent[1] + extent[3]) / 2;

        // Rotation turns about the transformation's origin, which is usually the centre of the
        // placement box and is not obliged to be. Turning about the box centre instead moves a
        // component that states an off-centre origin, rather than only turning it.
        var (rx, ry) = component.RotationCentre is { Length: >= 2 } centre
            ? (centre[0], centre[1])
            : (cx, cy);

        // The placement extent is where the icon's coordinate system goes. A reversed pair gives a
        // negative scale, which is Modelica's mirroring, so it is arithmetic rather than a case.
        return new Frame(
            cx, cy, rx, ry, component.Rotation,
            (extent[2] - extent[0]) / iconWidth, (extent[3] - extent[1]) / iconHeight,
            (icon[0] + icon[2]) / 2, (icon[1] + icon[3]) / 2, iconWidth / 2, iconHeight / 2);
    }

    /// <summary>
    /// Where the point (<paramref name="x"/>, <paramref name="y"/>) of the component's icon lands in
    /// the coordinates the component is placed in — the same arithmetic the drawing is made with.
    /// </summary>
    public static (double X, double Y) ToParent(DiagramComponent component, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(component);
        if (FrameOf(component) is not { } frame)
            return ((component.Extent[0] + component.Extent[2]) / 2, (component.Extent[1] + component.Extent[3]) / 2);
        return ToParent(frame, x, y);
    }

    private static (double X, double Y) ToParent(Frame frame, double x, double y)
    {
        var (dx, dy) = Rotate(
            frame.Cx - frame.Rx + frame.ScaleX * (x - frame.IconCx),
            frame.Cy - frame.Ry + frame.ScaleY * (y - frame.IconCy),
            frame.Rotation);
        return (frame.Rx + dx, frame.Ry + dy);
    }

    /// <summary>
    /// Where a connector the component shows on its icon (one of its <see cref="DiagramComponent.Children"/>)
    /// is drawn, and which way it faces; null when the component shows no connector of that name.
    ///
    /// <para><b>This is what a connection line must end on</b> (B314). The connectors drawn on a
    /// component are its type's icon-layer placements, in its icon's coordinate system, turned about
    /// the placement's origin - and a line routed by any other reading of the same declaration ends
    /// where nothing is drawn.</para>
    ///
    /// <para>A connector the instance has switched off is found too (<see cref="DiagramComponent.SwitchedOff"/>):
    /// it is not drawn, but a line to it ends at its place, as in Dymola.</para>
    /// </summary>
    public static DiagramPort? PortOf(DiagramComponent component, string connectorName)
    {
        ArgumentNullException.ThrowIfNull(component);
        var child = component.Children?.FirstOrDefault(c => string.Equals(c.Name, connectorName, StringComparison.Ordinal))
                    ?? component.SwitchedOff?.FirstOrDefault(c => string.Equals(c.Name, connectorName, StringComparison.Ordinal));
        if (child is null || FrameOf(component) is not { } frame)
            return null;

        var childFrame = FrameOf(child);
        var (x, y) = childFrame is { } cf ? ToParent(cf, cf.IconCx, cf.IconCy) : ToParent(child, 0, 0);
        return PortAt(frame, x, y);
    }

    /// <summary>
    /// A port at a fraction of the component's icon: (<paramref name="nx"/>, <paramref name="ny"/>)
    /// in [-1, 1] across its coordinate system, so (-1, 0) is the middle of the left edge and (0, 0)
    /// its centre, which faces nowhere. For a connector the type does not place, whose edge can only
    /// be guessed.
    /// </summary>
    public static DiagramPort PortOnEdge(DiagramComponent component, double nx, double ny)
    {
        ArgumentNullException.ThrowIfNull(component);
        if (FrameOf(component) is not { } frame)
        {
            var (x, y) = ToParent(component, 0, 0);
            return new DiagramPort(x, y, 0, 0);
        }

        return PortAt(frame, frame.IconCx + nx * frame.IconHalfWidth, frame.IconCy + ny * frame.IconHalfHeight);
    }

    // A port at an icon point: where it lands, and the edge it sits nearest as an outward unit
    // vector - chosen in the icon, where "left edge" means something, then turned with it.
    private static DiagramPort PortAt(Frame frame, double x, double y)
    {
        var (px, py) = ToParent(frame, x, y);

        var nx = (x - frame.IconCx) / frame.IconHalfWidth;
        var ny = (y - frame.IconCy) / frame.IconHalfHeight;
        if (nx == 0 && ny == 0)
            return new DiagramPort(px, py, 0, 0);

        var (ux, uy) = Math.Abs(nx) >= Math.Abs(ny) ? (Math.Sign(nx), 0) : (0, Math.Sign(ny));
        var (fx, fy) = Rotate(Math.Sign(frame.ScaleX) * ux, Math.Sign(frame.ScaleY) * uy, frame.Rotation);
        return new DiagramPort(px, py, Snap(fx), Snap(fy));

        static double Snap(double v) => Math.Abs(v) < 0.5 ? 0 : Math.Sign(v);
    }

    private static (double X, double Y) Rotate(double x, double y, double degrees)
    {
        if (degrees == 0)
            return (x, y);
        var r = degrees * Math.PI / 180;
        var (cos, sin) = (Math.Cos(r), Math.Sin(r));
        return (x * cos - y * sin, x * sin + y * cos);
    }

    /// <summary>
    /// What stands in for a component whose type has no icon, or could not be resolved: its box and
    /// its name. A blank space would read as "nothing is there", which is the wrong conclusion for an
    /// agent judging its own layout — the component is there, it simply draws nothing.
    /// </summary>
    private static void AppendPlaceholder(
        StringBuilder svg, DiagramComponent component, double cx, double cy,
        IconSvgRenderer.GraphicsContext context)
    {
        var e = Normalize(component.Extent);
        var stroke = context.UnitsPerMillimetre * DefaultThicknessMm;
        svg.AppendLine(
            $"    <rect x=\"{F(e[0])}\" y=\"{F(e[1])}\" width=\"{F(e[2] - e[0])}\" height=\"{F(e[3] - e[1])}\" "
            + $"fill=\"#f5f5f5\" stroke=\"#909090\" stroke-width=\"{W(stroke)}\" "
            + $"stroke-dasharray=\"{F(stroke * 4)},{F(stroke * 3)}\"/>");
        svg.AppendLine(
            $"    <text x=\"{F(cx)}\" y=\"{F(-cy)}\" font-size=\"10\" text-anchor=\"middle\" "
            + "dominant-baseline=\"middle\" fill=\"#404040\" transform=\"scale(1,-1)\">"
            + $"{System.Security.SecurityElement.Escape(component.Name)}</text>");
    }

    // A branch dot's radius on the page, as a line's thickness is stated: in millimetres.
    private const double BranchDotMm = 0.75;

    /// <summary>
    /// Where a net branches: a point at which its segments leave in three or more directions - a
    /// trunk with a line turning off it, or three lines leaving one corner. Lines of one net drawn
    /// along each other count once, so a fan-out's shared trunk is no branch until something leaves
    /// it. Connections with no <see cref="DiagramConnection.Net"/> are not judged.
    /// </summary>
    internal static IReadOnlyList<(double X, double Y, string Color)> BranchPoints(IReadOnlyList<DiagramConnection> connections)
    {
        var dots = new List<(double X, double Y, string Color)>();
        foreach (var net in connections.Where(c => c.Net is not null && c.Points.Count >= 2).GroupBy(c => c.Net, StringComparer.Ordinal))
        {
            var lines = net.ToList();
            if (lines.Count < 2)
                continue;
            var segments = lines
                .SelectMany(c => c.Points.Zip(c.Points.Skip(1), (p, q) => (P: (X: p[0], Y: p[1]), Q: (X: q[0], Y: q[1]))))
                .Where(s => s.P != s.Q)
                .ToList();
            var seen = new HashSet<(double, double)>();
            foreach (var point in lines.SelectMany(c => c.Points).Select(p => (X: p[0], Y: p[1])))
            {
                if (!seen.Add((Math.Round(point.X, 6), Math.Round(point.Y, 6))))
                    continue;
                var arms = new HashSet<(int, int)>();
                foreach (var (p, q) in segments)
                {
                    if (Same(point, p))
                        arms.Add(Way(p, q));
                    else if (Same(point, q))
                        arms.Add(Way(q, p));
                    else if (Within(point, p, q))
                    {
                        arms.Add(Way(point, p));
                        arms.Add(Way(point, q));
                    }
                }
                if (arms.Count >= 3)
                    dots.Add((point.X, point.Y, ColorOf(lines[0])));
            }
        }
        return dots;

        static bool Same((double X, double Y) a, (double X, double Y) b) => Math.Abs(a.X - b.X) < 1e-6 && Math.Abs(a.Y - b.Y) < 1e-6;

        // The way out of a point along a segment, by octant, so diagonals count as ways too.
        static (int, int) Way((double X, double Y) from, (double X, double Y) to)
            => (Math.Sign(Math.Round(to.X - from.X, 6)), Math.Sign(Math.Round(to.Y - from.Y, 6)));

        // Strictly inside an orthogonal segment; a diagonal's inside is not looked at.
        static bool Within((double X, double Y) r, (double X, double Y) p, (double X, double Y) q)
            => (Math.Abs(p.Y - q.Y) < 1e-6 && Math.Abs(r.Y - p.Y) < 1e-6 && r.X > Math.Min(p.X, q.X) + 1e-6 && r.X < Math.Max(p.X, q.X) - 1e-6)
               || (Math.Abs(p.X - q.X) < 1e-6 && Math.Abs(r.X - p.X) < 1e-6 && r.Y > Math.Min(p.Y, q.Y) + 1e-6 && r.Y < Math.Max(p.Y, q.Y) - 1e-6);
    }

    private static string ColorOf(DiagramConnection connection)
        => connection.Color is { Length: >= 3 } c ? $"#{c[0]:X2}{c[1]:X2}{c[2]:X2}" : ConnectionColor;

    private static void AppendConnection(
        StringBuilder svg, DiagramConnection connection, IconSvgRenderer.GraphicsContext context)
    {
        if (connection.Points.Count < 2)
            return;

        var points = string.Join(" ", connection.Points.Select(p => $"{F(p[0])},{F(p[1])}"));
        var color = ColorOf(connection);

        svg.AppendLine(
            $"    <polyline points=\"{points}\" fill=\"none\" stroke=\"{color}\" "
            + $"stroke-width=\"{W(context.UnitsPerMillimetre * DefaultThicknessMm)}\"/>");
    }

    /// <summary>
    /// A copy of the primitive with its <c>%</c> references resolved — the component's name, its
    /// class, and the values its parameters were given. Left alone when there is nothing to
    /// substitute, so the common case allocates nothing.
    /// </summary>
    private static GraphicsPrimitive WithText(GraphicsPrimitive primitive, DiagramComponent component)
    {
        if (primitive is not TextPrimitive text || !text.TextString.Contains('%'))
            return primitive;

        return new TextPrimitive
        {
            Visible = text.Visible,
            Origin = text.Origin,
            Rotation = text.Rotation,
            Extent = text.Extent,
            TextString = IconText.Resolve(
                text.TextString, component.Name, component.TypeName, component.ValueOf, component.NamesAConstant),
            FontSize = text.FontSize,
            FontName = text.FontName,
            FontStyles = text.FontStyles,
            TextColor = text.TextColor,
            HorizontalAlignment = text.HorizontalAlignment,
            LineColor = text.LineColor,
            FillColor = text.FillColor,
            LinePattern = text.LinePattern,
            FillPattern = text.FillPattern,
            LineThickness = text.LineThickness,
        };
    }

    /// <summary>The view: the declared system grown to hold everything actually drawn.</summary>
    private static double[] Union(
        double[] declared,
        IconData? diagramLayer,
        IReadOnlyList<DiagramComponent> components,
        IReadOnlyList<DiagramConnection> connections)
    {
        var view = (double[])declared.Clone();

        // The class's own diagram graphics are drawn too, and are not obliged to stay on the canvas.
        foreach (var (x, y) in (diagramLayer?.Graphics ?? []).SelectMany(Outline))
            Grow(view, x, y);

        foreach (var component in components)
            GrowBy(view, component, (x, y) => (x, y));

        foreach (var point in connections.SelectMany(c => c.Points))
            Grow(view, point[0], point[1]);

        if (view.SequenceEqual(declared))
            return view;

        // A margin, so anything off-canvas is visibly off-canvas rather than flush with the edge.
        var margin = Math.Max(view[2] - view[0], view[3] - view[1]) * 0.03;
        return [view[0] - margin, view[1] - margin, view[2] + margin, view[3] + margin];
    }

    /// <summary>
    /// Grows the view by what <paramref name="component"/> draws, measured through the transform it
    /// is drawn with (B319): its icon's coordinate system turned about its <c>origin</c> - not about
    /// the extent's centre, which is somewhere else when the two differ - and the connectors it
    /// carries, which MSL places outside the icon's system (the input and output triangles sit at
    /// x = ±100..±120). Measuring the extent alone cut those off a block flush with the canvas edge.
    /// </summary>
    /// <param name="toView">Takes a point in the coordinates <paramref name="component"/> is placed
    /// in to the view's.</param>
    private static void GrowBy(
        double[] view, DiagramComponent component, Func<double, double, (double X, double Y)> toView)
    {
        // A placeholder is drawn as its extent, unturned; so is a component whose icon has no area.
        if (component.Icon is not { HasGraphics: true } || FrameOf(component) is not { } frame)
        {
            var e = Normalize(component.Extent);
            foreach (var (x, y) in new[] { (e[0], e[1]), (e[2], e[1]), (e[0], e[3]), (e[2], e[3]) })
            {
                var (vx, vy) = toView(x, y);
                Grow(view, vx, vy);
            }
            return;
        }

        (double X, double Y) Inner(double x, double y)
        {
            var (px, py) = ToParent(frame, x, y);
            return toView(px, py);
        }

        var (left, bottom) = (frame.IconCx - frame.IconHalfWidth, frame.IconCy - frame.IconHalfHeight);
        var (right, top) = (frame.IconCx + frame.IconHalfWidth, frame.IconCy + frame.IconHalfHeight);
        foreach (var (x, y) in new[] { (left, bottom), (right, bottom), (left, top), (right, top) })
        {
            var (vx, vy) = Inner(x, y);
            Grow(view, vx, vy);
        }

        // And the icon's graphics, which are not confined to its coordinate system (B393): MSL puts
        // nearly every component's %name label above it, at y = 110..150 of a -100..100 icon, so a
        // component at the top of the canvas lost its name.
        foreach (var (x, y) in component.Icon.Graphics.SelectMany(Outline))
        {
            var (vx, vy) = Inner(x, y);
            Grow(view, vx, vy);
        }

        foreach (var child in component.Children ?? [])
            GrowBy(view, child, Inner);
    }

    /// <summary>
    /// The points that bound what a primitive draws, in the coordinates it is written in: its
    /// extent's corners or its points, placed and turned by its own <c>origin</c> and
    /// <c>rotation</c> as the drawing is. Nothing for one that is not drawn. A stroke's width and a
    /// line's arrowheads are not measured - they are a millimetre or so, which the margin covers.
    /// </summary>
    private static IEnumerable<(double X, double Y)> Outline(GraphicsPrimitive primitive)
    {
        if (!primitive.Visible)
            return [];

        IEnumerable<(double X, double Y)> own = primitive switch
        {
            TextPrimitive { TextString.Length: 0 } => [],
            RectanglePrimitive r => Corners(r.Extent),
            EllipsePrimitive e => Corners(e.Extent),
            TextPrimitive t => Corners(t.Extent),
            BitmapPrimitive b => Corners(b.Extent),
            LinePrimitive l => l.Points.Where(p => p.Length >= 2).Select(p => (p[0], p[1])),
            PolygonPrimitive p => p.Points.Where(q => q.Length >= 2).Select(q => (q[0], q[1])),
            _ => [],
        };

        var (ox, oy) = primitive.Origin is { Length: >= 2 } o ? (o[0], o[1]) : (0, 0);
        return own.Select(p =>
        {
            var (x, y) = Rotate(p.X, p.Y, primitive.Rotation);
            return (ox + x, oy + y);
        });

        static IEnumerable<(double X, double Y)> Corners(double[] e) => e.Length < 4
            ? []
            : [(e[0], e[1]), (e[2], e[1]), (e[0], e[3]), (e[2], e[3])];
    }

    private static void Grow(double[] view, double x, double y)
    {
        // Turned points carry rounding: a corner turned onto the canvas edge must not read as past it.
        x = Math.Round(x, 6);
        y = Math.Round(y, 6);
        view[0] = Math.Min(view[0], x);
        view[1] = Math.Min(view[1], y);
        view[2] = Math.Max(view[2], x);
        view[3] = Math.Max(view[3], y);
    }

    /// <summary>[x1,y1,x2,y2] with the lower corner first, for anything measuring or drawing a box.</summary>
    private static double[] Normalize(double[] extent) => extent.Length < 4
        ? (double[])DefaultExtent.Clone()
        : [
            Math.Min(extent[0], extent[2]), Math.Min(extent[1], extent[3]),
            Math.Max(extent[0], extent[2]), Math.Max(extent[1], extent[3]),
        ];

    private static void Indent(StringBuilder svg, string fragment, string indent = "    ")
    {
        foreach (var line in fragment.Split('\n'))
            if (line.Trim().Length > 0)
                svg.Append(indent).AppendLine(line.Trim());
    }

    /// <summary>Modelica's default line thickness, in millimetres.</summary>
    private const double DefaultThicknessMm = 0.25;

    /// <summary>
    /// The context for graphics drawn under <paramref name="scale"/>, calibrated so a line of the
    /// default 0.25 mm comes out one pixel wide however far in it is nested.
    /// </summary>
    private static IconSvgRenderer.GraphicsContext ContextFor(
        double pixelsPerUnit, double scale, bool mirrorX, bool mirrorY)
    {
        var effective = pixelsPerUnit * scale;
        return new IconSvgRenderer.GraphicsContext
        {
            UnitsPerMillimetre = effective > 0 ? 1 / (DefaultThicknessMm * effective) : IconSvgRenderer.DefaultUnitsPerMillimetre,
            MirrorX = mirrorX,
            MirrorY = mirrorY,
        };
    }

    private static string F(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>A stroke width, which needs more places than a coordinate does - see IconSvgRenderer.</summary>
    private static string W(double value) => value.ToString("0.#####", CultureInfo.InvariantCulture);
}
