using System.Reflection;
using System.ComponentModel;
using System.Text.RegularExpressions;
using ModelicaGraph.Analysis;
using ModelicaParser.DataTypes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ModelicaParser.Helpers;
using ModelicaParser.Visitors;
using MLQT.McpServer.Dtos;
using MLQT.McpServer.Helpers;
using MLQT.McpServer.Services;
using MLQT.Services.Interfaces;
using ModelicaGraph.Diagrams;

namespace MLQT.McpServer.Tools;

/// <summary>
/// Diagram-layer tools: read and set the graphical Placement of components so an authored model has a
/// usable diagram rather than components stacked at the origin. Coordinates are Modelica diagram units
/// (an extent is the component's bounding box {{x1,y1},{x2,y2}}). Auto-layout is not provided — set
/// explicit placements.
/// </summary>
[Obfuscation]
[McpServerToolType]
public sealed class DiagramTools
{
    private readonly ILibraryDataService _libraries;
    private readonly IRepositoryService? _repositories;
    private readonly IExternalResourceService _resources;
    private readonly SessionState _session;

    public DiagramTools(ILibraryDataService libraries, IExternalResourceService resources, SessionState session,
        IRepositoryService? repositories = null)
    {
        _libraries = libraries;
        _repositories = repositories;
        _resources = resources;
        _session = session;
    }

    internal object GetDiagramLayout(
        string classId)
    {
        var node = _libraries.GetModelById(classId);
        if (node is null)
            return ToolDiagnostics.ClassNotFound(_libraries, classId);
        if (node.IsParseFailurePlaceholder)
            return new ToolError($"Class '{classId}' failed to parse.");

        var code = node.Definition.ModelicaCode ?? string.Empty;

        // The same reader the image and the connection router use, so the numbers and the picture
        // cannot describe different diagrams - which they did while this had a regex of its own.
        var placements = DiagramPlacements.Of(_libraries.CombinedGraph, classId, code);

        // The components the image draws, protected ones included (B315).
        var components = DiagramComponents.Members(_libraries.CombinedGraph, node)
            .Select(m =>
            {
                placements.TryGetValue(m.Element.Name, out var placement);
                return new DiagramComponent(
                    m.Element.Name, m.Element.Type,
                    placement is null ? null : [.. placement.Extent.Select(ToInt)],
                    placement is null or { Rotation: 0 } ? null : ToInt(placement.Rotation),
                    m.InheritedFrom,
                    RedeclaredTo(node, m),
                    m.Element.ArraySubscripts);
            })
            .ToList();

        var connections = BehaviorExtractor.ExtractFromCode(code).Connections
            .Select(ConnectionView.Of).ToList();

        // What is wrong with the lines, judged against the diagram the image draws (B534).
        return new DiagramLayoutResult(classId, components, connections, RouteFaults.Find(_libraries, classId, code, _session));
    }

    // The class a redeclaration makes the component - its id, or the name as the redeclaration wrote
    // it when that class is not loaded, so a redeclaration MLQT cannot follow still reads as one.
    private string? RedeclaredTo(ModelicaGraph.DataTypes.ModelNode node, ModelicaGraph.Analysis.ResolvedElement member)
        => ModelicaGraph.Analysis.RedeclaredClass.For(_libraries.CombinedGraph, node, member) is { Redeclared: true } redeclared
            ? redeclared.Class?.Id ?? redeclared.Written
            : null;

