using ModelicaGraph.DataTypes;
using ModelicaParser.DataTypes;
using ModelicaParser.StyleRules;
using ModelicaParser.Helpers;

namespace ModelicaGraph.Analysis;

/// <summary>
/// Runs the enabled graph analyzers, stamps the configured severity on their findings, and applies
/// <c>__MLQT</c> suppression per target model — the graph-level counterpart to
/// <see cref="StyleChecking.RunStyleCheckingFindings"/>. Wired into the shared check session so the
/// GUI, CLI and MCP all get graph analyses with no per-surface work.
/// </summary>
public static class GraphAnalysisRunner
{
    /// <summary>The built-in graph analyzers. Grows as each analysis lands; empty means graph
    /// analysis is a no-op, so wiring it in is safe before any analyzer exists.</summary>
    public static readonly IReadOnlyList<IGraphAnalyzer> BuiltIn = new IGraphAnalyzer[]
    {
        new PackageOrderAnalyzer(),
        new SingleFilePackageAnalyzer(),
        new WithinClauseAnalyzer(),
        new UsesHygieneAnalyzer(),
        new UnusedClassAnalyzer(),
        new ShadowingAnalyzer(),
        new UnusedMembersAnalyzer(),
        new UnusedImportAnalyzer(),
        new UndeclaredNameAnalyzer(),
        new ExternalResourceAnalyzer(),
        new DependencyCycleAnalyzer(),
        new ConnectionIntegrityAnalyzer(),
        new ObsoleteClassAnalyzer(),
        new DiagramLineAnalyzer(),
        new DiagramPlacementAnalyzer(),
    };

    public static List<Finding> Run(GraphAnalysisContext context, bool honorSuppressions = true)
        => Run(context, BuiltIn, honorSuppressions);

    /// <summary>
    /// True if any enabled built-in analyzer needs dependency analysis. A caller that builds the graph
    /// (the CLI, MCP) should run <c>GraphBuilder.AnalyzeDependenciesAsync</c> before checking when this
    /// returns true, and pass <c>dependenciesAnalyzed: true</c>.
    /// </summary>
    public static bool RequiresDependencyAnalysis(StyleCheckingSettings settings)
        => BuiltIn.Any(a => a.NeedsDependencyAnalysis
            && a.RuleIds.Any(id => settings.SeverityFor(id) != RuleSeverity.Off));

    public static List<Finding> Run(
        GraphAnalysisContext context, IReadOnlyList<IGraphAnalyzer> analyzers, bool honorSuppressions = true)
    {
        var findings = new List<Finding>();

        // Drop excluded libraries and encrypted-library reconstructions from the REPORTED set only.
        // They stay in context.Graph, so a test library still counts as a user of the classes it
        // exercises — excluding it must not make the library under test look unused.
        //
        // The stub filter is here, not at a caller, for the reason StyleCheckRunner gives for the
        // per-class one: LibraryCheckSession filtered stubs before building this context and the GUI
        // builds its own, so a class recovered from a vendor's help HTML was analysed by the app and
        // not by the CLI. A stub's "source" is MLQT's own synthesized declaration — a package.order
        // or unused-class finding about one is a finding about the reconstruction.
        var reportable = context.Models
            .Where(m => !m.IsExternalStub && !context.Settings.IsLibraryExcluded(m.Id))
            .ToList();
        if (reportable.Count != context.Models.Count)
            context = new GraphAnalysisContext(
                context.Graph, context.Settings, reportable, context.DependenciesAnalyzed)
            {
                Timings = context.Timings,
            };

        foreach (var analyzer in analyzers)
        {
            if (!analyzer.RuleIds.Any(id => context.Settings.SeverityFor(id) != RuleSeverity.Off))
                continue;
            // A dependency-requiring analyzer must not run without the edges — that would flag
            // everything as unreferenced. Skip it rather than emit false positives.
            if (analyzer.NeedsDependencyAnalysis && !context.DependenciesAnalyzed)
                continue;

            try
            {
                // Named per analyzer, because "the graph analyses took 40 seconds" is not something
                // anybody can act on and "UnusedMembersAnalyzer took 38 of them" is (B128).
                var analysed = CheckTimings.Measure(
                    context.Timings,
                    CheckTimings.Phase.AnalysisPrefix + analyzer.Name,
                    () => analyzer.Analyze(context));

                findings.AddRange(analysed);
            }
            catch (Exception ex)
            {
                // The same bargain the per-class check already makes: one analysis that cannot finish
                // must not take the others with it, and must not vanish either. Before this, the CLI
                // died on the exception (exit code and stack trace, not the documented 2) while the
                // desktop app caught it several frames up and dropped every graph finding for every
                // repository in silence — two different wrong answers to the same question.
                findings.Add(Failure(context, analyzer, ex));
            }
        }

        if (findings.Count == 0)
            return findings;

        // Analyzers emit at the record default; configuration is applied here, by the same method the
        // per-class checker uses.
        context.Settings.StampSeverities(findings);

        return honorSuppressions ? ApplySuppressions(context.Graph, findings) : findings;
    }

