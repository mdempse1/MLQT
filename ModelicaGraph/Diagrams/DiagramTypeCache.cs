using System.Collections.Concurrent;
using ModelicaGraph.Analysis;
using ModelicaGraph.DataTypes;
using ModelicaParser.Icons;

namespace ModelicaGraph.Diagrams;

/// <summary>
/// What a run knows about each class drawn as a component - its icon, the connectors it shows on that
/// icon, a class's imports - kept so that a class placed in a hundred diagrams is read once.
/// </summary>
/// <remarks>
/// <para><b>Why it exists.</b> Building a component as the picture shows it reads its class's icon down
/// the extends chain and its icon-layer connectors, which is parsing, and none of that depends on the
/// instance. Without it the <c>MLQT.Diagram.*</c> check (B535) re-read each placed class in every class
/// that placed it: 70% of its time over MSL, whose examples place the same few hundred classes over and
/// over. Only whether a conditional connector is switched off depends on the instance, and that is
/// still decided per instance from the template kept here.</para>
///
/// <para><b>For one run over a graph that does not change.</b> A class edited, or a base of it, makes
/// what is kept here wrong, and nothing here would notice. So a cache is made by whoever runs over a
/// fixed graph - the check, once per analysis - and thrown away with it; anything that edits between
/// reads, as the MCP server does, passes none and builds afresh. Safe to share across threads: an
/// entry two threads ask for at once may be built twice, and either answer is the same.</para>
///
/// <para>What it holds is shared between every component that asked for it, and is read, never
/// changed.</para>
/// </remarks>
public sealed class DiagramTypeCache
{
    private readonly ConcurrentDictionary<string, IconData?> _icons = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IconData?> _iconsWithInheritance = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlyList<DiagramComponents.ConnectorTemplate>?> _connectors = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlyList<string>> _imports = new(StringComparer.Ordinal);

    /// <summary>
    /// Each class's extends chain, for the name lookups that decide what class a component is: each
    /// asks what the scopes around it inherit, and walked afresh that was 40% of the check's time
    /// over MSL once the icons were kept.
    /// </summary>
    internal TypeResolver.AncestorCache Ancestors { get; } = new();

    /// <summary>
    /// The interfaces of the classes walked through as bases, for every <c>Collect</c> of a class's
    /// members, as the other analyses share one for a run.
    /// </summary>
    internal ClassElementResolver.InterfaceCache Interfaces { get; } = new();

    private ClassCompleteness? _completeness;

    /// <summary>Whether a class and every base it names are loaded and readable, for the run.</summary>
    internal ClassCompleteness Completeness(DirectedGraph graph)
        => LazyInitializer.EnsureInitialized(ref _completeness, () => new ClassCompleteness(graph, Ancestors));

    private readonly ConcurrentDictionary<string, IReadOnlyList<ConnectorLocator.SourceConnect>> _connects = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Id, DiagramLayer Layer), IReadOnlyDictionary<string, ComponentPlacement>> _ownPlacements = new();

    /// <summary>The connects a base writes, with their lines as written - its text parsed once a run
    /// rather than in every class extending it, which is most of what a check allocates.</summary>
    internal IReadOnlyList<ConnectorLocator.SourceConnect> Connects(
        ModelNode node, Func<ModelNode, IReadOnlyList<ConnectorLocator.SourceConnect>> build)
        => _connects.GetOrAdd(node.Id, _ => build(node));

    /// <summary>The placements a class's own text gives its components on one layer, read once a run.</summary>
    internal IReadOnlyDictionary<string, ComponentPlacement> OwnPlacements(
        ModelNode node, DiagramLayer layer, Func<ModelNode, IReadOnlyDictionary<string, ComponentPlacement>> build)
        => _ownPlacements.GetOrAdd((node.Id, layer), _ => build(node));

    internal IconData? Icon(ModelNode type, Func<ModelNode, IconData?> build)
        => _icons.GetOrAdd(type.Id, _ => build(type));

    internal IconData? IconWithInheritance(ModelNode type, Func<ModelNode, IconData?> build)
        => _iconsWithInheritance.GetOrAdd(type.Id, _ => build(type));

    internal IReadOnlyList<DiagramComponents.ConnectorTemplate>? Connectors(
        ModelNode type, Func<ModelNode, IReadOnlyList<DiagramComponents.ConnectorTemplate>?> build)
        => _connectors.GetOrAdd(type.Id, _ => build(type));

    internal IReadOnlyList<string> Imports(ModelNode node, Func<ModelNode, IReadOnlyList<string>> build)
        => _imports.GetOrAdd(node.Id, _ => build(node));
}