    [McpServerTool(Name = "mlqt_get_diagram_image", ReadOnly = true, OpenWorld = false)]
    [Description("Render a Modelica class's diagram as a PNG image and return it, so you can LOOK at a layout " +
                "rather than read its coordinates back. Each component is drawn with its class's icon at " +
                "its Placement - the class a redeclaration makes it, where one does - with the connection " +
                "lines between them; a component whose type " +
                "is not loaded is drawn as a dashed box with its name, so an unresolved type and an " +
                "absent component do not look alike. Anything placed outside the class's coordinate " +
                "system is still shown, with the declared canvas outlined - being able to see that is " +
                "most of the point. Use it after mlqt_edit_class's set_component_placement / mlqt_edit_class's add_connection to check what " +
                "you built: overlapping components, a signal flowing right to left and a connector left " +
                "on the wrong edge are obvious here and invisible in mlqt_get_class's layout view. Needs only a " +
                "loaded library.")]
    public object GetDiagramImage(
        [Description("Fully-qualified class id.")] string classId,
        [Description("Image width in pixels (default 800, 200-2000). The height follows the diagram's " +
                     "aspect ratio.")]
        int width = 800)
    {
        var node = _libraries.GetModelById(classId);
        if (node is null)
            return ToolDiagnostics.ClassNotFound(_libraries, classId);
        if (node.IsParseFailurePlaceholder)
            return new ToolError($"Class '{classId}' failed to parse.");

        width = Math.Clamp(width, DiagramImage.MinWidth, DiagramImage.MaxWidth);

        string? svg;
        try
        {
            svg = DiagramImage.RenderSvg(_libraries, node, width);
        }
        catch (Exception ex)
        {
            return new ToolError($"Could not draw the diagram of '{classId}': {ex.Message}");
        }

        if (svg is null)
            return new ToolError(
                $"'{classId}' has nothing to draw: no component carries a Placement and the class has no "
                + "diagram graphics of its own. Use mlqt_edit_class's set_component_placement to position its components.");

        try
        {
            return new ImageContentBlock
            {
                MimeType = "image/png",
                // Data is the base64 as UTF-8 bytes, which is what goes on the wire.
                Data = System.Text.Encoding.UTF8.GetBytes(Convert.ToBase64String(DiagramImage.ToPng(svg))),
            };
        }
        catch (Exception ex)
        {
            return new ToolError($"Could not rasterise the diagram of '{classId}': {ex.Message}");
        }
    }