    /// <summary>
    /// Reports an analysis that threw, as the diagnostic that says the results are incomplete.
    /// Attributed to the root of the checked set, because a whole-graph analysis belongs to no one
    /// class — and a finding needs a model id a reader can navigate to.
    /// </summary>
    private static Finding Failure(GraphAnalysisContext context, IGraphAnalyzer analyzer, Exception ex) =>
        CheckFailure.For(
            OwnerOf(context), ex,
            what: $"The {analyzer.Name} analysis",
            discriminator: analyzer.Name);

    /// <summary>
    /// The class a whole-graph failure is reported against: the shortest top-level package in the
    /// checked set, else the first model, else nothing. Any of them is arbitrary; a stable choice is
    /// what matters, so the fingerprint does not move between runs over the same library.
    /// </summary>
    private static string OwnerOf(GraphAnalysisContext context)
    {
        if (context.Models.Count == 0)
            return string.Empty;

        var root = context.Models
            .Where(m => ModelicaName.IsSimple(m.Id))
            .OrderBy(m => m.Id, StringComparer.Ordinal)
            .FirstOrDefault();

        return root?.Id ?? context.Models.OrderBy(m => m.Id, StringComparer.Ordinal).First().Id;
    }

    // Drop findings the author waived via __MLQT annotations. Graph findings can span many models,
    // so parse each concerned model once (grouped) to read its suppression directives.
    private static List<Finding> ApplySuppressions(DirectedGraph graph, List<Finding> findings)
    {
        var kept = new List<Finding>();
        foreach (var group in findings.GroupBy(f => f.ModelId, StringComparer.Ordinal))
        {
            var suppressions = SuppressionsFor(graph, group.Key);
            foreach (var finding in group)
                // A diagnostic is never waived. RuleIds.IsDiagnostic is the set that says "the
                // results you are reading are incomplete", and an annotation that could hide one
                // would hide the fact that the total cannot be trusted. It was reachable here and
                // nowhere else, so the same MLQT.Check.Failed was waivable or not depending on which
                // pass had produced it.
                if (RuleIds.IsDiagnostic(finding.RuleId)
                    || !suppressions.Any(s => s.IsSuppressed(finding)))
                    kept.Add(finding);
        }
        return kept;
    }

    /// <summary>
    /// The suppression directives that reach one class: its own, then those of every class it is
    /// nested in (<see cref="ClassSuppressions.Enclosing"/>), leaving out any that carry none.
    /// Per-model on purpose: a class that will not parse costs its own waivers and no one else's, and
    /// its findings come through unsuppressed — visible rather than silently dropped, which is the
    /// safe direction for a check to fail in. A package that will not parse likewise waives nothing
    /// for the classes inside it.
    ///
    /// <para>Through <see cref="ClassSuppressions"/>, which keeps the answer on the class and borrows
    /// the tree to get it. This phase runs after the per-class check has released every class it
    /// read, so without the shared answer it re-parsed each class carrying a graph finding to ask
    /// what the checker had already asked of the same class minutes earlier.</para>
    /// </summary>
    private static IReadOnlyList<SuppressionSet> SuppressionsFor(DirectedGraph graph, string modelId)
    {
        var enclosing = ClassSuppressions.Enclosing(graph, modelId);

        var definition = graph.GetNode<ModelNode>(modelId)?.Definition;
        if (definition is null)
            return enclosing;

        var own = ClassSuppressions.For(definition, modelId);
        return own.IsEmpty ? enclosing : [own, .. enclosing];
    }
}
