using ModelicaGraph;
using ModelicaGraph.Analysis;
using ModelicaGraph.DataTypes;
using ModelicaParser.DataTypes;
using ModelicaParser.StyleRules;
using MLQT.Services.Interfaces;

namespace MLQT.Services.Checking;

/// <summary>
/// Facade over the style-checking pipeline: builds the per-library <see cref="StyleCheckContext"/>
/// once and runs the structured findings check across a set of models in parallel. Shared by the
/// MCP server and the CLI so there is a single load → check implementation.
///
/// Results are returned in an unspecified order (parallel); callers that need deterministic output
/// should sort (e.g. by model id, then line, then rule id).
/// </summary>
public static class LibraryCheckSession
{
    /// <param name="collectCoverage">Measure each class's coverage contribution while it is checked.
    /// The check has parsed the class anyway and is about to release the tree, so this costs the
    /// measurement alone and saves a later coverage report a whole parse pass over the library. Left
    /// off unless the caller is going to report coverage.</param>
    /// <param name="timings">Collects where the run's time went, or null (backlog B128). Costs two
    /// timestamp reads per phase, so passing one is not a decision that needs weighing.</param>
    /// <param name="cancellationToken">Stops the run - no class is started after it is cancelled, and the
    /// whole-graph analyses are not begun - and throws <see cref="OperationCanceledException"/>. Nothing
    /// is returned from a stopped run, so no caller can record half a check's findings as the whole.</param>
    public static IReadOnlyList<Finding> Check(
        DirectedGraph graph,
        IEnumerable<ModelNode> models,
        StyleCheckingSettings settings,
        ICustomDictionaryService customDictionary,
        IDictionaryManagerService dictionaryManager,
        bool honorSuppressions = true,
        bool? dependenciesAnalyzed = null,
        string? repositoryRoot = null,
        bool collectCoverage = false,
        CheckTimings? timings = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Classes recovered from an encrypted library's documentation are dropped here, at the one
        // place every surface goes through, rather than left to each caller to remember. They are
        // loaded so that references into them resolve — not so they can be judged: their "source"
        // is MLQT's own reconstruction, so any finding would be about the reconstruction, and it
        // would name a third-party library the user cannot edit in any case.
        //
        // This is the first of three filters, not the only one: StyleCheckRunner.RunFindings returns
        // nothing for a stub, and GraphAnalysisContext drops them again for the whole-graph pass. So
        // removing *this* one changes no result any caller can see, and mutation testing reports it
        // as a survivor for that reason (B219) — it is deliberate depth, not an untested guard. The
        // observable rule is covered by ExternalStubWriteGuardTests; keep it that way rather than
        // reading the survivor as a missing test.
        var modelList = (models as IReadOnlyList<ModelNode> ?? models.ToList())
            .Where(node => node is null || !node.IsExternalStub)
            .ToList();

        // Parse diagnostics are always reported and are not gated by the severity map. A class that
        // failed to parse is one the style rules below either skip outright (a placeholder) or read
        // only partly, so reporting the style result without the parse error would understate the
        // problem — and "no rules enabled" still has to report a file that cannot be read.
        if (!settings.HasAnyStyleRuleEnabled)
            return ParserErrorReporter.ToFindings(modelList);

        var context = StyleCheckContext.Build(
            settings, graph, customDictionary, dictionaryManager, repositoryRoot, collectCoverage,
            honorSuppressions, timings);
        var all = new System.Collections.Concurrent.ConcurrentBag<Finding>();

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1),
            CancellationToken = cancellationToken,
        };
        Parallel.ForEach(modelList, options, node =>
        {
            if (node is null || node.IsParseFailurePlaceholder)
                return;

            try
            {
                foreach (var finding in StyleCheckRunner.RunFindings(node, settings, context, honorSuppressions))
                    all.Add(finding);
            }
            catch (Exception ex)
            {
                // One class that cannot be checked must not stop the run — but it must not vanish
                // from it either. Swallowing this dropped every finding for the class, so the totals
                // moved between runs of the same tool on the same code with nothing to explain it.
                all.Add(CheckFailure.For(node.Id, ex));
            }
        });

        // Read after the per-class pass, not before it. A class nothing had parsed records its parse
        // errors when the pass first parses it, so read beforehand they reached only the next run in
        // the same session, and two checks of unchanged code disagreed (B352).
        var results = all.ToList();
        results.AddRange(ParserErrorReporter.ToFindings(modelList));

        // Whole-graph analyses (Phase 6): run once over the checked model set and merge. A no-op until
        // graph analyzers are registered and their rules enabled, so it never affects a per-class-only run.
        cancellationToken.ThrowIfCancellationRequested();
        var checkable = modelList.Where(m => m is not null && !m.IsParseFailurePlaceholder).ToList();
        var graphContext = new GraphAnalysisContext(graph, settings, checkable, dependenciesAnalyzed)
        {
            Timings = timings,
        };
        results.AddRange(GraphAnalysisRunner.Run(graphContext, honorSuppressions));

        return results;
    }
}