    internal async Task<object> SetComponentPlacement(
        string classId,
        string componentName,
        int x1,
        int y1,
        int x2,
        int y2,
        int rotation = 0,
        bool preview = false)
    {
        if (ReadOnlyClassGuard.Refuse(_libraries, _repositories, classId, "place a component") is { } readOnlyClass)
            return readOnlyClass;

        var (ctx, error) = ClassBodyEditor.Open(_libraries, _repositories, classId);
        if (error is not null)
            return error;

        if (ModelicaNav.FindComponent(ctx!.ClassCode, componentName) is { } declared
            && ComponentComment.SharedWith(declared) is { Count: > 0 } sharing)
            return SharedAnnotationRefusal(componentName, sharing, "placement");

        var newClassCode = SetPlacement(ctx.ClassCode, componentName, x1, y1, x2, y2, rotation);
        if (newClassCode is null)
            return InheritedFrom(classId, componentName) is { } owner
                ? new ToolError($"'{componentName}' is inherited from '{owner}', so its placement is that class's: " +
                                $"move it there, or leave it and place '{classId}''s own components round it.")
                : new ToolError($"'{classId}' has no component named '{componentName}'.");

        // Now that this component is positioned, bring the lines of its own connections with it so it
        // appears wired up without a further call: a line it has keeps its route, with only the end on
        // this component moved; one it has not is routed. Every other line is left as written.
        newClassCode = ConnectionLineAnnotator.FollowMove(_libraries, classId, ctx.ClassCode, newClassCode, componentName);

        // A kept route that now runs through a component or along another net's line is routed again
        // (the user's first routing decision, MLQT.McpServer/CLAUDE.md); one that broke a rule before the move as well is
        // left as it was, since the move did not do that.
        var onIt = ConnectionLineAnnotator.EndingOn(componentName);
        var already = RouteFaults.Find(_libraries, classId, ctx.ClassCode, _session);
        var broken = ConnectionLineAnnotator.Breaking(
            RouteFaults.Find(_libraries, classId, newClassCode, _session), already, moved: onIt);
        newClassCode = ConnectionLineAnnotator.RouteAgain(_libraries, classId, newClassCode, broken, withoutPoints: false, out var outcome);
        var notes = new List<string>();
        if (outcome.Changed.Count > 0)
            notes.Add($"Routed again, because after the move its line ran through a component or along another connection's line: " +
                      $"{string.Join(", ", outcome.Changed)}.");
        if (outcome.FellBack.Count > 0)
            notes.Add($"No way round the components was found for {string.Join(", ", outcome.FellBack)}, " +
                      "so its line is drawn without regard to them.");

        // What the move leaves wrong. A line routed again that still breaks a rule; and another
        // connection's line the component now sits on, which is not this move's to re-route - only the
        // moved component's lines change - but is the agent's to know of.
        var after = RouteFaults.Find(_libraries, classId, newClassCode, _session);
        var stillBroken = after.Where(f => outcome.Changed.Contains($"connect({f.PortA}, {f.PortB})")).ToList();
        if (stillBroken.Count > 0)
            notes.Add($"Still to mend by hand: {string.Join("; ", stillBroken.Select(f => $"connect({f.PortA}, {f.PortB}): {f.Detail}"))}.");
        var ownConnects = ConnectClauses.In(Composition(newClassCode)).ToList();
        var nowUnder = after
            .Where(f => f.Kind == RouteFaults.ThroughComponent && f.Other == componentName
                        && !onIt(new ConnectClause(f.PortA, f.PortB, 0, 0, 0, []))
                        && !already.Any(b => b.PortA == f.PortA && b.PortB == f.PortB && b.Kind == f.Kind && b.Other == f.Other))
            .Select(f => (Name: $"connect({f.PortA}, {f.PortB})",
                          Own: ownConnects.Any(ConnectionLineAnnotator.Joining(f.PortA, f.PortB))))
            .Distinct()
            .ToList();
        if (nowUnder.Where(u => u.Own).Select(u => u.Name).ToList() is { Count: > 0 } ownUnder)
            notes.Add($"'{componentName}' now sits on the line of {string.Join(", ", ownUnder)}, which this move leaves as written: " +
                      "route_connections with no fields routes it round.");
        // A base's line cannot be routed here: only the component can move off it.
        if (nowUnder.Where(u => !u.Own).Select(u => u.Name).ToList() is { Count: > 0 } inheritedUnder)
            notes.Add($"'{componentName}' now sits on the inherited line of {string.Join(", ", inheritedUnder)}, which is its base " +
                      $"class's to draw: move '{componentName}' off it.");
        var note = notes.Count > 0 ? string.Join(" ", notes) : null;

        var result = await ClassBodyEditor.ApplyAsync(
            _libraries, _resources, _session, ctx, newClassCode, preview, $"set placement in '{classId}'");
        if (result is ToolError)
            return result;
        var r = (ClassEditResult)result;
        return new StructureEditResult(classId, r.FilePath, r.PreviewOnly, !r.PreviewOnly, r.AffectedCount, r.NewFileContent, note);
    }

    /// <summary>
    /// <c>route_connections</c>: route again one connection (<paramref name="portA"/> and
    /// <paramref name="portB"/>), or every connection ending on the component <paramref name="name"/>,
    /// whatever their lines are now; or, given neither, only the lines that break a rule - through a
    /// component, along another net's line, or with no points (decision 2). A line that breaks none is
    /// left as written, whoever drew it.
    /// </summary>
    internal async Task<object> RouteConnections(string classId, string? portA, string? portB, string? name, bool preview = false)
    {
        if (ReadOnlyClassGuard.Refuse(_libraries, _repositories, classId, "route connections") is { } readOnlyClass)
            return readOnlyClass;
        var (ctx, error) = ClassBodyEditor.Open(_libraries, _repositories, classId);
        if (error is not null)
            return error;

        Func<ConnectClause, bool> chosen;
        string asked;
        var onlyBroken = false;
        var connects = ConnectClauses.In(Composition(ctx!.ClassCode));
        if (!string.IsNullOrWhiteSpace(portA) || !string.IsNullOrWhiteSpace(portB))
        {
            if (string.IsNullOrWhiteSpace(portA) || string.IsNullOrWhiteSpace(portB))
                return new ToolError("route_connections takes both portA and portB to name a connection, or name to name a component, or nothing.");
            if (!string.IsNullOrWhiteSpace(name))
                return new ToolError("route_connections takes either portA and portB or name, not both.");
            chosen = ConnectionLineAnnotator.Joining(portA.Trim(), portB.Trim());
            if (!connects.Any(chosen))
                return new ToolError($"'{classId}' has no connect({portA.Trim()}, {portB.Trim()}).");
            asked = $"connect({portA.Trim()}, {portB.Trim()})";
        }
        else if (!string.IsNullOrWhiteSpace(name))
        {
            // A component the class inherits is named as well as one it declares: its own connects to it
            // are the class's to route, though the component and the base's lines are the base's.
            if (ModelicaNav.FindComponent(ctx.ClassCode, name.Trim()) is null && InheritedFrom(classId, name.Trim()) is null)
                return new ToolError($"'{classId}' has no component named '{name.Trim()}'.");
            chosen = ConnectionLineAnnotator.EndingOn(name.Trim());
            if (!connects.Any(chosen))
                return new ToolError($"'{classId}' has no connect with an end on '{name.Trim()}'.");
            asked = $"the connections of '{name.Trim()}'";
        }
        else
        {
            chosen = ConnectionLineAnnotator.Breaking(RouteFaults.Find(_libraries, classId, ctx.ClassCode, _session));
            asked = "every line";
            onlyBroken = true;
        }

        var newClassCode = ConnectionLineAnnotator.RouteAgain(
            _libraries, classId, ctx.ClassCode, chosen, withoutPoints: onlyBroken, out var outcome);

        var notes = new List<string>();
        if (outcome.Changed.Count > 0)
            notes.Add($"Routed again: {string.Join(", ", outcome.Changed)}.");
        else if (onlyBroken)
            notes.Add("No line runs through a component, along another connection's line or without points, so none was routed again.");
        else if (outcome.LeftAlone.Count == 0)
            notes.Add($"The router draws {asked} as they are already drawn, so nothing changed.");
        else
            notes.Add("Nothing changed.");
        if (outcome.FellBack.Count > 0)
            notes.Add($"No way round the components was found for {string.Join(", ", outcome.FellBack)}, so its line is drawn " +
                      "without regard to them: move a component to open a way, or set its points with set_connection_points.");
        if (outcome.LeftAlone.Count > 0)
            notes.Add($"Left as written: {string.Join("; ", outcome.LeftAlone)}.");
        var before = onlyBroken ? RouteFaults.Find(_libraries, classId, ctx.ClassCode, _session) : [];
        // A base's line through one of the class's own components cannot be routed here.
        if (before.Where(f => !connects.Any(ConnectionLineAnnotator.Joining(f.PortA, f.PortB)))
                .ToList() is { Count: > 0 } inheritedFaults)
            notes.Add($"Not this class's to route: {string.Join("; ", inheritedFaults.Select(f => $"connect({f.PortA}, {f.PortB}): {f.Detail}"))}.");
        // An end off its connector, or a diagonal, is not this call's to mend (decision 2 of the routing
        // design), and an agent left about twenty such lines believing every line had been seen to (a
        // 2026-12 session's report): name them, and the call that does route them.
        // A line this call routed for another fault was drawn afresh, ends included, so it is not one of them.
        if (before.Where(f => f.Kind is RouteFaults.EndOffConnector or RouteFaults.Diagonal
                              && connects.Any(ConnectionLineAnnotator.Joining(f.PortA, f.PortB)))
                .Select(f => $"connect({f.PortA}, {f.PortB})")
                .Where(c => !outcome.Changed.Contains(c))
                .Distinct().ToList() is { Count: > 0 } offOrDiagonal)
            notes.Add($"Left as drawn, since this call routes only lines through a component, along another line or with " +
                      $"no points: {offOrDiagonal.Count} with an end off its connector or a diagonal segment " +
                      $"({string.Join(", ", offOrDiagonal)}). Route one with portA and portB, or a component's with name.");
        if (newClassCode != ctx.ClassCode
            && RouteFaults.Find(_libraries, classId, newClassCode, _session)
                .Where(f => outcome.Changed.Contains($"connect({f.PortA}, {f.PortB})")).ToList() is { Count: > 0 } left)
            notes.Add($"Still to mend by hand: {string.Join("; ", left.Select(f => $"connect({f.PortA}, {f.PortB}): {f.Detail}"))}.");
        var note = string.Join(" ", notes);

        if (newClassCode == ctx.ClassCode)
            return new StructureEditResult(classId, ctx.FilePath, preview, Changed: false, 0, null, note);
        var result = await ClassBodyEditor.ApplyAsync(
            _libraries, _resources, _session, ctx, newClassCode, preview, $"route connections in '{classId}'");
        if (result is ToolError)
            return result;
        var r = (ClassEditResult)result;
        return new StructureEditResult(classId, r.FilePath, r.PreviewOnly, !r.PreviewOnly, r.AffectedCount, r.NewFileContent, note);
    }

    /// <summary>
    /// <c>set_connection_points</c>: write a connection's line as the agent gives it, so a route can be
    /// fine-tuned without a text replace. Only <c>points</c> changes; the colour, thickness and the rest
    /// of the Line stay. Whatever the fault report then finds wrong with the line - an end off its
    /// connector, a diagonal, a segment through a component or along another line - is said, not refused:
    /// the agent may be part-way through.
    /// </summary>
    internal async Task<object> SetConnectionPoints(string classId, string portA, string portB, IReadOnlyList<double[]> points, bool preview = false)
    {
        if (ReadOnlyClassGuard.Refuse(_libraries, _repositories, classId, "set a connection's points") is { } readOnlyClass)
            return readOnlyClass;
        if (points.Count < 2)
            return new ToolError("points needs at least two points, each [x, y].");
        // Any, not FirstOrDefault: a null point matched, and FirstOrDefault then gave back a null that
        // read as no match, so it got through to throw.
        if (points.Any(p => p is not { Length: 2 } || p.Any(v => !double.IsFinite(v))))
        {
            var bad = points.First(p => p is not { Length: 2 } || p.Any(v => !double.IsFinite(v)));
            return new ToolError($"Each point is [x, y], two numbers; one is {(bad is null ? "null" : $"[{string.Join(", ", bad)}]")}.");
        }
        var (ctx, error) = ClassBodyEditor.Open(_libraries, _repositories, classId);
        if (error is not null)
            return error;

        var (a, b) = (portA.Trim(), portB.Trim());
        var newClassCode = ConnectionLineAnnotator.SetPoints(
            _libraries, classId, ctx!.ClassCode, a, b, [.. points.Select(p => new DiagramPoint(p[0], p[1]))],
            out var missing, out var nested);
        if (newClassCode is null)
            return new ToolError(missing!);

        var joining = ConnectionLineAnnotator.Joining(a, b);
        var faults = RouteFaults.Find(_libraries, classId, newClassCode, _session)
            .Where(f => joining(new ConnectClause(f.PortA, f.PortB, 0, 0, 0, [])) || f.Other is { } other && OtherIs(other, a, b))
            .ToList();
        var note = faults.Count == 0
            ? null
            : $"Written, but the line breaks a rule: {string.Join("; ", faults.Select(f => f.Detail))}.";
        // The fault report does not judge a nested connect's line, so say what it is rather than nothing.
        if (nested)
            note = (note is null ? "" : note + " ") + $"connect({a}, {b}) is inside a for, if or when: this one line is drawn for " +
                   "every index or branch, and the layout view's routeFaults does not judge it.";

        if (newClassCode == ctx.ClassCode)
            return new StructureEditResult(classId, ctx.FilePath, preview, Changed: false, 0, null,
                note ?? "The line already has these points.");
        var result = await ClassBodyEditor.ApplyAsync(
            _libraries, _resources, _session, ctx, newClassCode, preview, $"set connection points in '{classId}'");
        if (result is ToolError)
            return result;
        var r = (ClassEditResult)result;
        return new StructureEditResult(classId, r.FilePath, r.PreviewOnly, !r.PreviewOnly, r.AffectedCount, r.NewFileContent, note);

        static bool OtherIs(string other, string a, string b)
            => string.Equals(Squeeze(other), Squeeze($"connect({a},{b})"), StringComparison.Ordinal)
               || string.Equals(Squeeze(other), Squeeze($"connect({b},{a})"), StringComparison.Ordinal);

        static string Squeeze(string s) => string.Concat(s.Where(c => !char.IsWhiteSpace(c)));
    }

    private static global::modelicaParser.CompositionContext? Composition(string code)
        => ModelicaParserHelper.Parse(code)?.class_definition()?.FirstOrDefault()
            ?.class_specifier()?.long_class_specifier()?.composition();

    // The class a component of classId's is inherited from, or null when the class declares it itself
    // or has no such component.
    private string? InheritedFrom(string classId, string componentName)
        => _libraries.GetModelById(classId) is { } node
            ? ClassElementResolver.Collect(_libraries.CombinedGraph, node, includeProtected: true, includeInherited: true)
                .FirstOrDefault(m => m.Element.Kind == ClassElementKind.Component && m.InheritedFrom is not null
                                     && string.Equals(m.Element.Name, componentName, StringComparison.Ordinal))
                ?.OwnerId
            : null;

    private static int ToInt(double value) => (int)Math.Round(value);

    /// <summary>
    /// The refusal for a component whose annotation and description it shares with others declared
    /// beside it before <c>constrainedby</c> - changing one would change them all.
    /// </summary>
    internal static ToolError SharedAnnotationRefusal(string componentName, IReadOnlyList<string> sharing, string what) =>
        new($"'{componentName}' is declared with {string.Join(", ", sharing.Select(s => $"'{s}'"))} before one " +
            $"constrainedby clause, so they share one description and annotation, and setting its {what} " +
            "would set theirs too. Declare it on its own first (mlqt_edit_class replace), then set it.");

    // Set the Placement on a component, returning the new class code, or null if the component is absent.
    private static string? SetPlacement(string classCode, string componentName, int x1, int y1, int x2, int y2, int rotation)
    {
        var decl = ModelicaNav.FindComponent(classCode, componentName);
        if (decl is null)
            return null;

        var transformation = Transformation(x1, y1, x2, y2, rotation);
        var placement = "Placement(" + transformation + ")";

        var annotation = ComponentComment.Annotation(decl);
        if (annotation is not null)
        {
            var existing = FindPlacementArgument(annotation);
            if (existing is not null)
                return ReplaceTransformation(classCode, existing, transformation)
                       ?? classCode[..existing.Start.StartIndex] + placement + classCode[(existing.Stop.StopIndex + 1)..];

            // Annotation exists but no Placement: insert as the first argument.
            var cm = annotation.class_modification();
            var at = cm.Start.StartIndex + 1; // just after '('
            var hasArgs = cm.argument_list()?.argument().Length > 0;
            var insert = hasArgs ? placement + ", " : placement;
            return classCode[..at] + insert + classCode[at..];
        }

        // No annotation at all: add one after the declaration - after its constraining clause, if it
        // has one - before the terminating ';'.
        var end = ComponentComment.AnnotationInsertOffset(decl);
        return classCode[..end] + " annotation (" + placement + ")" + classCode[end..];
    }

    /// <summary>
    /// The <c>transformation(...)</c> that puts a component in the box (x1,y1)-(x2,y2) and then turns it
    /// by <paramref name="rotation"/> about the box's centre. The box is the component before it is
    /// turned, so a quarter turn swaps its width and height.
    ///
    /// <para><b>A turned component is written with its <c>origin</c></b> (B528): the extent centred
    /// on {0,0} and the box's centre as the origin, which is how Dymola and OMEdit write one. A
    /// Modelica rotation turns about <c>origin</c>, {0,0} when none is written, so the absolute extent
    /// with only a rotation beside it - which this used to write - turned the component about the
    /// middle of the diagram in every other tool. An unturned one keeps the absolute extent, which
    /// every tool reads alike. A reversed pair stays reversed either way, since that is how a
    /// placement mirrors.</para>
    /// </summary>
    internal static string Transformation(int x1, int y1, int x2, int y2, int rotation)
    {
        if (rotation == 0)
            return "transformation(extent={{" + x1 + "," + y1 + "},{" + x2 + "," + y2 + "}})";

        // Integer halves where the box allows them, decimals where it does not: the box is the
        // caller's, and rounding it would move the component.
        var (cx, cy) = ((x1 + x2) / 2.0, (y1 + y2) / 2.0);
        return "transformation(extent={{" + N(x1 - cx) + "," + N(y1 - cy) + "},{" + N(x2 - cx) + "," + N(y2 - cy)
               + "}}, rotation=" + rotation + ", origin={" + N(cx) + "," + N(cy) + "})";
    }

    private static string N(double value)
        => (value == 0 ? 0 : value).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static modelicaParser.ArgumentContext? FindPlacementArgument(modelicaParser.AnnotationContext annotation)
        => FindArgument(annotation.class_modification(), "Placement");

    private static modelicaParser.ArgumentContext? FindArgument(
        modelicaParser.Class_modificationContext? modification, string name)
    {
        var argList = modification?.argument_list();
        if (argList is null)
            return null;
        foreach (var arg in argList.argument())
        {
            if (arg.element_modification_or_replaceable()?.element_modification()?.name()?.GetText() == name)
                return arg;
        }
        return null;
    }

    /// <summary>
    /// The class code with only the <c>transformation(...)</c> of an existing Placement replaced -
    /// or added as its first argument when it has none - or null when the Placement has no argument
    /// list to edit.
    ///
    /// <para><b>Only the transformation</b> (B321). A Placement also carries
    /// <c>iconTransformation</c>, where the component sits on the enclosing class's <i>icon</i>,
    /// and <c>visible</c>. Overwriting the whole Placement deleted both, so moving a class's own
    /// connector on its diagram moved it on the class's icon too, in every diagram that uses the
    /// class. The old transformation's <c>origin</c> and <c>rotation</c> do go: the new one states
    /// its own (<see cref="Transformation"/>).</para>
    /// </summary>
    private static string? ReplaceTransformation(
        string classCode, modelicaParser.ArgumentContext placement, string transformation)
    {
        var arguments = placement.element_modification_or_replaceable()?.element_modification()
            ?.modification()?.class_modification();
        if (arguments?.argument_list() is null)
            return null;

        if (FindArgument(arguments, "transformation") is { } existing)
            return classCode[..existing.Start.StartIndex] + transformation + classCode[(existing.Stop.StopIndex + 1)..];

        var at = arguments.Start.StartIndex + 1; // just after '('
        return classCode[..at] + transformation + ", " + classCode[at..];
    }
}
